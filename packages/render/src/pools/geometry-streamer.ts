import type { Optional } from "@icicle-engine/core";
import type { GpuSession, GraphBuffer, GraphBuilder } from "@icicle-engine/gpu";
import type { PageFeedbackSink } from "../cull/cluster-cull.ts";
import type { GeometryStreamingStats } from "../protocol.ts";
import { type BakedMeshPage, type BakedMeshPageMeta, decodeMeshPage } from "./baked-mesh.ts";
import type { GeometryMesh, GeometryPageAllocation, GeometryPool } from "./geometry-pool.ts";

export interface GeometryStreamerOptions {
  readonly session: GpuSession;
  readonly geometry: GeometryPool;
  /** Reads an auxiliary geometry page chunk for the registered Mesh key. */
  readonly readChunk: (meshKey: number, chunkId: string) => Promise<Uint8Array>;
  /** Maximum concurrent async `readChunk()` operations; 4 by default. */
  readonly maxConcurrentLoads?: Optional<number>;
  /** Maximum pages mounted synchronously per `Extract` tick; 4 by default. */
  readonly maxMountsPerFrame?: Optional<number>;
  /** Minimum frames a page must remain unused by GPU feedback before LRU eviction; 2 by default. */
  readonly evictGraceFrames?: Optional<number>;
  /** Called when decoded pages or freed budget become ready so paused/Edit Mode views request a Redraw. */
  readonly onWorkReady?: Optional<() => void>;
}

type PageState = "unloaded" | "loading" | "ready" | "resident";

interface StreamedMeshEntry {
  readonly meshKey: number;
  readonly mesh: GeometryMesh;
  readonly pageBase: number;
  readonly pageCount: number;
  readonly pages: StreamedPageEntry[];
  disposed: boolean;
}

interface StreamedPageEntry {
  readonly owner: StreamedMeshEntry;
  readonly localPage: number;
  readonly globalPage: number;
  readonly meta: BakedMeshPageMeta;
  readonly pinned: boolean;
  state: PageState;
  /** Count of currently resident child pages that depend on this page. */
  residentChildCount: number;
  /** Latest GPU error priority requested for this page (0 when not requested). */
  priority: number;
  /** Frame counter when GPU feedback last marked this page USED (or when mounted). */
  lastUsedFrame: number;
  decoded: Optional<BakedMeshPage>;
  alloc: Optional<GeometryPageAllocation>;
}

interface StagingSlot {
  buffer: GPUBuffer;
  capacityWords: number;
  state: "idle" | "copied" | "mapping";
  copiedWords: number;
  submittedFrame: number;
}

interface RetiredPage {
  readonly alloc: GeometryPageAllocation;
  ready: boolean;
}

const FEEDBACK_USED_BIT = 0x80000000;
const FEEDBACK_PRIORITY_MASK = 0x7fffffff;
const STAGING_RING_SIZE = 6;
const DEFAULT_MAX_CONCURRENT_LOADS = 4;
const DEFAULT_MAX_MOUNTS_PER_FRAME = 4;
const DEFAULT_EVICT_GRACE_FRAMES = 2;

/**
 * Manages GPU-driven on-demand streaming of Virtual Geometry pages:
 * - non-blocking ring readback of per-page USED bits and missing-child priorities
 * - top-down dependency-ordered async `AssetStore.readChunk` loading
 * - synchronous `Extract`-stage mounting capped per frame
 * - bottom-up leaf-first LRU eviction under `Residency Budget` with deferred retirement after GPU work finishes
 */
export class GeometryStreamer implements PageFeedbackSink {
  readonly #session: GpuSession;
  readonly #geometry: GeometryPool;
  readonly #readChunk: (meshKey: number, chunkId: string) => Promise<Uint8Array>;
  readonly #maxConcurrentLoads: number;
  readonly #maxMountsPerFrame: number;
  readonly #evictGraceFrames: number;
  readonly #onWorkReady: Optional<() => void>;

  readonly #meshes = new Map<number, StreamedMeshEntry>();
  readonly #byGlobalPage = new Map<number, StreamedPageEntry>();
  readonly #requested = new Set<StreamedPageEntry>();
  readonly #readyQueue: StreamedPageEntry[] = [];
  readonly #retired: RetiredPage[] = [];
  readonly #ring: StagingSlot[] = [];
  readonly #pendingCopies: StagingSlot[] = [];

  #frame = 0;
  #lastFeedbackFrame = -1;
  #loadingCount = 0;
  #residentBytes = 0;
  #loads = 0;
  #evictions = 0;
  #hits = 0;
  #disposed = false;

  constructor(options: GeometryStreamerOptions) {
    this.#session = options.session;
    this.#geometry = options.geometry;
    this.#readChunk = options.readChunk;
    this.#maxConcurrentLoads = Math.max(
      1,
      options.maxConcurrentLoads ?? DEFAULT_MAX_CONCURRENT_LOADS,
    );
    this.#maxMountsPerFrame = Math.max(
      1,
      options.maxMountsPerFrame ?? DEFAULT_MAX_MOUNTS_PER_FRAME,
    );
    this.#evictGraceFrames = Math.max(0, options.evictGraceFrames ?? DEFAULT_EVICT_GRACE_FRAMES);
    this.#onWorkReady = options.onWorkReady;
  }

  /** Registers a newly uploaded streamed `GeometryMesh` (Page 0 already pinned and resident). */
  registerMesh(meshKey: number, mesh: GeometryMesh): void {
    if (mesh.pageBase === undefined || mesh.pageCount === undefined || !mesh.streaming) return;
    if (this.#meshes.has(meshKey)) this.unregisterMesh(meshKey);
    const pages: StreamedPageEntry[] = [];
    const entry: StreamedMeshEntry = {
      meshKey,
      mesh,
      pageBase: mesh.pageBase,
      pageCount: mesh.pageCount,
      pages,
      disposed: false,
    };
    for (let i = 0; i < mesh.pageCount; i++) {
      const meta = mesh.streaming.pages[i] as BakedMeshPageMeta;
      const globalPage = mesh.pageBase + i;
      const pinned = i === 0;
      const page: StreamedPageEntry = {
        owner: entry,
        localPage: i,
        globalPage,
        meta,
        pinned,
        state: pinned ? "resident" : "unloaded",
        residentChildCount: 0,
        priority: 0,
        lastUsedFrame: pinned ? this.#frame : 0,
        decoded: undefined,
        alloc: undefined,
      };
      pages.push(page);
      this.#byGlobalPage.set(globalPage, page);
    }
    this.#meshes.set(meshKey, entry);
  }

  /** Unregisters a streamed Mesh before its GPU ranges are released, freeing mounted non-root pages. */
  unregisterMesh(meshKey: number): void {
    const entry = this.#meshes.get(meshKey);
    if (!entry) return;
    entry.disposed = true;
    this.#meshes.delete(meshKey);
    for (const page of entry.pages) {
      this.#byGlobalPage.delete(page.globalPage);
      this.#requested.delete(page);
      page.decoded = undefined;
      if (!page.pinned && page.state === "resident" && page.alloc) {
        this.#geometry.unmountPage(entry.mesh, page.localPage);
        this.#residentBytes -= page.alloc.bytes;
        this.#geometry.releasePage(page.alloc);
        page.alloc = undefined;
      }
      page.state = "unloaded";
    }
    for (let i = this.#readyQueue.length - 1; i >= 0; i--) {
      if ((this.#readyQueue[i] as StreamedPageEntry).owner === entry) {
        this.#readyQueue.splice(i, 1);
      }
    }
  }

  /** Schedules a copy pass from `cullWork` into an idle `MAP_READ` ring slot (never blocks). */
  recordFeedbackCopy(
    graph: GraphBuilder,
    viewId: string,
    cullWork: GraphBuffer,
    feedbackBaseWord: number,
    pageCount: number,
  ): void {
    if (this.#disposed || pageCount <= 0 || this.#meshes.size === 0) return;
    const slot = this.#acquireStagingSlot(pageCount);
    if (!slot) return;
    slot.state = "copied";
    slot.copiedWords = pageCount;
    slot.submittedFrame = this.#frame;
    this.#pendingCopies.push(slot);
    const dst = graph.importBuffer(`icicle.pageFeedback.${viewId}`, slot.buffer);
    graph.copyPass(
      "cull_feedback",
      { reads: [[cullWork, "copy-src"]], writes: [[dst, "copy-dst"]] },
      (encoder, r) => {
        encoder.copyBufferToBuffer(
          r.buffer(cullWork),
          feedbackBaseWord * 4,
          r.buffer(dst),
          0,
          pageCount * 4,
        );
      },
    );
    graph.output(dst);
  }

  /** Initiates non-blocking `mapAsync` readback for every feedback copy submitted in the last render. */
  onSubmitted(): void {
    if (this.#disposed || this.#pendingCopies.length === 0) {
      this.#pendingCopies.length = 0;
      return;
    }
    const slots = this.#pendingCopies.splice(0);
    for (const slot of slots) {
      slot.state = "mapping";
      const words = slot.copiedWords;
      const submittedFrame = slot.submittedFrame;
      void slot.buffer
        .mapAsync(GPUMapMode.READ, 0, words * 4)
        .then(() => {
          if (this.#disposed) {
            try {
              slot.buffer.unmap();
            } catch {}
            slot.buffer.destroy();
            return;
          }
          const copy = new Uint32Array(slot.buffer.getMappedRange(0, words * 4).slice(0));
          slot.buffer.unmap();
          slot.state = "idle";
          this.#processFeedback(copy, submittedFrame);
        })
        .catch(() => {
          slot.state = "idle";
        });
    }
  }

  /**
   * Runs synchronously during `Extract` (before render):
   * 1. Releases retired page ranges whose GPU work has completed.
   * 2. Mounts ready decoded pages (capped per frame), evicting unused LRU leaf pages when needed.
   * 3. Keeps async chunk loading pipeline topped up.
   */
  tick(): void {
    if (this.#disposed) return;
    this.#frame++;
    this.#drainRetired();
    this.#mountReadyPages();
    this.#scheduleLoads();
  }

  /** Waits for submitted GPU work and releases all pending retired page allocations. */
  async flushRetired(): Promise<void> {
    if (this.#disposed || this.#retired.length === 0) return;
    await this.#session.device.queue.onSubmittedWorkDone().catch(() => {});
    for (const item of this.#retired) item.ready = true;
    this.#drainRetired();
  }

  /** Current streaming statistics for `render.residency`. */
  stats(): GeometryStreamingStats {
    let total = 0;
    let resident = 0;
    let pinned = 0;
    let loading = 0;
    for (const page of this.#byGlobalPage.values()) {
      total++;
      if (page.state === "resident") resident++;
      if (page.pinned) pinned++;
      if (page.state === "loading") loading++;
    }
    const budget = this.#geometry.budget;
    return {
      pages: {
        total,
        resident,
        pinned,
        loading,
        requested: this.#requested.size,
      },
      bytes: {
        resident: this.#residentBytes,
        ...(budget !== undefined && { budget }),
      },
      counters: {
        loads: this.#loads,
        evictions: this.#evictions,
        hits: this.#hits,
      },
    };
  }

  /** Aborts in-flight work cleanly and destroys idle staging buffers (e.g. on device loss). */
  dispose(): void {
    if (this.#disposed) return;
    this.#disposed = true;
    this.#pendingCopies.length = 0;
    this.#readyQueue.length = 0;
    this.#requested.clear();
    this.#retired.length = 0;
    for (const entry of this.#meshes.values()) entry.disposed = true;
    this.#meshes.clear();
    this.#byGlobalPage.clear();
    for (const slot of this.#ring) {
      if (slot.state !== "mapping") slot.buffer.destroy();
    }
    this.#ring.length = 0;
  }

  #acquireStagingSlot(words: number): Optional<StagingSlot> {
    const needed = Math.max(64, words);
    for (const slot of this.#ring) {
      if (slot.state !== "idle") continue;
      if (slot.capacityWords < needed) {
        slot.buffer.destroy();
        const cap = Math.max(needed, slot.capacityWords * 2);
        slot.buffer = this.#session.createBuffer({
          label: "icicle.pageFeedback.staging",
          size: cap * 4,
          usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
        });
        slot.capacityWords = cap;
      }
      return slot;
    }
    if (this.#ring.length < STAGING_RING_SIZE) {
      const slot: StagingSlot = {
        buffer: this.#session.createBuffer({
          label: "icicle.pageFeedback.staging",
          size: needed * 4,
          usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
        }),
        capacityWords: needed,
        state: "idle",
        copiedWords: 0,
        submittedFrame: 0,
      };
      this.#ring.push(slot);
      return slot;
    }
    return undefined;
  }

  #processFeedback(words: Uint32Array, submittedFrame: number): void {
    // Decay previous-frame request priorities once per frame so multiple views in the same frame merge.
    if (submittedFrame > this.#lastFeedbackFrame) {
      for (const page of this.#requested) page.priority = 0;
      this.#requested.clear();
      this.#lastFeedbackFrame = submittedFrame;
    }

    const isLatestFrame = submittedFrame === this.#lastFeedbackFrame;
    for (let g = 0; g < words.length; g++) {
      const w = words[g] as number;
      if (w === 0) continue;
      const page = this.#byGlobalPage.get(g);
      if (!page || page.owner.disposed) continue;
      if ((w & FEEDBACK_USED_BIT) !== 0) {
        page.lastUsedFrame = Math.max(page.lastUsedFrame, submittedFrame);
        this.#hits++;
      }
      if (!isLatestFrame) continue;
      const prio = w & FEEDBACK_PRIORITY_MASK;
      if (prio > 0 && page.state !== "resident") {
        page.priority = Math.max(page.priority, prio);
        this.#requested.add(page);
      }
    }
    this.#scheduleLoads();
  }

  #findLoadCandidate(page: StreamedPageEntry): Optional<StreamedPageEntry> {
    for (const depIdx of page.meta.deps) {
      const dep = page.owner.pages[depIdx];
      if (!dep || dep.state === "resident") continue;
      if (dep.state === "unloaded") return this.#findLoadCandidate(dep);
      // Ancestor is already loading or ready; wait for it before loading deeper descendants.
      return undefined;
    }
    return page.state === "unloaded" ? page : undefined;
  }

  #scheduleLoads(): void {
    if (
      this.#disposed ||
      this.#loadingCount >= this.#maxConcurrentLoads ||
      this.#requested.size === 0
    ) {
      return;
    }
    const ordered = [...this.#requested].sort(
      (a, b) => b.priority - a.priority || a.globalPage - b.globalPage,
    );
    for (const req of ordered) {
      if (this.#loadingCount >= this.#maxConcurrentLoads) break;
      const target = this.#findLoadCandidate(req);
      if (!target || target.meta.chunkId === "") continue;
      this.#startLoad(target);
    }
  }

  #startLoad(target: StreamedPageEntry): void {
    target.state = "loading";
    this.#loadingCount++;
    const { owner, meta } = target;
    void this.#readChunk(owner.meshKey, meta.chunkId)
      .then((bytes) => {
        this.#loadingCount--;
        if (this.#disposed || owner.disposed) return;
        target.decoded = decodeMeshPage(bytes);
        target.state = "ready";
        this.#readyQueue.push(target);
        this.#onWorkReady?.();
        this.#scheduleLoads();
      })
      .catch(() => {
        this.#loadingCount--;
        if (this.#disposed || owner.disposed) return;
        target.state = "unloaded";
        target.priority = 0;
        this.#requested.delete(target);
        this.#scheduleLoads();
      });
  }

  #depsResident(page: StreamedPageEntry): boolean {
    for (const depIdx of page.meta.deps) {
      if (page.owner.pages[depIdx]?.state !== "resident") return false;
    }
    return true;
  }

  #collectAncestors(page: StreamedPageEntry, out: Set<StreamedPageEntry>): void {
    for (const depIdx of page.meta.deps) {
      const dep = page.owner.pages[depIdx];
      if (!dep || out.has(dep)) continue;
      out.add(dep);
      this.#collectAncestors(dep, out);
    }
  }

  #evictFor(target: StreamedPageEntry, payload: BakedMeshPage): "evicted" | "waiting" | "none" {
    const protectedPages = new Set<StreamedPageEntry>([target]);
    this.#collectAncestors(target, protectedPages);

    const needVerts = payload.positions.length / 3;
    const needSlots = payload.clusterVertices.length;
    const needTriWords = Math.ceil(payload.clusterTriangles.length / 4);

    // Count space already queued for deferred retirement.
    let retiredVerts = 0;
    let retiredSlots = 0;
    let retiredTriWords = 0;
    for (const r of this.#retired) {
      retiredVerts += r.alloc.vertexCount;
      retiredSlots += r.alloc.slotCount;
      retiredTriWords += r.alloc.triangleWordCount;
    }

    const stats = this.#geometry.stats();
    // Each stream needs a single contiguous free run; do not assume retired blocks coalesce with existing free runs.
    const covers = () =>
      (stats.streams.vertices.largestFree >= needVerts || retiredVerts >= needVerts) &&
      (stats.streams.staticVertices.largestFree >= needVerts || retiredVerts >= needVerts) &&
      (stats.streams.slots.largestFree >= needSlots || retiredSlots >= needSlots) &&
      (stats.streams.triangleWords.largestFree >= needTriWords || retiredTriWords >= needTriWords);

    if (this.#retired.length > 0 && covers()) return "waiting";

    const evictable: StreamedPageEntry[] = [];
    for (const page of this.#byGlobalPage.values()) {
      if (
        page.pinned ||
        page.state !== "resident" ||
        page.residentChildCount > 0 ||
        page.lastUsedFrame >= this.#frame - this.#evictGraceFrames ||
        this.#requested.has(page) ||
        page.priority > 0 ||
        protectedPages.has(page)
      ) {
        continue;
      }
      evictable.push(page);
    }
    evictable.sort((a, b) => a.lastUsedFrame - b.lastUsedFrame || b.globalPage - a.globalPage);

    let evicted = 0;
    for (const victim of evictable) {
      if (evicted > 0 && covers()) break;
      const alloc = victim.alloc;
      if (!alloc) continue;
      this.#geometry.unmountPage(victim.owner.mesh, victim.localPage);
      victim.state = "unloaded";
      victim.alloc = undefined;
      this.#residentBytes -= alloc.bytes;
      for (const depIdx of victim.meta.deps) {
        const dep = victim.owner.pages[depIdx];
        if (dep && dep.residentChildCount > 0) dep.residentChildCount--;
      }
      this.#evictions++;
      evicted++;
      retiredVerts += alloc.vertexCount;
      retiredSlots += alloc.slotCount;
      retiredTriWords += alloc.triangleWordCount;
      this.#retire(alloc);
    }

    if (evicted > 0) return "evicted";
    if (this.#retired.length > 0) return "waiting";
    return "none";
  }

  #retire(alloc: GeometryPageAllocation): void {
    const item: RetiredPage = { alloc, ready: false };
    this.#retired.push(item);
    void this.#session.device.queue
      .onSubmittedWorkDone()
      .then(() => {
        item.ready = true;
        if (!this.#disposed && this.#readyQueue.length > 0) this.#onWorkReady?.();
      })
      .catch(() => {
        item.ready = true;
      });
  }

  #drainRetired(): void {
    let kept = 0;
    for (const item of this.#retired) {
      if (item.ready) this.#geometry.releasePage(item.alloc);
      else this.#retired[kept++] = item;
    }
    this.#retired.length = kept;
  }

  #mountReadyPages(): void {
    if (this.#readyQueue.length === 0) return;
    // Mount ancestors (lower localPage) and higher-priority pages first.
    this.#readyQueue.sort(
      (a, b) =>
        Number(this.#depsResident(b)) - Number(this.#depsResident(a)) ||
        b.priority - a.priority ||
        a.localPage - b.localPage,
    );
    let mounted = 0;
    let i = 0;
    while (i < this.#readyQueue.length && mounted < this.#maxMountsPerFrame) {
      const page = this.#readyQueue[i] as StreamedPageEntry;
      if (page.owner.disposed || !page.decoded || page.state !== "ready") {
        this.#readyQueue.splice(i, 1);
        continue;
      }
      if (!this.#depsResident(page)) {
        i++;
        continue;
      }
      if (!this.#geometry.wouldFitPage(page.decoded)) {
        const outcome = this.#evictFor(page, page.decoded);
        if (outcome === "evicted" || outcome === "waiting") {
          // Wait for deferred retirement to free ranges on a subsequent tick without UAF.
          i++;
          continue;
        }
        // Budget exhausted with nothing evictable: keep the resident parent drawing cleanly.
        page.decoded = undefined;
        page.state = "unloaded";
        page.priority = 0;
        this.#requested.delete(page);
        this.#readyQueue.splice(i, 1);
        continue;
      }
      const alloc = this.#geometry.mountPage(page.owner.mesh, page.localPage, page.decoded);
      page.alloc = alloc;
      page.decoded = undefined;
      page.state = "resident";
      page.lastUsedFrame = this.#frame;
      page.priority = 0;
      this.#requested.delete(page);
      for (const depIdx of page.meta.deps) {
        const dep = page.owner.pages[depIdx];
        if (dep) dep.residentChildCount++;
      }
      this.#residentBytes += alloc.bytes;
      this.#loads++;
      mounted++;
      this.#readyQueue.splice(i, 1);
    }
    if (mounted > 0 && (this.#readyQueue.length > 0 || this.#loadingCount > 0)) {
      this.#onWorkReady?.();
    }
  }
}
