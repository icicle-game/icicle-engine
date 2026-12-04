import type { Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { GrowableBuffer, grownCapacity, storageRefusal } from "./growable-buffer.ts";
import { RangeAllocator } from "./range-allocator.ts";

/** One instance as the GPU reads it; an Entity with N Sections has N of them. */
export interface InstanceRecord {
  /** Row-major 3x4 world matrix, the layout GlobalTransform stores. */
  readonly world: ArrayLike<number>;
  /** Local bounding sphere: center xyz, radius. */
  readonly bounds: ArrayLike<number>;
  /** The Section's Clusters in the Geometry Pool. */
  readonly firstCluster: number;
  readonly clusterCount: number;
  /** Material Table slot. */
  readonly material: number;
  readonly flags: number;
  /** Vertex index into the streams a Deformer may rewrite: positions, normals and tangents, Outline Normals. */
  readonly deformVertexBase: number;
  /** Vertex index into the streams that never change: UV and vertex color. */
  readonly staticVertexBase: number;
  /** Word offset of the Shading Model's per-instance data; 0 is none. */
  readonly instanceData: number;
  /** Number of LOD 0 leaf Clusters at [firstCluster, firstCluster + leafClusterCount); defaults to clusterCount. */
  readonly leafClusterCount?: Optional<number>;
  /** Mesh SDF descriptor index in MeshSdfPool; 0 when none. */
  readonly sdfId?: Optional<number>;
  /** First streaming page index in GeometryPool Stream 11; 0xffffffff when non-streamed or deformed. */
  readonly pageBase?: Optional<number>;
  /** Texture Table handle of this instance's baked RGBM lightmap atlas; 0 when none. */
  readonly lightmapTexture?: Optional<number>;
  /** Packed lightmap flags and fixed-point intensity (`(round(intensity * 4095) << 16) | flags`). */
  readonly lightmapParams?: Optional<number>;
  /** Normalized `[scaleU, scaleV, offsetU, offsetV]` atlas transform, or `[r, g, b, 1]` dynamic probe irradiance. */
  readonly lightmapSt?: Optional<ArrayLike<number>>;
}

const recordWords = 32;
const prevWorldWords = 12;

/**
 * `array<Instance>` is the Instance Pool; `world` maps a local point as `vec4(p, 1) * world`.
 * `instance_deformed` marks a deformed instance, whose Cluster bounds hold only in the bind pose,
 * so Cluster-level culling must skip it.
 */
export const instancePoolLibrary: ShaderLibrary = {
  name: "icicle_instance_pool",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": /* wgsl */ `
const instance_deformed = 1u;

struct Instance {
  world: mat3x4f,
  bounds: vec4f,
  first_cluster: u32,
  cluster_count: u32,
  material: u32,
  flags: u32,
  deform_vertex_base: u32,
  static_vertex_base: u32,
  instance_data: u32,
  leaf_cluster_count: u32,
  sdf_id: u32,
  page_base: u32,
  lightmap_texture: u32,
  lightmap_params: u32,
  lightmap_st: vec4f,
}
`,
  },
};

interface Slots {
  readonly first: number;
  readonly count: number;
}

interface DirtyBitset {
  bits: Uint32Array;
  minWord: number;
  maxWord: number;
}

const createDirtyBitset = (): DirtyBitset => ({
  bits: new Uint32Array(0),
  minWord: 0x7fffffff,
  maxWord: -1,
});

function markDirtyBit(state: DirtyBitset, slot: number): void {
  const word = slot >>> 5;
  if (word >= state.bits.length) {
    const next = new Uint32Array(Math.max((word + 1) * 2, 16));
    next.set(state.bits);
    state.bits = next;
  }
  state.bits[word] = (state.bits[word] as number) | (1 << (slot & 31));
  if (word < state.minWord) state.minWord = word;
  if (word > state.maxWord) state.maxWord = word;
}

function clearDirtyBits(state: DirtyBitset): void {
  if (state.maxWord >= state.minWord) {
    state.bits.fill(0, state.minWord, state.maxWord + 1);
    state.minWord = 0x7fffffff;
    state.maxWord = -1;
  }
}

/** Copies a world matrix; whether that changed `to`. */
function copyWorld(from: Float32Array, at: number, to: Float32Array, toAt: number): boolean {
  let changed = false;
  for (let i = 0; i < prevWorldWords; i++) {
    const v = from[at + i] as number;
    if (to[toAt + i] === v) continue;
    to[toAt + i] = v;
    changed = true;
  }
  return changed;
}

const storageBuffer = (session: GpuSession, label: string) =>
  new GrowableBuffer(session, label, GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST);

/** Sends all rows when `storage` has to grow for them, and else the dirty ones. */
function uploadRows(
  session: GpuSession,
  storage: GrowableBuffer,
  data: Uint32Array<ArrayBuffer> | Float32Array<ArrayBuffer>,
  strideWords: number,
  dirty: DirtyBitset,
): GPUBuffer {
  // At least one row: shaders bind the pool as an array of rows even when it is empty.
  const bytes = Math.max(strideWords * 4, data.byteLength);
  if (storage.size < bytes) {
    session.device.queue.writeBuffer(storage.grow(bytes), 0, data);
    clearDirtyBits(dirty);
  } else {
    uploadDirtyRuns(session, storage.buffer, data, strideWords, dirty);
  }
  return storage.buffer;
}

function uploadDirtyRuns(
  session: GpuSession,
  buffer: GPUBuffer,
  data: Uint32Array | Float32Array,
  strideWords: number,
  state: DirtyBitset,
): void {
  if (state.maxWord < state.minWord) return;
  const { bits, minWord: minW, maxWord: maxW } = state;
  const maxSlot = data.length / strideWords;
  let runStart = -1;
  for (let w = minW; w <= maxW; w++) {
    let mask = bits[w] as number;
    if (mask === 0) {
      if (runStart >= 0) {
        const runEnd = w << 5;
        session.device.queue.writeBuffer(
          buffer,
          runStart * strideWords * 4,
          data.subarray(runStart * strideWords, runEnd * strideWords),
        );
        runStart = -1;
      }
      continue;
    }
    bits[w] = 0;
    if (mask === 0xffffffff) {
      if (runStart < 0) runStart = w << 5;
      continue;
    }
    const base = w << 5;
    for (let b = 0; b < 32; b++) {
      if ((mask & 1) !== 0) {
        if (runStart < 0) runStart = base + b;
      } else if (runStart >= 0) {
        const runEnd = base + b;
        session.device.queue.writeBuffer(
          buffer,
          runStart * strideWords * 4,
          data.subarray(runStart * strideWords, runEnd * strideWords),
        );
        runStart = -1;
      }
      mask >>>= 1;
    }
  }
  if (runStart >= 0) {
    const runEnd = Math.min((maxW + 1) << 5, maxSlot);
    if (runEnd > runStart) {
      session.device.queue.writeBuffer(
        buffer,
        runStart * strideWords * 4,
        data.subarray(runStart * strideWords, runEnd * strideWords),
      );
    }
  }
  state.minWord = 0x7fffffff;
  state.maxWord = -1;
}

/**
 * Every renderable instance's record in one storage buffer. An Entity takes contiguous slots, one
 * per Section of its Mesh, and keeps them until it is freed.
 */
export class InstancePool {
  readonly #entities: Optional<number>[] = [];
  readonly #slots = new Map<number, Slots>();
  // shortcut: freed ranges are never merged, so many multi-Section frees fragment; merge when that shows.
  readonly #space = new RangeAllocator({ merge: false });
  readonly #session: Optional<GpuSession>;
  /** Slots the arrays below have room for. */
  #capacity = 0;
  #words = { u32: new Uint32Array(0), f32: new Float32Array(0) };
  #prevWorlds = new Float32Array(0);
  /** The world matrices of the last advancing frame, of the slots in `#drawnSlots`. */
  #drawnWorlds = new Float32Array(0);
  readonly #dirty = createDirtyBitset();
  readonly #prevDirty = createDirtyBitset();
  readonly #freshSlots = new Set<number>();
  /** Slots written since the last advancing frame, and those written before it. */
  #writtenSlots = new Set<number>();
  #drawnSlots = new Set<number>();
  readonly #clustersByMaterial = new Map<number, number>();
  #clustersVersion = 0;
  #records: Optional<GrowableBuffer>;
  #prevRecords: Optional<GrowableBuffer>;

  /** Takes no more than the device of `session`, when given, allows a storage buffer. */
  constructor(session?: Optional<GpuSession>) {
    this.#session = session;
  }

  /** Makes room for `slots`; throws a RangeError when the device does not allow it. */
  #ensureCapacity(slots: number): void {
    const grown = grownCapacity({ slots: this.#capacity }, { slots }, (c) =>
      this.#session
        ? storageRefusal(this.#session, "The Instance Pool", [c.slots * recordWords * 4])
        : undefined,
    );
    if (!grown) return;
    this.#capacity = grown.slots;
    const words = new Uint32Array(grown.slots * recordWords);
    words.set(this.#words.u32);
    this.#words = { u32: words, f32: new Float32Array(words.buffer) };
    const prev = new Float32Array(grown.slots * prevWorldWords);
    prev.set(this.#prevWorlds);
    this.#prevWorlds = prev;
    const drawn = new Float32Array(grown.slots * prevWorldWords);
    drawn.set(this.#drawnWorlds);
    this.#drawnWorlds = drawn;
  }

  #adjustClusters(material: number, delta: number): void {
    if (delta === 0) return;
    const next = (this.#clustersByMaterial.get(material) ?? 0) + delta;
    if (next > 0) this.#clustersByMaterial.set(material, next);
    else this.#clustersByMaterial.delete(material);
    this.#clustersVersion++;
  }

  /** Slots handed out so far, freed ones included; a shader walks this many. */
  get length(): number {
    return this.#space.end;
  }

  /** Entities holding slots. */
  get entities(): number {
    return this.#slots.size;
  }

  /** Monotonic version incremented whenever any Material's Cluster total changes. */
  get clustersVersion(): number {
    return this.#clustersVersion;
  }

  /** Visits each Material Table slot that records with Clusters use, with their Clusters together. */
  forEachMaterialClusters(visit: (material: number, clusters: number) => void): void {
    for (const [material, clusters] of this.#clustersByMaterial) visit(material, clusters);
  }

  /**
   * The Material slots, of those in `materials`, of the records whose world bounding sphere is not
   * outside one of `planes` (`frustumPlanes`), as the GPU cull tests them.
   * shortcut: a deformed instance counts at its bind-pose bounds, since the posed ones live only on
   * the GPU; read them back if an image sampled only by a posed-in instance goes missing.
   */
  materialsInside(
    planes: readonly number[],
    materials: { has(slot: number): boolean },
  ): Set<number> {
    const found = new Set<number>();
    const { u32, f32 } = this.#words;
    for (let s = 0; s < this.length; s++) {
      const at = s * recordWords;
      const material = u32[at + 18] as number;
      if (u32[at + 17] === 0 || found.has(material) || !materials.has(material)) continue;
      const m = (i: number) => f32[at + i] as number;
      const scale = Math.max(...[0, 1, 2].map((c) => Math.hypot(m(c), m(4 + c), m(8 + c))));
      const [x, y, z] = [0, 4, 8].map(
        (r) => m(r) * m(12) + m(r + 1) * m(13) + m(r + 2) * m(14) + m(r + 3),
      );
      const radius = m(15) * scale;
      let inside = true;
      for (let k = 0; k < 6 && inside; k++) {
        const p = (i: number) => planes[4 * k + i] as number;
        inside =
          p(0) * (x as number) + p(1) * (y as number) + p(2) * (z as number) + p(3) >= -radius;
      }
      if (inside) found.add(material);
    }
    return found;
  }

  /**
   * Takes `count` contiguous slots for the Entity, reusing freed ones first; returns the first slot.
   * Throws a RangeError, taking none, when its device has no room for more.
   */
  allocate(entity: number, count: number): number {
    if (this.#space.fit(count) === undefined) this.#ensureCapacity(this.#space.end + count);
    const first = this.#space.allocate(count);
    for (let s = first; s < first + count; s++) {
      this.#entities[s] = entity;
      this.#freshSlots.add(s);
    }
    this.#slots.set(entity, { first, count });
    return first;
  }

  /** Gives the Entity's slots back and zeroes their records; does nothing if it has none. */
  free(entity: number): void {
    const slots = this.#slots.get(entity);
    if (!slots) return;
    this.#slots.delete(entity);
    this.#entities.fill(undefined, slots.first, slots.first + slots.count);
    this.#space.free(slots.first, slots.count);
    // A zeroed record has no Clusters, so nothing draws from a freed slot.
    const { u32 } = this.#words;
    for (let s = slots.first; s < slots.first + slots.count; s++) {
      const at = s * recordWords;
      const oldClusters = u32[at + 17] as number;
      if (oldClusters > 0) this.#adjustClusters(u32[at + 18] as number, -oldClusters);
      u32.fill(0, at, at + recordWords);
      const prevAt = s * prevWorldWords;
      this.#prevWorlds.fill(0, prevAt, prevAt + prevWorldWords);
      this.#freshSlots.delete(s);
      this.#writtenSlots.delete(s);
      this.#drawnSlots.delete(s);
      markDirtyBit(this.#dirty, s);
      markDirtyBit(this.#prevDirty, s);
    }
  }

  slotsOf(entity: number): Optional<Slots> {
    return this.#slots.get(entity);
  }

  /** The Entity a slot belongs to, for picking from an instance ID. */
  entityOf(slot: number): Optional<number> {
    return this.#entities[slot];
  }

  /**
   * Makes the records as they now are those of a new advancing frame: `prevWorlds` becomes the world
   * matrices of the one before, and what is written from here until the next is a redraw's.
   */
  advancePrevWorlds(): void {
    const drawnWorlds = this.#drawnWorlds;
    const prevWorlds = this.#prevWorlds;
    for (const slot of this.#drawnSlots) {
      const at = slot * prevWorldWords;
      if (copyWorld(drawnWorlds, at, prevWorlds, at)) markDirtyBit(this.#prevDirty, slot);
    }
    this.#drawnSlots.clear();
    [this.#drawnSlots, this.#writtenSlots] = [this.#writtenSlots, this.#drawnSlots];
    const { f32 } = this.#words;
    for (const slot of this.#drawnSlots) {
      this.#freshSlots.delete(slot);
      copyWorld(f32, slot * recordWords, drawnWorlds, slot * prevWorldWords);
    }
  }

  /** Sets a slot's record; the next `upload` sends it. */
  write(slot: number, record: InstanceRecord): void {
    const { u32, f32 } = this.#words;
    const at = slot * recordWords;
    const oldClusters = u32[at + 17] as number;
    const oldMaterial = u32[at + 18] as number;
    if (oldClusters !== record.clusterCount || oldMaterial !== record.material) {
      if (oldClusters > 0) this.#adjustClusters(oldMaterial, -oldClusters);
      if (record.clusterCount > 0) this.#adjustClusters(record.material, record.clusterCount);
    }
    f32.set(record.world, at);
    f32.set(record.bounds, at + 12);
    u32[at + 16] = record.firstCluster;
    u32[at + 17] = record.clusterCount;
    u32[at + 18] = record.material;
    u32[at + 19] = record.flags;
    u32[at + 20] = record.deformVertexBase;
    u32[at + 21] = record.staticVertexBase;
    u32[at + 22] = record.instanceData;
    u32[at + 23] = record.leafClusterCount ?? record.clusterCount;
    u32[at + 24] = record.sdfId ?? 0;
    u32[at + 25] = record.pageBase ?? 0xffffffff;
    u32[at + 26] = record.lightmapTexture ?? 0;
    u32[at + 27] = record.lightmapParams ?? 0;
    const st = record.lightmapSt;
    if (st) {
      f32[at + 28] = st[0] ?? 0;
      f32[at + 29] = st[1] ?? 0;
      f32[at + 30] = st[2] ?? 0;
      f32[at + 31] = st[3] ?? 0;
    } else {
      f32[at + 28] = 0;
      f32[at + 29] = 0;
      f32[at + 30] = 0;
      f32[at + 31] = 0;
    }
    if (this.#freshSlots.has(slot)) {
      this.#prevWorlds.set(record.world, slot * prevWorldWords);
      markDirtyBit(this.#prevDirty, slot);
    }
    this.#writtenSlots.add(slot);
    markDirtyBit(this.#dirty, slot);
  }

  /** Updates only the lightmap/probe words across `count` contiguous slots; returns true when any word changed. */
  writeLightmap(
    first: number,
    count: number,
    texture: number,
    params: number,
    st0: number,
    st1: number,
    st2: number,
    st3: number,
  ): boolean {
    const { u32, f32 } = this.#words;
    const tex = texture >>> 0;
    const prm = params >>> 0;
    const f0 = Math.fround(st0);
    const f1 = Math.fround(st1);
    const f2 = Math.fround(st2);
    const f3 = Math.fround(st3);
    let changed = false;
    for (let i = 0; i < count; i++) {
      const slot = first + i;
      const at = slot * recordWords;
      if (
        u32[at + 26] === tex &&
        u32[at + 27] === prm &&
        f32[at + 28] === f0 &&
        f32[at + 29] === f1 &&
        f32[at + 30] === f2 &&
        f32[at + 31] === f3
      ) {
        continue;
      }
      u32[at + 26] = tex;
      u32[at + 27] = prm;
      f32[at + 28] = f0;
      f32[at + 29] = f1;
      f32[at + 30] = f2;
      f32[at + 31] = f3;
      markDirtyBit(this.#dirty, slot);
      changed = true;
    }
    return changed;
  }

  /** Updates only the 3x4 world matrix across `count` contiguous slots starting at `first`. */
  writeWorld(first: number, count: number, world: ArrayLike<number>, offset = 0): void {
    const { f32 } = this.#words;
    const m0 = world[offset] as number;
    const m1 = world[offset + 1] as number;
    const m2 = world[offset + 2] as number;
    const m3 = world[offset + 3] as number;
    const m4 = world[offset + 4] as number;
    const m5 = world[offset + 5] as number;
    const m6 = world[offset + 6] as number;
    const m7 = world[offset + 7] as number;
    const m8 = world[offset + 8] as number;
    const m9 = world[offset + 9] as number;
    const m10 = world[offset + 10] as number;
    const m11 = world[offset + 11] as number;
    for (let i = 0; i < count; i++) {
      const slot = first + i;
      const at = slot * recordWords;
      f32[at] = m0;
      f32[at + 1] = m1;
      f32[at + 2] = m2;
      f32[at + 3] = m3;
      f32[at + 4] = m4;
      f32[at + 5] = m5;
      f32[at + 6] = m6;
      f32[at + 7] = m7;
      f32[at + 8] = m8;
      f32[at + 9] = m9;
      f32[at + 10] = m10;
      f32[at + 11] = m11;
      if (this.#freshSlots.has(slot)) {
        const p = slot * prevWorldWords;
        this.#prevWorlds[p] = m0;
        this.#prevWorlds[p + 1] = m1;
        this.#prevWorlds[p + 2] = m2;
        this.#prevWorlds[p + 3] = m3;
        this.#prevWorlds[p + 4] = m4;
        this.#prevWorlds[p + 5] = m5;
        this.#prevWorlds[p + 6] = m6;
        this.#prevWorlds[p + 7] = m7;
        this.#prevWorlds[p + 8] = m8;
        this.#prevWorlds[p + 9] = m9;
        this.#prevWorlds[p + 10] = m10;
        this.#prevWorlds[p + 11] = m11;
        markDirtyBit(this.#prevDirty, slot);
      }
      this.#writtenSlots.add(slot);
      markDirtyBit(this.#dirty, slot);
    }
  }

  /**
   * Sends the records changed since the last upload, one `writeBuffer` per run of adjacent slots.
   * The returned buffer replaces the previous one when the pool outgrows it.
   */
  upload(session: GpuSession): GPUBuffer {
    this.#records ??= storageBuffer(session, "icicle.instancePool");
    return uploadRows(session, this.#records, this.#words.u32, recordWords, this.#dirty);
  }

  /**
   * Sends the previous-frame world matrices changed since the last upload, aligned 1:1 with slots
   * as `array<mat3x4f>`.
   */
  uploadPrevWorlds(session: GpuSession): GPUBuffer {
    this.#prevRecords ??= storageBuffer(session, "icicle.prevWorlds");
    return uploadRows(
      session,
      this.#prevRecords,
      this.#prevWorlds,
      prevWorldWords,
      this.#prevDirty,
    );
  }
}
