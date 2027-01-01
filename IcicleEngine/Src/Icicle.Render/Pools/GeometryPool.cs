using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Deform;
using Icicle.Render.Shaders;

namespace Icicle.Render.Pools;

/// <summary>GPU stream allocation owned by one mounted streaming page (<c>localPage &gt;= 1</c>).</summary>
public sealed record GeometryPageAllocation(
    int Vertices,
    int StaticVertices,
    int Slots,
    int TriangleWords,
    int VertexCount,
    int SlotCount,
    int TriangleWordCount,
    int Bytes);

/// <summary>Relocated section descriptor inside <see cref="GeometryPool"/>.</summary>
public readonly record struct GeometryMeshSection(int FirstCluster, int ClusterCount, int LeafClusterCount);

/// <summary>Resident handle for a mesh allocated in <see cref="GeometryPool"/>.</summary>
public sealed class GeometryMesh
{
    public required int VertexBase { get; init; }
    public required int StaticVertexBase { get; init; }
    public required int VertexCount { get; init; }
    public int? Deform { get; init; }
    /// <summary>Where a deformer can put the vertices; null for a mesh nothing deforms.</summary>
    internal PosedReach? Posed { get; init; }
    /// <summary>Local bounding sphere: center xyz, radius (4 floats).</summary>
    public required float[] Bounds { get; init; }
    /// <summary>Local axis-aligned bounding box: min xyz, max xyz (6 floats).</summary>
    public required float[] Aabb { get; init; }
    public required IReadOnlyList<GeometryMeshSection> Sections { get; init; }
    public int? FirstCluster { get; init; }
    public int? PageBase { get; init; }
    public int? PageCount { get; init; }
    public BakedMeshStreaming? Streaming { get; init; }
}

/// <summary>An exclusive vertex range in the deformable streams (0, 1, 2) owned by a single instance.</summary>
public sealed class GeometryRegion(int vertexBase)
{
    public int VertexBase { get; } = vertexBase;
}

public readonly record struct GeometryStreamStats(int Used, int Capacity, int LargestFree);

public sealed record GeometryPoolByteStats(ulong Used, ulong Capacity, ulong? Budget = null);

public sealed record GeometryRegionStats(int Count, int Vertices, ulong Bytes);

public sealed record GeometryPoolStats(
    GeometryPoolByteStats Bytes,
    IReadOnlyDictionary<string, GeometryStreamStats> Streams,
    GeometryRegionStats Regions);

/// <summary>
/// Single <c>array&lt;u32&gt;</c> storage buffer holding Streams 0..11 with a 12-word (48 B) base-offset header.
/// Streams relocate via <c>CopyBufferToBuffer</c> when growing while vertex and cluster indices stay invariant.
/// </summary>
public sealed class GeometryPool : IGeometryPageStore, IDisposable
{
    public const uint NoStreamingPageBase = 0xffffffffu;
    public const uint PageFlagResident = 1u;
    public const uint PageFlagPinned = 2u;
    public const int HeaderWords = 12;
    public const int RegionWords = 11;

    private const int CounterVertices = 0;
    private const int CounterStaticVertices = 1;
    private const int CounterClusters = 2;
    private const int CounterSlots = 3;
    private const int CounterTriangleWords = 4;
    private const int CounterDeformWords = 5;
    private const int CounterPages = 6;
    private const int CounterCount = 7;

    private static readonly string[] CounterNames =
    [
        "vertices",
        "staticVertices",
        "clusters",
        "slots",
        "triangleWords",
        "deformWords",
        "pages",
    ];

    private static readonly (int Counter, int Words)[] StreamSpecs =
    [
        (CounterVertices, 3),       // 0: positions
        (CounterVertices, 7),       // 1: normals and tangents
        (CounterVertices, 1),       // 2: outlineNormals (octahedral snorm16x2)
        (CounterStaticVertices, 3), // 3: attributes (uv0 f32x2 + color unorm8x4)
        (CounterClusters, 4),       // 4: clusters
        (CounterClusters, 8),       // 5: clusterBounds
        (CounterSlots, 1),          // 6: clusterVertices
        (CounterTriangleWords, 1),  // 7: clusterTriangles (4 bytes/word)
        (CounterDeformWords, 1),    // 8: deform
        (CounterStaticVertices, 2), // 9: uv1
        (CounterClusters, 12),      // 10: clusterLod
        (CounterPages, 4),          // 11: pages
    ];

    private static readonly int[] InitialCapacity = [4096, 4096, 256, 4096, 4096, 0, 0];

    /// <summary>WESL library <c>icicle_geometry</c> decoding Streams 0..11 of <see cref="GeometryPool"/>.</summary>
    public static readonly ShaderLibrary Library = new(
        "icicle_geometry",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = """
struct Cluster {
  vertex_offset: u32,
  triangle_offset: u32,
  vertex_count: u32,
  triangle_count: u32,
}

struct ClusterBounds {
  sphere: vec4f,
  cone: vec4f,
}

struct ClusterLod {
  lod_sphere: vec4f,
  parent_sphere: vec4f,
  lod_error: f32,
  parent_error: f32,
  packed_meta: u32,
  packed_pages: u32,
}

const cluster_lod_is_leaf = 0x100u;
const cluster_lod_is_root = 0x200u;
const page_flag_resident = 1u;
const page_flag_pinned = 2u;
const no_page_base = 4294967295u;

@group(constants::geometry_group) @binding(constants::geometry_binding)
var<storage, read> geometry: array<u32>;

struct GeometryPage {
  vertex_base: u32,
  static_vertex_base: u32,
  flags: u32,
  reserved: u32,
}

fn word(stream: u32, i: u32) -> u32 {
  return geometry[geometry[stream] + i];
}

fn float(stream: u32, i: u32) -> f32 {
  return bitcast<f32>(word(stream, i));
}

fn geometry_page(p: u32) -> GeometryPage {
  let i = 4u * p;
  return GeometryPage(word(11u, i), word(11u, i + 1u), word(11u, i + 2u), word(11u, i + 3u));
}

fn page_is_resident(p: u32) -> bool {
  return (word(11u, 4u * p + 2u) & page_flag_resident) != 0u;
}

fn vertex_bases(
  cluster_idx: u32,
  page_base: u32,
  deform_base: u32,
  static_base: u32,
) -> vec2u {
  if (page_base == no_page_base) {
    return vec2u(deform_base, static_base);
  }
  let local_page = word(10u, 12u * cluster_idx + 11u) & 0xffffu;
  let pg = geometry_page(page_base + local_page);
  return vec2u(pg.vertex_base, pg.static_vertex_base);
}

fn cluster(c: u32) -> Cluster {
  let i = 4u * c;
  return Cluster(word(4u, i), word(4u, i + 1u), word(4u, i + 2u), word(4u, i + 3u));
}

fn cluster_bounds(c: u32) -> ClusterBounds {
  let i = 8u * c;
  return ClusterBounds(
    vec4f(float(5u, i), float(5u, i + 1u), float(5u, i + 2u), float(5u, i + 3u)),
    vec4f(float(5u, i + 4u), float(5u, i + 5u), float(5u, i + 6u), float(5u, i + 7u)),
  );
}

fn cluster_lod(c: u32) -> ClusterLod {
  let i = 12u * c;
  return ClusterLod(
    vec4f(float(10u, i), float(10u, i + 1u), float(10u, i + 2u), float(10u, i + 3u)),
    vec4f(float(10u, i + 4u), float(10u, i + 5u), float(10u, i + 6u), float(10u, i + 7u)),
    float(10u, i + 8u),
    float(10u, i + 9u),
    word(10u, i + 10u),
    word(10u, i + 11u),
  );
}

fn cluster_vertex(c: Cluster, corner: u32) -> u32 {
  let byte = c.triangle_offset + corner;
  let slot = (word(7u, byte / 4u) >> (8u * (byte % 4u))) & 0xffu;
  return word(6u, c.vertex_offset + slot);
}

fn position(v: u32) -> vec3f {
  return vec3f(float(0u, 3u * v), float(0u, 3u * v + 1u), float(0u, 3u * v + 2u));
}

fn normal(v: u32) -> vec3f {
  return vec3f(float(1u, 7u * v), float(1u, 7u * v + 1u), float(1u, 7u * v + 2u));
}

fn tangent(v: u32) -> vec4f {
  let i = 7u * v + 3u;
  return vec4f(float(1u, i), float(1u, i + 1u), float(1u, i + 2u), float(1u, i + 3u));
}

fn outline_normal(v: u32) -> u32 {
  return word(2u, v);
}

const no_outline_normal = 2147516416u;

fn outline_direction(v: u32) -> vec3f {
  let packed = outline_normal(v);
  if (packed == no_outline_normal) { return normalize(normal(v)); }
  let e = unpack2x16snorm(packed);
  let z = 1.0 - abs(e.x) - abs(e.y);
  let folded = (1.0 - abs(e.yx)) * select(vec2f(-1.0), vec2f(1.0), e >= vec2f(0.0));
  return normalize(vec3f(select(e, folded, z < 0.0), z));
}

fn uv(v: u32) -> vec2f {
  return vec2f(float(3u, 3u * v), float(3u, 3u * v + 1u));
}

fn color(v: u32) -> vec4f {
  return unpack4x8unorm(word(3u, 3u * v + 2u));
}

fn uv1(v: u32) -> vec2f {
  return vec2f(float(9u, 2u * v), float(9u, 2u * v + 1u));
}
""",
        });

    private readonly struct PendingWrite(int offsetWords, int words, byte[]? data, uint fill)
    {
        public readonly int OffsetWords = offsetWords;
        public readonly int Words = words;
        public readonly byte[]? Data = data;
        public readonly uint Fill = fill;
    }

    private sealed record AllocationRecord(int[] At, int[] Need);

    private readonly GpuSession _session;
    private readonly RangeAllocator[] _space = new RangeAllocator[CounterCount];
    private readonly ConditionalWeakTable<object, AllocationRecord> _ranges = new();
    private readonly Dictionary<GeometryRegion, int> _regions = [];
    private readonly GrowableBuffer _storage;
    private readonly List<PendingWrite>[] _pending = new List<PendingWrite>[StreamSpecs.Length];
    private int[] _capacity = new int[CounterCount];
    private uint[] _bases = new uint[StreamSpecs.Length];
    private readonly ulong? _budget;
    private int _batchDepth;
    private uint[] _scratchU32 = [];

    public GeometryPool(GpuSession session, ulong? budget = null)
    {
        _session = session;
        for (var i = 0; i < CounterCount; i++) _space[i] = new RangeAllocator();
        for (var i = 0; i < StreamSpecs.Length; i++) _pending[i] = [];
        _storage = new GrowableBuffer(
            session,
            PublishedResources.GeometryPool,
            GpuBufferUsage.Storage | GpuBufferUsage.CopyDst | GpuBufferUsage.CopySrc);
        Grow(InitialCapacity.ToArray());
        _budget = budget;
    }

    public IGpuBuffer Buffer => _storage.Buffer;
    public int UsedPages => _space[CounterPages].End;
    public ulong? Budget => _budget;

    /// <summary>Current 12-word base offset header (word index of Streams 0..11 in the pool buffer).</summary>
    public ReadOnlySpan<uint> StreamBases => _bases;

    /// <summary>Computes stream base word offsets for the given counter capacities.</summary>
    public static uint[] ComputeStreamBases(
        int vertices,
        int staticVertices,
        int clusters,
        int slots,
        int triangleWords,
        int deformWords,
        int pages)
    {
        ReadOnlySpan<int> cap = [vertices, staticVertices, clusters, slots, triangleWords, deformWords, pages];
        var bases = new uint[StreamSpecs.Length];
        uint words = HeaderWords;
        for (var i = 0; i < StreamSpecs.Length; i++)
        {
            bases[i] = words;
            words += checked((uint)(StreamSpecs[i].Words * cap[StreamSpecs[i].Counter]));
        }
        return bases;
    }

    private static ulong WordsFor(ReadOnlySpan<int> capacity)
    {
        ulong words = HeaderWords;
        for (var i = 0; i < StreamSpecs.Length; i++)
            words += (ulong)StreamSpecs[i].Words * (ulong)capacity[StreamSpecs[i].Counter];
        return words;
    }

    private static int[] NeedOf(MeshData mesh, bool includePages = true)
    {
        var vertices = mesh.Positions.Length / 3;
        return
        [
            vertices,
            vertices,
            mesh.Clusters.Length / 4,
            mesh.ClusterVertices.Length,
            (mesh.ClusterTriangles.Length + 3) / 4,
            mesh.Deform?.Length ?? 0,
            includePages && mesh.Streaming is not null ? mesh.Streaming.Pages.Count : 0,
        ];
    }

    private static int[] PageNeedOf(BakedMeshPage page)
    {
        var vertices = page.Positions.Length / 3;
        return
        [
            vertices,
            vertices,
            0,
            page.ClusterVertices.Length,
            (page.ClusterTriangles.Length + 3) / 4,
            0,
            0,
        ];
    }

    public bool WouldFitPage(BakedMeshPage page) => RoomFor(Top(PageNeedOf(page)));

    public GeometryPoolStats Stats()
    {
        var live = new int[CounterCount];
        var streamStats = new Dictionary<string, GeometryStreamStats>(CounterCount, StringComparer.Ordinal);
        for (var c = 0; c < CounterCount; c++)
        {
            live[c] = _space[c].Used;
            streamStats[CounterNames[c]] = new GeometryStreamStats(
                _space[c].Used,
                _capacity[c],
                _space[c].LargestFree(_capacity[c]));
        }
        var regionVerts = 0;
        foreach (var count in _regions.Values) regionVerts += count;
        return new GeometryPoolStats(
            new GeometryPoolByteStats(4UL * WordsFor(live), 4UL * WordsFor(_capacity), _budget),
            streamStats,
            new GeometryRegionStats(_regions.Count, regionVerts, 4UL * RegionWords * (ulong)regionVerts));
    }

    /// <summary>Allocates an exclusive region of <paramref name="vertexCount"/> vertices in the deformable streams (0, 1, 2).</summary>
    public GeometryRegion AddRegion(int vertexCount)
    {
        var need = new int[CounterCount];
        need[CounterVertices] = vertexCount;
        var (at, _) = Take(need);
        var region = new GeometryRegion(at[CounterVertices]);
        _ranges.Add(region, new AllocationRecord(at, need));
        _regions[region] = vertexCount;
        return region;
    }

    /// <summary>Pre-grows the pool once for <paramref name="meshes"/> if within device limits and residency budget.</summary>
    public void ReserveFor(IEnumerable<MeshData> meshes)
    {
        var top = new int[CounterCount];
        for (var c = 0; c < CounterCount; c++) top[c] = _space[c].End;
        foreach (var mesh in meshes)
        {
            var need = NeedOf(mesh);
            for (var c = 0; c < CounterCount; c++) top[c] += need[c];
        }
        if (RoomFor(top)) GrowFor(top);
    }

    /// <summary>Buffers stream uploads inside <paramref name="fn"/> so contiguous meshes flush in merged <c>WriteBuffer</c> calls.</summary>
    public T Batch<T>(Func<T> fn, IEnumerable<MeshData>? reserve = null)
    {
        if (reserve is not null) ReserveFor(reserve);
        _batchDepth++;
        try
        {
            return fn();
        }
        finally
        {
            if (--_batchDepth == 0) Flush();
        }
    }

    /// <summary>Uploads a mesh's streams into the first fitting free ranges, growing the pool when required.</summary>
    public GeometryMesh Add(MeshData mesh)
    {
        var streamed = mesh.Streaming is not null;
        if (streamed && mesh.Streaming!.Pages.Count == 0)
            throw new ArgumentOutOfRangeException(nameof(mesh), "Streamed Mesh must have at least Page 0.");

        var posed = mesh is BakedMesh { Deform: not null } baked ? new PosedReach(baked) : null;
        var need = NeedOf(mesh, streamed);
        var vertexCount = need[CounterVertices];
        ValidateVertexStreams(mesh.Normals, mesh.OutlineNormals, mesh.Attributes, mesh.Uv1, vertexCount, "");
        if (mesh.ClusterLod is not null && mesh.ClusterLod.Length != 12 * need[CounterClusters])
        {
            throw new ArgumentOutOfRangeException(
                nameof(mesh),
                $"clusterLod holds {mesh.ClusterLod.Length / 12} clusters, but clusters holds {need[CounterClusters]}.");
        }

        var (at, reusedStaticVertices) = Take(need);

        var clusterWordCount = mesh.Clusters.Length;
        var lodWordCount = 12 * need[CounterClusters];
        var pageWordCount = streamed ? 4 * need[CounterPages] : 0;
        var rentedClusters = clusterWordCount > 0 ? ArrayPool<uint>.Shared.Rent(clusterWordCount) : null;
        uint[]? rentedLod = null;
        uint[]? rentedPages = null;
        try
        {
            var clustersSpan = rentedClusters is not null ? rentedClusters.AsSpan(0, clusterWordCount) : Span<uint>.Empty;
            mesh.Clusters.AsSpan().CopyTo(clustersSpan);
            for (var c = 0; c < need[CounterClusters]; c++)
            {
                if (streamed && mesh.ClusterLod is not null && (mesh.ClusterLod[12 * c + 11] & 0xffffu) != 0u)
                    continue;
                clustersSpan[4 * c] += (uint)at[CounterSlots];
                clustersSpan[4 * c + 1] += (uint)(4 * at[CounterTriangleWords]);
            }

            ReadOnlySpan<uint> clusterLodSpan;
            if (mesh.ClusterLod is not null)
            {
                clusterLodSpan = mesh.ClusterLod.AsSpan();
            }
            else if (lodWordCount == 0)
            {
                clusterLodSpan = ReadOnlySpan<uint>.Empty;
            }
            else
            {
                rentedLod = ArrayPool<uint>.Shared.Rent(lodWordCount);
                var lodSpan = rentedLod.AsSpan(0, lodWordCount);
                var lodF32 = MemoryMarshal.Cast<uint, float>(lodSpan);
                for (var c = 0; c < need[CounterClusters]; c++)
                {
                    var b = 8 * c;
                    var o = 12 * c;
                    var cx = mesh.ClusterBounds[b];
                    var cy = mesh.ClusterBounds[b + 1];
                    var cz = mesh.ClusterBounds[b + 2];
                    var r = mesh.ClusterBounds[b + 3];
                    lodF32[o] = cx;
                    lodF32[o + 1] = cy;
                    lodF32[o + 2] = cz;
                    lodF32[o + 3] = r;
                    lodF32[o + 4] = cx;
                    lodF32[o + 5] = cy;
                    lodF32[o + 6] = cz;
                    lodF32[o + 7] = r;
                    lodF32[o + 8] = 0f;
                    lodF32[o + 9] = -1f;
                    lodSpan[o + 10] = 0x300u;
                    lodSpan[o + 11] = 0u;
                }
                clusterLodSpan = lodSpan;
            }

            WriteGeometryStreams(
                at[CounterVertices],
                at[CounterStaticVertices],
                at[CounterSlots],
                at[CounterTriangleWords],
                vertexCount,
                need[CounterTriangleWords],
                reusedStaticVertices,
                mesh.Positions,
                mesh.Normals,
                mesh.OutlineNormals,
                mesh.Attributes,
                mesh.Uv1,
                mesh.ClusterVertices,
                mesh.ClusterTriangles);
            WriteStream(4, 4 * at[CounterClusters], clusterWordCount, MemoryMarshal.AsBytes(clustersSpan));
            WriteStream(5, 8 * at[CounterClusters], mesh.ClusterBounds.Length, MemoryMarshal.AsBytes(mesh.ClusterBounds.AsSpan()));
            if (mesh.Deform is not null && need[CounterDeformWords] > 0)
                WriteStream(8, at[CounterDeformWords], need[CounterDeformWords], MemoryMarshal.AsBytes(mesh.Deform.AsSpan()));
            WriteStream(10, 12 * at[CounterClusters], clusterLodSpan.Length, MemoryMarshal.AsBytes(clusterLodSpan));
            if (pageWordCount > 0)
            {
                rentedPages = ArrayPool<uint>.Shared.Rent(pageWordCount);
                var pageSpan = rentedPages.AsSpan(0, pageWordCount);
                pageSpan.Clear();
                pageSpan[0] = (uint)at[CounterVertices];
                pageSpan[1] = (uint)at[CounterStaticVertices];
                pageSpan[2] = PageFlagResident | PageFlagPinned;
                pageSpan[3] = 0u;
                WriteStream(11, 4 * at[CounterPages], pageWordCount, MemoryMarshal.AsBytes(pageSpan));
            }
        }
        finally
        {
            if (rentedClusters is not null) ArrayPool<uint>.Shared.Return(rentedClusters);
            if (rentedLod is not null) ArrayPool<uint>.Shared.Return(rentedLod);
            if (rentedPages is not null) ArrayPool<uint>.Shared.Return(rentedPages);
        }

        var b0 = mesh.Bounds;
        var cxB = (b0[0] + b0[3]) * 0.5f;
        var cyB = (b0[1] + b0[4]) * 0.5f;
        var czB = (b0[2] + b0[5]) * 0.5f;
        var dxB = b0[3] - b0[0];
        var dyB = b0[4] - b0[1];
        var dzB = b0[5] - b0[2];
        var rB = MathF.Sqrt(dxB * dxB + dyB * dyB + dzB * dzB) * 0.5f;

        var sections = new GeometryMeshSection[mesh.Sections.Count];
        for (var i = 0; i < mesh.Sections.Count; i++)
        {
            var s = mesh.Sections[i];
            sections[i] = new GeometryMeshSection(
                s.FirstCluster + at[CounterClusters],
                s.ClusterCount,
                s.LeafClusterCount ?? s.ClusterCount);
        }

        var resident = new GeometryMesh
        {
            VertexBase = at[CounterVertices],
            StaticVertexBase = at[CounterStaticVertices],
            VertexCount = vertexCount,
            Deform = mesh.Deform is not null ? at[CounterDeformWords] : null,
            Posed = posed,
            Aabb = [b0[0], b0[1], b0[2], b0[3], b0[4], b0[5]],
            Bounds = [cxB, cyB, czB, rB],
            Sections = sections,
            FirstCluster = streamed ? at[CounterClusters] : null,
            PageBase = streamed ? at[CounterPages] : null,
            PageCount = streamed ? need[CounterPages] : null,
            Streaming = streamed ? mesh.Streaming : null,
        };
        _ranges.Add(resident, new AllocationRecord(at, need));
        NoteChange(resident);
        return resident;
    }

    /// <summary>Those who are told which meshes are new, or got or lost pages.</summary>
    internal List<ChangedPlaces> Watching { get; } = [];

    private void NoteChange(GeometryMesh mesh)
    {
        foreach (var changed in Watching)
        {
            foreach (var section in mesh.Sections) changed.Sections.Add((uint)section.FirstCluster);
        }
    }

    public GeometryPageAllocation MountPage(GeometryMesh mesh, int localPage, BakedMeshPage page)
    {
        if (mesh.PageBase is not int pageBase || mesh.PageCount is not int pageCount ||
            mesh.FirstCluster is not int firstCluster || mesh.Streaming is null)
        {
            throw new ArgumentOutOfRangeException(nameof(mesh), "Cannot mount a page on a non-streamed GeometryMesh.");
        }
        if (localPage < 1 || localPage >= pageCount)
            throw new ArgumentOutOfRangeException(nameof(localPage), $"Streaming page {localPage} is out of range [1, {pageCount - 1}].");

        var meta = mesh.Streaming.Pages[localPage];
        var need = PageNeedOf(page);
        var vertexCount = need[CounterVertices];
        if (page.ClusterOffsets.Length != 4 * meta.ClusterCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(page),
                $"Page {localPage} clusterOffsets hold {page.ClusterOffsets.Length / 4} clusters, expected {meta.ClusterCount}.");
        }
        ValidateVertexStreams(page.Normals, page.OutlineNormals, page.Attributes, page.Uv1, vertexCount, $"Page {localPage} ");

        var (at, reusedStaticVertices) = Take(need);
        var relocLen = page.ClusterOffsets.Length;
        var rentedReloc = relocLen > 0 ? ArrayPool<uint>.Shared.Rent(relocLen) : null;
        try
        {
            var relocated = rentedReloc is not null ? rentedReloc.AsSpan(0, relocLen) : Span<uint>.Empty;
            page.ClusterOffsets.AsSpan().CopyTo(relocated);
            for (var i = 0; i < relocated.Length; i += 4)
            {
                relocated[i] += (uint)at[CounterSlots];
                relocated[i + 1] += (uint)(4 * at[CounterTriangleWords]);
            }

            WriteGeometryStreams(
                at[CounterVertices],
                at[CounterStaticVertices],
                at[CounterSlots],
                at[CounterTriangleWords],
                vertexCount,
                need[CounterTriangleWords],
                reusedStaticVertices,
                page.Positions,
                page.Normals,
                page.OutlineNormals,
                page.Attributes,
                page.Uv1,
                page.ClusterVertices,
                page.ClusterTriangles);
            WriteStream(4, 4 * (firstCluster + meta.ClusterOffset), relocLen, MemoryMarshal.AsBytes(relocated));
            Span<uint> descriptor = [(uint)at[CounterVertices], (uint)at[CounterStaticVertices], PageFlagResident, 0u];
            WriteStream(11, 4 * (pageBase + localPage), 4, MemoryMarshal.AsBytes(descriptor));
            NoteChange(mesh);
        }
        finally
        {
            if (rentedReloc is not null) ArrayPool<uint>.Shared.Return(rentedReloc);
        }

        var bytes = 4 * (11 * need[CounterVertices] + 5 * need[CounterStaticVertices] + need[CounterSlots] + need[CounterTriangleWords]);
        return new GeometryPageAllocation(
            at[CounterVertices],
            at[CounterStaticVertices],
            at[CounterSlots],
            at[CounterTriangleWords],
            vertexCount,
            need[CounterSlots],
            need[CounterTriangleWords],
            bytes);
    }

    public void UnmountPage(GeometryMesh mesh, int localPage)
    {
        if (mesh.PageBase is not int pageBase || mesh.PageCount is not int pageCount) return;
        if (localPage < 1 || localPage >= pageCount)
            throw new ArgumentOutOfRangeException(nameof(localPage), $"Cannot unmount streaming page {localPage}.");
        Span<uint> cleared = [0u, 0u, 0u, 0u];
        WriteStream(11, 4 * (pageBase + localPage), 4, MemoryMarshal.AsBytes(cleared));
        NoteChange(mesh);
    }

    public void ReleasePage(GeometryPageAllocation alloc)
    {
        if (_batchDepth > 0) Flush();
        _space[CounterVertices].Free(alloc.Vertices, alloc.VertexCount);
        _space[CounterStaticVertices].Free(alloc.StaticVertices, alloc.VertexCount);
        _space[CounterSlots].Free(alloc.Slots, alloc.SlotCount);
        _space[CounterTriangleWords].Free(alloc.TriangleWords, alloc.TriangleWordCount);
    }

    public void Release(GeometryMesh mesh) => ReleaseObject(mesh);

    public void Release(GeometryRegion region)
    {
        _regions.Remove(region);
        ReleaseObject(region);
    }

    private void ReleaseObject(object handle)
    {
        if (!_ranges.TryGetValue(handle, out var record)) return;
        if (_batchDepth > 0) Flush();
        _ranges.Remove(handle);
        for (var c = 0; c < CounterCount; c++)
            _space[c].Free(record.At[c], record.Need[c]);
    }

    private static void ValidateVertexStreams(
        float[] normals,
        uint[]? outlineNormals,
        uint[] attributes,
        float[]? uv1,
        int vertexCount,
        string prefix)
    {
        if (normals.Length != 7 * vertexCount)
            throw new ArgumentOutOfRangeException(nameof(normals), $"{prefix}normals hold {normals.Length / 7} vertices, but positions hold {vertexCount}.");
        if (outlineNormals is not null && outlineNormals.Length != vertexCount)
            throw new ArgumentOutOfRangeException(nameof(outlineNormals), $"{prefix}outlineNormals hold {outlineNormals.Length} vertices, but positions hold {vertexCount}.");
        if (attributes.Length != 3 * vertexCount)
            throw new ArgumentOutOfRangeException(nameof(attributes), $"{prefix}attributes hold {attributes.Length / 3} vertices, but positions hold {vertexCount}.");
        if (uv1 is not null && uv1.Length != 2 * vertexCount)
            throw new ArgumentOutOfRangeException(nameof(uv1), $"{prefix}uv1 hold {uv1.Length / 2} vertices, but positions hold {vertexCount}.");
    }

    private void WriteGeometryStreams(
        int atVertices,
        int atStaticVertices,
        int atSlots,
        int atTriangleWords,
        int vertexCount,
        int triangleWordCount,
        bool reusedStaticVertices,
        float[] positions,
        float[] normals,
        uint[]? outlineNormals,
        uint[] attributes,
        float[]? uv1,
        uint[] clusterVertices,
        byte[] clusterTriangles)
    {
        var triBytes = 4 * triangleWordCount;
        byte[]? rentedTriangles = null;
        try
        {
            ReadOnlySpan<byte> triangles;
            if (clusterTriangles.Length == triBytes)
            {
                triangles = clusterTriangles;
            }
            else
            {
                rentedTriangles = ArrayPool<byte>.Shared.Rent(triBytes);
                var triSpan = rentedTriangles.AsSpan(0, triBytes);
                clusterTriangles.AsSpan().CopyTo(triSpan);
                triSpan[clusterTriangles.Length..].Clear();
                triangles = triSpan;
            }

            WriteStream(0, 3 * atVertices, 3 * vertexCount, MemoryMarshal.AsBytes(positions.AsSpan()));
            WriteStream(1, 7 * atVertices, 7 * vertexCount, MemoryMarshal.AsBytes(normals.AsSpan()));
            if (outlineNormals is not null)
                WriteStream(2, atVertices, vertexCount, MemoryMarshal.AsBytes(outlineNormals.AsSpan()));
            else
                FillStream(2, atVertices, vertexCount, Octahedral.NoOutlineNormal);
            WriteStream(3, 3 * atStaticVertices, 3 * vertexCount, MemoryMarshal.AsBytes(attributes.AsSpan()));
            WriteStream(6, atSlots, clusterVertices.Length, MemoryMarshal.AsBytes(clusterVertices.AsSpan()));
            WriteStream(7, atTriangleWords, triangleWordCount, triangles);
            if (uv1 is not null)
                WriteStream(9, 2 * atStaticVertices, 2 * vertexCount, MemoryMarshal.AsBytes(uv1.AsSpan()));
            else if (reusedStaticVertices)
                FillStream(9, 2 * atStaticVertices, 2 * vertexCount, 0u);
        }
        finally
        {
            if (rentedTriangles is not null) ArrayPool<byte>.Shared.Return(rentedTriangles);
        }
    }

    private void WriteStream(int stream, int offsetWords, int words, ReadOnlySpan<byte> data)
    {
        if (words == 0) return;
        if (_batchDepth > 0)
        {
            var rented = ArrayPool<byte>.Shared.Rent(data.Length);
            data.CopyTo(rented);
            _pending[stream].Add(new PendingWrite(offsetWords, words, rented, 0u));
            return;
        }
        var byteOffset = 4UL * (_bases[stream] + (ulong)offsetWords);
        _session.Device.Queue.WriteBuffer(_storage.Buffer, byteOffset, data);
    }

    private void FillStream(int stream, int offsetWords, int words, uint value)
    {
        if (words == 0) return;
        if (_batchDepth > 0)
        {
            _pending[stream].Add(new PendingWrite(offsetWords, words, null, value));
            return;
        }
        if (_scratchU32.Length < words) _scratchU32 = new uint[words];
        var slice = _scratchU32.AsSpan(0, words);
        slice.Fill(value);
        var byteOffset = 4UL * (_bases[stream] + (ulong)offsetWords);
        _session.Device.Queue.WriteBuffer(_storage.Buffer, byteOffset, MemoryMarshal.AsBytes(slice));
    }

    private void Flush()
    {
        var queue = _session.Device.Queue;
        uint[]? staging = null;
        try
        {
            for (var s = 0; s < _pending.Length; s++)
            {
                var list = _pending[s];
                if (list.Count == 0) continue;
                try
                {
                    var sorted = true;
                    for (var i = 1; i < list.Count; i++)
                    {
                        if (list[i].OffsetWords < list[i - 1].OffsetWords)
                        {
                            sorted = false;
                            break;
                        }
                    }
                    if (!sorted) list.Sort((a, b) => a.OffsetWords.CompareTo(b.OffsetWords));
                    var baseWord = _bases[s];
                    for (var i = 0; i < list.Count;)
                    {
                        var first = list[i];
                        var runStart = first.OffsetWords;
                        var runEnd = runStart + first.Words;
                        var j = i + 1;
                        while (j < list.Count && list[j].OffsetWords == runEnd)
                        {
                            runEnd += list[j].Words;
                            j++;
                        }
                        if (j == i + 1 && first.Data is not null)
                        {
                            queue.WriteBuffer(
                                _storage.Buffer,
                                4UL * (baseWord + (ulong)runStart),
                                first.Data.AsSpan(0, first.Words * 4));
                        }
                        else
                        {
                            var totalWords = runEnd - runStart;
                            if (staging is null || staging.Length < totalWords)
                            {
                                if (staging is not null) ArrayPool<uint>.Shared.Return(staging);
                                staging = ArrayPool<uint>.Shared.Rent(totalWords);
                            }
                            var stagingBytes = MemoryMarshal.AsBytes(staging.AsSpan(0, totalWords));
                            for (var k = i; k < j; k++)
                            {
                                var w = list[k];
                                var rel = w.OffsetWords - runStart;
                                if (w.Data is not null)
                                    w.Data.AsSpan(0, w.Words * 4).CopyTo(stagingBytes.Slice(4 * rel));
                                else
                                    staging.AsSpan(rel, w.Words).Fill(w.Fill);
                            }
                            queue.WriteBuffer(
                                _storage.Buffer,
                                4UL * (baseWord + (ulong)runStart),
                                stagingBytes);
                        }
                        i = j;
                    }
                }
                finally
                {
                    for (var k = 0; k < list.Count; k++)
                    {
                        if (list[k].Data is { } rented)
                            ArrayPool<byte>.Shared.Return(rented);
                    }
                    list.Clear();
                }
            }
        }
        finally
        {
            if (staging is not null) ArrayPool<uint>.Shared.Return(staging);
        }
    }

    private int[] Top(int[] need)
    {
        var top = new int[CounterCount];
        for (var c = 0; c < CounterCount; c++)
            top[c] = _space[c].End + (_space[c].Fit(need[c]) is null ? need[c] : 0);
        return top;
    }

    private string? Refusal(int[] capacity)
    {
        Span<ulong> sizes = [4UL * WordsFor(capacity)];
        return GrowableBuffer.StorageRefusal(_session, "The Geometry Pool", sizes, _budget);
    }

    private bool RoomFor(int[] top) => !IsShort(top) || Refusal(top) is null;

    private bool IsShort(int[] top)
    {
        for (var c = 0; c < CounterCount; c++)
        {
            if (top[c] > _capacity[c]) return true;
        }
        return false;
    }

    private void GrowFor(int[] top)
    {
        if (!IsShort(top)) return;
        var next = _capacity.ToArray();
        for (var c = 0; c < CounterCount; c++)
        {
            if (top[c] > next[c]) next[c] = (int)Math.Min(int.MaxValue, Math.Max(2L * next[c], top[c]));
        }
        Grow(Refusal(next) is null ? next : ShareOfTheRest(top));
    }

    // Close to the limit each stream gets its share of all that is left. To grow by just what is needed would move the whole pool for every page.
    private int[] ShareOfTheRest(int[] top)
    {
        if (Refusal(top) is { } reason) throw new ArgumentOutOfRangeException(nameof(top), reason);
        var fits = top;
        var (least, most) = (1.0, 2.0);
        for (var i = 0; i < 16; i++)
        {
            var times = 0.5 * (least + most);
            var larger = Array.ConvertAll(top, count => (int)Math.Min(int.MaxValue, count * times));
            if (Refusal(larger) is null) (least, fits) = (times, larger);
            else most = times;
        }
        return fits;
    }

    private (int[] At, bool ReusedStaticVertices) Take(int[] need)
    {
        GrowFor(Top(need));
        var unused = _space[CounterStaticVertices].End;
        var at = new int[CounterCount];
        for (var c = 0; c < CounterCount; c++) at[c] = _space[c].Allocate(need[c]);
        return (at, at[CounterStaticVertices] < unused);
    }

    private void Grow(int[] capacity)
    {
        if (_batchDepth > 0) Flush();
        var oldBases = _bases;
        var bases = new uint[StreamSpecs.Length];
        uint words = HeaderWords;
        for (var i = 0; i < StreamSpecs.Length; i++)
        {
            bases[i] = words;
            words = checked(words + (uint)(StreamSpecs[i].Words * capacity[StreamSpecs[i].Counter]));
        }
        var buffer = _storage.Grow(4UL * words, (encoder, from, to) =>
        {
            for (var i = 0; i < StreamSpecs.Length; i++)
            {
                var spec = StreamSpecs[i];
                var bytes = 4UL * (ulong)spec.Words * (ulong)_space[spec.Counter].End;
                if (bytes == 0) continue;
                encoder.CopyBufferToBuffer(from, 4UL * oldBases[i], to, 4UL * bases[i], bytes);
            }
        });
        _session.Device.Queue.WriteBuffer(buffer, 0, MemoryMarshal.AsBytes(bases.AsSpan()));
        _bases = bases;
        _capacity = capacity;
    }

    public void Dispose()
    {
        for (var s = 0; s < _pending.Length; s++)
        {
            var list = _pending[s];
            for (var k = 0; k < list.Count; k++)
            {
                if (list[k].Data is { } rented)
                    ArrayPool<byte>.Shared.Return(rented);
            }
            list.Clear();
        }
        _storage.Dispose();
    }
}
