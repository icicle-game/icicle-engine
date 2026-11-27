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
  readonly #dirty = new Set<number>();
  #buffer: Optional<GPUBuffer>;

  /** Slots handed out so far, freed ones included; a shader walks this many. */
  get length(): number {
    return this.#entities.length;
  }

  /** Entities holding slots. */
  get entities(): number {
    return this.#slots.size;
  }

  /** Clusters of every record together, by Material Table slot. */
  clustersByMaterial(): Map<number, number> {
    const sums = new Map<number, number>();
    const { u32 } = this.#words;
    for (let s = 0; s < this.length; s++) {
      const clusters = u32[s * recordWords + 17] ?? 0;
      const material = u32[s * recordWords + 18] ?? 0;
      if (clusters > 0) sums.set(material, (sums.get(material) ?? 0) + clusters);
    }
    return sums;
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
    for (let s = slots.first; s < slots.first + slots.count; s++) {
      this.#words.u32.fill(0, s * recordWords, (s + 1) * recordWords);
      this.#dirty.add(s);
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
    f32.set(record.world, at);
    f32.set(record.bounds, at + 12);
    u32[at + 16] = record.firstCluster;
    u32[at + 17] = record.clusterCount;
    u32[at + 18] = record.material;
    u32[at + 19] = record.flags;
    u32[at + 20] = record.deformVertexBase;
    u32[at + 21] = record.staticVertexBase;
    u32[at + 22] = record.instanceData;
    this.#dirty.add(slot);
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
      this.#dirty.clear();
    }
    const dirty = [...this.#dirty].sort((a, b) => a - b);
    for (let i = 0; i < dirty.length; ) {
      const first = dirty[i] as number;
      let end = first + 1;
      while (dirty[++i] === end) end++;
      const run = u32.subarray(first * recordWords, end * recordWords);
      session.device.queue.writeBuffer(this.#buffer, first * recordWords * 4, run);
    }
    this.#dirty.clear();
    return this.#buffer;
  }
}
