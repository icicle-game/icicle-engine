using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;

namespace Icicle.Render.Deform;

/// <summary>How one deformed Entity is posed for the current frame.</summary>
public readonly record struct DeformPose(
    float[] World,
    uint? Joints = null,
    uint? Weights = null);

/// <summary>Per-frame joint world matrices (row-major 3×4), morph target weights, and posed instances.</summary>
public sealed record DeformFrame(
    float[] Joints,
    float[] Weights,
    IReadOnlyDictionary<Entity, DeformPose> Instances);

/// <summary>One deformed cluster draw emitted for per-vertex deformed motion vectors (16 B).</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct DeformedClusterDraw(
    uint Slot,
    uint ClusterIndex,
    uint PrevBase,
    uint Flags);

/// <summary>
/// Poses skinned and morph-target deformed instances on the GPU once a frame before any View culls:
/// <c>icicle.deform</c> writes posed vertices into each Entity's exclusive <see cref="GeometryPool"/> region
/// in local space while preserving previous-frame positions, and <c>icicle.deform.bounds</c> writes their
/// bounding sphere into each <see cref="InstancePool"/> slot.
/// </summary>
public sealed class Deformer : IDeformerPlacer, IDisposable
{
    public const int JobWords = 22;
    public const uint None = 0xFFFF_FFFFu;
    private const uint FlagInitPrev = 1u;
    private const uint FlagSavePrev = 2u;

    private enum DeformHistory : byte
    {
        NeverDeformed,
        FirstFrame,
        HasPrev,
    }

    private sealed class PlacedRegion(Entity entity, GeometryMesh mesh, GeometryRegion region, int prevBase)
    {
        public Entity Entity { get; } = entity;
        public GeometryMesh Mesh { get; } = mesh;
        public GeometryRegion Region { get; } = region;
        public int PrevBase { get; } = prevBase;
        public DeformHistory History;
        public uint? Joints;
        public float MorphWeight;
        public (Vector3 Center, float Radius)? Sphere;
    }

    private const string DeformWesl = """
import icicle_geometry::no_outline_normal;

@group(0) @binding(0) var<storage, read> jobs: array<u32>;

const job_words = 22u;
const none = 4294967295u;
const flag_init_prev = 1u;
const flag_save_prev = 2u;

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
@group(0) @binding(4) var<storage, read_write> prev_positions: array<u32>;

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
  let prev_v = jobs[j + 20u] + v;
  let flags = jobs[j + 21u];
  if ((flags & flag_save_prev) != 0u) {
    for (var k = 0u; k < 3u; k++) {
      prev_positions[3u * prev_v + k] = word(0u, 3u * dst + k);
    }
  } else if ((flags & flag_init_prev) != 0u) {
    for (var k = 0u; k < 3u; k++) {
      prev_positions[3u * prev_v + k] = bitcast<u32>(p[k]);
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
""";

    private const string BoundsWesl = """
import icicle_geometry::position;
import icicle_instance_pool::Instance;

@group(0) @binding(0) var<storage, read> jobs: array<u32>;
@group(0) @binding(2) var<storage, read_write> instances: array<Instance>;

var<workgroup> lo: array<vec3f, 64>;
var<workgroup> hi: array<vec3f, 64>;

@compute @workgroup_size(64) fn bounds(
  @builtin(workgroup_id) group: vec3u,
  @builtin(local_invocation_index) i: u32,
) {
  let j = group.x * 22u;
  let count = jobs[j + 2u];
  let base = jobs[j + 1u];
  var a = vec3f(3.4e38);
  var b = vec3f(-3.4e38);
  for (var v = i; v < count; v += 64u) {
    let p = position(base + v);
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
""";

    private static readonly float[] IdentityAffine = [1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f];

    /// <summary>
    /// Packs a <see cref="BakedMesh"/>'s skinning and sparse CSR morph targets into Stream 8 words,
    /// or returns <c>null</c> when the mesh has neither.
    /// </summary>
    public static uint[]? BuildDeformData(BakedMesh mesh)
    {
        var skinned = mesh.Skin is not null && mesh.Joints is not null && mesh.Weights is not null ? mesh.Skin : null;
        var morph = mesh.MorphDeltas;
        if (skinned is null && morph is null) return null;

        var vertices = mesh.Positions.Length / 3;
        var jointCount = skinned is not null ? skinned.InverseBindMatrices.Length / 16 : 0;
        var deltas = morph is not null ? morph.Targets.Length : 0;
        var total = 2 + (skinned is not null ? 4 * vertices + 13 * jointCount : 0) + (morph is not null ? vertices + 1 + 7 * deltas : 0);
        var words = new uint[total];
        var floats = MemoryMarshal.Cast<uint, float>(words.AsSpan());
        words[0] = (uint)jointCount;
        words[1] = morph is not null ? 1u : 0u;
        var at = 2;

        if (skinned is not null)
        {
            var jArr = mesh.Joints!;
            var wArr = mesh.Weights!;
            for (var v = 0; v < vertices; v++, at += 4)
            {
                var i = 4 * v;
                words[at] = jArr[i] | ((uint)jArr[i + 1] << 16);
                words[at + 1] = jArr[i + 2] | ((uint)jArr[i + 3] << 16);
                words[at + 2] = wArr[i] | ((uint)wArr[i + 1] << 16);
                words[at + 3] = wArr[i + 2] | ((uint)wArr[i + 3] << 16);
            }
            var ibm = skinned.InverseBindMatrices;
            for (var j = 0; j < jointCount; j++, at += 13)
            {
                words[at] = skinned.SkeletonIndices is not null && j < skinned.SkeletonIndices.Length
                    ? skinned.SkeletonIndices[j]
                    : (uint)j;
                for (var r = 0; r < 3; r++)
                {
                    for (var c = 0; c < 4; c++)
                        floats[at + 1 + 4 * r + c] = ibm[16 * j + 4 * c + r];
                }
            }
        }

        if (morph is not null)
        {
            morph.Offsets.AsSpan(0, vertices + 1).CopyTo(words.AsSpan(at));
            at += vertices + 1;
            for (var d = 0; d < deltas; d++, at += 7)
            {
                words[at] = morph.Targets[d];
                floats[at + 1] = morph.Positions[3 * d];
                floats[at + 2] = morph.Positions[3 * d + 1];
                floats[at + 3] = morph.Positions[3 * d + 2];
                floats[at + 4] = morph.Normals[3 * d];
                floats[at + 5] = morph.Normals[3 * d + 1];
                floats[at + 6] = morph.Normals[3 * d + 2];
            }
        }

        return words;
    }

    private static void InvertAffine(ReadOnlySpan<float> m, Span<float> dst)
    {
        float a00 = m[0], a01 = m[1], a02 = m[2], a03 = m[3];
        float a10 = m[4], a11 = m[5], a12 = m[6], a13 = m[7];
        float a20 = m[8], a21 = m[9], a22 = m[10], a23 = m[11];

        var c00 = a11 * a22 - a12 * a21;
        var c01 = -(a10 * a22 - a12 * a20);
        var c02 = a10 * a21 - a11 * a20;
        var det = a00 * c00 + a01 * c01 + a02 * c02;
        if (MathF.Abs(det) < 1e-20f)
        {
            IdentityAffine.CopyTo(dst);
            return;
        }
        var invDet = 1f / det;
        var r00 = c00 * invDet;
        var r01 = -(a01 * a22 - a02 * a21) * invDet;
        var r02 = (a01 * a12 - a02 * a11) * invDet;
        var r10 = c01 * invDet;
        var r11 = (a00 * a22 - a02 * a20) * invDet;
        var r12 = -(a00 * a12 - a02 * a10) * invDet;
        var r20 = c02 * invDet;
        var r21 = -(a00 * a21 - a01 * a20) * invDet;
        var r22 = (a00 * a11 - a01 * a10) * invDet;

        dst[0] = r00; dst[1] = r01; dst[2] = r02; dst[3] = -(r00 * a03 + r01 * a13 + r02 * a23);
        dst[4] = r10; dst[5] = r11; dst[6] = r12; dst[7] = -(r10 * a03 + r11 * a13 + r12 * a23);
        dst[8] = r20; dst[9] = r21; dst[10] = r22; dst[11] = -(r20 * a03 + r21 * a13 + r22 * a23);
    }

    private readonly GpuSession _session;
    private readonly GeometryPool _geometry;
    private readonly InstancePool _instances;
    private readonly CachedPipeline<IGpuComputePipeline> _deformPipeline;
    private readonly CachedPipeline<IGpuComputePipeline> _boundsPipeline;
    private readonly Dictionary<Entity, PlacedRegion> _regions = [];
    private readonly RangeAllocator _prevSpace = new();
    private readonly GrowableBuffer _prevPositions;
    private int _prevCapacity;
    private uint[] _jobWords = [];
    private ReadOnlyMemory<float> _joints;
    private readonly List<PlacedRegion> _jobPlaced = [];
    private IGpuBuffer? _jobsBuffer;
    private IGpuBuffer? _jointsBuffer;
    private IGpuBuffer? _weightsBuffer;
    private uint _jobs;
    private uint _mostVertices;

    public IReadOnlyList<IFrameFeature> Features { get; }

    private static readonly ShaderLibrary DeformLibrary = new(
        "icicle_deform",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./deform.wesl"] = DeformWesl,
            ["./bounds.wesl"] = BoundsWesl,
        });

    public Deformer(GpuSession session, GeometryPool geometry, InstancePool instances)
    {
        _session = session;
        _geometry = geometry;
        _instances = instances;
        instances.PosedSphere = SphereOf;
        _prevPositions = new GrowableBuffer(
            session,
            PublishedResources.PrevDeformPositions,
            GpuBufferUsage.Storage | GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc);

        var libs = new ShaderLibraries();
        libs.Add(GeometryPool.Library);
        libs.Add(InstancePool.Library);
        libs.Add(DeformLibrary);

        var linkConstants = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["geometry_group"] = 0,
            ["geometry_binding"] = 1,
        };

        CachedPipeline<IGpuComputePipeline> MakePipe(string module, string entryPoint) =>
            session.Pipelines.Compute(
                $"icicle.deform/{entryPoint}/{session.Tier}",
                new ComputePipelineRequest(
                    () => libs.Link($"icicle_deform::{module}", session.Tier, session.Device.Features, constants: linkConstants),
                    new ComputePipelineState
                    {
                        Label = $"icicle.deform.{entryPoint}",
                        Layout = null,
                        Compute = new ComputeStageState { EntryPoint = entryPoint },
                    }));

        _deformPipeline = MakePipe("deform", "deform");
        _boundsPipeline = MakePipe("bounds", "bounds");

        var deformFeature = new DelegateFrameFeature(
            "icicle.deform",
            publishes: [PublishedResources.DeformJobs, PublishedResources.DeformedGeometry, PublishedResources.PrevDeformPositions],
            setup: graph =>
            {
                if (_jobs == 0u || _jointsBuffer is null || _weightsBuffer is null || !_prevPositions.IsAllocated) return;
                var ready = _deformPipeline.Pipeline;
                var jobsCount = _jobs;
                for (var i = 0; i < (int)jobsCount; i++)
                {
                    var placed = _jobPlaced[i];
                    var flags = 0u;
                    if (ready is not null)
                    {
                        if (placed.History == DeformHistory.NeverDeformed)
                        {
                            flags = FlagInitPrev;
                            placed.History = DeformHistory.FirstFrame;
                        }
                        else if (graph.Advances)
                        {
                            flags = FlagSavePrev;
                            placed.History = DeformHistory.HasPrev;
                        }
                    }
                    _jobWords[i * JobWords + 21] = flags;
                }
                _jobsBuffer = StorageWords.Upload(
                    _session,
                    "icicle.deform.jobs",
                    _jobsBuffer,
                    _jobWords.AsSpan(0, (int)jobsCount * JobWords));

                var jobBuf = graph.ImportBuffer(PublishedResources.DeformJobs, _jobsBuffer);
                var pool = graph.ImportBuffer(PublishedResources.GeometryPool, _geometry.Buffer);
                var joints = graph.ImportBuffer("icicle.jointPool", _jointsBuffer);
                var weights = graph.ImportBuffer("icicle.morphWeights", _weightsBuffer);
                var prevPos = graph.ImportBuffer(PublishedResources.PrevDeformPositions, _prevPositions.Buffer);
                graph.Publish(PublishedResources.DeformJobs, jobBuf);
                graph.Publish(PublishedResources.DeformedGeometry, pool);
                graph.Publish(PublishedResources.PrevDeformPositions, prevPos);
                var maxVerts = _mostVertices;
                graph.ComputePass(
                    "deform",
                    new PassDeclaration
                    {
                        Reads =
                        [
                            GraphAccess.Read(jobBuf, GraphBufferUsage.Storage),
                            GraphAccess.Read(joints, GraphBufferUsage.Storage),
                            GraphAccess.Read(weights, GraphBufferUsage.Storage),
                        ],
                        Writes =
                        [
                            GraphAccess.Write(pool, GraphBufferUsage.Storage),
                            GraphAccess.Write(prevPos, GraphBufferUsage.Storage),
                        ],
                    },
                    (pass, r) =>
                    {
                        if (ready is null) return;
                        pass.SetPipeline(ready);
                        pass.SetBindGroup(0, Bind(ready, r, [jobBuf, pool, joints, weights, prevPos]));
                        pass.DispatchWorkgroups((maxVerts + 63u) / 64u, jobsCount);
                    });
                graph.Output(pool);
                graph.Output(prevPos);
            });

        var boundsFeature = new DelegateFrameFeature(
            "icicle.deform.bounds",
            after: ["icicle.deform"],
            setup: graph =>
            {
                if (_jobs == 0u) return;
                _instances.MarkGpuWrite();
                var jobBuf = graph.Published<GraphBuffer>(PublishedResources.DeformJobs);
                var pool = graph.Published<GraphBuffer>(PublishedResources.DeformedGeometry);
                var records = graph.ImportBuffer(PublishedResources.InstancePool, _instances.Upload(_session));
                var jobsCount = _jobs;
                graph.ComputePass(
                    "bounds",
                    new PassDeclaration
                    {
                        Reads =
                        [
                            GraphAccess.Read(jobBuf, GraphBufferUsage.Storage),
                            GraphAccess.Read(pool, GraphBufferUsage.Storage),
                        ],
                        Writes = [GraphAccess.Write(records, GraphBufferUsage.Storage)],
                    },
                    (pass, r) =>
                    {
                        var ready = _boundsPipeline.Pipeline;
                        if (ready is null) return;
                        pass.SetPipeline(ready);
                        pass.SetBindGroup(0, Bind(ready, r, [jobBuf, pool, records]));
                        pass.DispatchWorkgroups(jobsCount);
                    });
                graph.Output(records);
            });

        Features = [deformFeature, boundsFeature];
    }

    private IGpuBindGroup Bind(IGpuComputePipeline pipeline, IPassResources r, ReadOnlySpan<GraphBuffer> handles)
    {
        var entries = new GpuBindGroupEntry[handles.Length];
        for (var i = 0; i < handles.Length; i++)
            entries[i] = GpuBindGroupEntry.FromBuffer((uint)i, r.Buffer(handles[i]));
        return r.TrackTransient(_session.Device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Layout = pipeline.GetBindGroupLayout(0),
            Entries = entries,
        }));
    }

    private void EnsurePrevCapacity(int needVertices)
    {
        var target = Math.Max(1, needVertices);
        if (_prevPositions.IsAllocated && target <= _prevCapacity) return;
        ReadOnlySpan<int> cap = [_prevCapacity];
        ReadOnlySpan<int> need = [target];
        var grown = GrowableBuffer.GrownCapacity(
            cap,
            need,
            c => GrowableBuffer.StorageRefusal(_session, "The Deformer Previous Positions buffer", [(ulong)c[0] * 12UL]));
        var nextCap = grown?[0] ?? Math.Max(1, _prevCapacity);
        var bytes = Math.Max(16UL, (ulong)nextCap * 12UL);
        _prevPositions.Grow(bytes, _prevPositions.IsAllocated ? GrowableBuffer.KeepContents : null);
        _prevCapacity = nextCap;
    }

    public uint? Place(Entity entity, GeometryMesh mesh)
    {
        if (_regions.TryGetValue(entity, out var placed))
        {
            if (ReferenceEquals(placed.Mesh, mesh)) return (uint)placed.Region.VertexBase;
            _geometry.Release(placed.Region);
            _prevSpace.Free(placed.PrevBase, placed.Mesh.VertexCount);
            _regions.Remove(entity);
        }
        GeometryRegion region;
        try
        {
            region = _geometry.AddRegion(mesh.VertexCount);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        int prevBase;
        try
        {
            EnsurePrevCapacity(_prevSpace.EndToFit(mesh.VertexCount));
            prevBase = _prevSpace.Allocate(mesh.VertexCount);
        }
        catch (ArgumentOutOfRangeException)
        {
            _geometry.Release(region);
            return null;
        }
        catch (InvalidOperationException)
        {
            _geometry.Release(region);
            return null;
        }
        _regions[entity] = new PlacedRegion(entity, mesh, region, prevBase);
        return (uint)region.VertexBase;
    }

    public void Free(Entity entity)
    {
        if (!_regions.Remove(entity, out var placed)) return;
        _geometry.Release(placed.Region);
        _prevSpace.Free(placed.PrevBase, placed.Mesh.VertexCount);
    }

    public IEnumerable<Entity> Entities => _regions.Keys;

    internal void CollectDeformedDraws(List<DeformedClusterDraw> dst)
    {
        dst.Clear();
        if (_jobs == 0u || !_prevPositions.IsAllocated) return;
        var isTransparentMaterial = _instances.IsTransparentMaterial;
        for (var i = 0; i < (int)_jobs; i++)
        {
            var placed = _jobPlaced[i];
            if (placed.History == DeformHistory.NeverDeformed || !_regions.ContainsKey(placed.Entity))
                continue;
            var slots = _instances.SlotsOf(placed.Entity.Raw);
            if (slots is null || slots.Value.Count <= 0) continue;
            var hasPrevFlag = placed.History == DeformHistory.HasPrev ? 1u : 0u;
            for (var slot = slots.Value.First; slot < slots.Value.First + slots.Value.Count; slot++)
            {
                if (!_instances.TryPick(slot, out var pick) || isTransparentMaterial?.Invoke(pick.Material) == true) continue;
                for (var c = 0u; c < pick.ClusterCount; c++)
                {
                    dst.Add(new DeformedClusterDraw(
                        (uint)slot,
                        pick.FirstCluster + c,
                        (uint)placed.PrevBase,
                        hasPrevFlag));
                }
            }
        }
    }

    /// <summary>Around the vertices as the last <see cref="Pose(DeformFrame)"/> moves them, worked out once per Pose.</summary>
    private (Vector3 Center, float Radius) SphereOf(InstancePick pick)
    {
        if (_instances.EntityOf(pick.Slot) is not { } entity ||
            !_regions.TryGetValue(new Entity(entity), out var placed) || placed.Mesh.Posed is not { } posed)
        {
            return (pick.Center, float.PositiveInfinity);
        }
        var joints = placed.Joints is { } first ? _joints.Span[(int)(12 * first)..] : [];
        return placed.Sphere ??= posed.SphereOf(pick, joints, placed.MorphWeight);
    }

    /// <summary>Keeps <see cref="DeformFrame.Joints"/> until the next Pose.</summary>
    public void Pose(DeformFrame frame) =>
        Pose(frame.Joints, frame.Weights, frame.Instances);

    internal void Pose(
        ReadOnlyMemory<float> joints,
        ReadOnlySpan<float> weights,
        IReadOnlyDictionary<Entity, DeformPose> instances)
    {
        var needWords = JobWords * _regions.Count;
        if (_jobWords.Length < needWords)
            _jobWords = new uint[needWords];
        var floats = MemoryMarshal.Cast<uint, float>(_jobWords.AsSpan(0, needWords));
        _jobPlaced.Clear();
        _joints = joints;
        _jobs = 0u;
        _mostVertices = 0u;

        foreach (var (entity, placed) in _regions)
        {
            var slots = _instances.SlotsOf(entity.Raw);
            var hasPose = instances.TryGetValue(entity, out var pose);
            var at = (int)(JobWords * _jobs++);
            _jobWords[at] = (uint)placed.Mesh.VertexBase;
            _jobWords[at + 1] = (uint)placed.Region.VertexBase;
            _jobWords[at + 2] = (uint)placed.Mesh.VertexCount;
            _jobWords[at + 3] = placed.Mesh.Deform is int d ? (uint)d : None;
            _jobWords[at + 4] = hasPose && pose.Joints is uint j ? j : None;
            _jobWords[at + 5] = hasPose && pose.Weights is uint w ? w : None;
            _jobWords[at + 6] = slots is { } sr ? (uint)sr.First : 0u;
            _jobWords[at + 7] = slots is { } sc ? (uint)sc.Count : 0u;
            if (hasPose && pose.World.Length >= 12)
                InvertAffine(pose.World, floats.Slice(at + 8, 12));
            else
                IdentityAffine.CopyTo(floats.Slice(at + 8, 12));
            _jobWords[at + 20] = (uint)placed.PrevBase;
            _jobWords[at + 21] = 0u;
            _jobPlaced.Add(placed);
            placed.Sphere = null;
            placed.Joints = pose.Joints;
            placed.MorphWeight = 0f;
            if (pose.Weights is uint first)
            {
                var own = weights[(int)first..];
                foreach (var weight in own[..Math.Min(own.Length, AnimationComponents.MaxMorphWeights)])
                    placed.MorphWeight = MathF.Max(placed.MorphWeight, MathF.Abs(weight));
            }
            if ((uint)placed.Mesh.VertexCount > _mostVertices)
                _mostVertices = (uint)placed.Mesh.VertexCount;
        }

        _jointsBuffer = StorageWords.Upload(_session, "icicle.jointPool", _jointsBuffer, joints.Span);
        _weightsBuffer = StorageWords.Upload(_session, "icicle.morphWeights", _weightsBuffer, weights);
    }

    public Task ReadyAsync() => _session.Pipelines.ReadyAsync();

    public void Dispose()
    {
        _prevPositions.Dispose();
        _jobsBuffer?.Dispose();
        _jointsBuffer?.Dispose();
        _weightsBuffer?.Dispose();
        _jobsBuffer = null;
        _jointsBuffer = null;
        _weightsBuffer = null;
    }
}
