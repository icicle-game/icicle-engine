import type { Nullable, Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import type { BakedMeshSdf } from "./baked-mesh.ts";

export interface MeshSdfPoolOptions {
  /** Initial descriptor capacity (including slot 0 sentinel); 64 by default. */
  readonly initialDescriptors?: Optional<number>;
  /** Initial voxel word capacity; 4096 by default. */
  readonly initialVoxels?: Optional<number>;
  /** Optional Residency Budget in bytes; unlimited when omitted. */
  readonly budget?: Optional<number>;
}

export interface MeshSdfPoolStats {
  readonly bytes: {
    readonly used: number;
    readonly capacity: number;
    readonly budget?: Optional<number>;
  };
  readonly descriptors: {
    readonly used: number;
    readonly capacity: number;
  };
  readonly voxels: {
    readonly used: number;
    readonly capacity: number;
    readonly largestFree: number;
  };
}

interface VoxelRange {
  at: number;
  count: number;
}

interface Allocation {
  readonly voxelOffset: number;
  readonly voxelCount: number;
}

const POOL_HEADER_WORDS = 2;
const DESCRIPTOR_WORDS = 12;

/**
 * WGSL library `icicle_mesh_sdf` for reading `MeshSdfPool`:
 * `mesh_sdf_header(&pool, sdf_id)` and `sample_mesh_sdf(&pool, sdf_id, local_p) -> vec3f(dist, u, v)`.
 */
export const meshSdfLibrary: ShaderLibrary = {
  name: "icicle_mesh_sdf",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": /* wgsl */ `
struct MeshSdfHeader {
  aabb_min: vec3f,
  max_dist: f32,
  aabb_max: vec3f,
  voxel_offset: u32,
  dims: vec3u,
  flags: u32,
}

fn mesh_sdf_header(pool: ptr<storage, array<u32>, read>, sdf_id: u32) -> MeshSdfHeader {
  let base = (*pool)[0u] + sdf_id * ${DESCRIPTOR_WORDS}u;
  return MeshSdfHeader(
    vec3f(bitcast<f32>((*pool)[base + 0u]), bitcast<f32>((*pool)[base + 1u]), bitcast<f32>((*pool)[base + 2u])),
    bitcast<f32>((*pool)[base + 3u]),
    vec3f(bitcast<f32>((*pool)[base + 4u]), bitcast<f32>((*pool)[base + 5u]), bitcast<f32>((*pool)[base + 6u])),
    (*pool)[base + 7u],
    vec3u((*pool)[base + 8u], (*pool)[base + 9u], (*pool)[base + 10u]),
    (*pool)[base + 11u],
  );
}

fn sd_box(p: vec3f, half_ext: vec3f) -> f32 {
  let q = abs(p) - half_ext;
  return length(max(q, vec3f(0.0))) + min(max(q.x, max(q.y, q.z)), 0.0);
}

fn unpack_sdf_dist(voxel: u32, max_dist: f32) -> f32 {
  let raw = i32(voxel << 16u) >> 16;
  return (f32(max(raw, -32767)) / 32767.0) * max_dist;
}

fn unpack_sdf_uv(voxel: u32) -> vec2f {
  return vec2f(f32((voxel >> 16u) & 0xffu) / 255.0, f32((voxel >> 24u) & 0xffu) / 255.0);
}

/**
 * Evaluates a Mesh SDF at \`local_p\`, returning \`vec3f(signed_dist_m, u, v)\`.
 * Falls back to an analytic box distance field with triplanar UV when \`max_dist <= 0.0\`.
 */
fn sample_mesh_sdf(pool: ptr<storage, array<u32>, read>, sdf_id: u32, local_p: vec3f) -> vec3f {
  let h = mesh_sdf_header(pool, sdf_id);
  let extent = max(h.aabb_max - h.aabb_min, vec3f(1e-4));
  if (h.max_dist <= 0.0 || h.dims.x == 0u || h.dims.y == 0u || h.dims.z == 0u) {
    let center = 0.5 * (h.aabb_min + h.aabb_max);
    let half_ext = 0.5 * extent;
    let d = sd_box(local_p - center, half_ext);
    let rel = (local_p - h.aabb_min) / extent;
    let ap = abs((local_p - center) / max(half_ext, vec3f(1e-4)));
    var uv = rel.xy;
    if (ap.x >= ap.y && ap.x >= ap.z) {
      uv = rel.zy;
    } else if (ap.y >= ap.x && ap.y >= ap.z) {
      uv = rel.xz;
    }
    return vec3f(d, saturate(uv));
  }

  let dims_f = vec3f(h.dims);
  let half_voxel = 0.5 * (extent / dims_f);
  let clamped = clamp(local_p, h.aabb_min + half_voxel, h.aabb_max - half_voxel);
  let outer = length(local_p - clamped);

  let f = ((clamped - h.aabb_min) / extent) * dims_f - 0.5;
  let max_i = vec3i(h.dims) - vec3i(1);
  let i0 = clamp(vec3i(floor(f)), vec3i(0), max_i);
  let i1 = min(i0 + vec3i(1), max_i);
  let t = clamp(f - vec3f(i0), vec3f(0.0), vec3f(1.0));

  let voxel_base = (*pool)[1u] + h.voxel_offset;
  let dx = h.dims.x;
  let dy = h.dims.y;
  let idx000 = voxel_base + (u32(i0.z) * dy + u32(i0.y)) * dx + u32(i0.x);
  let idx100 = voxel_base + (u32(i0.z) * dy + u32(i0.y)) * dx + u32(i1.x);
  let idx010 = voxel_base + (u32(i0.z) * dy + u32(i1.y)) * dx + u32(i0.x);
  let idx110 = voxel_base + (u32(i0.z) * dy + u32(i1.y)) * dx + u32(i1.x);
  let idx001 = voxel_base + (u32(i1.z) * dy + u32(i0.y)) * dx + u32(i0.x);
  let idx101 = voxel_base + (u32(i1.z) * dy + u32(i0.y)) * dx + u32(i1.x);
  let idx011 = voxel_base + (u32(i1.z) * dy + u32(i1.y)) * dx + u32(i0.x);
  let idx111 = voxel_base + (u32(i1.z) * dy + u32(i1.y)) * dx + u32(i1.x);

  let c00 = mix(unpack_sdf_dist((*pool)[idx000], h.max_dist), unpack_sdf_dist((*pool)[idx100], h.max_dist), t.x);
  let c10 = mix(unpack_sdf_dist((*pool)[idx010], h.max_dist), unpack_sdf_dist((*pool)[idx110], h.max_dist), t.x);
  let c01 = mix(unpack_sdf_dist((*pool)[idx001], h.max_dist), unpack_sdf_dist((*pool)[idx101], h.max_dist), t.x);
  let c11 = mix(unpack_sdf_dist((*pool)[idx011], h.max_dist), unpack_sdf_dist((*pool)[idx111], h.max_dist), t.x);
  let dist = mix(mix(c00, c10, t.y), mix(c01, c11, t.y), t.z) + outer;

  let near_i = clamp(vec3i(round(f)), vec3i(0), max_i);
  let near_idx = voxel_base + (u32(near_i.z) * dy + u32(near_i.y)) * dx + u32(near_i.x);
  let uv = unpack_sdf_uv((*pool)[near_idx]);
  return vec3f(dist, uv);
}
`,
  },
};

/**
 * Single storage buffer holding every resident Mesh SDF descriptor and packed voxel grid.
 * Slot 0 is reserved as the empty sentinel so valid `sdfId` handles start at 1.
 */
export class MeshSdfPool {
  readonly #session: GpuSession;
  readonly #budget: Optional<number>;
  #descriptorCapacity: number;
  #voxelCapacity: number;
  #nextDescriptor = 1;
  readonly #freeDescriptors: number[] = [];
  readonly #freeVoxels: VoxelRange[];
  readonly #allocations = new Map<number, Allocation>();
  #voxelsUsed = 0;
  #buffer: GPUBuffer;

  constructor(session: GpuSession, options: MeshSdfPoolOptions = {}) {
    this.#session = session;
    this.#budget = options.budget;
    this.#descriptorCapacity = Math.max(2, options.initialDescriptors ?? 64);
    this.#voxelCapacity = Math.max(64, options.initialVoxels ?? 4096);
    this.#freeVoxels = [{ at: 0, count: this.#voxelCapacity }];
    this.#buffer = this.#createBuffer(this.#descriptorCapacity, this.#voxelCapacity);
    this.#writePoolHeader();
  }

  get buffer(): GPUBuffer {
    return this.#buffer;
  }

  /**
   * Adds a baked Mesh SDF (or `null` for an analytic `sdBox` fallback using `tightAabb`) and returns
   * its 1-based `sdfId`. Throws `RangeError` if growth would exceed the Residency Budget or device limit.
   */
  add(sdf: Nullable<BakedMeshSdf>, tightAabb: readonly number[]): number {
    const descriptorId = this.#freeDescriptors.pop() ?? this.#nextDescriptor;
    const isNewDescriptor = descriptorId === this.#nextDescriptor;
    const voxelCount = sdf ? sdf.voxels.length : 0;

    let needDescriptors = this.#descriptorCapacity;
    if (descriptorId >= needDescriptors) {
      while (descriptorId >= needDescriptors) needDescriptors *= 2;
    }

    let voxelOffset = 0;
    let holeIndex = -1;
    let needVoxels = this.#voxelCapacity;
    if (voxelCount > 0) {
      holeIndex = this.#freeVoxels.findIndex((r) => r.count >= voxelCount);
      if (holeIndex < 0) {
        const tail = this.#freeVoxels.at(-1);
        const tailFree = tail && tail.at + tail.count === this.#voxelCapacity ? tail.count : 0;
        const required = this.#voxelCapacity + voxelCount - tailFree;
        while (needVoxels < required) needVoxels *= 2;
      }
    }

    if (needDescriptors > this.#descriptorCapacity || needVoxels > this.#voxelCapacity) {
      this.#grow(needDescriptors, needVoxels);
      if (voxelCount > 0) {
        holeIndex = this.#freeVoxels.findIndex((r) => r.count >= voxelCount);
      }
    }

    if (isNewDescriptor) this.#nextDescriptor++;
    if (voxelCount > 0) {
      const hole = this.#freeVoxels[holeIndex] as VoxelRange;
      voxelOffset = hole.at;
      if (hole.count === voxelCount) this.#freeVoxels.splice(holeIndex, 1);
      else {
        hole.at += voxelCount;
        hole.count -= voxelCount;
      }
      this.#voxelsUsed += voxelCount;
    }

    const headerData = new ArrayBuffer(DESCRIPTOR_WORDS * 4);
    const f32 = new Float32Array(headerData);
    const u32 = new Uint32Array(headerData);
    if (sdf && voxelCount > 0) {
      f32.set(sdf.min, 0);
      f32[3] = sdf.maxDist;
      f32.set(sdf.max, 4);
      u32[7] = voxelOffset;
      u32.set(sdf.dims, 8);
      u32[11] = sdf.flags >>> 0;
    } else {
      f32[0] = tightAabb[0] ?? -0.5;
      f32[1] = tightAabb[1] ?? -0.5;
      f32[2] = tightAabb[2] ?? -0.5;
      f32[3] = 0;
      f32[4] = tightAabb[3] ?? 0.5;
      f32[5] = tightAabb[4] ?? 0.5;
      f32[6] = tightAabb[5] ?? 0.5;
      u32[7] = 0;
      u32[8] = 0;
      u32[9] = 0;
      u32[10] = 0;
      u32[11] = 0;
    }

    const headerOffsetBytes = (POOL_HEADER_WORDS + descriptorId * DESCRIPTOR_WORDS) * 4;
    this.#session.device.queue.writeBuffer(this.#buffer, headerOffsetBytes, headerData);
    if (sdf && voxelCount > 0) {
      const voxelBase = POOL_HEADER_WORDS + this.#descriptorCapacity * DESCRIPTOR_WORDS;
      this.#session.device.queue.writeBuffer(
        this.#buffer,
        (voxelBase + voxelOffset) * 4,
        sdf.voxels.buffer,
        sdf.voxels.byteOffset,
        sdf.voxels.byteLength,
      );
    }

    this.#allocations.set(descriptorId, { voxelOffset, voxelCount });
    return descriptorId;
  }

  /** Releases `sdfId` and returns its descriptor and voxel range (coalesced) for reuse. */
  release(sdfId: number): void {
    const alloc = this.#allocations.get(sdfId);
    if (!alloc) return;
    this.#allocations.delete(sdfId);
    this.#freeDescriptors.push(sdfId);
    if (alloc.voxelCount > 0) {
      this.#voxelsUsed -= alloc.voxelCount;
      this.#insertFreeRange(alloc.voxelOffset, alloc.voxelCount);
    }
  }

  stats(): MeshSdfPoolStats {
    const totalWords =
      POOL_HEADER_WORDS + this.#descriptorCapacity * DESCRIPTOR_WORDS + this.#voxelCapacity;
    const usedWords =
      POOL_HEADER_WORDS + this.#allocations.size * DESCRIPTOR_WORDS + this.#voxelsUsed;
    let largestFree = 0;
    for (const r of this.#freeVoxels) if (r.count > largestFree) largestFree = r.count;
    return {
      bytes: {
        used: usedWords * 4,
        capacity: totalWords * 4,
        ...(this.#budget !== undefined && { budget: this.#budget }),
      },
      descriptors: {
        used: this.#allocations.size,
        capacity: this.#descriptorCapacity - 1,
      },
      voxels: {
        used: this.#voxelsUsed,
        capacity: this.#voxelCapacity,
        largestFree,
      },
    };
  }

  #insertFreeRange(at: number, count: number): void {
    const free = this.#freeVoxels;
    let idx = free.findIndex((r) => r.at > at);
    if (idx < 0) idx = free.length;
    free.splice(idx, 0, { at, count });
    if (idx + 1 < free.length) {
      const cur = free[idx] as VoxelRange;
      const next = free[idx + 1] as VoxelRange;
      if (cur.at + cur.count === next.at) {
        cur.count += next.count;
        free.splice(idx + 1, 1);
      }
    }
    if (idx > 0) {
      const prev = free[idx - 1] as VoxelRange;
      const cur = free[idx] as VoxelRange;
      if (prev.at + prev.count === cur.at) {
        prev.count += cur.count;
        free.splice(idx, 1);
      }
    }
  }

  #createBuffer(descriptors: number, voxels: number): GPUBuffer {
    const bytes = (POOL_HEADER_WORDS + descriptors * DESCRIPTOR_WORDS + voxels) * 4;
    if (this.#budget !== undefined && bytes > this.#budget) {
      throw new RangeError(
        `The Mesh SDF Pool needs ${bytes} bytes, more than its Residency Budget of ${this.#budget}.`,
      );
    }
    const maxBytes = this.#session.device.limits.maxStorageBufferBindingSize;
    if (bytes > maxBytes) {
      throw new RangeError(
        `The Mesh SDF Pool needs ${bytes} bytes, more than the device limit of ${maxBytes}.`,
      );
    }
    return this.#session.createBuffer({
      label: "icicle.meshSdfPool",
      size: bytes,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    });
  }

  #writePoolHeader(): void {
    const voxelBase = POOL_HEADER_WORDS + this.#descriptorCapacity * DESCRIPTOR_WORDS;
    this.#session.device.queue.writeBuffer(
      this.#buffer,
      0,
      new Uint32Array([POOL_HEADER_WORDS, voxelBase]),
    );
  }

  #grow(nextDescriptors: number, nextVoxels: number): void {
    const nextBuffer = this.#createBuffer(nextDescriptors, nextVoxels);
    const oldVoxelBase = POOL_HEADER_WORDS + this.#descriptorCapacity * DESCRIPTOR_WORDS;
    const newVoxelBase = POOL_HEADER_WORDS + nextDescriptors * DESCRIPTOR_WORDS;

    const encoder = this.#session.device.createCommandEncoder({ label: "icicle.meshSdfPool.grow" });
    const descBytes = this.#descriptorCapacity * DESCRIPTOR_WORDS * 4;
    encoder.copyBufferToBuffer(
      this.#buffer,
      POOL_HEADER_WORDS * 4,
      nextBuffer,
      POOL_HEADER_WORDS * 4,
      descBytes,
    );
    const voxelBytes = this.#voxelCapacity * 4;
    if (voxelBytes > 0) {
      encoder.copyBufferToBuffer(
        this.#buffer,
        oldVoxelBase * 4,
        nextBuffer,
        newVoxelBase * 4,
        voxelBytes,
      );
    }
    this.#session.device.queue.submit([encoder.finish()]);
    this.#buffer.destroy();

    if (nextVoxels > this.#voxelCapacity) {
      this.#insertFreeRange(this.#voxelCapacity, nextVoxels - this.#voxelCapacity);
    }
    this.#descriptorCapacity = nextDescriptors;
    this.#voxelCapacity = nextVoxels;
    this.#buffer = nextBuffer;
    this.#writePoolHeader();
  }
}
