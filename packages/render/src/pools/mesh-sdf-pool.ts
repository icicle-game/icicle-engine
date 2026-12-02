import type { Nullable, Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import type { BakedMeshSdf } from "./baked-mesh.ts";
import { GrowableBuffer, grownCapacity, storageRefusal } from "./growable-buffer.ts";
import { RangeAllocator } from "./range-allocator.ts";

export interface MeshSdfPoolOptions {
  /** Initial descriptor capacity (including slot 0 sentinel); 64 by default. */
  readonly initialDescriptors?: Optional<number>;
  /** Initial voxel word capacity; 4096 by default. */
  readonly initialVoxels?: Optional<number>;
}

export interface MeshSdfPoolStats {
  readonly bytes: {
    readonly used: number;
    readonly capacity: number;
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

interface Allocation {
  readonly voxelOffset: number;
  readonly voxelCount: number;
}

/** Descriptors, slot 0 included, and voxel words. */
type Capacity = Readonly<Record<"descriptors" | "voxels", number>>;

const POOL_HEADER_WORDS = 2;
const DESCRIPTOR_WORDS = 12;

const voxelBaseOf = ({ descriptors }: Capacity) =>
  POOL_HEADER_WORDS + descriptors * DESCRIPTOR_WORDS;
const bytesOf = (capacity: Capacity) => 4 * (voxelBaseOf(capacity) + capacity.voxels);

/**
 * WGSL library `icicle_mesh_sdf` for reading `MeshSdfPool`:
 * `mesh_sdf_header(sdf_id)` and `sample_mesh_sdf(sdf_id, local_p)`. The pool, `mesh_sdf`, is at the
 * group and binding of link constants `mesh_sdf_group` and `mesh_sdf_binding`.
 */
export const meshSdfLibrary: ShaderLibrary = {
  name: "icicle_mesh_sdf",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": /* wgsl */ `
@group(constants::mesh_sdf_group) @binding(constants::mesh_sdf_binding)
var<storage, read> mesh_sdf: array<u32>;

struct MeshSdfHeader {
  aabb_min: vec3f,
  max_dist: f32,
  aabb_max: vec3f,
  voxel_offset: u32,
  dims: vec3u,
  flags: u32,
}

fn mesh_sdf_header(sdf_id: u32) -> MeshSdfHeader {
  let base = mesh_sdf[0u] + sdf_id * ${DESCRIPTOR_WORDS}u;
  return MeshSdfHeader(
    vec3f(bitcast<f32>(mesh_sdf[base + 0u]), bitcast<f32>(mesh_sdf[base + 1u]), bitcast<f32>(mesh_sdf[base + 2u])),
    bitcast<f32>(mesh_sdf[base + 3u]),
    vec3f(bitcast<f32>(mesh_sdf[base + 4u]), bitcast<f32>(mesh_sdf[base + 5u]), bitcast<f32>(mesh_sdf[base + 6u])),
    mesh_sdf[base + 7u],
    vec3u(mesh_sdf[base + 8u], mesh_sdf[base + 9u], mesh_sdf[base + 10u]),
    mesh_sdf[base + 11u],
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

struct MeshSdfSample {
  distance: f32,
  /** Change of \`distance\` per local unit. */
  gradient: vec3f,
  uv: vec2f,
}

/**
 * Evaluates a Mesh SDF at \`local_p\`.
 * Falls back to an analytic box distance field with triplanar UV when \`max_dist <= 0.0\`.
 */
fn sample_mesh_sdf(sdf_id: u32, local_p: vec3f) -> MeshSdfSample {
  let h = mesh_sdf_header(sdf_id);
  let extent = max(h.aabb_max - h.aabb_min, vec3f(1e-4));
  if (h.max_dist <= 0.0 || h.dims.x == 0u || h.dims.y == 0u || h.dims.z == 0u) {
    let center = 0.5 * (h.aabb_min + h.aabb_max);
    let half_ext = 0.5 * extent;
    let q = abs(local_p - center) - half_ext;
    let d = sd_box(local_p - center, half_ext);
    var g = max(q, vec3f(0.0));
    if (d <= 0.0) {
      g = select(vec3f(0.0, 0.0, 1.0), select(vec3f(0.0, 1.0, 0.0), vec3f(1.0, 0.0, 0.0), q.x >= q.y), max(q.x, q.y) >= q.z);
    }
    g = normalize(g) * select(vec3f(-1.0), vec3f(1.0), local_p >= center);
    let rel = (local_p - h.aabb_min) / extent;
    let ap = abs((local_p - center) / max(half_ext, vec3f(1e-4)));
    var uv = rel.xy;
    if (ap.x >= ap.y && ap.x >= ap.z) {
      uv = rel.zy;
    } else if (ap.y >= ap.x && ap.y >= ap.z) {
      uv = rel.xz;
    }
    return MeshSdfSample(d, g, saturate(uv));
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

  let voxel_base = mesh_sdf[1u] + h.voxel_offset;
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

  let v000 = unpack_sdf_dist(mesh_sdf[idx000], h.max_dist);
  let v100 = unpack_sdf_dist(mesh_sdf[idx100], h.max_dist);
  let v010 = unpack_sdf_dist(mesh_sdf[idx010], h.max_dist);
  let v110 = unpack_sdf_dist(mesh_sdf[idx110], h.max_dist);
  let v001 = unpack_sdf_dist(mesh_sdf[idx001], h.max_dist);
  let v101 = unpack_sdf_dist(mesh_sdf[idx101], h.max_dist);
  let v011 = unpack_sdf_dist(mesh_sdf[idx011], h.max_dist);
  let v111 = unpack_sdf_dist(mesh_sdf[idx111], h.max_dist);
  let c00 = mix(v000, v100, t.x);
  let c10 = mix(v010, v110, t.x);
  let c01 = mix(v001, v101, t.x);
  let c11 = mix(v011, v111, t.x);
  let c0 = mix(c00, c10, t.y);
  let c1 = mix(c01, c11, t.y);
  var dist = mix(c0, c1, t.z);
  var grad = vec3f(
    mix(mix(v100 - v000, v110 - v010, t.y), mix(v101 - v001, v111 - v011, t.y), t.z),
    mix(c10 - c00, c11 - c01, t.z),
    c1 - c0,
  ) * (dims_f / extent);
  if (outer > 0.0) {
    dist += outer;
    grad = select(vec3f(0.0), grad, local_p == clamped) + (local_p - clamped) / outer;
  }

  let near_i = clamp(vec3i(round(f)), vec3i(0), max_i);
  let near_idx = voxel_base + (u32(near_i.z) * dy + u32(near_i.y)) * dx + u32(near_i.x);
  let uv = unpack_sdf_uv(mesh_sdf[near_idx]);
  return MeshSdfSample(dist, grad, uv);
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
  readonly #storage: GrowableBuffer;
  #capacity: Capacity = { descriptors: 0, voxels: 0 };
  #nextDescriptor = 1;
  readonly #freeDescriptors: number[] = [];
  readonly #voxels = new RangeAllocator();
  readonly #allocations = new Map<number, Allocation>();

  constructor(session: GpuSession, options: MeshSdfPoolOptions = {}) {
    this.#session = session;
    this.#storage = new GrowableBuffer(
      session,
      "icicle.meshSdfPool",
      GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    );
    this.#grow({
      descriptors: Math.max(2, options.initialDescriptors ?? 64),
      voxels: Math.max(64, options.initialVoxels ?? 4096),
    });
  }

  get buffer(): GPUBuffer {
    return this.#storage.buffer;
  }

  /**
   * Adds a baked Mesh SDF (or `null` for an analytic `sdBox` fallback using `tightAabb`) and returns
   * its 1-based `sdfId`. Throws `RangeError` if growth would exceed the device limit.
   */
  add(sdf: Nullable<BakedMeshSdf>, tightAabb: readonly number[]): number {
    const voxelCount = sdf ? sdf.voxels.length : 0;
    const grown = grownCapacity(
      this.#capacity,
      {
        descriptors: this.#freeDescriptors.length > 0 ? 0 : this.#nextDescriptor + 1,
        voxels: this.#voxels.endToFit(voxelCount),
      },
      (c) => storageRefusal(this.#session, "The Mesh SDF Pool", [bytesOf(c)]),
    );
    if (grown) this.#grow(grown);
    const descriptorId = this.#freeDescriptors.pop() ?? this.#nextDescriptor++;
    const voxelOffset = this.#voxels.allocate(voxelCount);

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
    this.#session.device.queue.writeBuffer(this.buffer, headerOffsetBytes, headerData);
    if (sdf && voxelCount > 0) {
      this.#session.device.queue.writeBuffer(
        this.buffer,
        (voxelBaseOf(this.#capacity) + voxelOffset) * 4,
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
    this.#voxels.free(alloc.voxelOffset, alloc.voxelCount);
  }

  stats(): MeshSdfPoolStats {
    const descriptors = this.#allocations.size;
    const voxels = this.#voxels.used;
    return {
      bytes: { used: bytesOf({ descriptors, voxels }), capacity: bytesOf(this.#capacity) },
      descriptors: { used: descriptors, capacity: this.#capacity.descriptors - 1 },
      voxels: {
        used: voxels,
        capacity: this.#capacity.voxels,
        largestFree: this.#voxels.largestFree(),
      },
    };
  }

  /** Lays the pool out for `capacity` in a new buffer and moves what is already there. */
  #grow(capacity: Capacity): void {
    const old = this.#capacity;
    const buffer = this.#storage.grow(bytesOf(capacity), (encoder, from, to) => {
      const header = POOL_HEADER_WORDS * 4;
      const descriptors = old.descriptors * DESCRIPTOR_WORDS * 4;
      encoder.copyBufferToBuffer(from, header, to, header, descriptors);
      const [at, next] = [voxelBaseOf(old) * 4, voxelBaseOf(capacity) * 4];
      encoder.copyBufferToBuffer(from, at, to, next, old.voxels * 4);
    });
    const header = new Uint32Array([POOL_HEADER_WORDS, voxelBaseOf(capacity)]);
    this.#session.device.queue.writeBuffer(buffer, 0, header);
    this.#voxels.extendTo(capacity.voxels);
    this.#capacity = capacity;
  }
}
