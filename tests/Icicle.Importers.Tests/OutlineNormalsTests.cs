using System.Numerics;
using Icicle.Render.Pools;

namespace Icicle.Importers.Tests;

public sealed class OutlineNormalsTests
{
    private static (float[] Positions, uint[] Indices, Vector3[] FaceNormals) BuildHardCube()
    {
        var positions = new List<float>(24 * 3);
        var indices = new List<uint>(36);
        var faceNormals = new List<Vector3>(24);
        (int A, int B)[] corners = [(-1, -1), (1, -1), (1, 1), (-1, 1)];
        float[] p = new float[3];
        float[] n = new float[3];

        for (int axis = 0; axis < 3; axis++)
        {
            foreach (int s in new[] { 1, -1 })
            {
                Array.Clear(n);
                n[axis] = s;
                var normal = new Vector3(n[0], n[1], n[2]);
                uint baseVertex = (uint)(positions.Count / 3);
                foreach (var (a, b) in corners)
                {
                    p[axis] = s;
                    p[(axis + 1) % 3] = a;
                    p[(axis + 2) % 3] = b;
                    positions.Add(p[0]);
                    positions.Add(p[1]);
                    positions.Add(p[2]);
                    faceNormals.Add(normal);
                }
                if (s > 0)
                    indices.AddRange([baseVertex, baseVertex + 1, baseVertex + 2, baseVertex, baseVertex + 2, baseVertex + 3]);
                else
                    indices.AddRange([baseVertex, baseVertex + 2, baseVertex + 1, baseVertex, baseVertex + 3, baseVertex + 2]);
            }
        }
        return ([.. positions], [.. indices], [.. faceNormals]);
    }

    [Fact]
    public void HardCubeCoincidentVerticesShareOneOutwardSmoothNormal()
    {
        var (positions, indices, faceNormals) = BuildHardCube();
        uint[] outline = OutlineNormals.Bake(positions, [indices]);

        Assert.Equal(24, outline.Length);

        var byPosition = new Dictionary<(float, float, float), List<int>>();
        for (int v = 0; v < 24; v++)
        {
            var key = (positions[v * 3], positions[v * 3 + 1], positions[v * 3 + 2]);
            if (!byPosition.TryGetValue(key, out var list))
                byPosition[key] = list = [];
            list.Add(v);
        }

        Assert.Equal(8, byPosition.Count);
        foreach (var (pos, verts) in byPosition)
        {
            Assert.Equal(3, verts.Count);
            Assert.Single(verts.Select(v => outline[v]).Distinct());

            Vector3 decoded = Octahedral.Decode(outline[verts[0]]);
            // Each quad is split into two triangles along its diagonal, so incident triangle counts
            // at a corner are either 1 or 2 per face; every incident face still gets dot > 0.4.
            Assert.InRange(decoded.Length(), 0.999f, 1.001f);
            foreach (int v in verts)
                Assert.True(Vector3.Dot(decoded, faceNormals[v]) > 0.4f);
        }
    }

    [Fact]
    public void NegativeZeroMatchesPositiveZeroPosition()
    {
        float[] positions =
        [
            0f, 0f, 0f,   1f, 0f, 0f,   0f, 1f, 0f,
            -0f, 0f, 0f,  0f, 1f, 0f,   0f, 0f, 1f,
        ];
        uint[] indices = [0, 1, 2, 3, 4, 5];

        uint[] outline = OutlineNormals.Bake(positions, [indices]);
        Assert.Equal(outline[0], outline[3]);
    }

    [Fact]
    public void IsolatedOrDegenerateVertexGetsNoOutlineNormalSentinel()
    {
        float[] positions = [0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f];
        uint[] indices = [0, 1, 2];

        uint[] outline = OutlineNormals.Bake(positions, [indices]);
        Assert.All(outline, packed => Assert.Equal(Octahedral.NoOutlineNormal, packed));
    }

    [Fact]
    public void OutOfRangeIndexThrows()
    {
        float[] positions = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f];
        uint[] indices = [0, 1, 3];

        Assert.Throws<ArgumentOutOfRangeException>(() => OutlineNormals.Bake(positions, [indices]));
    }
}
