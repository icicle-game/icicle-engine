using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Icicle.Importers.Tests;

public sealed class MeshSdfBakerTests
{
    private sealed record CorpusMesh(float[] Positions, uint[] Indices, float[]? Uvs = null, int Resolution = 0);

    private static string FormatJsDouble(double v)
    {
        if (v == 0.0)
            return "0";
        double abs = Math.Abs(v);
        string s = v.ToString("G", CultureInfo.InvariantCulture);
        if (s.Contains('E', StringComparison.Ordinal))
        {
            int eIdx = s.IndexOf('E', StringComparison.Ordinal);
            int exp = int.Parse(s[(eIdx + 1)..], CultureInfo.InvariantCulture);
            if (exp is >= -6 and < 21)
            {
                string sign = v < 0 ? "-" : "";
                string mantissa = s[(v < 0 ? 1 : 0)..eIdx].Replace(".", "", StringComparison.Ordinal);
                if (exp < 0)
                    return $"{sign}0.{new string('0', -exp - 1)}{mantissa}";
                int wholeDigits = exp + 1;
                if (wholeDigits >= mantissa.Length)
                    return $"{sign}{mantissa}{new string('0', wholeDigits - mantissa.Length)}";
                return $"{sign}{mantissa[..wholeDigits]}.{mantissa[wholeDigits..]}";
            }
            string expStr = exp >= 0 ? $"e+{exp}" : $"e{exp}";
            return s[..eIdx] + expStr;
        }
        _ = abs;
        return s;
    }

    private static string SdfDigest(MeshSdfResult? sdf)
    {
        if (sdf is null)
            return "null";
        string json = $"{{\"min\":[{FormatJsDouble(sdf.MinX)},{FormatJsDouble(sdf.MinY)},{FormatJsDouble(sdf.MinZ)}]," +
                      $"\"max\":[{FormatJsDouble(sdf.MaxX)},{FormatJsDouble(sdf.MaxY)},{FormatJsDouble(sdf.MaxZ)}]," +
                      $"\"dims\":[{sdf.SizeX},{sdf.SizeY},{sdf.SizeZ}]," +
                      $"\"maxDist\":{FormatJsDouble(sdf.MaxDistance)}," +
                      $"\"flags\":{sdf.Flags}}}";
        byte[] headerBytes = Encoding.UTF8.GetBytes(json);
        byte[] voxelBytes = MemoryMarshal.AsBytes(sdf.Voxels.AsSpan()).ToArray();
        return TestHelpers.Sha256Prefix(headerBytes, voxelBytes);
    }

    private static CorpusMesh Box(double sx, double sy, double sz, double at = 0.0, int resolution = 0)
    {
        double[] size = [sx, sy, sz];
        var pos = new float[24];
        for (int i = 0; i < 24; i++)
        {
            int corner = i / 3;
            int axis = i % 3;
            pos[i] = (float)(at + ((corner & (1 << axis)) != 0 ? 0.5 : -0.5) * size[axis]);
        }
        uint[] idx =
        [
            0, 2, 1, 1, 2, 3, 4, 5, 6, 5, 7, 6, 0, 1, 4, 1, 5, 4,
            2, 6, 3, 3, 6, 7, 0, 4, 2, 2, 4, 6, 1, 3, 5, 3, 7, 5,
        ];
        return new CorpusMesh(pos, idx, null, resolution);
    }

    private static CorpusMesh Sphere(int rings, int segments, Func<double, double, double, double>? radius = null, int resolution = 0)
    {
        var pos = new List<float>();
        var uvs = new List<float>();
        var idx = new List<uint>();
        for (int j = 0; j <= rings; j++)
        {
            for (int i = 0; i <= segments; i++)
            {
                double a = (i % segments) / (double)segments * 2.0 * Math.PI;
                double b = j / (double)rings * Math.PI;
                double s = j == 0 || j == rings ? 0.0 : Math.Sin(b);
                double x = s * Math.Cos(a), y = Math.Cos(b), z = s * Math.Sin(a);
                double r = radius is null ? 1.0 : radius(x, y, z);
                pos.Add((float)(x * r));
                pos.Add((float)(y * r));
                pos.Add((float)(z * r));
                uvs.Add((float)(i / (double)segments));
                uvs.Add((float)(j / (double)rings));
            }
        }
        for (int j = 0; j < rings; j++)
        {
            for (int i = 0; i < segments; i++)
            {
                uint a = (uint)(j * (segments + 1) + i);
                uint c = a + (uint)segments + 1u;
                if (j > 0) { idx.Add(a); idx.Add(a + 1); idx.Add(c); }
                if (j < rings - 1) { idx.Add(a + 1); idx.Add(c + 1); idx.Add(c); }
            }
        }
        return new CorpusMesh([.. pos], [.. idx], [.. uvs], resolution);
    }

    private static double Bumps(double x, double y, double z) =>
        1.5 + 0.2 * Math.Sin(5 * x + 1.3 * y) * Math.Cos(4 * y - z) + 0.07 * Math.Sin(17 * x + 3 * z);

    private static CorpusMesh Soup(int count, double size, uint? seed = null, int resolution = 0)
    {
        var next = TestHelpers.CreateRng(seed ?? (uint)count);
        double Unit() => next() / 4294967296.0;
        var pos = new float[count * 9];
        for (int t = 0; t < count; t++)
        {
            double ax = Unit() * 4.0, ay = Unit() * 2.0, az = Unit() * 3.0;
            for (int k = 0; k < 9; k++)
                pos[t * 9 + k] = (float)((k % 3 == 0 ? ax : k % 3 == 1 ? ay : az) + Unit() * size);
        }
        var idx = new uint[count * 3];
        for (int i = 0; i < idx.Length; i++)
            idx[i] = (uint)i;
        var uvs = new float[count * 6];
        for (int i = 0; i < uvs.Length; i++)
            uvs[i] = (float)(Unit() * 6.0 - 3.0);
        return new CorpusMesh(pos, idx, uvs, resolution);
    }

    private static CorpusMesh SingleTriangle(double at = 0.0) => new(
        [(float)at, (float)at, (float)at, (float)(1.0 + at), (float)(0.3 + at), (float)at, (float)at, (float)(1.0 + at), (float)(0.2 + at)],
        [0, 1, 2]);

    private static CorpusMesh Spokes(int count, uint seed)
    {
        var next = TestHelpers.CreateRng(seed);
        double Unit() => next() / 4294967296.0 - 0.5;
        var pos = new float[count * 9];
        for (int t = 0; t < count; t++)
        {
            float e0 = (float)(Unit() * 1000.0);
            float e1 = (float)(Unit() * 1000.0);
            float e2 = (float)(Unit() * 1000.0);
            pos[t * 9 + 0] = (float)(Unit() * 1e-13);
            pos[t * 9 + 1] = (float)(Unit() * 1e-13);
            pos[t * 9 + 2] = (float)(Unit() * 1e-13);
            pos[t * 9 + 3] = e0;
            pos[t * 9 + 4] = e1;
            pos[t * 9 + 5] = e2;
            pos[t * 9 + 6] = e0 / 2f;
            pos[t * 9 + 7] = e1 / 2f;
            pos[t * 9 + 8] = e2 / 2f;
        }
        var idx = Enumerable.Range(0, count * 3).Select(i => (uint)i).ToArray();
        return new CorpusMesh(pos, idx, null, 16);
    }

    private static CorpusMesh Ribbon(int size)
    {
        uint At(int i, int j) => (uint)(j * (size + 1) + i);
        var pos = new List<float>();
        var idx = new List<uint>();
        for (int j = 0; j <= size; j++)
        {
            for (int i = 0; i <= size; i++)
            {
                double angle = j / (double)size * 20.0 + i / (double)size * 3.0;
                pos.Add((float)(Math.Cos(angle) * 2.0));
                pos.Add((float)(j / (double)size * 4.0));
                pos.Add((float)(Math.Sin(angle) * 2.0));
                if (i == size || j == size)
                    continue;
                idx.Add(At(i, j)); idx.Add(At(i + 1, j)); idx.Add(At(i, j + 1));
                idx.Add(At(i + 1, j)); idx.Add(At(i + 1, j + 1)); idx.Add(At(i, j + 1));
            }
        }
        return new CorpusMesh([.. pos], [.. idx], null, 16);
    }

    [Fact]
    public void MatchesGoldenDigestsAcrossMeshCorpus()
    {
        CorpusMesh ball = Sphere(10, 16);
        CorpusMesh some = Soup(400, 0.8);
        CorpusMesh hardBall = Sphere(9, 18, Bumps); // round(sqrt(300/4)) = 9

        CorpusMesh HardTriangles(int count, Func<int, Func<double>, double[]> fn)
        {
            var next = TestHelpers.CreateRng((uint)count);
            double Unit() => next() / 4294967296.0;
            var pos = new float[count * 9];
            for (int t = 0; t < count; t++)
            {
                double[] v = fn(t, Unit);
                for (int k = 0; k < 9; k++)
                    pos[t * 9 + k] = (float)v[k];
            }
            var idx = Enumerable.Range(0, count * 3).Select(i => (uint)i).ToArray();
            var uvs = new float[count * 6];
            for (int i = 0; i < uvs.Length; i++)
                uvs[i] = (float)Unit();
            return new CorpusMesh(pos, idx, uvs, 16);
        }

        double[] quadCorners = [0, 0, 0, 1, 0, 0.1, 1, 1, 0.2, 0, 0, 0, 1, 1, 0.2, 0, 1, 0.1];
        CorpusMesh Quads(Func<double, int, int, Func<double>, double> move) =>
            HardTriangles(300, (t, unit) =>
            {
                var r = new double[9];
                int baseOff = (t % 2) * 9;
                for (int i = 0; i < 9; i++)
                    r[i] = move(quadCorners[baseOff + i], t >> 1, i, unit);
                return r;
            });

        CorpusMesh farTri = SingleTriangle(1e6);
        uint ballVertOffset = (uint)(hardBall.Positions.Length / 3);
        var outlier = new CorpusMesh(
            [.. hardBall.Positions, .. farTri.Positions],
            [.. hardBall.Indices, .. farTri.Indices.Select(i => i + ballVertOffset)],
            null, 16);

        var oddUvs = new float[ball.Uvs!.Length];
        for (int i = 0; i < oddUvs.Length; i++)
        {
            float v = ball.Uvs[i];
            oddUvs[i] = (i % 6) switch
            {
                0 => v,
                1 => float.NaN,
                2 => v * 40f - 20f,
                3 => float.PositiveInfinity,
                4 => -v,
                _ => 1e9f * v,
            };
        }

        var cases = new (string Name, CorpusMesh Mesh, string Expected)[]
        {
            ("box", Box(1, 1, 1, resolution: 16), "57d562ad016e00de"),
            ("box-of-fine-voxels", Box(1, 1, 1, resolution: 64), "f8282a5a5b93efe1"),
            ("box-of-too-many-voxels", Box(1, 0.4, 0.2, resolution: 999), "f097ac379347f088"),
            ("box-of-few-voxels", Box(2, 1, 0.5, resolution: 1), "cefcf5eb42124f6b"),
            ("box-of-a-fraction-of-voxels", Box(2, 1, 0.5, resolution: 12), "4f8dad07f62ee0e6"),
            ("slab", Box(10, 3, 0.2), "9a006543170fdd68"),
            ("flat-box", Box(10, 3, 0.001), "72809125d1bda095"),
            ("far-box", Box(1, 1, 1, at: 1e5, resolution: 20), "33edb6140af951ec"),
            ("small-box", Box(2e-5, 1e-5, 3e-5), "8ca8b8e7524c9675"),
            ("no-larger-than-nothing", Box(1e-8, 1e-8, 1e-8), "null"),
            ("huge-box", Box(1e6, 3e6, 2e6), "6079fb32478e4e9f"),
            ("ball", ball with { Resolution = 24 }, "3445a79bafe544fb"),
            ("ball-without-uvs", ball with { Uvs = null }, "b0f20121ed7278c7"),
            ("ball-of-few-uvs", ball with { Uvs = ball.Uvs[..100] }, "2effab5f8da957ee"),
            ("ball-with-a-hole", ball with { Indices = ball.Indices[..^24] }, "d4a04f92bb3936e1"),
            ("half-a-ball", ball with { Indices = ball.Indices[..(ball.Indices.Length / 2)] }, "0c2a1cb1d5f053ba"),
            ("inside-out-ball", ball with { Indices = ball.Indices.Reverse().ToArray() }, "b92fc72502490833"),
            ("ball-of-a-flipped-triangle", ball with { Indices = [.. ball.Indices[3..], ball.Indices[2], ball.Indices[1], ball.Indices[0]] }, "e18b4224ce0f12e3"),
            ("ball-without-its-last-index", ball with { Indices = ball.Indices[..^1] }, "e859d8179fe154b5"),
            ("ball-of-odd-uvs", ball with { Uvs = oddUvs }, "e43c969b13c90b7f"),
            ("plane", new CorpusMesh([-1, 0, -1, 1, 0, -1, 1, 0, 1, -1, 0, 1], [0, 2, 1, 0, 3, 2], [0, 0, 1, 0, 1, 1, 0, 1]), "35284aaf01c9b72f"),
            ("triangle", SingleTriangle(), "75e66b268ad9a5aa"),
            ("degenerate-triangles", new CorpusMesh([0, 0, 0, 1, 1, 1, 2, 2, 2, 5, 5, 5], [0, 1, 2, 0, 0, 3]), "null"),
            ("ball-and-degenerate-triangles", ball with { Indices = [0, 0, 5, .. ball.Indices[..300], 7, 7, 7, .. ball.Indices[300..]] }, "8f45497fa28b481a"),
            ("soup", some, "16dc182182e18f9d"),
            ("dense-soup", Soup(3000, 0.3, resolution: 32), "642563068e3aa5de"),
            ("spokes", Spokes(8, 50), "6aa50e784928cd40"),
            ("repeated-triangle", some with { Indices = Enumerable.Range(0, 900).Select(i => (uint)(i % 3)).ToArray() }, "7a33500866be39e1"),
            ("empty", some with { Indices = [] }, "null"),
            ("outlier", outlier, "d04fbae22226dcb2"),
            ("far-ball", hardBall with { Positions = hardBall.Positions.Select((v, i) => (float)(v * 20.0 + (i % 3 != 0 ? 0.0 : 5e6))).ToArray(), Resolution = 16 }, "d852c943f8e6ca65"),
            ("same-quad", Quads((v, _, _, _) => v), "a3f010f3a53f6d9e"),
            ("nearly-the-same-quad", Quads((v, _, _, u) => v + u() * 1e-6), "754834821dcab51f"),
            ("stacked-quads", Quads((v, t, i, _) => v + (i % 3 == 2 ? t * 1e-6 : 0.0)), "4950666fba0ff7d6"),
            ("fan", HardTriangles(300, (t, _) =>
            {
                double a0 = t * (2.0 * Math.PI / 300.0);
                double a1 = (t + 1) * (2.0 * Math.PI / 300.0);
                return [0, 0, 0, Math.Cos(a0), -1, Math.Sin(a0), Math.Cos(a1), -1, Math.Sin(a1)];
            }), "33b769938a172ca7"),
            ("twisted-strips", HardTriangles(300, (t, _) =>
            {
                int strip = t >> 1;
                double a = strip / 150.0 * 2.0 * Math.PI;
                double b = (strip + 1) / 150.0 * 2.0 * Math.PI;
                double cAng = (t % 2 != 0) ? b : a + 2.0;
                double cY = (t % 2 != 0) ? -5.0 : 5.0;
                return [Math.Cos(a), -5, Math.Sin(a), Math.Cos(b + 2), 5, Math.Sin(b + 2), Math.Cos(cAng), cY, Math.Sin(cAng)];
            }), "89405dcd1c360baf"),
            ("twisted-ribbon", Ribbon(12), "1d299405d057b959"),
            ("needles", HardTriangles(300, (_, u) =>
            {
                double ax = u() * 2, ay = u() * 2, az = u() * 2;
                double bx = u() * 2, by = u() * 2, bz = u() * 2;
                return [ax, ay, az, bx, by, bz, bx + (u() - 0.5) * 1e-4, by + (u() - 0.5) * 1e-4, bz + (u() - 0.5) * 1e-4];
            }), "5a70179b5c6d6aa9"),
        };

        var all = new List<byte[]>();
        foreach (var (name, mesh, expected) in cases)
        {
            MeshSdfResult? sdf = MeshSdfBaker.Bake(mesh.Positions, mesh.Indices, mesh.Uvs ?? ReadOnlySpan<float>.Empty, mesh.Resolution);
            Assert.Equal((name, expected), (name, SdfDigest(sdf)));
            all.Add(Encoding.UTF8.GetBytes(expected));
        }
        TestHelpers.AssertBakedDigests([(15, ["6d59790160a0c55d"])], TestHelpers.Sha256Prefix([.. all]));
    }

    [Fact]
    public void SingleSidedShellSetsFlagAndUnitCubeMatchesBruteForceWithinQuantization()
    {
        // Single-sided plane gets flags == 1.
        MeshSdfResult? plane = MeshSdfBaker.Bake(
            [-1, 0, -1, 1, 0, -1, 1, 0, 1, -1, 0, 1],
            [0, 2, 1, 0, 3, 2]);
        Assert.NotNull(plane);
        Assert.Equal(1u, plane.Flags);

        // Closed unit cube matches analytical SDF within 1/32767 * maxDistance.
        CorpusMesh cube = Box(1, 1, 1, resolution: 16);
        MeshSdfResult? sdf = MeshSdfBaker.Bake(cube.Positions, cube.Indices, resolution: 16);
        Assert.NotNull(sdf);
        Assert.Equal(0u, sdf.Flags);
        Assert.Equal((16, 16, 16), (sdf.SizeX, sdf.SizeY, sdf.SizeZ));

        double tol = sdf.MaxDistance / 32767.0 + 1e-9;
        for (int iz = 0; iz < sdf.SizeZ; iz++)
        {
            double pz = sdf.MinZ + (iz + 0.5) / sdf.SizeZ * (sdf.MaxZ - sdf.MinZ);
            for (int iy = 0; iy < sdf.SizeY; iy++)
            {
                double py = sdf.MinY + (iy + 0.5) / sdf.SizeY * (sdf.MaxY - sdf.MinY);
                for (int ix = 0; ix < sdf.SizeX; ix++)
                {
                    double px = sdf.MinX + (ix + 0.5) / sdf.SizeX * (sdf.MaxX - sdf.MinX);
                    double qx = Math.Abs(px) - 0.5;
                    double qy = Math.Abs(py) - 0.5;
                    double qz = Math.Abs(pz) - 0.5;
                    double outDist = Math.Sqrt(Math.Pow(Math.Max(qx, 0), 2) + Math.Pow(Math.Max(qy, 0), 2) + Math.Pow(Math.Max(qz, 0), 2));
                    double inDist = Math.Min(Math.Max(qx, Math.Max(qy, qz)), 0.0);
                    double exact = outDist + inDist;
                    (double got, _, _) = MeshSdfBaker.UnpackVoxel(sdf.Voxels[(iz * sdf.SizeY + iy) * sdf.SizeX + ix], sdf.MaxDistance);
                    Assert.True(Math.Abs(got - exact) <= tol, $"At ({ix},{iy},{iz}): got {got}, exact {exact}, tol {tol}");
                }
            }
        }
    }

    [Fact]
    public void RejectsOutOfRangeIndicesAndNonFiniteReferencedVertices()
    {
        CorpusMesh ball = Sphere(6, 8);
        uint[] badIdx = (uint[])ball.Indices.Clone();
        badIdx[7] = (uint)(ball.Positions.Length / 3);
        Assert.Throws<InvalidDataException>(() => MeshSdfBaker.Bake(ball.Positions, badIdx));

        badIdx[7] = uint.MaxValue;
        Assert.Throws<InvalidDataException>(() => MeshSdfBaker.Bake(ball.Positions, badIdx));
        Assert.Throws<InvalidDataException>(() => MeshSdfBaker.Bake([], ball.Indices));

        float[] nanPos = (float[])ball.Positions.Clone();
        nanPos[31] = float.NaN;
        Assert.Throws<InvalidDataException>(() => MeshSdfBaker.Bake(nanPos, ball.Indices));

        float[] infPos = (float[])ball.Positions.Clone();
        infPos[31] = float.NegativeInfinity;
        Assert.Throws<InvalidDataException>(() => MeshSdfBaker.Bake(infPos, ball.Indices));

        Assert.Throws<ArgumentOutOfRangeException>(() => MeshSdfBaker.Bake(ball.Positions, ball.Indices, resolution: -1));

        // Unused non-finite vertex is ignored.
        float[] withUnused = [.. ball.Positions, float.NaN, float.PositiveInfinity, 0f];
        Assert.Equal(SdfDigest(MeshSdfBaker.Bake(ball.Positions, ball.Indices)), SdfDigest(MeshSdfBaker.Bake(withUnused, ball.Indices)));
    }

    [Fact]
    public void HandlesExtremeScalesDeeplyNestedTrianglesAndMatchesBruteForceOnSoup()
    {
        CorpusMesh ball = Sphere(6, 8);
        foreach (float scale in new[] { 1e-30f, 1e-6f, 1e12f, 1e37f })
        {
            float[] scaled = ball.Positions.Select(v => v * scale).ToArray();
            MeshSdfResult? res = MeshSdfBaker.Bake(scaled, ball.Indices, resolution: 8);
            if (res is not null)
                Assert.True(double.IsFinite(res.MaxDistance));
        }

        // Deeply nested triangles where every spatial halving peels off one triangle.
        CorpusMesh nested = Soup(300, 1.0);
        for (int i = 0; i < nested.Positions.Length; i++)
            nested.Positions[i] = (float)(nested.Positions[i] * Math.ScaleB(1.0, 90 - i / 9));
        MeshSdfResult? nestedSdf = MeshSdfBaker.Bake(nested.Positions, nested.Indices, nested.Uvs, resolution: 8);
        Assert.NotNull(nestedSdf);
        Assert.NotEmpty(nestedSdf.Voxels);

        // Compare BVH SDF on random thin soup against brute-force per-triangle distance (error <= maxDist/32767).
        CorpusMesh thinSoup = Soup(40, 0.9, seed: 99, resolution: 8);
        MeshSdfResult? sdf = MeshSdfBaker.Bake(thinSoup.Positions, thinSoup.Indices, resolution: 8);
        Assert.NotNull(sdf);
        Assert.Equal(1u, sdf.Flags);
        double longest = 0;
        for (int k = 0; k < 3; k++)
        {
            double lo = Enumerable.Range(0, thinSoup.Positions.Length / 3).Min(v => (double)thinSoup.Positions[v * 3 + k]);
            double hi = Enumerable.Range(0, thinSoup.Positions.Length / 3).Max(v => (double)thinSoup.Positions[v * 3 + k]);
            longest = Math.Max(longest, hi - lo);
        }
        double shell = Math.Min(0.5 * (longest / 8.0), 0.05);
        double tol = sdf.MaxDistance / 32767.0 + 1e-9;
        for (int iz = 0; iz < sdf.SizeZ; iz++)
        {
            double pz = sdf.MinZ + (iz + 0.5) / sdf.SizeZ * (sdf.MaxZ - sdf.MinZ);
            for (int iy = 0; iy < sdf.SizeY; iy++)
            {
                double py = sdf.MinY + (iy + 0.5) / sdf.SizeY * (sdf.MaxY - sdf.MinY);
                for (int ix = 0; ix < sdf.SizeX; ix++)
                {
                    double px = sdf.MinX + (ix + 0.5) / sdf.SizeX * (sdf.MaxX - sdf.MinX);
                    double bestSq = double.PositiveInfinity;
                    for (int t = 0; t < thinSoup.Indices.Length; t += 3)
                    {
                        double dSq = PointTriangleDistSq(px, py, pz, thinSoup.Positions, (int)thinSoup.Indices[t] * 3, (int)thinSoup.Indices[t + 1] * 3, (int)thinSoup.Indices[t + 2] * 3);
                        if (dSq < bestSq) bestSq = dSq;
                    }
                    double exact = Math.Sqrt(bestSq) - shell;
                    (double got, _, _) = MeshSdfBaker.UnpackVoxel(sdf.Voxels[(iz * sdf.SizeY + iy) * sdf.SizeX + ix], sdf.MaxDistance);
                    Assert.True(Math.Abs(got - exact) <= tol);
                }
            }
        }
    }

    private static double PointTriangleDistSq(double px, double py, double pz, float[] p, int ia, int ib, int ic)
    {
        double ax = p[ia], ay = p[ia + 1], az = p[ia + 2];
        double bx = p[ib], by = p[ib + 1], bz = p[ib + 2];
        double cx = p[ic], cy = p[ic + 1], cz = p[ic + 2];
        double abx = bx - ax, aby = by - ay, abz = bz - az;
        double acx = cx - ax, acy = cy - ay, acz = cz - az;
        double apx = px - ax, apy = py - ay, apz = pz - az;
        double d1 = abx * apx + aby * apy + abz * apz, d2 = acx * apx + acy * apy + acz * apz;
        if (d1 <= 0 && d2 <= 0) return apx * apx + apy * apy + apz * apz;
        double bpx = px - bx, bpy = py - by, bpz = pz - bz;
        double d3 = abx * bpx + aby * bpy + abz * bpz, d4 = acx * bpx + acy * bpy + acz * bpz;
        if (d3 >= 0 && d4 <= d3) return bpx * bpx + bpy * bpy + bpz * bpz;
        double vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        {
            double v = d1 / (d1 - d3);
            double dx = px - (ax + v * abx), dy = py - (ay + v * aby), dz = pz - (az + v * abz);
            return dx * dx + dy * dy + dz * dz;
        }
        double cpx = px - cx, cpy = py - cy, cpz = pz - cz;
        double d5 = abx * cpx + aby * cpy + abz * cpz, d6 = acx * cpx + acy * cpy + acz * cpz;
        if (d6 >= 0 && d5 <= d6) return cpx * cpx + cpy * cpy + cpz * cpz;
        double vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        {
            double w = d2 / (d2 - d6);
            double dx = px - (ax + w * acx), dy = py - (ay + w * acy), dz = pz - (az + w * acz);
            return dx * dx + dy * dy + dz * dz;
        }
        double va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
        {
            double w = (d4 - d3) / (d4 - d3 + (d5 - d6));
            double dx = px - (bx + w * (cx - bx)), dy = py - (by + w * (cy - by)), dz = pz - (bz + w * (cz - bz));
            return dx * dx + dy * dy + dz * dz;
        }
        double denom = 1.0 / (va + vb + vc);
        double bv = vb * denom, bw = vc * denom;
        double fx = px - (ax + abx * bv + acx * bw), fy = py - (ay + aby * bv + acy * bw), fz = pz - (az + abz * bv + acz * bw);
        return fx * fx + fy * fy + fz * fz;
    }
}
