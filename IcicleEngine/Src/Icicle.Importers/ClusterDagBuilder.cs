using System.Buffers;
using Icicle.Render.Pools;

namespace Icicle.Importers;

/// <summary>One material section's triangle list referencing shared mesh vertex streams.</summary>
public sealed record MeshSourceSection(string Material, uint[] Indices);

/// <summary>
/// Input geometry for cluster DAG and mesh baking. <paramref name="Normals"/> (3 floats per vertex) and
/// <paramref name="Colors"/> (RGBA8, red in the low byte) steer simplification away from collapses that bend shading.
/// Vertices must already be welded: a collapse never moves a corner onto a vertex it shares no triangle with, so a
/// mesh with a vertex per corner gets no coarser LODs.
/// </summary>
public sealed record MeshSource(
    float[] Positions,
    IReadOnlyList<MeshSourceSection> Sections,
    float[]? Uvs = null,
    float[]? Normals = null,
    uint[]? Colors = null);

/// <summary>Streaming partition controls for <see cref="ClusterDagBuilder.Build"/>.</summary>
public sealed record ClusterDagOptions(
    bool Streaming = false,
    int PageClusterTarget = ClusterDagBuilder.DefaultPageClusterTarget,
    int RootPageClusterLimit = ClusterDagBuilder.DefaultRootPageClusterLimit);

/// <summary>Baked cluster range belonging to one section.</summary>
public sealed record DagSection(string Material, int FirstCluster, int ClusterCount, int LeafClusterCount);

/// <summary>One coarse-to-fine, group-atomic streaming geometry page.</summary>
public sealed record ClusterDagPage(
    int Section,
    int ClusterOffset,
    int ClusterCount,
    int[] Deps,
    uint[] SourceVertices,
    uint[] ClusterVertices,
    byte[] ClusterTriangles,
    uint[] ClusterOffsets);

/// <summary>Multi-level cluster DAG buffers produced by <see cref="ClusterDagBuilder.Build"/>.</summary>
public sealed record ClusterDagResult(
    IReadOnlyList<DagSection> Sections,
    uint[] Clusters,
    float[] ClusterBounds,
    uint[] ClusterLod,
    uint[] ClusterVertices,
    byte[] ClusterTriangles,
    IReadOnlyList<ClusterDagPage>? Pages = null);

/// <summary>Options for <see cref="ClusterDagBuilder.BakeMesh"/>. <c>SdfResolution == null</c> selects auto; <c>0</c> disables SDF baking.</summary>
public sealed record MeshBakeOptions(
    bool Streaming = false,
    int PageClusterTarget = ClusterDagBuilder.DefaultPageClusterTarget,
    int RootPageClusterLimit = ClusterDagBuilder.DefaultRootPageClusterLimit,
    bool OutlineNormals = false,
    int? SdfResolution = null);

/// <summary>Cluster DAG plus AABB bounds, optional outline normals, and optional per-section SDFs.</summary>
public sealed record ClusteredMesh(
    float[] Bounds,
    IReadOnlyList<DagSection> Sections,
    uint[] Clusters,
    float[] ClusterBounds,
    uint[] ClusterLod,
    uint[] ClusterVertices,
    byte[] ClusterTriangles,
    uint[]? OutlineNormals = null,
    IReadOnlyList<BakedMeshSdf?>? Sdfs = null,
    IReadOnlyList<ClusterDagPage>? Pages = null);

/// <summary>
/// Deterministically builds multi-level seamless cluster DAGs, locks inter-group and cross-section
/// boundaries during simplification, and partitions large static meshes into coarse-to-fine
/// group-atomic <see cref="ClusterDagPage"/> streams.
/// </summary>
public static class ClusterDagBuilder
{
    /// <summary>Words per cluster in <c>clusterLod</c>: lodSphere(4f), parentSphere(4f), lodError(f), parentError(f), packedMeta(u32), packedPages(u32).</summary>
    public const int ClusterLodWords = 12;

    public const uint ClusterLodIsLeaf = 0x100u;
    public const uint ClusterLodIsRoot = 0x200u;

    /// <summary>Sentinel child page index for leaf clusters without finer children.</summary>
    public const int PageChildNone = 0xffff;

    public const int DefaultPageClusterTarget = 32;
    public const int DefaultRootPageClusterLimit = 32;

    public const int MaxClusterVertices = 128;
    public const int MinClusterTriangles = 64;
    public const int MaxClusterTriangles = 128;

    private const float ConeWeight = 0.25f;
    private const float SplitFactor = 2.0f;
    private const int TargetGroupSize = 4;
    private const double SimplifyRatio = 0.5;
    private const double StallRatio = 0.85;
    private const int MaxLevels = 12;

    private readonly record struct Sphere(float X, float Y, float Z, float R);

    private sealed class DagCluster
    {
        public required uint[] Vertices { get; init; }
        public required byte[] Triangles { get; init; }
        public required Sphere CullSphere { get; init; }
        public required (float X, float Y, float Z, float Cutoff) Cone { get; init; }
        public Sphere LodSphere;
        public Sphere ParentSphere;
        public float LodError;
        public float ParentError = -1f;
        public required int LodLevel { get; init; }
        public required bool IsLeaf { get; init; }
        public bool IsRoot = true;
        public required int GroupId { get; set; }
        public required int CreatedGroupId { get; set; }
        public int ParentGroupId;
        public int LocalPageId;
        public int ChildPageId = PageChildNone;
    }

    private sealed class DagVertices(float[] positions, uint[] posRemap, byte[] crossSectionPos, float[] attributes, float[] attributeWeights)
    {
        public readonly float[] Positions = positions;
        public readonly float[] Attributes = attributes;
        public readonly float[] AttributeWeights = attributeWeights;
        public readonly uint[] PosRemap = posRemap;
        public readonly byte[] CrossSectionPos = crossSectionPos;
        public readonly int[] PosGroupCount = new int[posRemap.Length];
        public readonly int[] PosLastGroup = new int[posRemap.Length];
        public readonly uint[] LocalOf = new uint[posRemap.Length];
        public int GroupsCounted;
    }

    private sealed class RawPage(int section, List<DagCluster> clusters)
    {
        public readonly int Section = section;
        public readonly List<DagCluster> Clusters = clusters;
        public int ClusterOffset;
        public int[] Deps = [];
    }

    private readonly record struct BuiltSection(string Material, List<DagCluster> Clusters, int LeafClusterCount);

    public static ClusterDagResult Build(MeshSource source, ClusterDagOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Positions.Length % 3 != 0)
            throw new ArgumentException("positions length must be a multiple of 3.", nameof(source));

        options ??= new ClusterDagOptions();
        int vertexCount = source.Positions.Length / 3;
        uint[] posRemap = vertexCount > 0
            ? MeshOptimizer.GeneratePositionRemap(source.Positions, vertexCount)
            : [];

        byte[] crossSectionPos = new byte[vertexCount];
        if (source.Sections.Count > 1)
        {
            int[] firstSection = new int[vertexCount];
            for (int si = 0; si < source.Sections.Count; si++)
            {
                uint[] indices = source.Sections[si].Indices;
                int mark = si + 1;
                for (int i = 0; i < indices.Length; i++)
                {
                    uint pid = posRemap[indices[i]];
                    int prev = firstSection[pid];
                    if (prev == 0) firstSection[pid] = mark;
                    else if (prev != mark) crossSectionPos[pid] = 1;
                }
            }
        }

        var (attributes, attributeWeights) = SimplifyAttributes(source, vertexCount);
        var mesh = new DagVertices(source.Positions, posRemap, crossSectionPos, attributes, attributeWeights);
        var built = new BuiltSection[source.Sections.Count];
        int totalClusters = 0;
        int totalVertices = 0;
        int totalTriangles = 0;

        for (int si = 0; si < source.Sections.Count; si++)
        {
            var section = source.Sections[si];
            var (clusters, leafCount) = BuildSectionDag(section, mesh);
            built[si] = new BuiltSection(section.Material, clusters, leafCount);
            totalClusters += clusters.Count;
            foreach (var c in clusters)
            {
                totalVertices += c.Vertices.Length;
                totalTriangles += c.Triangles.Length;
            }
        }

        int pageTarget = Math.Max(1, options.PageClusterTarget);
        if (options.Streaming && totalClusters > options.RootPageClusterLimit)
        {
            var streamed = BuildStreamedResult(built, totalClusters, pageTarget);
            if (streamed is not null)
                return streamed;
        }

        uint[] outClusters = new uint[totalClusters * 4];
        float[] outBounds = new float[totalClusters * 8];
        uint[] outLod = new uint[totalClusters * ClusterLodWords];
        uint[] clusterVertices = new uint[totalVertices];
        byte[] clusterTriangles = new byte[totalTriangles];
        var sections = new DagSection[built.Length];

        int cIdx = 0;
        int vOff = 0;
        int tOff = 0;
        for (int si = 0; si < built.Length; si++)
        {
            var part = built[si];
            sections[si] = new DagSection(part.Material, cIdx, part.Clusters.Count, part.LeafClusterCount);
            foreach (var c in part.Clusters)
            {
                WriteClusterMetadata(outClusters, outBounds, outLod, c, cIdx, (uint)vOff, (uint)tOff, 0u);
                c.Vertices.CopyTo(clusterVertices, vOff);
                c.Triangles.CopyTo(clusterTriangles, tOff);
                vOff += c.Vertices.Length;
                tOff += c.Triangles.Length;
                cIdx++;
            }
        }

        return new ClusterDagResult(sections, outClusters, outBounds, outLod, clusterVertices, clusterTriangles);
    }

    public static ClusteredMesh BakeMesh(MeshSource source, MeshBakeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Positions.Length % 3 != 0)
            throw new ArgumentException("positions length must be a multiple of 3.", nameof(source));

        options ??= new MeshBakeOptions();
        int vertexCount = source.Positions.Length / 3;
        foreach (var s in source.Sections)
        {
            foreach (uint idx in s.Indices)
            {
                if (idx >= (uint)vertexCount)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(source),
                        $"Section \"{s.Material}\" indexes vertex {idx} but the Mesh has {vertexCount} vertices.");
                }
            }
        }

        var dag = Build(source, new ClusterDagOptions(options.Streaming, options.PageClusterTarget, options.RootPageClusterLimit));

        float[] bounds = vertexCount > 0
            ? [float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity,
               float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity]
            : new float[6];
        for (int i = 0; i < source.Positions.Length; i += 3)
        {
            float x = source.Positions[i];
            float y = source.Positions[i + 1];
            float z = source.Positions[i + 2];
            if (x < bounds[0]) bounds[0] = x;
            if (y < bounds[1]) bounds[1] = y;
            if (z < bounds[2]) bounds[2] = z;
            if (x > bounds[3]) bounds[3] = x;
            if (y > bounds[4]) bounds[4] = y;
            if (z > bounds[5]) bounds[5] = z;
        }

        BakedMeshSdf?[]? sdfs = null;
        if (options.SdfResolution != 0)
        {
            int res = options.SdfResolution is int r ? Math.Clamp(r, 1, 64) : 0;
            ReadOnlySpan<float> uvSpan = source.Uvs is not null ? source.Uvs : [];
            sdfs = new BakedMeshSdf?[source.Sections.Count];
            for (int si = 0; si < source.Sections.Count; si++)
            {
                uint[] idx = source.Sections[si].Indices;
                if (idx.Length < 3) continue;
                var baked = MeshSdfBaker.Bake(source.Positions, idx, uvSpan, res);
                if (baked is null) continue;
                sdfs[si] = new BakedMeshSdf
                {
                    Min = [(float)baked.MinX, (float)baked.MinY, (float)baked.MinZ],
                    Max = [(float)baked.MaxX, (float)baked.MaxY, (float)baked.MaxZ],
                    Dims = [baked.SizeX, baked.SizeY, baked.SizeZ],
                    MaxDist = (float)baked.MaxDistance,
                    Flags = baked.Flags,
                    Voxels = baked.Voxels,
                };
            }
        }

        uint[]? outlineNormals = null;
        if (options.OutlineNormals)
        {
            var lists = new uint[source.Sections.Count][];
            for (int si = 0; si < source.Sections.Count; si++)
                lists[si] = source.Sections[si].Indices;
            outlineNormals = OutlineNormals.Bake(source.Positions, lists);
        }

        return new ClusteredMesh(
            bounds,
            dag.Sections,
            dag.Clusters,
            dag.ClusterBounds,
            dag.ClusterLod,
            dag.ClusterVertices,
            dag.ClusterTriangles,
            outlineNormals,
            sdfs,
            dag.Pages);
    }

    /// <summary>
    /// Splits a full-vertex <see cref="BakedMesh"/> and its <see cref="ClusterDagPage"/> list into
    /// a root-only <see cref="BakedMesh"/> carrying Page 0 geometry plus encoded binary page chunks
    /// (<c>&lt;chunkPrefix&gt;/page-&lt;p&gt;.bin</c>) for Pages <c>1..N-1</c>.
    /// </summary>
    public static (BakedMesh Mesh, Dictionary<string, byte[]> PageChunks) BuildStreamedBakedMesh(
        BakedMesh full,
        IReadOnlyList<ClusterDagPage> pages,
        string chunkPrefix)
    {
        ArgumentNullException.ThrowIfNull(full);
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count == 0)
            throw new ArgumentException("pages must contain at least Page 0.", nameof(pages));

        var rootPage = pages[0];
        var meta = new BakedMeshPageMeta[pages.Count];
        meta[0] = new BakedMeshPageMeta
        {
            Section = rootPage.Section,
            ClusterOffset = rootPage.ClusterOffset,
            ClusterCount = rootPage.ClusterCount,
            VertexCount = rootPage.SourceVertices.Length,
            Deps = rootPage.Deps,
            ChunkId = "",
        };

        var chunks = new Dictionary<string, byte[]>(Math.Max(0, pages.Count - 1), StringComparer.Ordinal);
        for (int p = 1; p < pages.Count; p++)
        {
            var pg = pages[p];
            string chunkId = $"{chunkPrefix}/page-{p}.bin";
            var payload = new BakedMeshPage
            {
                Positions = SliceStride(full.Positions, pg.SourceVertices, 3),
                Normals = SliceStride(full.Normals, pg.SourceVertices, 7),
                OutlineNormals = full.OutlineNormals is not null ? SliceStride(full.OutlineNormals, pg.SourceVertices, 1) : null,
                Attributes = SliceStride(full.Attributes, pg.SourceVertices, 3),
                Uv1 = full.Uv1 is not null ? SliceStride(full.Uv1, pg.SourceVertices, 2) : null,
                ClusterVertices = pg.ClusterVertices,
                ClusterTriangles = pg.ClusterTriangles,
                ClusterOffsets = pg.ClusterOffsets,
            };
            chunks[chunkId] = BakedMeshCodec.EncodePage(payload);
            meta[p] = new BakedMeshPageMeta
            {
                Section = pg.Section,
                ClusterOffset = pg.ClusterOffset,
                ClusterCount = pg.ClusterCount,
                VertexCount = pg.SourceVertices.Length,
                Deps = pg.Deps,
                ChunkId = chunkId,
            };
        }

        var rootMesh = full with
        {
            Positions = SliceStride(full.Positions, rootPage.SourceVertices, 3),
            Normals = SliceStride(full.Normals, rootPage.SourceVertices, 7),
            OutlineNormals = full.OutlineNormals is not null ? SliceStride(full.OutlineNormals, rootPage.SourceVertices, 1) : null,
            Attributes = SliceStride(full.Attributes, rootPage.SourceVertices, 3),
            Uv1 = full.Uv1 is not null ? SliceStride(full.Uv1, rootPage.SourceVertices, 2) : null,
            ClusterVertices = rootPage.ClusterVertices,
            ClusterTriangles = rootPage.ClusterTriangles,
            Streaming = new BakedMeshStreaming(meta),
        };
        return (rootMesh, chunks);
    }

    private static T[] SliceStride<T>(T[] src, uint[] vertices, int stride)
    {
        var dst = new T[vertices.Length * stride];
        for (int i = 0; i < vertices.Length; i++)
        {
            int from = (int)vertices[i] * stride;
            int to = i * stride;
            for (int k = 0; k < stride; k++)
                dst[to + k] = src[from + k];
        }
        return dst;
    }

    private static uint ExpandBits10(uint v)
    {
        uint x = v & 0x3ffu;
        x = (x | (x << 16)) & 0x030000ffu;
        x = (x | (x << 8)) & 0x0300f00fu;
        x = (x | (x << 4)) & 0x030c30c3u;
        x = (x | (x << 2)) & 0x09249249u;
        return x;
    }

    private static uint Morton30(double nx, double ny, double nz)
    {
        uint qx = (uint)Math.Clamp((int)Math.Floor(nx * 1023.0), 0, 1023);
        uint qy = (uint)Math.Clamp((int)Math.Floor(ny * 1023.0), 0, 1023);
        uint qz = (uint)Math.Clamp((int)Math.Floor(nz * 1023.0), 0, 1023);
        return (ExpandBits10(qx) << 2) | (ExpandBits10(qy) << 1) | ExpandBits10(qz);
    }

    private static double Hypot3(double dx, double dy, double dz) =>
        Math.Sqrt(dx * dx + dy * dy + dz * dz);

    private readonly record struct GroupSimplifyOutput(
        DagCluster[] Children,
        Sphere GroupSphere,
        float GroupError,
        List<DagCluster> Parents);

    // Normals at weight 0.5 and alpha-premultiplied colors at 1.0, the weights meshoptimizer's gltfpack simplifies with.
    private static (float[] Values, float[] Weights) SimplifyAttributes(MeshSource source, int vertexCount)
    {
        if (source.Normals is not null && source.Normals.Length != vertexCount * 3)
            throw new ArgumentException($"normals length ({source.Normals.Length}) is not {vertexCount * 3}.", nameof(source));
        if (source.Colors is not null && source.Colors.Length != vertexCount)
            throw new ArgumentException($"colors length ({source.Colors.Length}) is not {vertexCount}.", nameof(source));

        int count = (source.Normals is null ? 0 : 3) + (source.Colors is null ? 0 : 3);
        float[] weights = new float[count];
        float[] values = new float[vertexCount * count];
        int at = 0;
        if (source.Normals is { } normals)
        {
            weights.AsSpan(at, 3).Fill(0.5f);
            for (int v = 0; v < vertexCount; v++)
                normals.AsSpan(v * 3, 3).CopyTo(values.AsSpan(v * count + at, 3));
            at += 3;
        }
        if (source.Colors is { } colors)
        {
            weights.AsSpan(at, 3).Fill(1f);
            for (int v = 0; v < vertexCount; v++)
            {
                uint c = colors[v];
                float alpha = (c >> 24) / 255f;
                for (int k = 0; k < 3; k++)
                    values[v * count + at + k] = ((c >> (8 * k)) & 0xffu) / 255f * alpha;
            }
        }
        return (values, weights);
    }

    private static (uint[] Indices, float[] Positions, uint[] Vertices) CompactTriangles(
        ReadOnlySpan<uint> meshIndices,
        float[] meshPositions,
        uint[] localOf)
    {
        uint[] indices = new uint[meshIndices.Length];
        uint[] used = ArrayPool<uint>.Shared.Rent(meshIndices.Length);
        try
        {
            int count = 0;
            for (int i = 0; i < meshIndices.Length; i++)
            {
                uint v = meshIndices[i];
                if (localOf[v] == 0)
                {
                    used[count++] = v;
                    localOf[v] = (uint)count;
                }
                indices[i] = localOf[v] - 1u;
            }

            float[] positions = new float[count * 3];
            uint[] vertices = new uint[count];
            for (int i = 0; i < count; i++)
            {
                uint v = used[i];
                vertices[i] = v;
                localOf[v] = 0;
                int src = (int)v * 3;
                int dst = i * 3;
                positions[dst] = meshPositions[src];
                positions[dst + 1] = meshPositions[src + 1];
                positions[dst + 2] = meshPositions[src + 2];
            }
            return (indices, positions, vertices);
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(used);
        }
    }

    private static int GetSharedWeight(int[] offsets, int[] neighbors, int[] weights, int u, int v)
    {
        int start = offsets[u], end = offsets[u + 1];
        int idx = Array.BinarySearch(neighbors, start, end - start, v);
        return idx >= 0 ? weights[idx] : 0;
    }

    private static List<List<int>> PartitionClusters(List<DagCluster> frontier, uint[] posRemap)
    {
        int n = frontier.Count;
        if (n <= TargetGroupSize)
        {
            var single = new List<int>(n);
            for (int i = 0; i < n; i++) single.Add(i);
            return [single];
        }

        int corners = 0;
        for (int i = 0; i < n; i++) corners += frontier[i].Triangles.Length;
        int[] edges = ArrayPool<int>.Shared.Rent(corners * 2);
        int[] owners = ArrayPool<int>.Shared.Rent(corners);
        int[] adjOffsets = new int[n + 1];
        int[] adjNeighbors;
        int[] adjWeights;
        try
        {
            int edgeCount = 0;
            for (int fi = 0; fi < n; fi++)
            {
                uint[] verts = frontier[fi].Vertices;
                byte[] tris = frontier[fi].Triangles;
                for (int i = 0; i < tris.Length; i++)
                {
                    uint a = posRemap[verts[tris[i]]];
                    uint b = posRemap[verts[tris[i % 3 == 2 ? i - 2 : i + 1]]];
                    if (a == b) continue;
                    edges[edgeCount * 2] = (int)(a < b ? a : b);
                    edges[edgeCount * 2 + 1] = (int)(a < b ? b : a);
                    owners[edgeCount++] = fi;
                }
            }

            uint[] ids = ArrayPool<uint>.Shared.Rent(edgeCount);
            uint[] first = ArrayPool<uint>.Shared.Rent(edgeCount);
            int[]? last = null;
            int[] before = ArrayPool<int>.Shared.Rent(edgeCount);
            ulong[] pairs = ArrayPool<ulong>.Shared.Rent(Math.Max(16, edgeCount * 2));
            try
            {
                int uniqueEdges = RowIds.Compute(edges.AsSpan(0, edgeCount * 2), 2, ids.AsSpan(0, edgeCount), first.AsSpan(0, edgeCount));
                last = ArrayPool<int>.Shared.Rent(uniqueEdges);
                Array.Fill(last, -1, 0, uniqueEdges);
                int pairCount = 0;
                for (int e = 0; e < edgeCount; e++)
                {
                    int v = owners[e];
                    uint eid = ids[e];
                    int tail = last[eid];
                    if (tail >= 0 && owners[tail] == v) continue;
                    for (int o = tail; o >= 0; o = before[o])
                    {
                        int u = owners[o];
                        if (pairCount + 2 > pairs.Length)
                        {
                            ulong[] grown = ArrayPool<ulong>.Shared.Rent(pairs.Length * 2);
                            Array.Copy(pairs, grown, pairCount);
                            ArrayPool<ulong>.Shared.Return(pairs);
                            pairs = grown;
                        }
                        pairs[pairCount++] = ((ulong)(uint)v << 32) | (uint)u;
                        pairs[pairCount++] = ((ulong)(uint)u << 32) | (uint)v;
                    }
                    before[e] = tail;
                    last[eid] = e;
                }

                if (pairCount == 0)
                {
                    adjNeighbors = [];
                    adjWeights = [];
                }
                else
                {
                    Array.Sort(pairs, 0, pairCount);
                    int unique = 1;
                    for (int i = 1; i < pairCount; i++)
                    {
                        if (pairs[i] != pairs[i - 1])
                            unique++;
                    }
                    adjNeighbors = new int[unique];
                    adjWeights = new int[unique];
                    int wIdx = 0;
                    int cur = 0;
                    while (cur < pairCount)
                    {
                        ulong key = pairs[cur];
                        int end = cur + 1;
                        while (end < pairCount && pairs[end] == key)
                            end++;
                        int u = (int)(key >> 32);
                        int v = (int)key;
                        adjOffsets[u + 1]++;
                        adjNeighbors[wIdx] = v;
                        adjWeights[wIdx] = end - cur;
                        wIdx++;
                        cur = end;
                    }
                    for (int i = 0; i < n; i++)
                        adjOffsets[i + 1] += adjOffsets[i];
                }
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(ids);
                ArrayPool<uint>.Shared.Return(first);
                if (last is not null) ArrayPool<int>.Shared.Return(last);
                ArrayPool<int>.Shared.Return(before);
                ArrayPool<ulong>.Shared.Return(pairs);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(edges);
            ArrayPool<int>.Shared.Return(owners);
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            var s = frontier[i].CullSphere;
            if (s.X < minX) minX = s.X;
            if (s.Y < minY) minY = s.Y;
            if (s.Z < minZ) minZ = s.Z;
            if (s.X > maxX) maxX = s.X;
            if (s.Y > maxY) maxY = s.Y;
            if (s.Z > maxZ) maxZ = s.Z;
        }

        double extX = Math.Max(maxX - minX, 1e-6);
        double extY = Math.Max(maxY - minY, 1e-6);
        double extZ = Math.Max(maxZ - minZ, 1e-6);

        ulong[] mortonKeys = new ulong[n];
        for (int i = 0; i < n; i++)
        {
            var s = frontier[i].CullSphere;
            uint code = Morton30((s.X - minX) / extX, (s.Y - minY) / extY, (s.Z - minZ) / extZ);
            mortonKeys[i] = ((ulong)code << 32) | (uint)i;
        }
        Array.Sort(mortonKeys);

        int[] order = new int[n];
        int[] rank = new int[n];
        int[] prevAlive = new int[n];
        int[] nextAlive = new int[n];
        for (int i = 0; i < n; i++)
        {
            int idx = (int)mortonKeys[i];
            order[i] = idx;
            rank[idx] = i;
            prevAlive[i] = i - 1;
            nextAlive[i] = i + 1 < n ? i + 1 : -1;
        }

        bool[] assigned = new bool[n];
        int[] remainingDeg = new int[n];
        var seedQueue = new PriorityQueue<int, long>(n);
        for (int i = 0; i < n; i++)
        {
            int deg = adjOffsets[i + 1] - adjOffsets[i];
            remainingDeg[i] = deg;
            seedQueue.Enqueue(i, ((long)deg << 32) | (uint)rank[i]);
        }

        int[] candShared = new int[n];
        int[] candStamp = new int[n];
        var candList = new List<int>(16);
        int stamp = 0;
        var groups = new List<List<int>>((n + TargetGroupSize - 1) / TargetGroupSize);
        int remaining = n;
        int lastRank = 0;
        const int FallbackWindow = 64;

        void MarkAssigned(int idx)
        {
            assigned[idx] = true;
            remaining--;
            int r = rank[idx];
            int prev = prevAlive[r];
            int next = nextAlive[r];
            if (prev >= 0) nextAlive[prev] = next;
            if (next >= 0) prevAlive[next] = prev;
            lastRank = r;
            int aStart = adjOffsets[idx], aEnd = adjOffsets[idx + 1];
            for (int k = aStart; k < aEnd; k++)
            {
                int nb = adjNeighbors[k];
                if (assigned[nb]) continue;
                int nd = --remainingDeg[nb];
                seedQueue.Enqueue(nb, ((long)nd << 32) | (uint)rank[nb]);
            }
        }

        while (remaining > 0)
        {
            int seed;
            while (true)
            {
                seedQueue.TryDequeue(out int idx, out long prio);
                if (!assigned[idx] && (int)(prio >> 32) == remainingDeg[idx])
                {
                    seed = idx;
                    break;
                }
            }

            var group = new List<int>(TargetGroupSize) { seed };
            MarkAssigned(seed);

            var seedSphere = frontier[seed].CullSphere;
            double sumX = seedSphere.X, sumY = seedSphere.Y, sumZ = seedSphere.Z;

            while (group.Count < TargetGroupSize && remaining > 0)
            {
                double invCount = 1.0 / group.Count;
                double cx = sumX * invCount;
                double cy = sumY * invCount;
                double cz = sumZ * invCount;

                stamp++;
                candList.Clear();
                for (int gi = 0; gi < group.Count; gi++)
                {
                    int u = group[gi];
                    int aStart = adjOffsets[u], aEnd = adjOffsets[u + 1];
                    for (int k = aStart; k < aEnd; k++)
                    {
                        int nb = adjNeighbors[k];
                        if (assigned[nb]) continue;
                        if (candStamp[nb] != stamp)
                        {
                            candStamp[nb] = stamp;
                            candShared[nb] = adjWeights[k];
                            candList.Add(nb);
                        }
                        else
                        {
                            candShared[nb] += adjWeights[k];
                        }
                    }
                }

                int best = -1;
                if (candList.Count > 0)
                {
                    int bestShared = -1;
                    double bestDistSq = double.PositiveInfinity;
                    for (int ci = 0; ci < candList.Count; ci++)
                    {
                        int cand = candList[ci];
                        int shared = candShared[cand];
                        if (shared < bestShared) continue;
                        var p = frontier[cand].CullSphere;
                        double dx = p.X - cx, dy = p.Y - cy, dz = p.Z - cz;
                        double dSq = dx * dx + dy * dy + dz * dz;
                        if (shared > bestShared || dSq < bestDistSq || (dSq == bestDistSq && cand < best))
                        {
                            bestShared = shared;
                            bestDistSq = dSq;
                            best = cand;
                        }
                    }
                }
                else
                {
                    double bestDistSq = double.PositiveInfinity;
                    int step = 0;
                    for (int r = prevAlive[lastRank]; r >= 0 && step < FallbackWindow; r = prevAlive[r], step++)
                    {
                        int cand = order[r];
                        var p = frontier[cand].CullSphere;
                        double dx = p.X - cx, dy = p.Y - cy, dz = p.Z - cz;
                        double dSq = dx * dx + dy * dy + dz * dz;
                        if (dSq < bestDistSq || (dSq == bestDistSq && r < rank[best]))
                        {
                            bestDistSq = dSq;
                            best = cand;
                        }
                    }
                    step = 0;
                    for (int r = nextAlive[lastRank]; r >= 0 && step < FallbackWindow; r = nextAlive[r], step++)
                    {
                        int cand = order[r];
                        var p = frontier[cand].CullSphere;
                        double dx = p.X - cx, dy = p.Y - cy, dz = p.Z - cz;
                        double dSq = dx * dx + dy * dy + dz * dz;
                        if (dSq < bestDistSq || (dSq == bestDistSq && r < rank[best]))
                        {
                            bestDistSq = dSq;
                            best = cand;
                        }
                    }
                }

                group.Add(best);
                MarkAssigned(best);
                var bs = frontier[best].CullSphere;
                sumX += bs.X; sumY += bs.Y; sumZ += bs.Z;
            }
            groups.Add(group);
        }

        // Absorb singleton groups into their best neighbor to avoid over-locking borders.
        if (groups.Count > 1)
        {
            var merged = new List<List<int>>(groups.Count);
            var singletons = new List<int>();
            foreach (var g in groups)
            {
                if (g.Count == 1) singletons.Add(g[0]);
                else merged.Add(g);
            }
            if (merged.Count > 0 && singletons.Count > 0)
            {
                foreach (int s in singletons)
                {
                    int bestG = 0;
                    int bestShared = -1;
                    double bestDistSq = double.PositiveInfinity;
                    var sc = frontier[s].CullSphere;
                    for (int gi = 0; gi < merged.Count; gi++)
                    {
                        var g = merged[gi];
                        int shared = 0;
                        double gx = 0, gy = 0, gz = 0;
                        foreach (int u in g)
                        {
                            shared += GetSharedWeight(adjOffsets, adjNeighbors, adjWeights, s, u);
                            var c = frontier[u].CullSphere;
                            gx += c.X; gy += c.Y; gz += c.Z;
                        }
                        double inv = 1.0 / g.Count;
                        double dx = sc.X - gx * inv, dy = sc.Y - gy * inv, dz = sc.Z - gz * inv;
                        double dSq = dx * dx + dy * dy + dz * dz;
                        if (shared > bestShared || (shared == bestShared && dSq < bestDistSq))
                        {
                            bestShared = shared;
                            bestDistSq = dSq;
                            bestG = gi;
                        }
                    }
                    merged[bestG].Add(s);
                }
                return merged;
            }
        }

        return groups;
    }

    private static List<DagCluster> BuildSectionClusters(
        ReadOnlySpan<uint> meshIndices,
        float[] meshPositions,
        uint[] localOf,
        int lodLevel,
        bool isLeaf,
        Sphere? lodSphere,
        float lodError,
        int rawGroupId)
    {
        if (meshIndices.Length == 0)
            return [];

        var (indices, positions, vertices) = CompactTriangles(meshIndices, meshPositions, localOf);
        return BuildCompactedClusters(indices, positions, vertices, lodLevel, isLeaf, lodSphere, lodError, rawGroupId);
    }

    private static List<DagCluster> BuildCompactedClusters(
        ReadOnlySpan<uint> indices,
        ReadOnlySpan<float> positions,
        ReadOnlySpan<uint> vertices,
        int lodLevel,
        bool isLeaf,
        Sphere? lodSphere,
        float lodError,
        int rawGroupId)
    {
        var built = MeshOptimizer.BuildMeshletsFlex(
            indices,
            positions,
            vertices.Length,
            MaxClusterVertices,
            MinClusterTriangles,
            MaxClusterTriangles,
            ConeWeight,
            SplitFactor);

        var result = new List<DagCluster>(built.Meshlets.Length);
        for (int i = 0; i < built.Meshlets.Length; i++)
        {
            Meshlet m = built.Meshlets[i];
            int vOff = (int)m.VertexOffset;
            int tOff = (int)m.TriangleOffset;
            int vCount = (int)m.VertexCount;
            int tCount = (int)m.TriangleCount;

            var localVerts = built.Vertices.AsSpan(vOff, vCount);
            var localTris = built.Triangles.AsSpan(tOff, tCount * 3);
            MeshletBounds b = MeshOptimizer.ComputeMeshletBounds(localVerts, localTris, tCount, positions);

            uint[] meshVerts = new uint[vCount];
            for (int k = 0; k < vCount; k++)
                meshVerts[k] = vertices[(int)localVerts[k]];

            var cull = new Sphere(b.Center.X, b.Center.Y, b.Center.Z, b.Radius);
            var sphere = lodSphere ?? cull;
            result.Add(new DagCluster
            {
                Vertices = meshVerts,
                Triangles = localTris.ToArray(),
                CullSphere = cull,
                Cone = (b.ConeAxis.X, b.ConeAxis.Y, b.ConeAxis.Z, b.ConeCutoff),
                LodSphere = sphere,
                ParentSphere = sphere,
                LodError = lodError,
                LodLevel = lodLevel,
                IsLeaf = isLeaf,
                GroupId = rawGroupId & 0xffff,
                CreatedGroupId = rawGroupId,
            });
        }
        return result;
    }

    private static Sphere MergeLodSpheres(ReadOnlySpan<DagCluster> children)
    {
        Span<float> centers = children.Length <= 16 ? stackalloc float[children.Length * 3] : new float[children.Length * 3];
        Span<float> radii = children.Length <= 16 ? stackalloc float[children.Length] : new float[children.Length];
        for (int i = 0; i < children.Length; i++)
        {
            var s = children[i].LodSphere;
            centers[i * 3] = s.X;
            centers[i * 3 + 1] = s.Y;
            centers[i * 3 + 2] = s.Z;
            radii[i] = s.R;
        }

        var (cx, cy, cz, r) = MeshOptimizer.ComputeSphereBounds(centers, radii, children.Length);
        for (int i = 0; i < children.Length; i++)
        {
            var cs = children[i].LodSphere;
            double needed = Hypot3((double)cs.X - cx, (double)cs.Y - cy, (double)cs.Z - cz) + cs.R;
            if (needed > r)
                r = (float)(needed * (1.0 + 1e-6) + 1e-6);
        }
        return new Sphere(cx, cy, cz, r);
    }

    private static (List<DagCluster> Clusters, int LeafClusterCount) BuildSectionDag(
        MeshSourceSection section,
        DagVertices mesh)
    {
        float[] meshPositions = mesh.Positions;
        var leaves = BuildSectionClusters(section.Indices, meshPositions, mesh.LocalOf, 0, isLeaf: true, lodSphere: null, lodError: 0f, rawGroupId: 0);
        int leafCount = leaves.Count;
        if (leafCount <= 1)
            return (leaves, leafCount);

        var allClusters = new List<DagCluster>(leaves);
        var frontier = leaves;
        uint[] posRemap = mesh.PosRemap;
        int vertexCount = posRemap.Length;
        byte[] crossSectionPos = mesh.CrossSectionPos;
        int[] posGroupCount = mesh.PosGroupCount;
        int[] posLastGroup = mesh.PosLastGroup;
        var touchedPos = new List<uint>();
        int nextGroupId = 1;

        for (int level = 0; level < MaxLevels && frontier.Count > 1; level++)
        {
            var groups = PartitionClusters(frontier, posRemap);
            touchedPos.Clear();

            foreach (var g in groups)
            {
                int stamp = ++mesh.GroupsCounted;
                foreach (int fi in g)
                {
                    uint[] verts = frontier[fi].Vertices;
                    for (int i = 0; i < verts.Length; i++)
                    {
                        uint pid = posRemap[verts[i]];
                        if (posLastGroup[pid] == stamp) continue;
                        posLastGroup[pid] = stamp;
                        if (posGroupCount[pid] == 0) touchedPos.Add(pid);
                        posGroupCount[pid]++;
                    }
                }
            }

            int childLod = level + 1;
            var currentFrontier = frontier;
            var outputs = new GroupSimplifyOutput?[groups.Count];

            GroupSimplifyOutput? SimplifyGroup(int gi, uint[] localOf)
            {
                var g = groups[gi];
                var children = new DagCluster[g.Count];
                int totalIdx = 0;
                for (int i = 0; i < g.Count; i++)
                {
                    var c = currentFrontier[g[i]];
                    children[i] = c;
                    totalIdx += c.Triangles.Length;
                }
                if (totalIdx == 0) return null;

                uint[] groupIndices = ArrayPool<uint>.Shared.Rent(totalIdx);
                uint[] compIndices;
                float[] compPositions;
                uint[] compVertices;
                try
                {
                    int at = 0;
                    foreach (var c in children)
                    {
                        for (int i = 0; i < c.Triangles.Length; i++)
                            groupIndices[at++] = c.Vertices[c.Triangles[i]];
                    }
                    (compIndices, compPositions, compVertices) = CompactTriangles(groupIndices.AsSpan(0, totalIdx), meshPositions, localOf);
                }
                finally
                {
                    ArrayPool<uint>.Shared.Return(groupIndices);
                }

                byte[] locked = new byte[compVertices.Length];
                for (int i = 0; i < locked.Length; i++)
                {
                    uint pid = posRemap[compVertices[i]];
                    if (posGroupCount[pid] > 1 || crossSectionPos[pid] == 1)
                        locked[i] = 1;
                }

                int attributeCount = mesh.AttributeWeights.Length;
                float[] compAttributes = new float[compVertices.Length * attributeCount];
                for (int i = 0; i < compVertices.Length; i++)
                    Array.Copy(mesh.Attributes, compVertices[i] * attributeCount, compAttributes, i * attributeCount, attributeCount);

                int targetIndices = Math.Max(3, (int)Math.Floor((totalIdx / 3.0) * SimplifyRatio) * 3);
                var (simplified, rawError) = MeshOptimizer.SimplifyWithAttributes(
                    compIndices,
                    compPositions,
                    compVertices.Length,
                    compAttributes,
                    mesh.AttributeWeights,
                    locked,
                    targetIndices,
                    1e30f,
                    errorAbsolute: true,
                    lockBorder: true,
                    regularize: true);

                if (simplified.Length == 0 || simplified.Length >= (int)Math.Floor(totalIdx * StallRatio))
                    return null;

                Sphere groupSphere = MergeLodSpheres(children);
                float maxChildError = 0f;
                foreach (var child in children)
                {
                    if (child.LodError > maxChildError)
                        maxChildError = child.LodError;
                }
                float simplifyError = float.IsFinite(rawError) && rawError > 0f ? rawError : 0f;
                float groupError = (float)Math.Max((double)maxChildError + simplifyError, maxChildError);

                List<DagCluster> parents = BuildCompactedClusters(
                    simplified,
                    compPositions,
                    compVertices,
                    childLod,
                    isLeaf: false,
                    lodSphere: groupSphere,
                    lodError: groupError,
                    rawGroupId: 0);

                return new GroupSimplifyOutput(children, groupSphere, groupError, parents);
            }

            if (ImporterParallel.CanParallelize && groups.Count > 1)
            {
                ImporterParallel.For(
                    0,
                    groups.Count,
                    () =>
                    {
                        uint[] buf = ArrayPool<uint>.Shared.Rent(vertexCount);
                        Array.Clear(buf, 0, vertexCount);
                        return buf;
                    },
                    (gi, localOf) =>
                    {
                        outputs[gi] = SimplifyGroup(gi, localOf);
                        return localOf;
                    },
                    static buf => ArrayPool<uint>.Shared.Return(buf));
            }
            else
            {
                for (int gi = 0; gi < groups.Count; gi++)
                    outputs[gi] = SimplifyGroup(gi, mesh.LocalOf);
            }

            var nextFrontier = new List<DagCluster>();
            for (int gi = 0; gi < outputs.Length; gi++)
            {
                if (outputs[gi] is not GroupSimplifyOutput res)
                    continue;
                int rawGroupId = nextGroupId++;
                foreach (var child in res.Children)
                {
                    child.ParentSphere = res.GroupSphere;
                    child.ParentError = res.GroupError;
                    child.IsRoot = false;
                    child.ParentGroupId = rawGroupId;
                }
                int maskedGroup = rawGroupId & 0xffff;
                foreach (var parent in res.Parents)
                {
                    parent.GroupId = maskedGroup;
                    parent.CreatedGroupId = rawGroupId;
                }
                allClusters.AddRange(res.Parents);
                nextFrontier.AddRange(res.Parents);
            }

            foreach (uint pid in touchedPos)
                posGroupCount[pid] = 0;
            frontier = nextFrontier;
        }

        return (allClusters, leafCount);
    }

    private static (uint[] SourceVertices, uint[] ClusterVertices, byte[] ClusterTriangles, uint[] ClusterOffsets)
        CompactPageGeometry(List<DagCluster> pageClusters)
    {
        var remap = new Dictionary<uint, uint>();
        var sourceVertices = new List<uint>();
        int totalSlots = 0;
        int totalTriBytes = 0;
        foreach (var c in pageClusters)
        {
            totalSlots += c.Vertices.Length;
            totalTriBytes += c.Triangles.Length;
        }

        uint[] clusterVertices = new uint[totalSlots];
        byte[] clusterTriangles = new byte[totalTriBytes];
        uint[] clusterOffsets = new uint[pageClusters.Count * 4];

        int vOff = 0;
        int tOff = 0;
        for (int i = 0; i < pageClusters.Count; i++)
        {
            var c = pageClusters[i];
            clusterOffsets[i * 4] = (uint)vOff;
            clusterOffsets[i * 4 + 1] = (uint)tOff;
            clusterOffsets[i * 4 + 2] = (uint)c.Vertices.Length;
            clusterOffsets[i * 4 + 3] = (uint)(c.Triangles.Length / 3);
            for (int k = 0; k < c.Vertices.Length; k++)
            {
                uint orig = c.Vertices[k];
                if (!remap.TryGetValue(orig, out uint local))
                {
                    local = (uint)sourceVertices.Count;
                    remap[orig] = local;
                    sourceVertices.Add(orig);
                }
                clusterVertices[vOff + k] = local;
            }
            c.Triangles.CopyTo(clusterTriangles, tOff);
            vOff += c.Vertices.Length;
            tOff += c.Triangles.Length;
        }

        return ([.. sourceVertices], clusterVertices, clusterTriangles, clusterOffsets);
    }

    private static void WriteClusterMetadata(
        uint[] clusters,
        float[] clusterBounds,
        uint[] clusterLod,
        DagCluster c,
        int cIdx,
        uint vOff,
        uint tOff,
        uint packedPages)
    {
        clusters[cIdx * 4] = vOff;
        clusters[cIdx * 4 + 1] = tOff;
        clusters[cIdx * 4 + 2] = (uint)c.Vertices.Length;
        clusters[cIdx * 4 + 3] = (uint)(c.Triangles.Length / 3);

        int bo = cIdx * 8;
        clusterBounds[bo] = c.CullSphere.X;
        clusterBounds[bo + 1] = c.CullSphere.Y;
        clusterBounds[bo + 2] = c.CullSphere.Z;
        clusterBounds[bo + 3] = c.CullSphere.R;
        clusterBounds[bo + 4] = c.Cone.X;
        clusterBounds[bo + 5] = c.Cone.Y;
        clusterBounds[bo + 6] = c.Cone.Z;
        clusterBounds[bo + 7] = c.Cone.Cutoff;

        int lo = cIdx * ClusterLodWords;
        clusterLod[lo] = BitConverter.SingleToUInt32Bits(c.LodSphere.X);
        clusterLod[lo + 1] = BitConverter.SingleToUInt32Bits(c.LodSphere.Y);
        clusterLod[lo + 2] = BitConverter.SingleToUInt32Bits(c.LodSphere.Z);
        clusterLod[lo + 3] = BitConverter.SingleToUInt32Bits(c.LodSphere.R);
        clusterLod[lo + 4] = BitConverter.SingleToUInt32Bits(c.ParentSphere.X);
        clusterLod[lo + 5] = BitConverter.SingleToUInt32Bits(c.ParentSphere.Y);
        clusterLod[lo + 6] = BitConverter.SingleToUInt32Bits(c.ParentSphere.Z);
        clusterLod[lo + 7] = BitConverter.SingleToUInt32Bits(c.ParentSphere.R);
        clusterLod[lo + 8] = BitConverter.SingleToUInt32Bits(c.LodError);
        clusterLod[lo + 9] = BitConverter.SingleToUInt32Bits(c.IsRoot ? -1f : c.ParentError);
        clusterLod[lo + 10] =
            ((uint)c.LodLevel & 0xffu) |
            (c.IsLeaf ? ClusterLodIsLeaf : 0u) |
            (c.IsRoot ? ClusterLodIsRoot : 0u) |
            (((uint)c.GroupId & 0xffffu) << 16);
        clusterLod[lo + 11] = packedPages;
    }

    private static ClusterDagResult? BuildStreamedResult(
        BuiltSection[] built,
        int totalClusters,
        int pageClusterTarget)
    {
        var rootClusters = new List<DagCluster>();
        var sectionRoots = new List<DagCluster>[built.Length];
        var sectionChildPages = new List<RawPage>[built.Length];
        var sectionGroupParents = new Dictionary<int, List<DagCluster>>[built.Length];
        var sectionChildGroupPage = new Dictionary<int, int>[built.Length];
        var rawPages = new List<RawPage> { new(0, rootClusters) };

        for (int si = 0; si < built.Length; si++)
        {
            sectionRoots[si] = [];
            sectionChildPages[si] = [];
            var groupParents = new Dictionary<int, List<DagCluster>>();
            var childGroups = new Dictionary<int, List<DagCluster>>();

            foreach (var c in built[si].Clusters)
            {
                if (c.CreatedGroupId > 0)
                {
                    if (!groupParents.TryGetValue(c.CreatedGroupId, out var list))
                        groupParents[c.CreatedGroupId] = list = [];
                    list.Add(c);
                }
                if (c.IsRoot)
                {
                    c.LocalPageId = 0;
                    rootClusters.Add(c);
                    sectionRoots[si].Add(c);
                }
                else
                {
                    if (!childGroups.TryGetValue(c.ParentGroupId, out var group))
                        childGroups[c.ParentGroupId] = group = [];
                    group.Add(c);
                }
            }
            sectionGroupParents[si] = groupParents;

            var byLevel = new Dictionary<int, List<(int Id, List<DagCluster> Clusters)>>();
            foreach (var (id, group) in childGroups)
            {
                int level = group[0].LodLevel;
                if (!byLevel.TryGetValue(level, out var list))
                    byLevel[level] = list = [];
                list.Add((id, group));
            }

            var sortedLevels = byLevel.Keys.OrderByDescending(static l => l).ToArray();
            var orderedGroups = new List<(int Id, List<DagCluster> Clusters)>();
            foreach (int level in sortedLevels)
            {
                var list = byLevel[level];
                double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
                double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
                foreach (var (_, grp) in list)
                {
                    var ps = grp[0].ParentSphere;
                    if (ps.X < minX) minX = ps.X;
                    if (ps.Y < minY) minY = ps.Y;
                    if (ps.Z < minZ) minZ = ps.Z;
                    if (ps.X > maxX) maxX = ps.X;
                    if (ps.Y > maxY) maxY = ps.Y;
                    if (ps.Z > maxZ) maxZ = ps.Z;
                }
                double extX = Math.Max(maxX - minX, 1e-6);
                double extY = Math.Max(maxY - minY, 1e-6);
                double extZ = Math.Max(maxZ - minZ, 1e-6);

                var keyed = new (int Id, List<DagCluster> Clusters, uint Morton)[list.Count];
                for (int i = 0; i < list.Count; i++)
                {
                    var ps = list[i].Clusters[0].ParentSphere;
                    keyed[i] = (list[i].Id, list[i].Clusters, Morton30((ps.X - minX) / extX, (ps.Y - minY) / extY, (ps.Z - minZ) / extZ));
                }
                Array.Sort(keyed, static (a, b) =>
                {
                    int cmp = a.Morton.CompareTo(b.Morton);
                    return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
                });
                foreach (var k in keyed)
                    orderedGroups.Add((k.Id, k.Clusters));
            }

            var childGroupPage = new Dictionary<int, int>();
            var current = new List<DagCluster>();
            void FlushPage()
            {
                if (current.Count == 0) return;
                int pageId = rawPages.Count;
                foreach (var c in current) c.LocalPageId = pageId;
                var page = new RawPage(si, current);
                rawPages.Add(page);
                sectionChildPages[si].Add(page);
                current = [];
            }

            foreach (var (id, grp) in orderedGroups)
            {
                if (current.Count > 0 && current.Count + grp.Count > pageClusterTarget)
                    FlushPage();
                childGroupPage[id] = rawPages.Count;
                current.AddRange(grp);
            }
            FlushPage();
            sectionChildGroupPage[si] = childGroupPage;
        }

        if (rawPages.Count <= 1)
            return null;
        if (rawPages.Count >= PageChildNone)
            throw new InvalidOperationException($"Mesh requires {rawPages.Count} streaming pages, exceeding {PageChildNone - 1}.");

        for (int si = 0; si < built.Length; si++)
        {
            var childGroupPage = sectionChildGroupPage[si];
            foreach (var c in built[si].Clusters)
            {
                c.ChildPageId = c.IsLeaf
                    ? PageChildNone
                    : (childGroupPage.TryGetValue(c.CreatedGroupId, out int pid) ? pid : PageChildNone);
            }
        }

        for (int p = 1; p < rawPages.Count; p++)
        {
            var page = rawPages[p];
            var groupParents = sectionGroupParents[page.Section];
            var depSet = new SortedSet<int>();
            foreach (var c in page.Clusters)
            {
                if (!groupParents.TryGetValue(c.ParentGroupId, out var parents)) continue;
                foreach (var parent in parents)
                {
                    int q = parent.LocalPageId;
                    if (q > p)
                        throw new InvalidOperationException($"Streaming page {p} depends on later page {q}.");
                    if (q < p)
                        depSet.Add(q);
                }
            }
            page.Deps = [.. depSet];
        }

        var orderedRoots = new List<DagCluster>(rootClusters.Count);
        for (int si = 0; si < built.Length; si++)
            orderedRoots.AddRange(sectionRoots[si]);
        var rootCompact = CompactPageGeometry(orderedRoots);
        var rootPos = new Dictionary<DagCluster, int>(orderedRoots.Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < orderedRoots.Count; i++)
            rootPos[orderedRoots[i]] = i;

        uint[] outClusters = new uint[totalClusters * 4];
        float[] outBounds = new float[totalClusters * 8];
        uint[] outLod = new uint[totalClusters * ClusterLodWords];
        var sections = new DagSection[built.Length];

        int cIdx = 0;
        for (int si = 0; si < built.Length; si++)
        {
            var part = built[si];
            int firstCluster = cIdx;
            foreach (var c in sectionRoots[si])
            {
                int ri = rootPos[c];
                uint vOff = rootCompact.ClusterOffsets[ri * 4];
                uint tOff = rootCompact.ClusterOffsets[ri * 4 + 1];
                uint packed = ((uint)c.LocalPageId & 0xffffu) | (((uint)c.ChildPageId & 0xffffu) << 16);
                WriteClusterMetadata(outClusters, outBounds, outLod, c, cIdx, vOff, tOff, packed);
                cIdx++;
            }
            foreach (var raw in sectionChildPages[si])
            {
                raw.ClusterOffset = cIdx;
                foreach (var c in raw.Clusters)
                {
                    uint packed = ((uint)c.LocalPageId & 0xffffu) | (((uint)c.ChildPageId & 0xffffu) << 16);
                    WriteClusterMetadata(outClusters, outBounds, outLod, c, cIdx, 0u, 0u, packed);
                    cIdx++;
                }
            }
            sections[si] = new DagSection(part.Material, firstCluster, part.Clusters.Count, part.LeafClusterCount);
        }

        var pages = new ClusterDagPage[rawPages.Count];
        pages[0] = new ClusterDagPage(
            0,
            0,
            orderedRoots.Count,
            [],
            rootCompact.SourceVertices,
            rootCompact.ClusterVertices,
            rootCompact.ClusterTriangles,
            rootCompact.ClusterOffsets);
        for (int p = 1; p < rawPages.Count; p++)
        {
            var raw = rawPages[p];
            var compact = CompactPageGeometry(raw.Clusters);
            pages[p] = new ClusterDagPage(
                raw.Section,
                raw.ClusterOffset,
                raw.Clusters.Count,
                raw.Deps,
                compact.SourceVertices,
                compact.ClusterVertices,
                compact.ClusterTriangles,
                compact.ClusterOffsets);
        }

        return new ClusterDagResult(
            sections,
            outClusters,
            outBounds,
            outLod,
            rootCompact.ClusterVertices,
            rootCompact.ClusterTriangles,
            pages);
    }
}
