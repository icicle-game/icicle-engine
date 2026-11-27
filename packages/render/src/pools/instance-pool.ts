import type { Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { ShaderLibrary } from "../shaders/link-shader.ts";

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
}

const recordWords = 24;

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
}
`,
  },
};

interface Slots {
  readonly first: number;
  readonly count: number;
}

/**
 * Every renderable instance's record in one storage buffer. An Entity takes contiguous slots, one
 * per Section of its Mesh, and keeps them until it is freed.
 */
export class InstancePool {
  readonly #entities: Optional<number>[] = [];
  readonly #slots = new Map<number, Slots>();
  // shortcut: freed ranges are never merged, so many multi-Section frees fragment; merge when that shows.
  readonly #free: Slots[] = [];
  #words = { u32: new Uint32Array(0), f32: new Float32Array(0) };
  #dirtyBits = new Uint32Array(0);
  #dirtyMinWord = 0x7fffffff;
  #dirtyMaxWord = -1;
  readonly #clustersByMaterial = new Map<number, number>();
  #clustersVersion = 0;
  #buffer: Optional<GPUBuffer>;

  #markDirty(slot: number): void {
    const word = slot >>> 5;
    if (word >= this.#dirtyBits.length) {
      const next = new Uint32Array(Math.max((word + 1) * 2, 16));
      next.set(this.#dirtyBits);
      this.#dirtyBits = next;
    }
    this.#dirtyBits[word] = (this.#dirtyBits[word] as number) | (1 << (slot & 31));
    if (word < this.#dirtyMinWord) this.#dirtyMinWord = word;
    if (word > this.#dirtyMaxWord) this.#dirtyMaxWord = word;
  }

  #clearDirty(): void {
    if (this.#dirtyMaxWord >= this.#dirtyMinWord) {
      this.#dirtyBits.fill(0, this.#dirtyMinWord, this.#dirtyMaxWord + 1);
      this.#dirtyMinWord = 0x7fffffff;
      this.#dirtyMaxWord = -1;
    }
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
    return this.#entities.length;
  }

  /** Entities holding slots. */
  get entities(): number {
    return this.#slots.size;
  }

  /** Monotonic version incremented whenever any Material's Cluster total changes. */
  get clustersVersion(): number {
    return this.#clustersVersion;
  }

  /** Clusters of every record together, by Material Table slot. */
  clustersByMaterial(): Map<number, number> {
    return new Map(this.#clustersByMaterial);
  }

  /** Visits each Material Table slot with non-zero Clusters without copying the map. */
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

  /** Takes `count` contiguous slots for the Entity, reusing freed ones first; returns the first slot. */
  allocate(entity: number, count: number): number {
    const hole = this.#free.findIndex((range) => range.count >= count);
    let first = this.#entities.length;
    if (hole >= 0) {
      const range = this.#free[hole] as Slots;
      first = range.first;
      if (range.count === count) this.#free.splice(hole, 1);
      else this.#free[hole] = { first: first + count, count: range.count - count };
    }
    for (let s = first; s < first + count; s++) this.#entities[s] = entity;
    this.#slots.set(entity, { first, count });
    return first;
  }

  /** Gives the Entity's slots back and zeroes their records; does nothing if it has none. */
  free(entity: number): void {
    const slots = this.#slots.get(entity);
    if (!slots) return;
    this.#slots.delete(entity);
    this.#entities.fill(undefined, slots.first, slots.first + slots.count);
    this.#free.push(slots);
    // A zeroed record has no Clusters, so nothing draws from a freed slot.
    const { u32 } = this.#words;
    for (let s = slots.first; s < slots.first + slots.count; s++) {
      const at = s * recordWords;
      if (at + recordWords <= u32.length) {
        const oldClusters = u32[at + 17] as number;
        if (oldClusters > 0) this.#adjustClusters(u32[at + 18] as number, -oldClusters);
        u32.fill(0, at, at + recordWords);
      }
      this.#markDirty(s);
    }
  }

  slotsOf(entity: number): Optional<Slots> {
    return this.#slots.get(entity);
  }

  /** The Entity a slot belongs to, for picking from an instance ID. */
  entityOf(slot: number): Optional<number> {
    return this.#entities[slot];
  }

  /** Sets a slot's record; the next `upload` sends it. */
  write(slot: number, record: InstanceRecord): void {
    if (this.#words.u32.length < (slot + 1) * recordWords) {
      const words = new Uint32Array(2 * (slot + 1) * recordWords);
      words.set(this.#words.u32);
      this.#words = { u32: words, f32: new Float32Array(words.buffer) };
    }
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
    this.#markDirty(slot);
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
      this.#markDirty(slot);
    }
  }

  /**
   * Sends the records changed since the last upload, one `writeBuffer` per run of adjacent slots.
   * The returned buffer replaces the previous one when the pool outgrows it.
   */
  upload(session: GpuSession): GPUBuffer {
    const { u32 } = this.#words;
    // At least one record: shaders bind the pool as an array of records even when it is empty.
    const bytes = Math.max(recordWords * 4, u32.byteLength);
    if (!this.#buffer || this.#buffer.size < bytes) {
      this.#buffer?.destroy();
      this.#buffer = session.createBuffer({
        label: "icicle.instancePool",
        size: bytes,
        usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
      });
      session.device.queue.writeBuffer(this.#buffer, 0, u32);
      this.#clearDirty();
      return this.#buffer;
    }
    if (this.#dirtyMaxWord < this.#dirtyMinWord) return this.#buffer;

    const bits = this.#dirtyBits;
    const minW = this.#dirtyMinWord;
    const maxW = this.#dirtyMaxWord;
    const maxSlot = u32.length / recordWords;
    let runStart = -1;
    for (let w = minW; w <= maxW; w++) {
      let mask = bits[w] as number;
      if (mask === 0) {
        if (runStart >= 0) {
          const runEnd = w << 5;
          session.device.queue.writeBuffer(
            this.#buffer,
            runStart * recordWords * 4,
            u32.subarray(runStart * recordWords, runEnd * recordWords),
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
            this.#buffer,
            runStart * recordWords * 4,
            u32.subarray(runStart * recordWords, runEnd * recordWords),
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
          this.#buffer,
          runStart * recordWords * 4,
          u32.subarray(runStart * recordWords, runEnd * recordWords),
        );
      }
    }
    this.#dirtyMinWord = 0x7fffffff;
    this.#dirtyMaxWord = -1;
    return this.#buffer;
  }
}
