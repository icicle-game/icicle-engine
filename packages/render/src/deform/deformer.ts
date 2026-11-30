import type { Optional } from "@icicle-engine/core";
import type { FrameFeature, GpuSession, GraphBuffer } from "@icicle-engine/gpu";
import type { BakedMesh } from "../pools/baked-mesh.ts";
import {
  type GeometryMesh,
  type GeometryPool,
  type GeometryRegion,
  geometryLibrary,
} from "../pools/geometry-pool.ts";
import { type InstancePool, instancePoolLibrary } from "../pools/instance-pool.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";

/**
 * A Mesh's Skin and sparse Morph Targets as the Deformer reads them from the Geometry Pool:
 * joint count and whether it has Morph Targets, then per vertex its four joints as u16 pairs and
 * four weights as unorm16 pairs, per joint its Skeleton index and inverse bind matrix as row-major
 * 3×4, then per vertex the first of its Morph deltas (one more for the end), and per delta its
 * Morph Target, position offset and normal offset. Undefined when the Mesh has neither.
 */
export function deformData(mesh: BakedMesh): Optional<Uint32Array> {
  const { skin, joints, weights, morphDeltas: morph } = mesh;
  const skinned = skin && joints && weights ? skin : undefined;
  if (!skinned && !morph) return undefined;
  const vertices = mesh.positions.length / 3;
  const jointCount = skinned ? skinned.inverseBindMatrices.length / 16 : 0;
  const deltas = morph ? morph.targets.length : 0;
  const words = new Uint32Array(
    2 + (skinned ? 4 * vertices + 13 * jointCount : 0) + (morph ? vertices + 1 + 7 * deltas : 0),
  );
  const floats = new Float32Array(words.buffer);
  words.set([jointCount, morph ? 1 : 0]);
  let at = 2;
  if (skinned) {
    const pair = (a: Uint16Array, i: number) => (a[i] as number) | ((a[i + 1] as number) << 16);
    for (let v = 0; v < vertices; v++, at += 4) {
      const i = 4 * v;
      words.set([pair(joints as Uint16Array, i), pair(joints as Uint16Array, i + 2)], at);
      words.set([pair(weights as Uint16Array, i), pair(weights as Uint16Array, i + 2)], at + 2);
    }
    const ibm = skinned.inverseBindMatrices;
    for (let j = 0; j < jointCount; j++, at += 13) {
      words[at] = skinned.skeletonIndices?.[j] ?? j;
      for (let r = 0; r < 3; r++) {
        for (let c = 0; c < 4; c++) floats[at + 1 + 4 * r + c] = ibm[16 * j + 4 * c + r] as number;
      }
    }
  }
  if (morph) {
    words.set(morph.offsets, at);
    at += vertices + 1;
    for (let d = 0; d < deltas; d++, at += 7) {
      words[at] = morph.targets[d] as number;
      floats.set(morph.positions.subarray(3 * d, 3 * d + 3), at + 1);
      floats.set(morph.normals.subarray(3 * d, 3 * d + 3), at + 4);
    }
  }
  return words;
}

/** How one Entity is posed this frame. */
export interface DeformPose {
  /** Row-major 3×4 world matrix, the layout GlobalTransform stores. */
  readonly world: ArrayLike<number>;
  /** Where its Skeleton's joints start in `joints`; absent to draw its Skin in the bind pose. */
  readonly joints?: Optional<number>;
  /** Where its Morph Target weights start in `weights`; absent for none. */
  readonly weights?: Optional<number>;
}

/** The poses one frame deforms with. */
export interface DeformFrame {
  /** The Joint Pool: each joint's world matrix, row-major 3×4, Skeleton after Skeleton. */
  readonly joints: Float32Array;
  /** The Morph weight table. */
  readonly weights: Float32Array;
  /** By Entity; one left out stays in its bind pose with its Morph Targets off. */
  readonly instances: ReadonlyMap<number, DeformPose>;
}

/**
 * Poses deformed instances on the GPU once a frame, before any View culls: `icicle.deform` writes
 * each one's posed vertices into its exclusive region, in its local space, and
 * `icicle.deform.bounds` writes their bounding sphere into each of its Instance Pool records.
 */
export interface Deformer {
  /** `icicle.deform`, then `icicle.deform.bounds`; Deformers between them write the same regions. */
  readonly features: readonly FrameFeature[];
  /**
   * The vertex base of the Entity's exclusive region for `mesh`, made on first ask and again when
   * the Mesh changes; undefined when the Geometry Pool has no room for it.
   */
  place(entity: number, mesh: GeometryMeshRef): Optional<number>;
  /** Gives back the Entity's exclusive region, if it has one. */
  free(entity: number): void;
  /** The Entities with an exclusive region. */
  entities(): Iterable<number>;
  /** Sets the poses the next frames deform with. */
  pose(frame: DeformFrame): void;
}

type GeometryMeshRef = Pick<GeometryMesh, "vertexBase" | "vertexCount" | "deform">;

export interface DeformerOptions {
  readonly session: GpuSession;
  readonly geometry: GeometryPool;
  readonly instances: InstancePool;
}

const jobWords = 20;
const none = 0xffffffff;

const shader = /* wgsl */ `
import icicle_geometry::no_outline_normal;

/**
 * Per job: the Mesh's vertex base, its exclusive region's, its vertex count, where its deform
 * words start, where its Skeleton's joints and its Morph weights start, its first Instance Pool
 * slot and slot count, then the inverse of its world matrix as row-major 3x4.
 */
@group(0) @binding(0) var<storage, read> jobs: array<u32>;

const job_words = ${jobWords}u;
const none = ${none}u;

struct Affine { x: vec4f, y: vec4f, z: vec4f }

fn row(r: vec4f, b: Affine) -> vec4f { return r.x * b.x + r.y * b.y + r.z * b.z + vec4f(0.0, 0.0, 0.0, r.w); }
fn mul(a: Affine, b: Affine) -> Affine { return Affine(row(a.x, b), row(a.y, b), row(a.z, b)); }
fn transform(m: Affine, v: vec4f) -> vec3f { return vec3f(dot(m.x, v), dot(m.y, v), dot(m.z, v)); }
fn unit(v: vec3f) -> vec3f { return select(vec3f(0.0), normalize(v), dot(v, v) > 0.0); }

fn job_affine(j: u32) -> Affine {
  return Affine(
    bitcast<vec4f>(vec4u(jobs[j], jobs[j + 1u], jobs[j + 2u], jobs[j + 3u])),
    bitcast<vec4f>(vec4u(jobs[j + 4u], jobs[j + 5u], jobs[j + 6u], jobs[j + 7u])),
    bitcast<vec4f>(vec4u(jobs[j + 8u], jobs[j + 9u], jobs[j + 10u], jobs[j + 11u])),
  );
}

fn oct_decode(packed: u32) -> vec3f {
  let e = unpack2x16snorm(packed);
  let z = 1.0 - abs(e.x) - abs(e.y);
  let folded = (1.0 - abs(e.yx)) * select(vec2f(-1.0), vec2f(1.0), e >= vec2f(0.0));
  return normalize(vec3f(select(e, folded, z < 0.0), z));
}

fn oct_encode(d: vec3f) -> u32 {
  let n = d / (abs(d.x) + abs(d.y) + abs(d.z));
  let folded = (1.0 - abs(n.yx)) * select(vec2f(-1.0), vec2f(1.0), n.xy >= vec2f(0.0));
  return pack2x16snorm(select(n.xy, folded, n.z < 0.0));
}

@group(0) @binding(1) var<storage, read_write> geometry: array<u32>;
@group(0) @binding(2) var<storage, read> joints: array<vec4f>;
@group(0) @binding(3) var<storage, read> weights: array<f32>;

fn word(stream: u32, i: u32) -> u32 { return geometry[geometry[stream] + i]; }
fn float3(stream: u32, i: u32) -> vec3f {
  return bitcast<vec3f>(vec3u(word(stream, i), word(stream, i + 1u), word(stream, i + 2u)));
}
fn data(i: u32) -> u32 { return word(8u, i); }
fn data3(i: u32) -> vec3f { return float3(8u, i); }
fn data_affine(i: u32) -> Affine {
  return Affine(
    vec4f(data3(i), bitcast<f32>(data(i + 3u))),
    vec4f(data3(i + 4u), bitcast<f32>(data(i + 7u))),
    vec4f(data3(i + 8u), bitcast<f32>(data(i + 11u))),
  );
}
fn put(stream: u32, i: u32, value: u32) { geometry[geometry[stream] + i] = value; }

/** Adds the job's Morph Targets to each vertex, then skins it, into its exclusive region. */
@compute @workgroup_size(64) fn deform(@builtin(global_invocation_id) id: vec3u) {
  let j = id.y * job_words;
  let count = jobs[j + 2u];
  let v = id.x;
  if (v >= count) { return; }
  let src = jobs[j] + v;
  let dst = jobs[j + 1u] + v;
  let d = jobs[j + 3u];
  var p = float3(0u, 3u * src);
  var n = float3(1u, 7u * src);
  let tangent = vec4f(float3(1u, 7u * src + 3u), bitcast<f32>(word(1u, 7u * src + 6u)));
  var outline = word(2u, src);
  var joint_count = 0u;
  if (d != none) {
    joint_count = data(d);
    var at = d + 2u;
    if (joint_count > 0u) { at += 4u * count + 13u * joint_count; }
    let w0 = jobs[j + 5u];
    if (data(d + 1u) == 1u && w0 != none) {
      let deltas = at + count + 1u;
      for (var k = data(at + v); k < data(at + v + 1u); k++) {
        let e = deltas + 7u * k;
        let w = weights[w0 + data(e)];
        p += w * data3(e + 1u);
        n += w * data3(e + 4u);
      }
    }
  }
  n = unit(n);
  var t = unit(tangent.xyz - n * dot(n, tangent.xyz));
  let skeleton = jobs[j + 4u];
  if (joint_count > 0u && skeleton != none) {
    let s = d + 2u + 4u * v;
    let local = vec4u(data(s) & 0xffffu, data(s) >> 16u, data(s + 1u) & 0xffffu, data(s + 1u) >> 16u);
    let w = vec4f(unpack2x16unorm(data(s + 2u)), unpack2x16unorm(data(s + 3u)));
    let table = d + 2u + 4u * count;
    let inverse_world = job_affine(j + 8u);
    var m = Affine(vec4f(0.0), vec4f(0.0), vec4f(0.0));
    for (var i = 0u; i < 4u; i++) {
      if (w[i] == 0.0) { continue; }
      let e = table + 13u * local[i];
      let at = 3u * (skeleton + data(e));
      let palette = mul(inverse_world, mul(Affine(joints[at], joints[at + 1u], joints[at + 2u]), data_affine(e + 1u)));
      m = Affine(m.x + w[i] * palette.x, m.y + w[i] * palette.y, m.z + w[i] * palette.z);
    }
    p = transform(m, vec4f(p, 1.0));
    n = unit(transform(m, vec4f(n, 0.0)));
    t = unit(transform(m, vec4f(t, 0.0)));
    if (outline != no_outline_normal) {
      outline = oct_encode(unit(transform(m, vec4f(oct_decode(outline), 0.0))));
    }
  }
  for (var k = 0u; k < 3u; k++) {
    put(0u, 3u * dst + k, bitcast<u32>(p[k]));
    put(1u, 7u * dst + k, bitcast<u32>(n[k]));
    put(1u, 7u * dst + 3u + k, bitcast<u32>(t[k]));
  }
  put(1u, 7u * dst + 6u, bitcast<u32>(tangent.w));
  put(2u, dst, outline);
}
`;

const boundsShader = /* wgsl */ `
import icicle_geometry::position;
import icicle_instance_pool::Instance;

@group(0) @binding(0) var<storage, read> jobs: array<u32>;
@group(0) @binding(1) var<storage, read> geometry: array<u32>;
@group(0) @binding(2) var<storage, read_write> instances: array<Instance>;

var<workgroup> lo: array<vec3f, 64>;
var<workgroup> hi: array<vec3f, 64>;

/** One workgroup per job: the sphere around its region's box goes into each of its records. */
@compute @workgroup_size(64) fn bounds(
  @builtin(workgroup_id) group: vec3u,
  @builtin(local_invocation_index) i: u32,
) {
  let j = group.x * ${jobWords}u;
  let count = jobs[j + 2u];
  let base = jobs[j + 1u];
  var a = vec3f(3.4e38);
  var b = vec3f(-3.4e38);
  for (var v = i; v < count; v += 64u) {
    let p = position(&geometry, base + v);
    a = min(a, p);
    b = max(b, p);
  }
  lo[i] = a;
  hi[i] = b;
  for (var s = 32u; s > 0u; s >>= 1u) {
    workgroupBarrier();
    if (i < s) {
      lo[i] = min(lo[i], lo[i + s]);
      hi[i] = max(hi[i], hi[i + s]);
    }
  }
  if (i != 0u || count == 0u) { return; }
  let sphere = vec4f((lo[0] + hi[0]) * 0.5, length(hi[0] - lo[0]) * 0.5);
  let first = jobs[j + 6u];
  for (var s = first; s < first + jobs[j + 7u]; s++) { instances[s].bounds = sphere; }
}
`;

/** The inverse of a row-major 3×4 affine matrix, row-major 3×4. */
function invertAffine(m: ArrayLike<number>): number[] {
  const a = (r: number, c: number) => m[4 * r + c] as number;
  const det =
    a(0, 0) * (a(1, 1) * a(2, 2) - a(1, 2) * a(2, 1)) -
    a(0, 1) * (a(1, 0) * a(2, 2) - a(1, 2) * a(2, 0)) +
    a(0, 2) * (a(1, 0) * a(2, 1) - a(1, 1) * a(2, 0));
  const cof = (r: number, c: number) => {
    const [r0, r1] = [0, 1, 2].filter((x) => x !== r) as [number, number];
    const [c0, c1] = [0, 1, 2].filter((x) => x !== c) as [number, number];
    return ((r + c) % 2 ? -1 : 1) * (a(r0, c0) * a(r1, c1) - a(r0, c1) * a(r1, c0));
  };
  // The inverse's linear part is the transposed cofactors over the determinant.
  const inv = [0, 1, 2].map((r) => [0, 1, 2].map((c) => cof(c, r) / det));
  return inv.flatMap((row) => [
    ...row,
    -(row[0] as number) * a(0, 3) - (row[1] as number) * a(1, 3) - (row[2] as number) * a(2, 3),
  ]);
}

export function createDeformer({ session, geometry, instances }: DeformerOptions): Deformer {
  const { device, tier } = session;
  const libraries = new ShaderLibraries();
  libraries.register(geometryLibrary);
  libraries.register(instancePoolLibrary);
  libraries.register({
    name: "icicle_deform",
    edition: "2026_pre",
    modules: { "./deform.wesl": shader, "./bounds.wesl": boundsShader },
  });
  const pipeline = (module: string, entryPoint: string) =>
    session.pipelines.compute(`icicle.deform/${entryPoint}/${tier}`, {
      shader: () =>
        libraries.link({ root: `icicle_deform::${module}`, tier, features: device.features }),
      descriptor: { layout: "auto", compute: { entryPoint } },
    });
  const deformPipeline = pipeline("deform", "deform");
  const boundsPipeline = pipeline("bounds", "bounds");

  const regions = new Map<number, { mesh: GeometryMeshRef; region: GeometryRegion }>();
  const buffers = new Map<string, GPUBuffer>();
  /** The buffer `label`, made again when `data` outgrows it, holding `data`. */
  const upload = (label: string, data: Uint32Array | Float32Array): void => {
    let buffer = buffers.get(label);
    const size = Math.max(16, data.byteLength);
    if (!buffer || buffer.size < size) {
      buffer?.destroy();
      buffer = session.createBuffer({
        label,
        size,
        usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
      });
      buffers.set(label, buffer);
    }
    device.queue.writeBuffer(buffer, 0, data);
  };
  const buffer = (label: string) => buffers.get(label) as GPUBuffer;
  let jobs = 0;
  let mostVertices = 0;

  const deformFeature: FrameFeature = {
    id: "icicle.deform",
    scope: "frame",
    publishes: ["icicle.deformJobs", "icicle.deformedGeometry"],
    setup(graph) {
      if (jobs === 0) return;
      const jobBuffer = graph.importBuffer("icicle.deformJobs", buffer("icicle.deform.jobs"));
      const pool = graph.importBuffer("icicle.geometryPool", geometry.buffer);
      const joints = graph.importBuffer("icicle.jointPool", buffer("icicle.jointPool"));
      const weights = graph.importBuffer("icicle.morphWeights", buffer("icicle.morphWeights"));
      graph.publish("icicle.deformJobs", jobBuffer);
      graph.publish("icicle.deformedGeometry", pool);
      graph.computePass(
        "deform",
        {
          reads: [
            [jobBuffer, "storage"],
            [joints, "storage"],
            [weights, "storage"],
          ],
          writes: [[pool, "storage"]],
        },
        (pass, r) => {
          const ready = deformPipeline.pipeline;
          if (!ready) return;
          pass.setPipeline(ready);
          pass.setBindGroup(0, bindGroup(ready, r.buffer, [jobBuffer, pool, joints, weights]));
          pass.dispatchWorkgroups(Math.ceil(mostVertices / 64), jobs);
        },
      );
      graph.output(pool);
    },
  };

  const boundsFeature: FrameFeature = {
    id: "icicle.deform.bounds",
    scope: "frame",
    after: ["icicle.deform"],
    setup(graph) {
      if (jobs === 0) return;
      const jobBuffer = graph.published("icicle.deformJobs") as GraphBuffer;
      const pool = graph.published("icicle.deformedGeometry") as GraphBuffer;
      const records = graph.importBuffer("icicle.instancePool", instances.upload(session));
      graph.computePass(
        "bounds",
        {
          reads: [
            [jobBuffer, "storage"],
            [pool, "storage"],
          ],
          writes: [[records, "storage"]],
        },
        (pass, r) => {
          const ready = boundsPipeline.pipeline;
          if (!ready) return;
          pass.setPipeline(ready);
          pass.setBindGroup(0, bindGroup(ready, r.buffer, [jobBuffer, pool, records]));
          pass.dispatchWorkgroups(jobs);
        },
      );
      graph.output(records);
    },
  };

  const bindGroup = (
    pipeline: GPUComputePipeline,
    resolve: (handle: GraphBuffer) => GPUBuffer,
    handles: readonly GraphBuffer[],
  ): GPUBindGroup =>
    device.createBindGroup({
      layout: pipeline.getBindGroupLayout(0),
      entries: handles.map((h, binding) => ({ binding, resource: { buffer: resolve(h) } })),
    });

  return {
    features: [deformFeature, boundsFeature],
    place(entity, mesh) {
      const placed = regions.get(entity);
      if (placed?.mesh === mesh) return placed.region.vertexBase;
      if (placed) geometry.release(placed.region);
      regions.delete(entity);
      let region: GeometryRegion;
      try {
        region = geometry.addRegion(mesh.vertexCount);
      } catch (error) {
        if (error instanceof RangeError) return undefined;
        throw error;
      }
      regions.set(entity, { mesh, region });
      return region.vertexBase;
    },
    free(entity) {
      const placed = regions.get(entity);
      if (!placed) return;
      geometry.release(placed.region);
      regions.delete(entity);
    },
    entities: () => regions.keys(),
    pose(frame) {
      const words = new Uint32Array(jobWords * regions.size);
      const floats = new Float32Array(words.buffer);
      const identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];
      jobs = 0;
      mostVertices = 0;
      for (const [entity, { mesh, region }] of regions) {
        const slots = instances.slotsOf(entity);
        const pose = frame.instances.get(entity);
        const at = jobWords * jobs++;
        words.set(
          [
            mesh.vertexBase,
            region.vertexBase,
            mesh.vertexCount,
            mesh.deform ?? none,
            pose?.joints ?? none,
            pose?.weights ?? none,
            slots?.first ?? 0,
            slots?.count ?? 0,
          ],
          at,
        );
        floats.set(pose ? invertAffine(pose.world) : identity, at + 8);
        mostVertices = Math.max(mostVertices, mesh.vertexCount);
      }
      upload("icicle.deform.jobs", words);
      upload("icicle.jointPool", frame.joints);
      upload("icicle.morphWeights", frame.weights);
    },
  };
}
