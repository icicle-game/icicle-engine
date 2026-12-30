using System.Diagnostics;
using Icicle.Tests;

namespace Icicle.Importers.Tests;

public sealed class TangentGeneratorTests
{
    private static (float[] Positions, float[] Normals, float[] Uvs) BuildDome(int count, bool mirrored = false)
    {
        var pos = new float[count * 9];
        var norm = new float[count * 9];
        var uv = new float[count * 6];
        for (int t = 0; t < count; t++)
        {
            double mid = t + 0.5 < count * 0.75 && t + 0.5 > count * 0.25 ? -1.0 : 1.0;
            double uvSign = mirrored ? mid : 1.0;

            void WriteRim(int cornerIdx, int i)
            {
                double angle = (i % count) / (double)count * 2.0 * Math.PI;
                double x = Math.Cos(angle), z = Math.Sin(angle);
                pos[cornerIdx * 3] = (float)x;
                pos[cornerIdx * 3 + 1] = -0.5f;
                pos[cornerIdx * 3 + 2] = (float)z;
                norm[cornerIdx * 3] = (float)(x * 0.6);
                norm[cornerIdx * 3 + 1] = 0.8f;
                norm[cornerIdx * 3 + 2] = (float)(z * 0.6);
                uv[cornerIdx * 2] = (float)(uvSign * x);
                uv[cornerIdx * 2 + 1] = (float)z;
            }

            int c0 = t * 3;
            pos[c0 * 3] = 0f; pos[c0 * 3 + 1] = 0f; pos[c0 * 3 + 2] = 0f;
            norm[c0 * 3] = 0f; norm[c0 * 3 + 1] = 1f; norm[c0 * 3 + 2] = 0f;
            uv[c0 * 2] = 0f; uv[c0 * 2 + 1] = 0f;
            WriteRim(c0 + 1, t + 1);
            WriteRim(c0 + 2, t);
        }
        return (pos, norm, uv);
    }

    private static void AssertAllUnitOrthogonal(float[] tangents, float[] normals, float tol = 1e-4f)
    {
        int corners = normals.Length / 3;
        Assert.Equal(corners * 4, tangents.Length);
        for (int c = 0; c < corners; c++)
        {
            float tx = tangents[c * 4], ty = tangents[c * 4 + 1], tz = tangents[c * 4 + 2], tw = tangents[c * 4 + 3];
            float nx = normals[c * 3], ny = normals[c * 3 + 1], nz = normals[c * 3 + 2];
            double len = Math.Sqrt((double)tx * tx + (double)ty * ty + (double)tz * tz);
            Assert.True(Math.Abs(len - 1.0) < tol, $"Corner {c} tangent length {len} not unit.");
            Assert.True(tw is 1f or -1f, $"Corner {c} handedness {tw} not +-1.");
            double nLen = Math.Sqrt((double)nx * nx + (double)ny * ny + (double)nz * nz);
            if (nLen > 0 && double.IsFinite(nLen))
            {
                double dot = (tx * nx + ty * ny + tz * nz) / nLen;
                Assert.True(Math.Abs(dot) < tol, $"Corner {c} tangent not orthogonal to normal (dot={dot}).");
            }
        }
    }

    [Fact]
    public void MirroredUvQuadMatchesGltfBitangentConvention()
    {
        // First triangle maps u -> +x, v -> -y => tangent (1, 0, 0, +1) so cross(N, T) * w = +y = -v.
        // Second triangle mirrors UV (u -> -y, v -> +x) => tangent (0, -1, 0, -1) so cross(N, T) * w = -x = -v.
        float[] pos =
        [
            0, 0, 0, 1, 0, 0, 0, 1, 0,
            0, 1, 0, 1, 0, 0, 1, 1, 0,
        ];
        float[] norm =
        [
            0, 0, 1, 0, 0, 1, 0, 0, 1,
            0, 0, 1, 0, 0, 1, 0, 0, 1,
        ];
        float[] uv =
        [
            0, 1, 1, 1, 0, 0,
            0, 0, 1, 1, 0, 1,
        ];
        float[] t = TangentGenerator.GenerateCornerTangents(pos, norm, uv);
        AssertAllUnitOrthogonal(t, norm);
        for (int c = 0; c < 3; c++)
        {
            Assert.Equal(1f, t[c * 4], 4);
            Assert.Equal(0f, t[c * 4 + 1], 4);
            Assert.Equal(0f, t[c * 4 + 2], 4);
            Assert.Equal(1f, t[c * 4 + 3]);
        }
        for (int c = 3; c < 6; c++)
        {
            Assert.Equal(0f, t[c * 4], 4);
            Assert.Equal(-1f, t[c * 4 + 1], 4);
            Assert.Equal(0f, t[c * 4 + 2], 4);
            Assert.Equal(-1f, t[c * 4 + 3]);
        }
    }

    [Fact]
    public void GeneratesUnitOrthogonalTangentsForTetrahedronCubeAndHugeCoordinates()
    {
        // Unit tetrahedron.
        float[] tv = [0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1];
        int[] tf = [0, 2, 1, 0, 1, 3, 1, 2, 3, 2, 0, 3];
        var tPos = new float[tf.Length * 3];
        var tNorm = new float[tf.Length * 3];
        var tUv = new float[tf.Length * 2];
        for (int f = 0; f < 4; f++)
        {
            int i0 = tf[f * 3], i1 = tf[f * 3 + 1], i2 = tf[f * 3 + 2];
            double ax = tv[i1 * 3] - tv[i0 * 3], ay = tv[i1 * 3 + 1] - tv[i0 * 3 + 1], az = tv[i1 * 3 + 2] - tv[i0 * 3 + 2];
            double bx = tv[i2 * 3] - tv[i0 * 3], by = tv[i2 * 3 + 1] - tv[i0 * 3 + 1], bz = tv[i2 * 3 + 2] - tv[i0 * 3 + 2];
            double nx = ay * bz - az * by, ny = az * bx - ax * bz, nz = ax * by - ay * bx;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            for (int c = 0; c < 3; c++)
            {
                int vi = tf[f * 3 + c];
                int dst = (f * 3 + c) * 3;
                tPos[dst] = tv[vi * 3]; tPos[dst + 1] = tv[vi * 3 + 1]; tPos[dst + 2] = tv[vi * 3 + 2];
                tNorm[dst] = (float)(nx / len); tNorm[dst + 1] = (float)(ny / len); tNorm[dst + 2] = (float)(nz / len);
                tUv[(f * 3 + c) * 2] = c == 1 ? 1f : 0f;
                tUv[(f * 3 + c) * 2 + 1] = c == 2 ? 1f : 0f;
            }
        }
        float[] tetT = TangentGenerator.GenerateCornerTangents(tPos, tNorm, tUv);
        AssertAllUnitOrthogonal(tetT, tNorm);

        // Huge coordinates past 2^126 are scaled by 1/4 without overflow or NaN.
        float big = MathF.ScaleB(1.0f, 127);
        float[] farPos = [0, 0, 0, big, 0, 0, 0, big, 0];
        float[] farNorm = [0, 0, 1, 0, 0, 1, 0, 0, 1];
        float[] farUv = [0, 1, 1, 1, 0, 0];
        float[] farT = TangentGenerator.GenerateCornerTangents(farPos, farNorm, farUv);
        AssertAllUnitOrthogonal(farT, farNorm);
        Assert.Equal(1f, farT[0], 4);
        Assert.Equal(1f, farT[3]);

        // Degenerate zero-area, zero-UV, and non-finite triangles still get valid orthogonal unit tangents.
        float[] degPos = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0];
        float[] degNorm = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1];
        float[] degUv = [0, 0, 0, 0, 0, 0, float.NaN, 0, 1, 0, 0, 1];
        float[] degT = TangentGenerator.GenerateCornerTangents(degPos, degNorm, degUv);
        AssertAllUnitOrthogonal(degT, degNorm);

        // Empty input returns empty array; mismatched lengths throw.
        Assert.Empty(TangentGenerator.GenerateCornerTangents([], [], []));
        Assert.Throws<ArgumentException>(() => TangentGenerator.GenerateCornerTangents(new float[3], new float[3], new float[2]));
        Assert.Throws<ArgumentException>(() => TangentGenerator.GenerateCornerTangents(new float[9], new float[6], new float[6]));
        Assert.Throws<ArgumentException>(() => TangentGenerator.GenerateCornerTangents(new float[9], new float[9], new float[4]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HighValenceStarDomeUsesFastLinearPathAndAgreesWithMikkTSpace(bool mirrored)
    {
        var small = BuildDome(4000, mirrored);
        float[] expected = TangentGenerator.GenerateCornerTangents(small.Positions, small.Normals, small.Uvs);
        AssertAllUnitOrthogonal(expected, small.Normals);

        var large = BuildDome(70_000, mirrored);
        var sw = Stopwatch.StartNew();
        float[] actual = TangentGenerator.GenerateCornerTangents(large.Positions, large.Normals, large.Uvs);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 5_000, $"70k star dome took {sw.ElapsedMilliseconds} ms (expected fast linear fallback).");
        AssertAllUnitOrthogonal(actual, large.Normals);

        // Deterministic across runs.
        Assert.Equal(actual, TangentGenerator.GenerateCornerTangents(large.Positions, large.Normals, large.Uvs));

        // Sampled sectors agree closely between MikkTSpace (4k) and linear fallback (70k).
        for (int t = 0; t < 4000; t++)
        {
            int at = (int)Math.Floor((t + 0.5) / 4000.0 * 70_000.0) * 12;
            for (int k = 0; k < 12; k++)
                Assert.True(MathF.Abs(actual[at + k] - expected[t * 12 + k]) < 0.01f, $"Mismatch at sector {t}, comp {k}: {actual[at + k]} vs {expected[t * 12 + k]}");
        }
    }

    [Fact]
    public void DisconnectedBowTieFansKeepSeparateGroups()
    {
        // Two triangles touching only at (0,0,0) with same normal/uv at (0,0,0) and same orientation,
        // but rotated 90 degrees in UV space: because they share no edge, MikkTSpace keeps them separate.
        float[] pos =
        [
            0, 0, 0, 1, 0, 0, 0, 1, 0,
            0, 0, 0, -1, 0, 0, 0, -1, 0,
        ];
        float[] norm =
        [
            0, 0, 1, 0, 0, 1, 0, 0, 1,
            0, 0, 1, 0, 0, 1, 0, 0, 1,
        ];
        float[] uv =
        [
            0, 0, 1, 0, 0, -1,
            0, 0, 0, -1, -1, 0,
        ];
        float[] t = TangentGenerator.GenerateCornerTangents(pos, norm, uv);
        AssertAllUnitOrthogonal(t, norm);
        // Triangle 0 tangent = (+1, 0, 0), triangle 1 tangent = (0, +1, 0).
        Assert.Equal(1f, t[0], 4);
        Assert.Equal(0f, t[1], 4);
        Assert.Equal(0f, t[12], 4);
        Assert.Equal(1f, t[13], 4);
    }

    [Fact]
    public void ManyCollapsedTrianglesInheritMatchingVertexTangents()
    {
        var dome = BuildDome(400);
        float[] baseTangents = TangentGenerator.GenerateCornerTangents(dome.Positions, dome.Normals, dome.Uvs);
        const int extra = 9000;
        int totalTris = 400 + extra;
        var pos = new float[totalTris * 9];
        var norm = new float[totalTris * 9];
        var uv = new float[totalTris * 6];
        Array.Copy(dome.Positions, pos, dome.Positions.Length);
        Array.Copy(dome.Normals, norm, dome.Normals.Length);
        Array.Copy(dome.Uvs, uv, dome.Uvs.Length);

        var next = TestBytes.CreateRng(7);
        int[] donorCorner = new int[extra];
        for (int i = 0; i < extra; i++)
        {
            int src = (int)(next() % (400 * 3));
            donorCorner[i] = src;
            int dstTri = 400 + i;
            for (int c = 0; c < 3; c++)
            {
                int dst = dstTri * 3 + c;
                Array.Copy(dome.Positions, src * 3, pos, dst * 3, 3);
                Array.Copy(dome.Normals, src * 3, norm, dst * 3, 3);
                Array.Copy(dome.Uvs, src * 2, uv, dst * 2, 2);
            }
        }

        float[] tangents = TangentGenerator.GenerateCornerTangents(pos, norm, uv);
        AssertAllUnitOrthogonal(tangents, norm);
        for (int i = 0; i < extra; i++)
        {
            int d = donorCorner[i] * 4;
            int got = (400 + i) * 12;
            Assert.Equal(baseTangents[d], tangents[got]);
            Assert.Equal(baseTangents[d + 1], tangents[got + 1]);
            Assert.Equal(baseTangents[d + 2], tangents[got + 2]);
            Assert.Equal(baseTangents[d + 3], tangents[got + 3]);
        }
    }
}
