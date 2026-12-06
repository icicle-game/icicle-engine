using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Shaders;

namespace Icicle.Render.Pools;

public readonly record struct MeshSdfByteStats(ulong Used, ulong Capacity);
public readonly record struct MeshSdfDescriptorStats(int Used, int Capacity);
public readonly record struct MeshSdfVoxelStats(int Used, int Capacity, int LargestFree);
public sealed record MeshSdfPoolStats(
    MeshSdfByteStats Bytes,
    MeshSdfDescriptorStats Descriptors,
    MeshSdfVoxelStats Voxels);

/// <summary>
/// Single storage buffer holding every resident local 3D Mesh SDF descriptor (48 B each) and packed voxel grid
/// (low 16 bits signed distance <c>snorm16</c>, bits 16..23 / 24..31 <c>unorm8</c> closest-point UV).
/// Slot 0 is reserved as the empty sentinel so valid <c>sdfId</c> handles start at 1.
/// </summary>
public sealed class MeshSdfPool : IDisposable
{
    public const int PoolHeaderWords = 2;
    public const int DescriptorWords = 12;

    public static readonly ShaderLibrary Library = new(
        "icicle_mesh_sdf",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = $$"""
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
  let base = mesh_sdf[0u] + sdf_id * {{DescriptorWords}}u;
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
  gradient: vec3f,
  uv: vec2f,
}

fn sample_mesh_sdf_with_header(h: MeshSdfHeader, local_p: vec3f) -> MeshSdfSample {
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

fn sample_mesh_sdf(sdf_id: u32, local_p: vec3f) -> MeshSdfSample {
  return sample_mesh_sdf_with_header(mesh_sdf_header(sdf_id), local_p);
}
""",
        });

    private readonly record struct Allocation(int VoxelOffset, int VoxelCount);

    private readonly GpuSession _session;
    private readonly GrowableBuffer _storage;
    private int _capDescriptors;
    private int _capVoxels;
    private int _nextDescriptor = 1;
    private readonly Stack<uint> _freeDescriptors = new();
    private readonly RangeAllocator _voxels = new();
    private readonly Dictionary<uint, Allocation> _allocations = [];

    public MeshSdfPool(GpuSession session, int initialDescriptors = 64, int initialVoxels = 4096)
    {
        _session = session;
        _storage = new GrowableBuffer(
            session,
            "icicle.meshSdfPool",
            GpuBufferUsage.Storage | GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc);
        Grow(Math.Max(2, initialDescriptors), Math.Max(64, initialVoxels));
    }

    public IGpuBuffer Buffer => _storage.Buffer;

    /// <summary>Monotonic counter incremented whenever the pool buffer is written.</summary>
    public int Revision { get; private set; }

    private static int VoxelBaseOf(int descriptors) => PoolHeaderWords + descriptors * DescriptorWords;
    private static ulong BytesOf(int descriptors, int voxels) => 4UL * (ulong)(VoxelBaseOf(descriptors) + voxels);

    /// <summary>Adds a baked Mesh SDF (or <see langword="null"/> for an analytic box fallback using <paramref name="tightAabb"/>) and returns its 1-based <c>sdfId</c>.</summary>
    public uint Add(BakedMeshSdf? sdf, ReadOnlySpan<float> tightAabb)
    {
        var voxelCount = sdf?.Voxels.Length ?? 0;
        var needDesc = _freeDescriptors.Count > 0 ? 0 : _nextDescriptor + 1;
        var needVoxels = _voxels.EndToFit(voxelCount);
        var grown = GrowableBuffer.GrownCapacity(
            [_capDescriptors, _capVoxels],
            [needDesc, needVoxels],
            c => GrowableBuffer.StorageRefusal(_session, "The Mesh SDF Pool", [BytesOf(c[0], c[1])]));
        if (grown is not null) Grow(grown[0], grown[1]);

        var id = _freeDescriptors.Count > 0 ? _freeDescriptors.Pop() : (uint)_nextDescriptor++;
        var voxelOffset = voxelCount > 0 ? _voxels.Allocate(voxelCount) : 0;

        var headerBytes = new byte[DescriptorWords * 4];
        var f32 = MemoryMarshal.Cast<byte, float>(headerBytes.AsSpan());
        var u32 = MemoryMarshal.Cast<byte, uint>(headerBytes.AsSpan());
        if (sdf is not null && voxelCount > 0)
        {
            f32[0] = sdf.Min[0]; f32[1] = sdf.Min[1]; f32[2] = sdf.Min[2];
            f32[3] = sdf.MaxDist;
            f32[4] = sdf.Max[0]; f32[5] = sdf.Max[1]; f32[6] = sdf.Max[2];
            u32[7] = (uint)voxelOffset;
            u32[8] = (uint)sdf.Dims[0]; u32[9] = (uint)sdf.Dims[1]; u32[10] = (uint)sdf.Dims[2];
            u32[11] = sdf.Flags;
        }
        else
        {
            f32[0] = tightAabb.Length > 0 ? tightAabb[0] : -0.5f;
            f32[1] = tightAabb.Length > 1 ? tightAabb[1] : -0.5f;
            f32[2] = tightAabb.Length > 2 ? tightAabb[2] : -0.5f;
            f32[3] = 0f;
            f32[4] = tightAabb.Length > 3 ? tightAabb[3] : 0.5f;
            f32[5] = tightAabb.Length > 4 ? tightAabb[4] : 0.5f;
            f32[6] = tightAabb.Length > 5 ? tightAabb[5] : 0.5f;
        }

        var headerOffsetBytes = 4UL * (ulong)(PoolHeaderWords + (int)id * DescriptorWords);
        _session.Device.Queue.WriteBuffer(Buffer, headerOffsetBytes, headerBytes);
        if (sdf is not null && voxelCount > 0)
        {
            var voxelOffsetBytes = 4UL * (ulong)(VoxelBaseOf(_capDescriptors) + voxelOffset);
            _session.Device.Queue.WriteBuffer(Buffer, voxelOffsetBytes, MemoryMarshal.AsBytes(sdf.Voxels.AsSpan()));
        }

        _allocations[id] = new Allocation(voxelOffset, voxelCount);
        Revision++;
        return id;
    }

    public void Release(uint sdfId)
    {
        if (!_allocations.Remove(sdfId, out var alloc)) return;
        _freeDescriptors.Push(sdfId);
        if (alloc.VoxelCount > 0) _voxels.Free(alloc.VoxelOffset, alloc.VoxelCount);
    }

    public MeshSdfPoolStats Stats()
    {
        var desc = _allocations.Count;
        var vox = _voxels.Used;
        return new MeshSdfPoolStats(
            new MeshSdfByteStats(BytesOf(desc, vox), BytesOf(_capDescriptors, _capVoxels)),
            new MeshSdfDescriptorStats(desc, Math.Max(0, _capDescriptors - 1)),
            new MeshSdfVoxelStats(vox, _capVoxels, _voxels.LargestFree(_capVoxels)));
    }

    private void Grow(int nextDescriptors, int nextVoxels)
    {
        var oldDesc = _capDescriptors;
        var oldVox = _capVoxels;
        var buf = _storage.Grow(
            BytesOf(nextDescriptors, nextVoxels),
            oldDesc > 0
                ? (encoder, from, to) =>
                {
                    const ulong hdr = PoolHeaderWords * 4UL;
                    var descBytes = (ulong)oldDesc * DescriptorWords * 4UL;
                    if (descBytes > 0) encoder.CopyBufferToBuffer(from, hdr, to, hdr, descBytes);
                    var voxBytes = (ulong)oldVox * 4UL;
                    if (voxBytes > 0)
                    {
                        encoder.CopyBufferToBuffer(
                            from,
                            (ulong)VoxelBaseOf(oldDesc) * 4UL,
                            to,
                            (ulong)VoxelBaseOf(nextDescriptors) * 4UL,
                            voxBytes);
                    }
                }
                : null);
        Span<uint> header = [(uint)PoolHeaderWords, (uint)VoxelBaseOf(nextDescriptors)];
        _session.Device.Queue.WriteBuffer(buf, 0, MemoryMarshal.AsBytes(header));
        _voxels.ExtendTo(nextVoxels);
        _capDescriptors = nextDescriptors;
        _capVoxels = nextVoxels;
    }

    public void Dispose() => _storage.Dispose();
}
