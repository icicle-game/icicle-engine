using System.Diagnostics;
using System.Numerics;
using Icicle.Tests;

namespace Icicle.Importers.Tests;

public sealed class MeshOptimizerTests
{
    private static (float[] Positions, uint[] Indices) BuildGrid(int nx, int ny, float bumpAmp = 0f)
    {
        var pos = new float[(nx + 1) * (ny + 1) * 3];
        for (int y = 0; y <= ny; y++)
        {
            for (int x = 0; x <= nx; x++)
            {
                int i = y * (nx + 1) + x;
                float fx = x / (float)nx;
                float fy = y / (float)ny;
                pos[i * 3] = fx * 10f;
                pos[i * 3 + 1] = fy * 10f;
                pos[i * 3 + 2] = bumpAmp * MathF.Sin(fx * MathF.PI * 3f) * MathF.Cos(fy * MathF.PI * 3f);
            }
        }
        var idx = new uint[nx * ny * 6];
        int at = 0;
        for (int y = 0; y < ny; y++)
        {
            for (int x = 0; x < nx; x++)
            {
                uint a = (uint)(y * (nx + 1) + x);
                uint b = a + 1;
                uint c = a + (uint)(nx + 1);
                uint d = c + 1;
                idx[at++] = a; idx[at++] = b; idx[at++] = d;
                idx[at++] = a; idx[at++] = d; idx[at++] = c;
            }
        }
        return (pos, idx);
    }

    private static (float[] Positions, uint[] Indices) BuildSphere(int rings, int segments)
    {
        var pos = new List<float>();
        var idx = new List<uint>();
        for (int j = 0; j <= rings; j++)
        {
            for (int i = 0; i <= segments; i++)
            {
                double a = (i % segments) / (double)segments * 2.0 * Math.PI;
                double b = j / (double)rings * Math.PI;
                double s = j == 0 || j == rings ? 0.0 : Math.Sin(b);
                pos.Add((float)(s * Math.Cos(a)));
                pos.Add((float)Math.Cos(b));
                pos.Add((float)(s * Math.Sin(a)));
            }
        }
        for (int j = 0; j < rings; j++)
        {
            for (int i = 0; i < segments; i++)
            {
                uint a = (uint)(j * (segments + 1) + i);
                uint c = a + (uint)(segments + 1);
                if (j > 0) { idx.Add(a); idx.Add(a + 1); idx.Add(c); }
                if (j < rings - 1) { idx.Add(a + 1); idx.Add(c + 1); idx.Add(c); }
            }
        }
        return ([.. pos], [.. idx]);
    }

    private static HashSet<(uint, uint)> CollectBorderEdges(uint[] indices, uint[] remap)
    {
        var counts = new Dictionary<(uint, uint), int>();
        for (int t = 0; t < indices.Length; t += 3)
        {
            uint a = remap[indices[t]], b = remap[indices[t + 1]], c = remap[indices[t + 2]];
            if (a == b || b == c || c == a) continue;
            void Add(uint u, uint v)
            {
                var k = u < v ? (u, v) : (v, u);
                counts[k] = counts.TryGetValue(k, out int cur) ? cur + 1 : 1;
            }
            Add(a, b); Add(b, c); Add(c, a);
        }
        return counts.Where(kv => kv.Value == 1).Select(kv => kv.Key).ToHashSet();
    }

    private static HashSet<(uint, uint)> CollectAllEdges(uint[] indices, uint[] remap)
    {
        var edges = new HashSet<(uint, uint)>();
        for (int t = 0; t < indices.Length; t += 3)
        {
            uint a = remap[indices[t]], b = remap[indices[t + 1]], c = remap[indices[t + 2]];
            void Add(uint u, uint v) => edges.Add(u < v ? (u, v) : (v, u));
            Add(a, b); Add(b, c); Add(c, a);
        }
        return edges;
    }

    [Fact]
    public void GeneratePositionRemapMergesCoincidentAndSignedZeroVertices()
    {
        float[] pos =
        [
            0f, 0f, 0f,
            1f, 2f, 3f,
            -0f, 0f, -0f,
            1f, 2f, 3f,
            4f, 5f, 6f,
        ];
        uint[] remap = MeshOptimizer.GeneratePositionRemap(pos, 5);
        Assert.Equal(new uint[] { 0, 1, 0, 1, 4 }, remap);
        Assert.Empty(MeshOptimizer.GeneratePositionRemap([], 0));
        Assert.Throws<ArgumentException>(() => MeshOptimizer.GeneratePositionRemap(pos[..5], 2));
    }

    [Fact]
    public void BuildMeshletsFlexCoversAllTrianglesWithinLimitsAndProducesValidBounds()
    {
        (float[] pos, uint[] idx) = BuildSphere(16, 32);
        int vCount = pos.Length / 3;
        int maxVerts = 64, minTris = 32, maxTris = 64;

        MeshletBuildResult res = MeshOptimizer.BuildMeshletsFlex(idx, pos, vCount, maxVerts, minTris, maxTris, 0.25f, 2.0f);
        Assert.True(res.Meshlets.Length >= 8);

        // Deterministic across runs.
        MeshletBuildResult res2 = MeshOptimizer.BuildMeshletsFlex(idx, pos, vCount, maxVerts, minTris, maxTris, 0.25f, 2.0f);
        Assert.Equal(res.Meshlets, res2.Meshlets);
        Assert.Equal(res.Vertices, res2.Vertices);
        Assert.Equal(res.Triangles, res2.Triangles);

        var expectedTris = new Dictionary<(uint, uint, uint), int>();
        for (int t = 0; t < idx.Length; t += 3)
        {
            var key = (idx[t], idx[t + 1], idx[t + 2]);
            expectedTris[key] = expectedTris.TryGetValue(key, out int c) ? c + 1 : 1;
        }

        int totalTris = 0;
        var seenTris = new Dictionary<(uint, uint, uint), int>();
        foreach (Meshlet m in res.Meshlets)
        {
            Assert.InRange(m.VertexCount, 1u, (uint)maxVerts);
            Assert.InRange(m.TriangleCount, 1u, (uint)maxTris);
            totalTris += (int)m.TriangleCount;

            ReadOnlySpan<uint> mv = res.Vertices.AsSpan((int)m.VertexOffset, (int)m.VertexCount);
            ReadOnlySpan<byte> mt = res.Triangles.AsSpan((int)m.TriangleOffset, (int)m.TriangleCount * 3);
            for (int t = 0; t < (int)m.TriangleCount; t++)
            {
                byte l0 = mt[t * 3], l1 = mt[t * 3 + 1], l2 = mt[t * 3 + 2];
                Assert.True(l0 < m.VertexCount && l1 < m.VertexCount && l2 < m.VertexCount);
                var key = (mv[l0], mv[l1], mv[l2]);
                seenTris[key] = seenTris.TryGetValue(key, out int c) ? c + 1 : 1;
            }

            MeshletBounds b = MeshOptimizer.ComputeMeshletBounds(mv, mt, (int)m.TriangleCount, pos);
            Assert.True(b.Radius > 0f && float.IsFinite(b.Radius));
            for (int i = 0; i < mv.Length; i++)
            {
                int p = (int)mv[i] * 3;
                var vp = new Vector3(pos[p], pos[p + 1], pos[p + 2]);
                double dist = Math.Sqrt(
                    Math.Pow((double)vp.X - b.Center.X, 2) +
                    Math.Pow((double)vp.Y - b.Center.Y, 2) +
                    Math.Pow((double)vp.Z - b.Center.Z, 2));
                Assert.True(dist <= b.Radius, $"Vertex distance {dist} exceeded bounding sphere radius {b.Radius}.");
            }
            Assert.InRange(b.ConeCutoff, 0f, 1f);
            if (b.ConeCutoff < 1f)
                Assert.Equal(1f, b.ConeAxis.Length(), 4);
        }

        Assert.Equal(idx.Length / 3, totalTris);
        Assert.Equal(expectedTris.Count, seenTris.Count);
        foreach (var (k, v) in expectedTris)
            Assert.Equal(v, seenTris[k]);
    }

    [Fact]
    public void BuildMeshletsFlexHandlesDegenerateAndDisconnectedTriangles()
    {
        float[] pos = [0, 0, 0, 1, 0, 0, 0, 1, 0, 100, 0, 0, 101, 0, 0, 100, 1, 0];
        uint[] idx = [0, 0, 1, 0, 1, 2, 3, 4, 5];
        MeshletBuildResult res = MeshOptimizer.BuildMeshletsFlex(idx, pos, 6, 3, 1, 2, 0.25f, 2.0f);
        Assert.Equal(3, res.Meshlets.Sum(m => (int)m.TriangleCount));
        Assert.Empty(MeshOptimizer.BuildMeshletsFlex([], pos, 6, 16, 4, 16, 0f, 0f).Meshlets);
        Assert.Throws<ArgumentOutOfRangeException>(() => MeshOptimizer.BuildMeshletsFlex(idx, pos, 6, 257, 1, 4, 0f, 0f));
        Assert.Throws<InvalidDataException>(() => MeshOptimizer.BuildMeshletsFlex([0, 1, 99], pos, 6, 16, 1, 4, 0f, 0f));
    }

    [Fact]
    public void BuildMeshletsFlexContinuesPastDisconnectedPocketsBelowMinTriangles()
    {
        (float[] pos, uint[] idx) = BuildSphere(16, 32);
        int vCount = pos.Length / 3;
        MeshletBuildResult res = MeshOptimizer.BuildMeshletsFlex(idx, pos, vCount, 128, 64, 128, 0.25f, 2.0f);
        Assert.InRange(res.Meshlets.Length, 8, 9);
        int undersized = res.Meshlets.Count(m => m.TriangleCount < 64);
        Assert.True(undersized <= 1, $"Expected at most one trailing undersized meshlet, got {undersized} across {res.Meshlets.Length} meshlets.");
    }

    [Fact]
    public void BuildMeshletsFlexHandlesManyDisconnectedTrianglesDeterministicallyInSubLinearFallbackTime()
    {
        const int triCount = 40_000;
        var next = TestBytes.CreateRng(1337);
        float Rand() => next() / 4294967296f * 100f;

        var pos = new float[triCount * 9];
        var idx = new uint[triCount * 3];
        for (int t = 0; t < triCount; t++)
        {
            float ox = Rand(), oy = Rand(), oz = Rand();
            int p = t * 9;
            pos[p] = ox; pos[p + 1] = oy; pos[p + 2] = oz;
            pos[p + 3] = ox + 0.1f; pos[p + 4] = oy; pos[p + 5] = oz;
            pos[p + 6] = ox; pos[p + 7] = oy + 0.1f; pos[p + 8] = oz;
            uint v = (uint)(t * 3);
            idx[t * 3] = v; idx[t * 3 + 1] = v + 1; idx[t * 3 + 2] = v + 2;
        }

        // Warm up JIT on tiny input.
        _ = MeshOptimizer.BuildMeshletsFlex(idx.AsSpan(0, 9), pos, 9, 128, 64, 128, 0.25f, 2.0f);

        var sw = Stopwatch.StartNew();
        MeshletBuildResult first = MeshOptimizer.BuildMeshletsFlex(idx, pos, triCount * 3, 128, 64, 128, 0.25f, 2.0f);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1_000, $"40k disconnected triangles took {sw.ElapsedMilliseconds} ms.");
        Assert.Equal(triCount, first.Meshlets.Sum(static m => (int)m.TriangleCount));

        // Deterministic across runs and valid local indices/bounds.
        MeshletBuildResult second = MeshOptimizer.BuildMeshletsFlex(idx, pos, triCount * 3, 128, 64, 128, 0.25f, 2.0f);
        Assert.Equal(first.Meshlets, second.Meshlets);
        Assert.Equal(first.Vertices, second.Vertices);
        Assert.Equal(first.Triangles, second.Triangles);

        var seen = new bool[triCount];
        foreach (Meshlet m in first.Meshlets)
        {
            Assert.InRange(m.VertexCount, 3u, 128u);
            Assert.InRange(m.TriangleCount, 1u, 128u);
            ReadOnlySpan<uint> mv = first.Vertices.AsSpan((int)m.VertexOffset, (int)m.VertexCount);
            ReadOnlySpan<byte> mt = first.Triangles.AsSpan((int)m.TriangleOffset, (int)m.TriangleCount * 3);
            for (int t = 0; t < (int)m.TriangleCount; t++)
            {
                uint v0 = mv[mt[t * 3]];
                Assert.Equal(0u, v0 % 3u);
                int triIdx = (int)(v0 / 3u);
                Assert.False(seen[triIdx]);
                seen[triIdx] = true;
            }
            MeshletBounds b = MeshOptimizer.ComputeMeshletBounds(mv, mt, (int)m.TriangleCount, pos);
            Assert.True(float.IsFinite(b.Radius) && b.Radius > 0f);
        }
        Assert.All(seen, Assert.True);
    }

    [Fact]
    public void ComputeSphereBoundsEnclosesEveryInputSphereTightly()
    {
        var next = TestBytes.CreateRng(4242);
        float Rand(float lo, float hi) => lo + (next() / 4294967296f) * (hi - lo);

        const int count = 128;
        var centers = new float[count * 3];
        var radii = new float[count];
        for (int i = 0; i < count; i++)
        {
            centers[i * 3] = Rand(-10f, 10f);
            centers[i * 3 + 1] = Rand(-5f, 15f);
            centers[i * 3 + 2] = Rand(-8f, 8f);
            radii[i] = Rand(0.1f, 3f);
        }

        (float cx, float cy, float cz, float r) = MeshOptimizer.ComputeSphereBounds(centers, radii, count);
        for (int i = 0; i < count; i++)
        {
            double dx = (double)centers[i * 3] - cx;
            double dy = (double)centers[i * 3 + 1] - cy;
            double dz = (double)centers[i * 3 + 2] - cz;
            double need = Math.Sqrt(dx * dx + dy * dy + dz * dz) + radii[i];
            Assert.True(need <= r, $"Sphere {i} needs radius {need}, got {r}.");
        }
        // Must be tighter than a trivial bounding box corner sphere (~21).
        Assert.True(r < 22f);

        Assert.Equal((0f, 0f, 0f, 0f), MeshOptimizer.ComputeSphereBounds([], [], 0));
        Assert.Equal((1f, 2f, 3f, 4f), MeshOptimizer.ComputeSphereBounds([1f, 2f, 3f], [4f], 1));
        Assert.Throws<InvalidDataException>(() => MeshOptimizer.ComputeSphereBounds([float.NaN, 0, 0], [1f], 1));
    }

    [Fact]
    public void SimplifyWithAttributesReducesTrianglesWhilePreserving100PercentLockedVerticesAndBorders()
    {
        (float[] pos, uint[] idx) = BuildGrid(16, 16, bumpAmp: 0.4f);
        int vCount = pos.Length / 3;
        uint[] remap = MeshOptimizer.GeneratePositionRemap(pos, vCount);
        HashSet<(uint, uint)> originalBorders = CollectBorderEdges(idx, remap);
        Assert.Equal(64, originalBorders.Count);

        // Also lock an interior cross seam (x == 8).
        var vertexLock = new byte[vCount];
        var lockedVerts = new HashSet<uint>();
        for (int y = 0; y <= 16; y++)
        {
            uint v = (uint)(y * 17 + 8);
            vertexLock[v] = 1;
            lockedVerts.Add(v);
        }

        int targetIndices = idx.Length / 2;
        (uint[] simp, float err) = MeshOptimizer.SimplifyWithAttributes(
            idx, pos, vCount, [], [], vertexLock, targetIndices, 1e30f,
            errorAbsolute: true, lockBorder: true, regularize: true);

        Assert.True(simp.Length % 3 == 0);
        Assert.True(simp.Length < idx.Length * 0.7, $"Expected significant simplification: {simp.Length} vs {idx.Length}.");
        Assert.True(float.IsFinite(err) && err >= 0f);

        // Deterministic output.
        (uint[] simp2, float err2) = MeshOptimizer.SimplifyWithAttributes(
            idx, pos, vCount, [], [], vertexLock, targetIndices, 1e30f,
            errorAbsolute: true, lockBorder: true, regularize: true);
        Assert.Equal(simp, simp2);
        Assert.Equal(err, err2);

        // 100% of locked original vertex indices remain present.
        var usedVerts = simp.ToHashSet();
        foreach (uint lv in lockedVerts)
            Assert.Contains(lv, usedVerts);

        // 100% of original border edges AND locked interior seam edges remain present.
        HashSet<(uint, uint)> simpEdges = CollectAllEdges(simp, remap);
        foreach (var edge in originalBorders)
            Assert.Contains(edge, simpEdges);
        for (int y = 0; y < 16; y++)
        {
            uint a = remap[y * 17 + 8], b = remap[(y + 1) * 17 + 8];
            Assert.Contains(a < b ? (a, b) : (b, a), simpEdges);
        }

        // Exact same border edge set (no new holes opened).
        HashSet<(uint, uint)> simpBorders = CollectBorderEdges(simp, remap);
        Assert.Equal(originalBorders, simpBorders);
    }

    [Fact]
    public void SimplifyWithAttributesRespectsFlatZeroErrorAndClosedSphereErrorBound()
    {
        (float[] flatPos, uint[] flatIdx) = BuildGrid(12, 12, bumpAmp: 0f);
        (uint[] flatSimp, float flatErr) = MeshOptimizer.SimplifyWithAttributes(
            flatIdx, flatPos, flatPos.Length / 3, [], [], [], flatIdx.Length / 2, 1e-4f,
            errorAbsolute: true, lockBorder: true, regularize: true);
        Assert.True(flatSimp.Length <= flatIdx.Length / 2 + 3);
        Assert.True(flatErr < 1e-5f);

        // Closed UV sphere simplification with tight relative error stops early.
        (float[] sPos, uint[] sIdx) = BuildSphere(16, 24);
        (uint[] tight, float tightErr) = MeshOptimizer.SimplifyWithAttributes(
            sIdx, sPos, sPos.Length / 3, [], [], [], sIdx.Length / 4, 0.005f,
            errorAbsolute: false, lockBorder: true, regularize: false);
        Assert.True(tightErr <= 0.005f + 1e-6f);
        Assert.True(tight.Length <= sIdx.Length);

        (uint[] loose, float looseErr) = MeshOptimizer.SimplifyWithAttributes(
            sIdx, sPos, sPos.Length / 3, [], [], [], sIdx.Length / 2, 1e30f,
            errorAbsolute: true, lockBorder: true, regularize: true);
        Assert.True(loose.Length < sIdx.Length * 0.65);
        Assert.True(float.IsFinite(looseErr) && looseErr > 0f);
    }

    [Fact]
    public void SimplifyingACappedCylinderKeepsTheCapAndWallVerticesOnTheirOwnTriangles()
    {
        // A flat top cap and a side wall meet at a sharp rim: each rim position has one vertex per side, with its own normal.
        const int segments = 48;
        var pos = new List<float>();
        var nrm = new List<float>();
        var idx = new List<uint>();
        void Vertex(float x, float y, float z, float nx, float ny, float nz)
        {
            pos.AddRange([x, y, z]);
            nrm.AddRange([nx, ny, nz]);
        }
        for (int s = 0; s <= segments; s++)
        {
            float a = 2f * MathF.PI * s / segments;
            float c = MathF.Cos(a), n = -MathF.Sin(a);
            Vertex(c * 15f, 0f, n * 15f, c, 0f, n);
            Vertex(c * 15f, -1f, n * 15f, c, 0f, n);
        }
        for (uint s = 0; s < segments; s++)
            idx.AddRange([2 * s, 2 * s + 1, 2 * s + 2, 2 * s + 2, 2 * s + 1, 2 * s + 3]);
        uint center = (uint)(pos.Count / 3);
        Vertex(0f, 0f, 0f, 0f, 1f, 0f);
        for (int s = 0; s <= segments; s++)
        {
            float a = 2f * MathF.PI * s / segments;
            Vertex(MathF.Cos(a) * 15f, 0f, -MathF.Sin(a) * 15f, 0f, 1f, 0f);
        }
        for (uint s = 0; s < segments; s++)
            idx.AddRange([center, center + 1 + s, center + 2 + s]);

        float[] positions = [.. pos];
        (uint[] simp, _) = MeshOptimizer.SimplifyWithAttributes(
            [.. idx], positions, positions.Length / 3, [], [], [], idx.Count / 2, 1e30f,
            errorAbsolute: true, lockBorder: true, regularize: true);

        Assert.True(simp.Length < idx.Count, "Expected the cylinder to simplify.");
        for (int t = 0; t < simp.Length; t += 3)
        {
            var p = new Vector3[3];
            for (int k = 0; k < 3; k++)
                p[k] = new Vector3(positions[simp[t + k] * 3], positions[simp[t + k] * 3 + 1], positions[simp[t + k] * 3 + 2]);
            var face = Vector3.Normalize(Vector3.Cross(p[1] - p[0], p[2] - p[0]));
            for (int k = 0; k < 3; k++)
            {
                uint v = simp[t + k];
                var vn = new Vector3(nrm[(int)v * 3], nrm[(int)v * 3 + 1], nrm[(int)v * 3 + 2]);
                Assert.True(Vector3.Dot(face, vn) > 0.5f, $"Triangle {t / 3} facing {face} uses vertex {v} whose normal {vn} belongs to the other side of the rim.");
            }
        }
    }

    [Fact]
    public void CollapsingAPyramidApexOntoItsBaseReportsTheApexHeight()
    {
        // Open square pyramid, apex 1 above the base: the locked border leaves only the apex free to collapse,
        // and the flat square that remains lies exactly 1 below where the apex was.
        float[] positions = [1, 1, 0, -1, 1, 0, -1, -1, 0, 1, -1, 0, 0, 0, 1];
        uint[] indices = [0, 1, 4, 1, 2, 4, 2, 3, 4, 3, 0, 4];

        (uint[] simp, float err) = MeshOptimizer.SimplifyWithAttributes(
            indices, positions, 5, [], [], [], 6, 1e30f,
            errorAbsolute: true, lockBorder: true, regularize: false);

        Assert.Equal(6, simp.Length);
        Assert.DoesNotContain(4u, simp);
        Assert.Equal(1f, err, 1e-5f);
    }

    // A 15-unit disc 0.5 thick: flat top and bottom fans, joined by a smooth quarter-round lip of radius 0.25 at
    // each edge. The first lip ring sits only 0.034 below the top, so position error alone lets the top's edge
    // vertices fold onto it, and the long fan triangles then interpolate the lip's tilted normal across the top.
    internal static (float[] Positions, float[] Normals, uint[] Indices) BuildRoundedTable()
    {
        const int segments = 96;
        const int rings = 7;
        var pos = new List<float>();
        var nrm = new List<float>();
        void Vertex(Vector3 p, Vector3 n)
        {
            pos.AddRange([p.X, p.Y, p.Z]);
            nrm.AddRange([n.X, n.Y, n.Z]);
        }
        Vertex(Vector3.Zero, Vector3.UnitY);
        for (int k = 0; k < rings; k++)
        {
            float t = MathF.PI * k / (rings - 1);
            for (int s = 0; s < segments; s++)
            {
                float a = 2f * MathF.PI * s / segments;
                var radial = new Vector3(MathF.Cos(a), 0f, MathF.Sin(a));
                Vertex(radial * (14.75f + 0.25f * MathF.Sin(t)) + new Vector3(0f, -0.25f + 0.25f * MathF.Cos(t), 0f),
                    radial * MathF.Sin(t) + Vector3.UnitY * MathF.Cos(t));
            }
        }
        uint bottom = (uint)(pos.Count / 3);
        Vertex(new Vector3(0f, -0.5f, 0f), -Vector3.UnitY);
        float[] positions = [.. pos];
        float[] normals = [.. nrm];

        var idx = new List<uint>();
        void Tri(uint a, uint b, uint c)
        {
            if (Vector3.Dot(FaceNormal(positions, a, b, c), Normal(normals, a) + Normal(normals, b) + Normal(normals, c)) < 0f) (b, c) = (c, b);
            idx.AddRange([a, b, c]);
        }
        uint Ring(int k, int s) => (uint)(1 + k * segments + (s % segments));
        for (int s = 0; s < segments; s++)
        {
            Tri(0, Ring(0, s), Ring(0, s + 1));
            Tri(bottom, Ring(rings - 1, s), Ring(rings - 1, s + 1));
            for (int k = 0; k < rings - 1; k++)
            {
                Tri(Ring(k, s), Ring(k, s + 1), Ring(k + 1, s + 1));
                Tri(Ring(k, s), Ring(k + 1, s + 1), Ring(k + 1, s));
            }
        }
        return (positions, normals, [.. idx]);
    }

    internal static Vector3 Normal(float[] normals, uint v) => new(normals[v * 3], normals[v * 3 + 1], normals[v * 3 + 2]);

    internal static Vector3 FaceNormal(float[] positions, uint a, uint b, uint c)
    {
        Vector3 P(uint v) => new(positions[v * 3], positions[v * 3 + 1], positions[v * 3 + 2]);
        return Vector3.Normalize(Vector3.Cross(P(b) - P(a), P(c) - P(a)));
    }

    /// <summary>Asserts every triangle over the table's flat top or bottom (away from the lip) shades with that face's normal only.</summary>
    internal static void AssertFlatTableFacesShadeStraight(float[] positions, float[] normals, uint a, uint b, uint c)
    {
        float cx = (positions[a * 3] + positions[b * 3] + positions[c * 3]) / 3f;
        float cz = (positions[a * 3 + 2] + positions[b * 3 + 2] + positions[c * 3 + 2]) / 3f;
        if (MathF.Sqrt(cx * cx + cz * cz) >= 14f)
            return;
        Vector3 face = FaceNormal(positions, a, b, c);
        foreach (uint v in (uint[])[a, b, c])
            Assert.True(Vector3.Dot(face, Normal(normals, v)) > 0.99f, $"Flat triangle ({a}, {b}, {c}) facing {face} shades vertex {v} with the lip normal {Normal(normals, v)}.");
    }

    [Fact]
    public void SimplifyingARoundedTableKeepsTheFlatTopShadedStraightUp()
    {
        var (positions, normals, indices) = BuildRoundedTable();

        (uint[] simp, _) = MeshOptimizer.SimplifyWithAttributes(
            indices, positions, positions.Length / 3, normals, [0.5f, 0.5f, 0.5f], [], indices.Length / 2, 1e30f,
            errorAbsolute: true, lockBorder: true, regularize: true);

        Assert.True(simp.Length <= indices.Length / 2, "Expected the table to simplify to half.");
        for (int t = 0; t < simp.Length; t += 3)
            AssertFlatTableFacesShadeStraight(positions, normals, simp[t], simp[t + 1], simp[t + 2]);
    }

    [Fact]
    public void SimplifyWithAttributes_AlternatingLockBorderParallelAndDegenerate_AreBitExact()
    {
        (float[] pos, uint[] idx) = BuildGrid(12, 12, bumpAmp: 0.35f);
        int vCount = pos.Length / 3;
        var locks = new byte[vCount];
        for (int y = 0; y <= 12; y++)
            locks[y * 13 + 6] = 1;

        var (openBase, openErr) = MeshOptimizer.SimplifyWithAttributes(
            idx, pos, vCount, [], [], [], idx.Length / 2, 1e30f,
            errorAbsolute: true, lockBorder: false, regularize: true);
        var (lockedBase, lockedErr) = MeshOptimizer.SimplifyWithAttributes(
            idx, pos, vCount, [], [], locks, idx.Length / 2, 1e30f,
            errorAbsolute: true, lockBorder: true, regularize: true);

        Assert.True(openBase.Length < idx.Length);
        Assert.True(lockedBase.Length < idx.Length);

        // Zero-scale early return must leave thread-local scratch clean for subsequent calls.
        float[] collapsedPos = new float[9];
        var (collapsed, collapsedErr) = MeshOptimizer.SimplifyWithAttributes(
            [0, 1, 2, 0, 2, 1], collapsedPos, 3, [], [], [], 3, 1e30f,
            errorAbsolute: true, lockBorder: true, regularize: true);
        Assert.Equal(6, collapsed.Length);
        Assert.Equal(0f, collapsedErr);

        Parallel.For(0, 16, i =>
        {
            if ((i & 1) == 0)
            {
                var (o, oe) = MeshOptimizer.SimplifyWithAttributes(
                    idx, pos, vCount, [], [], [], idx.Length / 2, 1e30f,
                    errorAbsolute: true, lockBorder: false, regularize: true);
                Assert.Equal(openBase, o);
                Assert.Equal(BitConverter.SingleToInt32Bits(openErr), BitConverter.SingleToInt32Bits(oe));
            }
            else
            {
                var (l, le) = MeshOptimizer.SimplifyWithAttributes(
                    idx, pos, vCount, [], [], locks, idx.Length / 2, 1e30f,
                    errorAbsolute: true, lockBorder: true, regularize: true);
                Assert.Equal(lockedBase, l);
                Assert.Equal(BitConverter.SingleToInt32Bits(lockedErr), BitConverter.SingleToInt32Bits(le));
            }
        });
    }

    [Fact]
    public void ComputeMeshletBounds_AtAndAboveStackThreshold_EnclosesVerticesWithValidCone()
    {
        foreach (int count in new[] { 256, 300 })
        {
            var positions = new float[count * 3];
            var verts = new uint[count];
            for (int i = 0; i < count; i++)
            {
                verts[i] = (uint)i;
                float a = i * (MathF.PI * 2f / count);
                positions[i * 3] = MathF.Cos(a) * 2f;
                positions[i * 3 + 1] = MathF.Sin(a) * 2f;
                positions[i * 3 + 2] = 0f;
            }
            var tris = new byte[count * 3];
            for (int t = 0; t < count; t++)
            {
                tris[t * 3] = 0;
                tris[t * 3 + 1] = (byte)(1 + (t % 250));
                tris[t * 3 + 2] = (byte)(2 + (t % 250));
            }

            MeshletBounds b = MeshOptimizer.ComputeMeshletBounds(verts, tris, count, positions);
            Assert.True(float.IsFinite(b.Radius) && b.Radius >= 2f - 1e-4f);
            Assert.InRange(b.ConeCutoff, 0f, 1f);
            for (int i = 0; i < count; i++)
            {
                double dx = (double)positions[i * 3] - b.Center.X;
                double dy = (double)positions[i * 3 + 1] - b.Center.Y;
                double dz = (double)positions[i * 3 + 2] - b.Center.Z;
                Assert.True(Math.Sqrt(dx * dx + dy * dy + dz * dz) <= b.Radius);
            }
        }
    }

    [Fact]
    public void BuildMeshletsFlex_DegenerateTrianglesAfterPooledNonDegenerateRun_StayDeterministic()
    {
        (float[] warmPos, uint[] warmIdx) = BuildSphere(12, 24);
        _ = MeshOptimizer.BuildMeshletsFlex(warmIdx, warmPos, warmPos.Length / 3, 64, 32, 64, 0.25f, 2.0f);

        var (gridPos, gridIdx) = BuildGrid(8, 8, bumpAmp: 0.2f);
        var mixedIdx = new uint[gridIdx.Length + 6];
        Array.Copy(gridIdx, mixedIdx, gridIdx.Length);
        mixedIdx[^6] = 0; mixedIdx[^5] = 0; mixedIdx[^4] = 1;
        mixedIdx[^3] = 2; mixedIdx[^2] = 2; mixedIdx[^1] = 2;

        var first = MeshOptimizer.BuildMeshletsFlex(mixedIdx, gridPos, gridPos.Length / 3, 64, 16, 64, 0.25f, 2.0f);
        var second = MeshOptimizer.BuildMeshletsFlex(mixedIdx, gridPos, gridPos.Length / 3, 64, 16, 64, 0.25f, 2.0f);
        Assert.Equal(first.Meshlets, second.Meshlets);
        Assert.Equal(first.Vertices, second.Vertices);
        Assert.Equal(first.Triangles, second.Triangles);
    }
}
