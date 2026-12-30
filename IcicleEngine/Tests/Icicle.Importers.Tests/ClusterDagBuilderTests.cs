using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Icicle.Render.Pools;
using Icicle.Tests;

namespace Icicle.Importers.Tests;

public sealed class ClusterDagBuilderTests
{
    private static (float[] Positions, uint[] Indices) BuildUvGrid(int cellsX, int cellsY, float size = 4f)
    {
        int vertsX = cellsX + 1;
        int vertsY = cellsY + 1;
        float[] positions = new float[vertsX * vertsY * 3];
        for (int y = 0; y < vertsY; y++)
        {
            for (int x = 0; x < vertsX; x++)
            {
                int i = (y * vertsX + x) * 3;
                float u = (float)x / cellsX;
                float v = (float)y / cellsY;
                positions[i] = (u - 0.5f) * size;
                positions[i + 1] = MathF.Sin(u * MathF.PI * 2f) * MathF.Cos(v * MathF.PI * 2f) * 0.35f;
                positions[i + 2] = (v - 0.5f) * size;
            }
        }

        uint[] indices = new uint[cellsX * cellsY * 6];
        int at = 0;
        for (int y = 0; y < cellsY; y++)
        {
            for (int x = 0; x < cellsX; x++)
            {
                uint a = (uint)(y * vertsX + x);
                uint b = a + 1;
                uint c = a + (uint)vertsX;
                uint d = c + 1;
                indices[at++] = a;
                indices[at++] = c;
                indices[at++] = b;
                indices[at++] = b;
                indices[at++] = c;
                indices[at++] = d;
            }
        }
        return (positions, indices);
    }

    private static (float[] Positions, uint[] Indices) BuildUvSphere(int rings, int segments, float radius = 1f)
    {
        var pos = new List<float>();
        for (int r = 0; r <= rings; r++)
        {
            float phi = MathF.PI * r / rings;
            float y = MathF.Cos(phi) * radius;
            float sinPhi = MathF.Sin(phi) * radius;
            for (int s = 0; s <= segments; s++)
            {
                float theta = 2f * MathF.PI * s / segments;
                pos.Add(MathF.Cos(theta) * sinPhi);
                pos.Add(y);
                pos.Add(MathF.Sin(theta) * sinPhi);
            }
        }

        int stride = segments + 1;
        var idx = new List<uint>();
        for (int r = 0; r < rings; r++)
        {
            for (int s = 0; s < segments; s++)
            {
                uint a = (uint)(r * stride + s);
                uint b = a + 1;
                uint c = a + (uint)stride;
                uint d = c + 1;
                if (r > 0) idx.AddRange([a, b, c]);
                if (r < rings - 1) idx.AddRange([b, d, c]);
            }
        }
        return ([.. pos], [.. idx]);
    }

    private static HashSet<(uint, uint)> BoundaryEdges(uint[] indices, uint[] posRemap)
    {
        var counts = new Dictionary<(uint, uint), int>();
        for (int i = 0; i < indices.Length; i += 3)
        {
            for (int k = 0; k < 3; k++)
            {
                uint a = posRemap[indices[i + k]];
                uint b = posRemap[indices[i + (k + 1) % 3]];
                if (a == b) continue;
                var edge = a < b ? (a, b) : (b, a);
                counts[edge] = counts.GetValueOrDefault(edge) + 1;
            }
        }
        return counts.Where(static kv => kv.Value == 1).Select(static kv => kv.Key).ToHashSet();
    }

    [Fact]
    public void BuildsMultiLevelDagWithMonotonicErrorsAndContainedSpheres()
    {
        var (positions, indices) = BuildUvSphere(32, 48);
        var source = new MeshSource(positions, [new MeshSourceSection("mat/0", indices)]);
        ClusterDagResult dag = ClusterDagBuilder.Build(source);

        Assert.Single(dag.Sections);
        var sec = dag.Sections[0];
        Assert.True(sec.LeafClusterCount > 4);
        Assert.True(sec.ClusterCount > sec.LeafClusterCount, "Expected multi-level DAG with coarse parents.");

        int rootCount = 0;
        int maxLevel = 0;
        for (int c = 0; c < sec.ClusterCount; c++)
        {
            uint vCount = dag.Clusters[c * 4 + 2];
            uint tCount = dag.Clusters[c * 4 + 3];
            Assert.InRange(vCount, 3u, (uint)ClusterDagBuilder.MaxClusterVertices);
            Assert.InRange(tCount, 1u, (uint)ClusterDagBuilder.MaxClusterTriangles);

            int lo = c * ClusterDagBuilder.ClusterLodWords;
            float lcx = BitConverter.UInt32BitsToSingle(dag.ClusterLod[lo]);
            float lcy = BitConverter.UInt32BitsToSingle(dag.ClusterLod[lo + 1]);
            float lcz = BitConverter.UInt32BitsToSingle(dag.ClusterLod[lo + 2]);
            float lr = BitConverter.UInt32BitsToSingle(dag.ClusterLod[lo + 3]);
            float pcx = BitConverter.UInt32BitsToSingle(dag.ClusterLod[lo + 4]);
            float pcy = BitConverter.UInt32BitsToSingle(dag.ClusterLod[lo + 5]);
            float pcz = BitConverter.UInt32BitsToSingle(dag.ClusterLod[lo + 6]);
            float pr = BitConverter.UInt32BitsToSingle(dag.ClusterLod[lo + 7]);
            float lodErr = BitConverter.UInt32BitsToSingle(dag.ClusterLod[lo + 8]);
            float parentErr = BitConverter.UInt32BitsToSingle(dag.ClusterLod[lo + 9]);
            uint meta = dag.ClusterLod[lo + 10];
            int level = (int)(meta & 0xffu);
            bool isLeaf = (meta & ClusterDagBuilder.ClusterLodIsLeaf) != 0;
            bool isRoot = (meta & ClusterDagBuilder.ClusterLodIsRoot) != 0;

            if (level > maxLevel) maxLevel = level;
            Assert.Equal(c < sec.LeafClusterCount, isLeaf);
            if (isLeaf) Assert.Equal(0f, lodErr);

            if (isRoot)
            {
                rootCount++;
                Assert.Equal(-1f, parentErr);
            }
            else
            {
                Assert.True(parentErr >= lodErr, $"Cluster {c}: parentError {parentErr} < lodError {lodErr}");
                double dist = Math.Sqrt(
                    Math.Pow(lcx - pcx, 2) + Math.Pow(lcy - pcy, 2) + Math.Pow(lcz - pcz, 2));
                Assert.True(dist + lr <= pr + 1e-4, $"Cluster {c}: child sphere exceeds parent sphere.");
            }
        }

        Assert.True(maxLevel >= 1);
        Assert.True(rootCount >= 1);
        Assert.True(rootCount < sec.LeafClusterCount);
    }

    [Fact]
    public void SimplificationLocksOpenBordersAndMultiSectionSeams()
    {
        // Split a 32x32 grid into two material sections along x = 16; shared seam + outer border stay locked.
        var (positions, allIndices) = BuildUvGrid(32, 32);
        var left = new List<uint>();
        var right = new List<uint>();
        for (int i = 0; i < allIndices.Length; i += 3)
        {
            float cx = (positions[allIndices[i] * 3] + positions[allIndices[i + 1] * 3] + positions[allIndices[i + 2] * 3]) / 3f;
            if (cx < 0f) left.AddRange([allIndices[i], allIndices[i + 1], allIndices[i + 2]]);
            else right.AddRange([allIndices[i], allIndices[i + 1], allIndices[i + 2]]);
        }

        uint[] posRemap = MeshOptimizer.GeneratePositionRemap(positions, positions.Length / 3);
        var leftOrigBoundary = BoundaryEdges([.. left], posRemap);
        var rightOrigBoundary = BoundaryEdges([.. right], posRemap);

        var source = new MeshSource(positions, [
            new MeshSourceSection("mat/left", [.. left]),
            new MeshSourceSection("mat/right", [.. right]),
        ]);
        ClusterDagResult dag = ClusterDagBuilder.Build(source);

        Assert.Equal(2, dag.Sections.Count);

        for (int si = 0; si < 2; si++)
        {
            var sec = dag.Sections[si];
            var rootTris = new List<uint>();
            for (int c = sec.FirstCluster; c < sec.FirstCluster + sec.ClusterCount; c++)
            {
                uint meta = dag.ClusterLod[c * ClusterDagBuilder.ClusterLodWords + 10];
                if ((meta & ClusterDagBuilder.ClusterLodIsRoot) == 0) continue;
                int vOff = (int)dag.Clusters[c * 4];
                int tOff = (int)dag.Clusters[c * 4 + 1];
                int tCount = (int)dag.Clusters[c * 4 + 3];
                for (int t = 0; t < tCount * 3; t++)
                    rootTris.Add(dag.ClusterVertices[vOff + dag.ClusterTriangles[tOff + t]]);
            }

            var rootBoundary = BoundaryEdges([.. rootTris], posRemap);
            var origBoundary = si == 0 ? leftOrigBoundary : rightOrigBoundary;
            Assert.Equal(origBoundary, rootBoundary);
        }
    }

    [Fact]
    public void StreamingPartitionsIntoPageZeroAndAcyclicPageChunks()
    {
        var (positions, indices) = BuildUvSphere(36, 48);
        var source = new MeshSource(positions, [new MeshSourceSection("mat/0", indices)]);
        var opts = new MeshBakeOptions(Streaming: true, PageClusterTarget: 8, RootPageClusterLimit: 8, SdfResolution: 0);
        ClusteredMesh clustered = ClusterDagBuilder.BakeMesh(source, opts);

        Assert.NotNull(clustered.Pages);
        Assert.True(clustered.Pages.Count > 1, "Expected multiple streaming pages.");

        var rootPage = clustered.Pages[0];
        Assert.Empty(rootPage.Deps);
        Assert.True(rootPage.ClusterCount >= 1);

        int totalPagedClusters = rootPage.ClusterCount;
        for (int p = 1; p < clustered.Pages.Count; p++)
        {
            var pg = clustered.Pages[p];
            totalPagedClusters += pg.ClusterCount;
            Assert.True(pg.ClusterCount >= 1);
            Assert.All(pg.Deps, dep => Assert.InRange(dep, 0, p - 1));
            Assert.Equal(pg.Deps.OrderBy(static d => d), pg.Deps);
        }
        Assert.Equal(clustered.Sections[0].ClusterCount, totalPagedClusters);

        int vCount = positions.Length / 3;
        var full = new BakedMesh
        {
            Bounds = clustered.Bounds,
            Sections = [new MeshSection(0, clustered.Sections[0].ClusterCount, clustered.Sections[0].LeafClusterCount)],
            BakedSections = [new BakedMeshSection("mat/0", 0, clustered.Sections[0].ClusterCount, clustered.Sections[0].LeafClusterCount)],
            Clusters = clustered.Clusters,
            ClusterBounds = clustered.ClusterBounds,
            ClusterLod = clustered.ClusterLod,
            ClusterVertices = clustered.ClusterVertices,
            ClusterTriangles = clustered.ClusterTriangles,
            Positions = positions,
            Normals = new float[vCount * 7],
            Attributes = new uint[vCount * 3],
        };

        var (streamed, chunks) = ClusterDagBuilder.BuildStreamedBakedMesh(full, clustered.Pages, "mesh/sphere");
        Assert.NotNull(streamed.Streaming);
        Assert.Equal(clustered.Pages.Count, streamed.Streaming.Pages.Count);
        Assert.Equal("", streamed.Streaming.Pages[0].ChunkId);
        Assert.Equal(clustered.Pages.Count - 1, chunks.Count);

        byte[] encodedRoot = BakedMeshCodec.Encode(streamed);
        BakedMesh decodedRoot = BakedMeshCodec.Decode(encodedRoot);
        Assert.Equal(streamed.Streaming.Pages.Count, decodedRoot.Streaming!.Pages.Count);

        for (int p = 1; p < clustered.Pages.Count; p++)
        {
            string chunkId = $"mesh/sphere/page-{p}.bin";
            Assert.True(chunks.TryGetValue(chunkId, out byte[]? pageBytes));
            BakedMeshPage decodedPage = BakedMeshCodec.DecodePage(pageBytes);
            Assert.Equal(clustered.Pages[p].SourceVertices.Length * 3, decodedPage.Positions.Length);
            Assert.Equal(clustered.Pages[p].ClusterCount * 4, decodedPage.ClusterOffsets.Length);
        }
    }

    [Fact]
    public void BakeMeshOmitsOutlineNormalsByDefaultAndIncludesWhenRequested()
    {
        float[] positions = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f];
        uint[] indices = [0, 1, 2];
        var source = new MeshSource(positions, [new MeshSourceSection("m", indices)]);

        ClusteredMesh without = ClusterDagBuilder.BakeMesh(source, new MeshBakeOptions(SdfResolution: 0));
        Assert.Null(without.OutlineNormals);
        Assert.Null(without.Sdfs);

        ClusteredMesh with = ClusterDagBuilder.BakeMesh(source, new MeshBakeOptions(OutlineNormals: true, SdfResolution: 8));
        Assert.NotNull(with.OutlineNormals);
        Assert.Equal(3, with.OutlineNormals.Length);
        Assert.NotNull(with.Sdfs);
        Assert.Single(with.Sdfs);
        Assert.NotNull(with.Sdfs[0]);
    }

    [Fact]
    public void BuildIsDeterministicAcrossRuns()
    {
        var (positions, indices) = BuildUvSphere(24, 32);
        var source = new MeshSource(positions, [new MeshSourceSection("mat/0", indices)]);

        ClusterDagResult a = ClusterDagBuilder.Build(source, new ClusterDagOptions(Streaming: true, PageClusterTarget: 8, RootPageClusterLimit: 8));
        ClusterDagResult b = ClusterDagBuilder.Build(source, new ClusterDagOptions(Streaming: true, PageClusterTarget: 8, RootPageClusterLimit: 8));

        Assert.Equal(a.Clusters, b.Clusters);
        Assert.Equal(a.ClusterLod, b.ClusterLod);
        Assert.Equal(a.ClusterVertices, b.ClusterVertices);
        Assert.Equal(a.ClusterTriangles, b.ClusterTriangles);
    }

    [Fact]
    public void BuildsDisconnectedMultiComponentMeshFastAndDeterministically()
    {
        const int triCount = 12_000;
        var next = TestBytes.CreateRng(9001);
        float Rand() => next() / 4294967296f * 50f;

        var positions = new float[triCount * 9];
        var indices = new uint[triCount * 3];
        for (int t = 0; t < triCount; t++)
        {
            float ox = Rand(), oy = Rand(), oz = Rand();
            int p = t * 9;
            positions[p] = ox; positions[p + 1] = oy; positions[p + 2] = oz;
            positions[p + 3] = ox + 0.1f; positions[p + 4] = oy; positions[p + 5] = oz;
            positions[p + 6] = ox; positions[p + 7] = oy + 0.1f; positions[p + 8] = oz;
            uint v = (uint)(t * 3);
            indices[t * 3] = v; indices[t * 3 + 1] = v + 1; indices[t * 3 + 2] = v + 2;
        }

        var source = new MeshSource(positions, [new MeshSourceSection("foliage", indices)]);
        var sw = Stopwatch.StartNew();
        ClusterDagResult a = ClusterDagBuilder.Build(source);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 5_000, $"12k disconnected triangles DAG took {sw.ElapsedMilliseconds} ms.");
        Assert.Single(a.Sections);
        Assert.True(a.Sections[0].LeafClusterCount >= triCount / 42);
        for (int c = 0; c < a.Sections[0].ClusterCount; c++)
        {
            uint vOff = a.Clusters[c * 4];
            uint tOff = a.Clusters[c * 4 + 1];
            uint vCount = a.Clusters[c * 4 + 2];
            uint tCount = a.Clusters[c * 4 + 3];
            Assert.InRange(vCount, 3u, (uint)ClusterDagBuilder.MaxClusterVertices);
            Assert.InRange(tCount, 1u, (uint)ClusterDagBuilder.MaxClusterTriangles);
            for (int t = 0; t < (int)tCount * 3; t++)
                Assert.True(a.ClusterTriangles[tOff + t] < vCount);
            float radius = a.ClusterBounds[c * 8 + 3];
            Assert.True(float.IsFinite(radius) && radius > 0f);
        }

        ClusterDagResult b = ClusterDagBuilder.Build(source);
        Assert.Equal(a.Clusters, b.Clusters);
        Assert.Equal(a.ClusterBounds, b.ClusterBounds);
        Assert.Equal(a.ClusterLod, b.ClusterLod);
        Assert.Equal(a.ClusterVertices, b.ClusterVertices);
        Assert.Equal(a.ClusterTriangles, b.ClusterTriangles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_FlatShadedBumpyGridWithAVertexPerCorner_GetsCoarserLods(bool withNormals)
    {
        // Every triangle has its own three corners; with normals each carries its face's normal, as a flat-shaded import does.
        const int n = 32;
        static float Z(int x, int y) => MathF.Sin(x * 0.3f) * MathF.Cos(y * 0.3f);
        var positions = new List<float>();
        var normals = new List<float>();
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                int[][] tris = [[x, y, x + 1, y, x + 1, y + 1], [x, y, x + 1, y + 1, x, y + 1]];
                foreach (int[] t in tris)
                {
                    var p = new Vector3[3];
                    for (int k = 0; k < 3; k++)
                        p[k] = new Vector3(t[k * 2], t[k * 2 + 1], Z(t[k * 2], t[k * 2 + 1]));
                    Vector3 nrm = Vector3.Normalize(Vector3.Cross(p[1] - p[0], p[2] - p[0]));
                    foreach (var c in p)
                    {
                        positions.AddRange([c.X, c.Y, c.Z]);
                        normals.AddRange([nrm.X, nrm.Y, nrm.Z]);
                    }
                }
            }
        }
        uint[] indices = [.. Enumerable.Range(0, positions.Count / 3).Select(static i => (uint)i)];

        var dag = ClusterDagBuilder.Build(new MeshSource([.. positions], [new MeshSourceSection("m", indices)], Normals: withNormals ? [.. normals] : null));

        var section = dag.Sections[0];
        Assert.True(section.ClusterCount > section.LeafClusterCount, $"{section.ClusterCount} clusters, {section.LeafClusterCount} leaves");
    }

    [Fact]
    public void Build_WithNormals_KeepsTheRoundedTableTopShadedStraightUpAtEveryLod()
    {
        var (positions, normals, indices) = MeshOptimizerTests.BuildRoundedTable();

        var dag = ClusterDagBuilder.Build(new MeshSource(positions, [new MeshSourceSection("table", indices)], Normals: normals));

        int clusterCount = dag.Clusters.Length / 4;
        Assert.True(clusterCount > dag.Sections[0].LeafClusterCount, "Expected coarser LODs above the leaves.");
        for (int c = 0; c < clusterCount; c++)
        {
            uint vOff = dag.Clusters[c * 4], tOff = dag.Clusters[c * 4 + 1], triCount = dag.Clusters[c * 4 + 3];
            for (uint t = 0; t < triCount; t++)
            {
                uint V(uint k) => dag.ClusterVertices[vOff + dag.ClusterTriangles[tOff + t * 3 + k]];
                MeshOptimizerTests.AssertFlatTableFacesShadeStraight(positions, normals, V(0), V(1), V(2));
            }
        }
    }

    [Fact]
    public void Build_StreamingSphereAndMultiSectionGrid_MatchGoldenBitExactDigest()
    {
        static string Digest(ClusterDagResult dag)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(MemoryMarshal.AsBytes(dag.Clusters.AsSpan()));
            hash.AppendData(MemoryMarshal.AsBytes(dag.ClusterBounds.AsSpan()));
            hash.AppendData(MemoryMarshal.AsBytes(dag.ClusterLod.AsSpan()));
            hash.AppendData(MemoryMarshal.AsBytes(dag.ClusterVertices.AsSpan()));
            hash.AppendData(dag.ClusterTriangles);
            if (dag.Pages is not null)
            {
                foreach (var p in dag.Pages)
                {
                    hash.AppendData(MemoryMarshal.AsBytes(p.Deps.AsSpan()));
                    hash.AppendData(MemoryMarshal.AsBytes(p.SourceVertices.AsSpan()));
                    hash.AppendData(MemoryMarshal.AsBytes(p.ClusterVertices.AsSpan()));
                    hash.AppendData(p.ClusterTriangles);
                    hash.AppendData(MemoryMarshal.AsBytes(p.ClusterOffsets.AsSpan()));
                }
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        var (sPos, sIdx) = BuildUvSphere(24, 32);
        var sphereDag = ClusterDagBuilder.Build(
            new MeshSource(sPos, [new MeshSourceSection("mat/0", sIdx)]),
            new ClusterDagOptions(Streaming: true, PageClusterTarget: 8, RootPageClusterLimit: 8));

        var (gPos, gIdx) = BuildUvGrid(24, 24);
        var left = new List<uint>();
        var right = new List<uint>();
        for (int i = 0; i < gIdx.Length; i += 3)
        {
            float cx = (gPos[gIdx[i] * 3] + gPos[gIdx[i + 1] * 3] + gPos[gIdx[i + 2] * 3]) / 3f;
            if (cx < 0f) left.AddRange([gIdx[i], gIdx[i + 1], gIdx[i + 2]]);
            else right.AddRange([gIdx[i], gIdx[i + 1], gIdx[i + 2]]);
        }
        var gridDag = ClusterDagBuilder.Build(
            new MeshSource(gPos, [new MeshSourceSection("l", [.. left]), new MeshSourceSection("r", [.. right])]));

        BakedDigests.Match(
            [
                (14, ["4F111A80908D701BC297ECCEEFD592643D899898E904C666EDEF0D928D79CE84", "6839943F43D4B031D86663C8491C06EC1C9993446CD076D031BB4D17D51F4083"]),
                (15, ["9E53508D269CFF0093377AC0A3246B515E07BA1A630C9F25E60425056273C2DC", "ACD7046A09D607F35168EBCDFB4A23C01EDF7456239C4733A22F6219C4C74E2D"]),
            ],
            Digest(sphereDag),
            Digest(gridDag));
    }
}
