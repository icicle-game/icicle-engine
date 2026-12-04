using System.Numerics;

namespace Icicle.Render.Pools;

/// <summary>Procedural primitive mesh generators producing clustered <see cref="MeshData"/>.</summary>
public static class Primitives
{
    private static uint[] PackAttributes(IReadOnlyList<Vector2> uvs)
    {
        var words = new uint[3 * uvs.Count];
        for (var i = 0; i < uvs.Count; i++)
        {
            words[3 * i] = BitConverter.SingleToUInt32Bits(uvs[i].X);
            words[3 * i + 1] = BitConverter.SingleToUInt32Bits(uvs[i].Y);
            words[3 * i + 2] = 0xffffffffu;
        }
        return words;
    }

    /// <summary>Splits indexed triangles into meshlet clusters of at most 124 triangles and 64 vertices.</summary>
    public static MeshData BuildMeshData(
        IReadOnlyList<float> positions,
        IReadOnlyList<float> normals,
        IReadOnlyList<Vector2> uvs,
        IReadOnlyList<int> indices,
        IReadOnlyList<Vector2>? uv1s = null)
    {
        var vertCount = positions.Count / 3;
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
        for (var i = 0; i < vertCount; i++)
        {
            var x = positions[i * 3];
            var y = positions[i * 3 + 1];
            var z = positions[i * 3 + 2];
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (z < minZ) minZ = z;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
            if (z > maxZ) maxZ = z;
        }
        if (vertCount == 0)
        {
            minX = minY = minZ = maxX = maxY = maxZ = 0f;
        }

        var clusters = new List<uint>();
        var clusterBounds = new List<float>();
        var clusterVertices = new List<uint>();
        var clusterTriangles = new List<byte>();

        var triCount = indices.Count / 3;
        var t = 0;
        var localMap = new Dictionary<int, int>(64);
        var localVerts = new List<int>(64);
        var localTris = new List<byte>(124 * 3);
        while (t < triCount)
        {
            localMap.Clear();
            localVerts.Clear();
            localTris.Clear();
            float cMinX = float.PositiveInfinity, cMinY = float.PositiveInfinity, cMinZ = float.PositiveInfinity;
            float cMaxX = float.NegativeInfinity, cMaxY = float.NegativeInfinity, cMaxZ = float.NegativeInfinity;

            while (t < triCount && localTris.Count / 3 < 124)
            {
                var i0 = indices[t * 3];
                var i1 = indices[t * 3 + 1];
                var i2 = indices[t * 3 + 2];
                var needed = 0;
                if (!localMap.ContainsKey(i0)) needed++;
                if (i1 != i0 && !localMap.ContainsKey(i1)) needed++;
                if (i2 != i0 && i2 != i1 && !localMap.ContainsKey(i2)) needed++;
                if (localVerts.Count + needed > 64) break;

                Span<int> tri = [i0, i1, i2];
                for (var k = 0; k < 3; k++)
                {
                    var idx = tri[k];
                    if (!localMap.TryGetValue(idx, out var local))
                    {
                        local = localVerts.Count;
                        localMap[idx] = local;
                        localVerts.Add(idx);
                        var x = positions[idx * 3];
                        var y = positions[idx * 3 + 1];
                        var z = positions[idx * 3 + 2];
                        if (x < cMinX) cMinX = x;
                        if (y < cMinY) cMinY = y;
                        if (z < cMinZ) cMinZ = z;
                        if (x > cMaxX) cMaxX = x;
                        if (y > cMaxY) cMaxY = y;
                        if (z > cMaxZ) cMaxZ = z;
                    }
                    localTris.Add((byte)local);
                }
                t++;
            }

            var firstVertex = (uint)clusterVertices.Count;
            // triangle_offset is a byte offset into clusterTriangles (3 bytes per triangle).
            var firstTriangleByte = (uint)clusterTriangles.Count;
            clusters.Add(firstVertex);
            clusters.Add(firstTriangleByte);
            clusters.Add((uint)localVerts.Count);
            clusters.Add((uint)(localTris.Count / 3));
            foreach (var v in localVerts) clusterVertices.Add((uint)v);
            clusterTriangles.AddRange(localTris);

            var cx = 0.5f * (cMinX + cMaxX);
            var cy = 0.5f * (cMinY + cMaxY);
            var cz = 0.5f * (cMinZ + cMaxZ);
            var dx = cMaxX - cx;
            var dy = cMaxY - cy;
            var dz = cMaxZ - cz;
            var r = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            clusterBounds.Add(cx);
            clusterBounds.Add(cy);
            clusterBounds.Add(cz);
            clusterBounds.Add(r);
            clusterBounds.Add(0f);
            clusterBounds.Add(0f);
            clusterBounds.Add(0f);
            clusterBounds.Add(0f);
        }

        var uv1 = new float[vertCount * 2];
        if (uv1s is not null)
        {
            for (var i = 0; i < vertCount; i++)
            {
                uv1[i * 2] = uv1s[i].X;
                uv1[i * 2 + 1] = uv1s[i].Y;
            }
        }
        else
        {
            const float pad = 0.02f;
            const float span = 1f - 2f * pad;
            for (var i = 0; i < vertCount; i++)
            {
                uv1[i * 2] = pad + uvs[i].X * span;
                uv1[i * 2 + 1] = pad + uvs[i].Y * span;
            }
        }

        var posArr = positions as float[] ?? [.. positions];
        var nrmArr = normals as float[] ?? [.. normals];
        return new MeshData
        {
            Bounds = [minX, minY, minZ, maxX, maxY, maxZ],
            Sections = [new MeshSection(0, clusters.Count / 4)],
            Clusters = [.. clusters],
            ClusterBounds = [.. clusterBounds],
            ClusterVertices = [.. clusterVertices],
            ClusterTriangles = [.. clusterTriangles],
            Positions = posArr,
            Normals = nrmArr,
            Attributes = PackAttributes(uvs),
            Uv1 = uv1,
        };
    }

    /// <summary>Creates an axis-aligned 3D box centered at the origin with half-extents <c>(hx, hy, hz)</c>.</summary>
    public static MeshData CreateBox(float hx = 0.5f, float hy = 0.5f, float hz = 0.5f)
    {
        (Vector3 N, Vector3 T, Vector3[] V)[] faces =
        [
            (new(0, 0, 1), new(1, 0, 0), [new(-hx, -hy, hz), new(hx, -hy, hz), new(hx, hy, hz), new(-hx, hy, hz)]),
            (new(0, 0, -1), new(-1, 0, 0), [new(hx, -hy, -hz), new(-hx, -hy, -hz), new(-hx, hy, -hz), new(hx, hy, -hz)]),
            (new(1, 0, 0), new(0, 0, -1), [new(hx, -hy, hz), new(hx, -hy, -hz), new(hx, hy, -hz), new(hx, hy, hz)]),
            (new(-1, 0, 0), new(0, 0, 1), [new(-hx, -hy, -hz), new(-hx, -hy, hz), new(-hx, hy, hz), new(-hx, hy, -hz)]),
            (new(0, 1, 0), new(1, 0, 0), [new(-hx, hy, hz), new(hx, hy, hz), new(hx, hy, -hz), new(-hx, hy, -hz)]),
            (new(0, -1, 0), new(1, 0, 0), [new(-hx, -hy, -hz), new(hx, -hy, -hz), new(hx, -hy, hz), new(-hx, -hy, hz)]),
        ];
        Vector2[] faceUvs = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];

        var positions = new List<float>(24 * 3);
        var normals = new List<float>(24 * 7);
        var uvs = new List<Vector2>(24);
        var uv1s = new List<Vector2>(24);
        var indices = new List<int>(36);

        const float cellW = 1f / 3f;
        const float cellH = 0.5f;
        const float padU = 0.03f * cellW;
        const float padV = 0.03f * cellH;
        const float su = cellW - 2f * padU;
        const float sv = cellH - 2f * padV;

        for (var fi = 0; fi < faces.Length; fi++)
        {
            var (n, t, verts) = faces[fi];
            var col = fi % 3;
            var row = fi / 3;
            var u0 = col * cellW + padU;
            var v0 = row * cellH + padV;
            var baseV = positions.Count / 3;
            for (var i = 0; i < 4; i++)
            {
                var v = verts[i];
                var fu = faceUvs[i];
                positions.Add(v.X); positions.Add(v.Y); positions.Add(v.Z);
                normals.Add(n.X); normals.Add(n.Y); normals.Add(n.Z);
                normals.Add(t.X); normals.Add(t.Y); normals.Add(t.Z); normals.Add(1f);
                uvs.Add(fu);
                uv1s.Add(new Vector2(u0 + fu.X * su, v0 + fu.Y * sv));
            }
            indices.Add(baseV); indices.Add(baseV + 1); indices.Add(baseV + 2);
            indices.Add(baseV); indices.Add(baseV + 2); indices.Add(baseV + 3);
        }
        return BuildMeshData(positions, normals, uvs, indices, uv1s);
    }

    /// <summary>Creates a UV sphere centered at the origin.</summary>
    public static MeshData CreateSphere(float radius = 0.5f, int segments = 24, int rings = 16)
    {
        var seg = Math.Max(4, segments);
        var rng = Math.Max(3, rings);
        var positions = new List<float>((rng + 1) * (seg + 1) * 3);
        var normals = new List<float>((rng + 1) * (seg + 1) * 7);
        var uvs = new List<Vector2>((rng + 1) * (seg + 1));
        var indices = new List<int>(rng * seg * 6);

        for (var r = 0; r <= rng; r++)
        {
            var v = (float)r / rng;
            var theta = MathF.PI * v;
            var sinT = MathF.Sin(theta);
            var cosT = MathF.Cos(theta);
            for (var s = 0; s <= seg; s++)
            {
                var u = (float)s / seg;
                var phi = 2f * MathF.PI * u;
                var nx = sinT * MathF.Cos(phi);
                var ny = cosT;
                var nz = -sinT * MathF.Sin(phi);
                positions.Add(nx * radius); positions.Add(ny * radius); positions.Add(nz * radius);
                normals.Add(nx); normals.Add(ny); normals.Add(nz);
                normals.Add(-MathF.Sin(phi)); normals.Add(0f); normals.Add(-MathF.Cos(phi)); normals.Add(1f);
                uvs.Add(new Vector2(u, v));
            }
        }
        for (var r = 0; r < rng; r++)
        {
            for (var s = 0; s < seg; s++)
            {
                var a = r * (seg + 1) + s;
                var b = a + seg + 1;
                indices.Add(a); indices.Add(b); indices.Add(a + 1);
                indices.Add(a + 1); indices.Add(b); indices.Add(b + 1);
            }
        }
        return BuildMeshData(positions, normals, uvs, indices);
    }

    /// <summary>Creates a horizontal XZ plane facing <c>+Y</c>, centered at the origin.</summary>
    public static MeshData CreatePlane(float width = 1f, float depth = 1f, int subdivX = 1, int subdivZ = 1)
    {
        var sx = Math.Max(1, subdivX);
        var sz = Math.Max(1, subdivZ);
        var positions = new List<float>((sz + 1) * (sx + 1) * 3);
        var normals = new List<float>((sz + 1) * (sx + 1) * 7);
        var uvs = new List<Vector2>((sz + 1) * (sx + 1));
        var indices = new List<int>(sz * sx * 6);

        for (var iz = 0; iz <= sz; iz++)
        {
            var v = (float)iz / sz;
            var z = (v - 0.5f) * depth;
            for (var ix = 0; ix <= sx; ix++)
            {
                var u = (float)ix / sx;
                var x = (u - 0.5f) * width;
                positions.Add(x); positions.Add(0f); positions.Add(z);
                normals.Add(0f); normals.Add(1f); normals.Add(0f);
                normals.Add(1f); normals.Add(0f); normals.Add(0f); normals.Add(1f);
                uvs.Add(new Vector2(u, v));
            }
        }
        for (var iz = 0; iz < sz; iz++)
        {
            for (var ix = 0; ix < sx; ix++)
            {
                var a = iz * (sx + 1) + ix;
                var b = a + sx + 1;
                indices.Add(a); indices.Add(b); indices.Add(a + 1);
                indices.Add(a + 1); indices.Add(b); indices.Add(b + 1);
            }
        }
        return BuildMeshData(positions, normals, uvs, indices);
    }

    /// <summary>Creates a vertical XY quad facing <c>+Z</c>, centered at the origin.</summary>
    public static MeshData CreateQuad(float width = 1f, float height = 1f)
    {
        var hx = width * 0.5f;
        var hy = height * 0.5f;
        float[] positions =
        [
            -hx, -hy, 0f,
             hx, -hy, 0f,
             hx,  hy, 0f,
            -hx,  hy, 0f,
        ];
        float[] normals =
        [
            0f, 0f, 1f, 1f, 0f, 0f, 1f,
            0f, 0f, 1f, 1f, 0f, 0f, 1f,
            0f, 0f, 1f, 1f, 0f, 0f, 1f,
            0f, 0f, 1f, 1f, 0f, 0f, 1f,
        ];
        Vector2[] uvs = [new(0, 1), new(1, 1), new(1, 0), new(0, 0)];
        int[] indices = [0, 1, 2, 0, 2, 3];
        return BuildMeshData(positions, normals, uvs, indices);
    }

    /// <summary>Creates a vertical Y-axis cylinder with top and bottom caps centered at the origin.</summary>
    public static MeshData CreateCylinder(float radius = 0.5f, float height = 1f, int segments = 24)
    {
        var seg = Math.Max(3, segments);
        var halfH = height * 0.5f;
        var positions = new List<float>();
        var normals = new List<float>();
        var uvs = new List<Vector2>();
        var indices = new List<int>();

        // Side wall
        var sideBase = 0;
        for (var row = 0; row <= 1; row++)
        {
            var y = row == 0 ? halfH : -halfH;
            var v = (float)row;
            for (var s = 0; s <= seg; s++)
            {
                var u = (float)s / seg;
                var phi = 2f * MathF.PI * u;
                var nx = MathF.Cos(phi);
                var nz = -MathF.Sin(phi);
                positions.Add(nx * radius); positions.Add(y); positions.Add(nz * radius);
                normals.Add(nx); normals.Add(0f); normals.Add(nz);
                normals.Add(-MathF.Sin(phi)); normals.Add(0f); normals.Add(-MathF.Cos(phi)); normals.Add(1f);
                uvs.Add(new Vector2(u, v));
            }
        }
        for (var s = 0; s < seg; s++)
        {
            var a = sideBase + s;
            var b = a + seg + 1;
            indices.Add(a); indices.Add(b); indices.Add(a + 1);
            indices.Add(a + 1); indices.Add(b); indices.Add(b + 1);
        }

        // Top (+Y) and bottom (-Y) caps
        for (var cap = 0; cap < 2; cap++)
        {
            var isTop = cap == 0;
            var y = isTop ? halfH : -halfH;
            var ny = isTop ? 1f : -1f;
            var center = positions.Count / 3;
            positions.Add(0f); positions.Add(y); positions.Add(0f);
            normals.Add(0f); normals.Add(ny); normals.Add(0f);
            normals.Add(1f); normals.Add(0f); normals.Add(0f); normals.Add(1f);
            uvs.Add(new Vector2(0.5f, 0.5f));

            var ringBase = positions.Count / 3;
            for (var s = 0; s <= seg; s++)
            {
                var phi = 2f * MathF.PI * s / seg;
                var cx = MathF.Cos(phi);
                var cz = -MathF.Sin(phi);
                positions.Add(cx * radius); positions.Add(y); positions.Add(cz * radius);
                normals.Add(0f); normals.Add(ny); normals.Add(0f);
                normals.Add(1f); normals.Add(0f); normals.Add(0f); normals.Add(1f);
                uvs.Add(new Vector2(0.5f + 0.5f * cx, 0.5f + 0.5f * cz));
            }
            for (var s = 0; s < seg; s++)
            {
                if (isTop)
                {
                    indices.Add(center); indices.Add(ringBase + s); indices.Add(ringBase + s + 1);
                }
                else
                {
                    indices.Add(center); indices.Add(ringBase + s + 1); indices.Add(ringBase + s);
                }
            }
        }

        return BuildMeshData(positions, normals, uvs, indices);
    }

    /// <summary>Creates a vertical Y-axis capsule centered at the origin.</summary>
    public static MeshData CreateCapsule(float radius = 0.35f, float halfHeight = 0.55f, int segments = 20, int hemiRings = 6)
    {
        var seg = Math.Max(4, segments);
        var hr = Math.Max(2, hemiRings);
        var totalRings = hr * 2 + 1;
        var positions = new List<float>((totalRings + 1) * (seg + 1) * 3);
        var normals = new List<float>((totalRings + 1) * (seg + 1) * 7);
        var uvs = new List<Vector2>((totalRings + 1) * (seg + 1));
        var indices = new List<int>(totalRings * seg * 6);

        for (var r = 0; r <= totalRings; r++)
        {
            var isTop = r <= hr;
            var theta = isTop
                ? MathF.PI * 0.5f * r / hr
                : MathF.PI * 0.5f + MathF.PI * 0.5f * (r - hr - 1) / hr;
            var yOffset = isTop ? halfHeight : -halfHeight;
            var sinT = MathF.Sin(theta);
            var cosT = MathF.Cos(theta);
            var v = (float)r / totalRings;
            for (var s = 0; s <= seg; s++)
            {
                var u = (float)s / seg;
                var phi = 2f * MathF.PI * u;
                var nx = sinT * MathF.Cos(phi);
                var ny = cosT;
                var nz = -sinT * MathF.Sin(phi);
                positions.Add(nx * radius); positions.Add(ny * radius + yOffset); positions.Add(nz * radius);
                normals.Add(nx); normals.Add(ny); normals.Add(nz);
                normals.Add(-MathF.Sin(phi)); normals.Add(0f); normals.Add(-MathF.Cos(phi)); normals.Add(1f);
                uvs.Add(new Vector2(u, v));
            }
        }
        for (var r = 0; r < totalRings; r++)
        {
            for (var s = 0; s < seg; s++)
            {
                var a = r * (seg + 1) + s;
                var b = a + seg + 1;
                indices.Add(a); indices.Add(b); indices.Add(a + 1);
                indices.Add(a + 1); indices.Add(b); indices.Add(b + 1);
            }
        }
        return BuildMeshData(positions, normals, uvs, indices);
    }
}
