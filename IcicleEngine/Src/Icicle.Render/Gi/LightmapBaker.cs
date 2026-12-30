using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Pools;
using Icicle.Render.Textures;

namespace Icicle.Render.Gi;

public sealed record LightmapBakeMaterial
{
    public (float R, float G, float B) Albedo { get; init; } = (0.8f, 0.8f, 0.8f);
    public (float R, float G, float B) Emissive { get; init; } = (0f, 0f, 0f);
    public BakedTexture? BaseColorTexture { get; init; }
    public BakedTexture? EmissiveTexture { get; init; }
    public uint BaseColorUvSet { get; init; }
    public uint EmissiveUvSet { get; init; }
    public (float X, float Y) UvScale { get; init; } = (1f, 1f);
    public (float X, float Y) UvOffset { get; init; } = (0f, 0f);
    public bool DoubleSided { get; init; }
    /// <summary>Light passes as if the surface were not there. It still receives a lightmap.</summary>
    public bool Transparent { get; init; }
}

/// <summary>One mesh in the Scene that a bake computes light for, or that stands in its way.</summary>
public sealed record LightmapBakeInstance
{
    /// <summary>A number of your own by which <see cref="LightmapBakeResult.Allocations"/> names the instance.</summary>
    public required ulong Id { get; init; }
    /// <summary>Its shape.</summary>
    public required MeshData Mesh { get; init; }
    /// <summary>The world matrix as three rows of four numbers, with the position in 3, 7 and 11.</summary>
    public required float[] World { get; init; }
    /// <summary>The linear color of its surface, when it has no <see cref="SectionMaterials"/>.</summary>
    public (float R, float G, float B) Albedo { get; init; } = (0.8f, 0.8f, 0.8f);
    /// <summary>The linear light that its surface gives off, when it has no <see cref="SectionMaterials"/>.</summary>
    public (float R, float G, float B) Emissive { get; init; } = (0f, 0f, 0f);
    public IReadOnlyList<LightmapBakeMaterial>? SectionMaterials { get; init; }
    public bool CastShadow { get; init; } = true;
    /// <summary>Whether it gets a lightmap; without one it only blocks and reflects light for the others.</summary>
    public bool ReceiveLightmap { get; init; } = true;
    public float Scale { get; init; } = 1f;
}

/// <summary>A box in the Scene where the bake is finer.</summary>
/// <param name="Bounds">Its least X, Y and Z, then its greatest, in meters.</param>
/// <param name="TexelScale">How many times finer lightmaps are in it, from 0.1; where boxes overlap the greatest counts.</param>
/// <param name="ProbeSpacing">Meters between light probes, from 0.25, and 0 for that of the settings; where boxes that name one overlap the smallest counts.</param>
public sealed record LightmapImportanceRegion(float[] Bounds, float TexelScale, float ProbeSpacing);

/// <summary>How fine a bake is, and how long it takes.</summary>
public sealed record LightmapBakeSettings
{
    public int AtlasSize { get; init; } = 256;
    public float TexelsPerUnit { get; init; } = 4f;
    /// <summary>Rays that each texel of a lightmap sends out, from 1 to 512; a light probe sends 8 to 32 of them.</summary>
    public int Samples { get; init; } = 32;
    /// <summary>How often light is reflected on its way to a lightmap or a light probe, from 0 to 6.</summary>
    public int Bounces { get; init; } = 2;
    public bool BakeDirect { get; init; }
    public float ProbeSpacing { get; init; } = 2f;
    /// <summary>The most light probes a grid can have, from 8 to 65536; a grid that would need more has them further apart.</summary>
    public int ProbeBudget { get; init; } = LightmapBaker.MaxProbes;
    public float MaxRange { get; init; } = LightmapUv.DefaultRgbMMax;
    public bool Denoise { get; init; } = true;
}

/// <summary>What <see cref="LightmapBaker"/> computes lightmaps and light probes from.</summary>
public sealed record LightmapBakeInput
{
    /// <summary>The meshes of the Scene.</summary>
    public required IReadOnlyList<LightmapBakeInstance> Instances { get; init; }
    /// <summary>The lights of the Scene.</summary>
    public IReadOnlyList<SceneLight> Lights { get; init; } = [];
    /// <summary>
    /// The linear light that comes from straight above where nothing is in the way; it blends into <see cref="GroundColor"/>
    /// below.
    /// </summary>
    public (float R, float G, float B) SkyColor { get; init; } = (0.2f, 0.25f, 0.35f);
    /// <summary>The linear light that comes from straight below where nothing is in the way.</summary>
    public (float R, float G, float B) GroundColor { get; init; } = (0.08f, 0.07f, 0.06f);
    /// <summary>Boxes that are baked finer; when there are any, light probes stand only in them.</summary>
    public IReadOnlyList<LightmapImportanceRegion> ImportanceVolumes { get; init; } = [];
    /// <summary>How fine the bake is.</summary>
    public LightmapBakeSettings Settings { get; init; } = new();
}

public readonly record struct LightmapAllocation(
    int Atlas,
    (float ScaleU, float ScaleV, float OffsetU, float OffsetV) St,
    int WidthPx,
    int HeightPx);

/// <summary>One baked lightmap.</summary>
/// <param name="Size">Texels along each side.</param>
/// <param name="Linear">The light as red, green and blue for each texel.</param>
/// <param name="Rgbm">The same as four bytes for each texel: a color, and in alpha the part of <paramref name="MaxRange"/> it is multiplied by.</param>
/// <param name="Texture">The Texture that shows it.</param>
/// <param name="MaxRange">The brightest light its bytes can hold.</param>
public sealed record BakedLightmapAtlas(int Size, float[] Linear, byte[] Rgbm, BakedTexture Texture, float MaxRange);

/// <summary>Uniform 3D volumetric irradiance probe grid (<c>E / pi</c> linear RGB per probe).</summary>
/// <param name="Origin">The place of the first probe in the world.</param>
/// <param name="Spacing">Meters between two probes on each axis.</param>
/// <param name="Dims">How many probes there are on each axis.</param>
/// <param name="Irradiance">Red, green and blue for each probe, first along X, then Y, then Z.</param>
public sealed record LightmapProbeGrid(
    (float X, float Y, float Z) Origin,
    (float X, float Y, float Z) Spacing,
    (int X, int Y, int Z) Dims,
    float[] Irradiance);

public sealed record LightmapBakeStats(
    int AtlasCount,
    int AtlasSize,
    int BakedEntities,
    int ProbeCount,
    int TotalTriangles,
    int BakedTexels,
    double AverageIrradiance,
    bool BakeDirect);

/// <summary>What a bake computed.</summary>
/// <param name="Atlases">The lightmaps.</param>
/// <param name="Allocations">Where in the lightmaps each instance is, by its <see cref="LightmapBakeInstance.Id"/>.</param>
/// <param name="Probes">The light probes, for <see cref="LightmapBaker.SampleProbes"/>: a grid for each box that asks for a distance of its own, the closest first, and last the one around all. Empty when there was no mesh.</param>
/// <param name="Stats">How large it all became.</param>
public sealed record LightmapBakeResult(
    IReadOnlyList<BakedLightmapAtlas> Atlases,
    IReadOnlyDictionary<ulong, LightmapAllocation> Allocations,
    IReadOnlyList<LightmapProbeGrid> Probes,
    LightmapBakeStats Stats);

public readonly record struct ProbeSample(
    (float R, float G, float B) Irradiance,
    bool InsideBounds);

/// <summary>
/// Deterministic CPU raytraced multi-bounce lightmap and 3D volumetric light probe baker.
/// Computes linear irradiance in <c>E / pi</c> units using a median-split BVH, PCG hashing,
/// stratified cosine-weighted hemisphere bounces, edge-preserving bilateral denoising, and gutter dilation.
/// </summary>
public static class LightmapBaker
{
    private const double InvPi = 1.0 / Math.PI;
    private const double TwoPi = Math.PI * 2.0;
    private const float RayEps = 1e-4f;
    public const int MaxProbes = 1024;

    private static readonly double[] SrgbToLinearLut = BuildSrgbToLinearLut();

    private static double[] BuildSrgbToLinearLut()
    {
        var lut = new double[256];
        for (var i = 0; i < 256; i++)
        {
            var c = i / 255.0;
            lut[i] = c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return lut;
    }

    private readonly struct BakeMaterial(
        double ar, double ag, double ab,
        double er, double eg, double eb,
        BakedTexture? baseColorTex,
        BakedTexture? emissiveTex,
        double uvScaleX, double uvScaleY,
        double uvOffsetX, double uvOffsetY,
        bool baseColorUv1, bool emissiveUv1,
        bool doubleSided)
    {
        public readonly double Ar = ar, Ag = ag, Ab = ab;
        public readonly double Er = er, Eg = eg, Eb = eb;
        public readonly BakedTexture? BaseColorTexture = baseColorTex;
        public readonly BakedTexture? EmissiveTexture = emissiveTex;
        public readonly double UvScaleX = uvScaleX, UvScaleY = uvScaleY;
        public readonly double UvOffsetX = uvOffsetX, UvOffsetY = uvOffsetY;
        public readonly bool BaseColorUv1 = baseColorUv1, EmissiveUv1 = emissiveUv1;
        public readonly bool DoubleSided = doubleSided;
        public readonly bool HasAlbedo = ar > 0.0 || ag > 0.0 || ab > 0.0;
        public readonly bool IsEmissive = er > 0.0 || eg > 0.0 || eb > 0.0;
    }

    // Hot 36-byte float ray-intersection geometry separated from full shading triangle attributes.
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct RayTriangle(
        float p0x, float p0y, float p0z,
        float e1x, float e1y, float e1z,
        float e2x, float e2y, float e2z)
    {
        public readonly float P0x = p0x, P0y = p0y, P0z = p0z;
        public readonly float E1x = e1x, E1y = e1y, E1z = e1z;
        public readonly float E2x = e2x, E2y = e2y, E2z = e2z;
    }

    private readonly record struct BakeTexel(
        int AtlasIdx,
        int Tx,
        int Ty,
        double Wx, double Wy, double Wz,
        double Nx, double Ny, double Nz);

    private readonly struct WorldTriangle
    {
        public readonly double P0x, P0y, P0z;
        public readonly double E1x, E1y, E1z;
        public readonly double E2x, E2y, E2z;
        public readonly double N0x, N0y, N0z;
        public readonly double N1x, N1y, N1z;
        public readonly double N2x, N2y, N2z;
        public readonly double Fnx, Fny, Fnz;
        public readonly double U0, V0, U1, V1, U2, V2;
        public readonly double Uv0x0, Uv0y0, Uv0x1, Uv0y1, Uv0x2, Uv0y2;
        public readonly int MaterialIndex;
        public readonly double Area;
        public readonly bool CastShadow;
        public readonly bool IsEmissive;
        public readonly double MinX, MinY, MinZ, MaxX, MaxY, MaxZ;
        public readonly double Cx, Cy, Cz;

        public WorldTriangle(
            double p0x, double p0y, double p0z,
            double e1x, double e1y, double e1z,
            double e2x, double e2y, double e2z,
            double n0x, double n0y, double n0z,
            double n1x, double n1y, double n1z,
            double n2x, double n2y, double n2z,
            double fnx, double fny, double fnz,
            double u0, double v0, double u1, double v1, double u2, double v2,
            double uv0x0, double uv0y0, double uv0x1, double uv0y1, double uv0x2, double uv0y2,
            int materialIndex,
            double area,
            bool castShadow,
            bool isEmissive,
            double minX, double minY, double minZ,
            double maxX, double maxY, double maxZ,
            double cx, double cy, double cz)
        {
            P0x = p0x; P0y = p0y; P0z = p0z;
            E1x = e1x; E1y = e1y; E1z = e1z;
            E2x = e2x; E2y = e2y; E2z = e2z;
            N0x = n0x; N0y = n0y; N0z = n0z;
            N1x = n1x; N1y = n1y; N1z = n1z;
            N2x = n2x; N2y = n2y; N2z = n2z;
            Fnx = fnx; Fny = fny; Fnz = fnz;
            U0 = u0; V0 = v0; U1 = u1; V1 = v1; U2 = u2; V2 = v2;
            Uv0x0 = uv0x0; Uv0y0 = uv0y0;
            Uv0x1 = uv0x1; Uv0y1 = uv0y1;
            Uv0x2 = uv0x2; Uv0y2 = uv0y2;
            MaterialIndex = materialIndex;
            Area = area;
            CastShadow = castShadow;
            IsEmissive = isEmissive;
            MinX = minX; MinY = minY; MinZ = minZ;
            MaxX = maxX; MaxY = maxY; MaxZ = maxZ;
            Cx = cx; Cy = cy; Cz = cz;
        }
    }

    private readonly record struct EmissiveTriangle(
        int TriIndex,
        double Area,
        double Prob,
        double Cdf);

    private readonly record struct BvhNode(
        float MinX, float MinY, float MinZ,
        float MaxX, float MaxY, float MaxZ,
        int Left, int Right, int First, int Count);

    private struct RayHit
    {
        public int TriIndex;
        public float T, U, V;
    }

    private sealed class WorkingAtlas(int size, int gutter)
    {
        public readonly float[] Linear = new float[size * size * 3];
        public readonly byte[] Valid = new byte[size * size];
        public int CursorX = gutter;
        public int CursorY = gutter;
        public int RowHeight;
    }

    private static double PcgHash(uint x)
    {
        var state = unchecked(x * 747796405u + 2891336453u);
        var word = unchecked(((state >> (int)((state >> 28) + 4u)) ^ state) * 277803737u);
        state = (word >> 22) ^ word;
        return state / 4294967296.0;
    }

    private static uint HashSeed(uint a, int b, int c, int d)
    {
        unchecked
        {
            var h = a * 374761393u;
            h ^= (uint)b * 668265263u;
            h ^= (uint)c * 2147483647u;
            h ^= (uint)d * 1274126177u;
            return h;
        }
    }

    private static (BvhNode[] Nodes, uint[] Order, RayTriangle[] RayTris, byte[] RayCastShadow) BuildBvh(WorldTriangle[] allTris)
    {
        var bvhIndices = new List<uint>(allTris.Length);
        for (var i = 0; i < allTris.Length; i++)
        {
            if (allTris[i].CastShadow || allTris[i].IsEmissive) bvhIndices.Add((uint)i);
        }
        var order = bvhIndices.ToArray();
        var nodes = new List<BvhNode>();
        if (order.Length == 0) return ([], order, [], []);

        int Build(int first, int count)
        {
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
            double cMinX = double.PositiveInfinity, cMinY = double.PositiveInfinity, cMinZ = double.PositiveInfinity;
            double cMaxX = double.NegativeInfinity, cMaxY = double.NegativeInfinity, cMaxZ = double.NegativeInfinity;
            for (var i = first; i < first + count; i++)
            {
                ref readonly var t = ref allTris[(int)order[i]];
                var tMinX = (float)t.MinX; var tMinY = (float)t.MinY; var tMinZ = (float)t.MinZ;
                var tMaxX = (float)t.MaxX; var tMaxY = (float)t.MaxY; var tMaxZ = (float)t.MaxZ;
                if (tMinX < minX) minX = tMinX; if (tMinY < minY) minY = tMinY; if (tMinZ < minZ) minZ = tMinZ;
                if (tMaxX > maxX) maxX = tMaxX; if (tMaxY > maxY) maxY = tMaxY; if (tMaxZ > maxZ) maxZ = tMaxZ;
                if (t.Cx < cMinX) cMinX = t.Cx; if (t.Cy < cMinY) cMinY = t.Cy; if (t.Cz < cMinZ) cMinZ = t.Cz;
                if (t.Cx > cMaxX) cMaxX = t.Cx; if (t.Cy > cMaxY) cMaxY = t.Cy; if (t.Cz > cMaxZ) cMaxZ = t.Cz;
            }
            var idx = nodes.Count;
            if (count <= 4)
            {
                nodes.Add(new BvhNode(minX, minY, minZ, maxX, maxY, maxZ, -1, -1, first, count));
                return idx;
            }
            double ex = cMaxX - cMinX, ey = cMaxY - cMinY, ez = cMaxZ - cMinZ;
            var axis = ex >= ey && ex >= ez ? 0 : ey >= ez ? 1 : 2;
            var span = axis == 0 ? ex : axis == 1 ? ey : ez;
            if (span <= 1e-6)
            {
                nodes.Add(new BvhNode(minX, minY, minZ, maxX, maxY, maxZ, -1, -1, first, count));
                return idx;
            }
            var split = (axis == 0 ? cMinX : axis == 1 ? cMinY : cMinZ) + 0.5 * span;
            var lo = first;
            var hi = first + count - 1;
            while (lo <= hi)
            {
                ref readonly var t = ref allTris[(int)order[lo]];
                var c = axis == 0 ? t.Cx : axis == 1 ? t.Cy : t.Cz;
                if (c < split) lo++;
                else { (order[lo], order[hi]) = (order[hi], order[lo]); hi--; }
            }
            var leftCount = lo - first;
            if (leftCount == 0 || leftCount == count) leftCount = count >> 1;
            nodes.Add(default);
            var left = Build(first, leftCount);
            var right = Build(first + leftCount, count - leftCount);
            nodes[idx] = new BvhNode(minX, minY, minZ, maxX, maxY, maxZ, left, right, 0, 0);
            return idx;
        }

        Build(0, order.Length);
        var rayTris = new RayTriangle[order.Length];
        var rayCastShadow = new byte[order.Length];
        for (var i = 0; i < order.Length; i++)
        {
            ref readonly var t = ref allTris[(int)order[i]];
            rayTris[i] = new RayTriangle(
                (float)t.P0x, (float)t.P0y, (float)t.P0z,
                (float)t.E1x, (float)t.E1y, (float)t.E1z,
                (float)t.E2x, (float)t.E2y, (float)t.E2z);
            rayCastShadow[i] = t.CastShadow ? (byte)1 : (byte)0;
        }
        return (nodes.ToArray(), order, rayTris, rayCastShadow);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HitAabb(in BvhNode node, float ox, float oy, float oz, float ix, float iy, float iz, float tMax)
    {
        float tx1 = (node.MinX - ox) * ix, tx2 = (node.MaxX - ox) * ix;
        float tmin = MathF.Min(tx1, tx2), tmax = MathF.Max(tx1, tx2);
        float ty1 = (node.MinY - oy) * iy, ty2 = (node.MaxY - oy) * iy;
        tmin = MathF.Max(tmin, MathF.Min(ty1, ty2));
        tmax = MathF.Min(tmax, MathF.Max(ty1, ty2));
        float tz1 = (node.MinZ - oz) * iz, tz2 = (node.MaxZ - oz) * iz;
        tmin = MathF.Max(tmin, MathF.Min(tz1, tz2));
        tmax = MathF.Min(tmax, MathF.Max(tz1, tz2));
        return tmax >= MathF.Max(RayEps, tmin) && tmin < tMax;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IntersectRayTriangle(
        ref readonly RayTriangle tri,
        float ox, float oy, float oz,
        float dx, float dy, float dz,
        float bestT,
        out float t, out float u, out float v)
    {
        float px = dy * tri.E2z - dz * tri.E2y;
        float py = dz * tri.E2x - dx * tri.E2z;
        float pz = dx * tri.E2y - dy * tri.E2x;
        var det = tri.E1x * px + tri.E1y * py + tri.E1z * pz;
        if (MathF.Abs(det) < 1e-8f) { t = u = v = 0f; return false; }
        var invDet = 1f / det;
        float tx = ox - tri.P0x, ty = oy - tri.P0y, tz = oz - tri.P0z;
        u = (tx * px + ty * py + tz * pz) * invDet;
        if (u < -1e-5f || u > 1f + 1e-5f) { t = v = 0f; return false; }
        float qx = ty * tri.E1z - tz * tri.E1y;
        float qy = tz * tri.E1x - tx * tri.E1z;
        float qz = tx * tri.E1y - ty * tri.E1x;
        v = (dx * qx + dy * qy + dz * qz) * invDet;
        if (v < -1e-5f || u + v > 1f + 1e-5f) { t = 0f; return false; }
        t = (tri.E2x * qx + tri.E2y * qy + tri.E2z * qz) * invDet;
        return t > RayEps && t < bestT;
    }

    private static bool TraceBvh(
        RayTriangle[] rayTris,
        byte[] rayCastShadow,
        BvhNode[] nodes,
        uint[] order,
        double dox, double doy, double doz,
        double ddx, double ddy, double ddz,
        double maxDist,
        bool anyHit,
        int ignoreTriIndex,
        int[] stack,
        ref RayHit outHit)
    {
        if (nodes.Length == 0) return false;
        float ox = (float)dox, oy = (float)doy, oz = (float)doz;
        float dx = (float)ddx, dy = (float)ddy, dz = (float)ddz;
        var ix = MathF.Abs(dx) > 1e-9f ? 1f / dx : 1e9f;
        var iy = MathF.Abs(dy) > 1e-9f ? 1f / dy : 1e9f;
        var iz = MathF.Abs(dz) > 1e-9f ? 1f / dz : 1e9f;
        var sp = 0;
        stack[sp++] = 0;
        var bestT = (float)maxDist;
        var found = false;

        while (sp > 0)
        {
            ref readonly var node = ref nodes[stack[--sp]];
            if (!HitAabb(in node, ox, oy, oz, ix, iy, iz, bestT)) continue;
            if (node.Count > 0)
            {
                var end = node.First + node.Count;
                for (var i = node.First; i < end; i++)
                {
                    if (anyHit && rayCastShadow[i] == 0) continue;
                    if (ignoreTriIndex >= 0 && (int)order[i] == ignoreTriIndex) continue;
                    if (IntersectRayTriangle(in rayTris[i], ox, oy, oz, dx, dy, dz, bestT, out var t, out var u, out var v))
                    {
                        bestT = t;
                        outHit.TriIndex = (int)order[i];
                        outHit.T = t;
                        outHit.U = u;
                        outHit.V = v;
                        found = true;
                        if (anyHit) return true;
                    }
                }
            }
            else
            {
                if (node.Left >= 0) stack[sp++] = node.Left;
                if (node.Right >= 0) stack[sp++] = node.Right;
            }
        }
        return found;
    }

    private static (double X, double Y, double Z) TransformNormal3x4(ReadOnlySpan<float> m, double nx, double ny, double nz)
    {
        double m0 = m[0], m1 = m[1], m2 = m[2];
        double m4 = m[4], m5 = m[5], m6 = m[6];
        double m8 = m[8], m9 = m[9], m10 = m[10];
        double c0x = m5 * m10 - m6 * m9, c0y = m6 * m8 - m4 * m10, c0z = m4 * m9 - m5 * m8;
        double c1x = m9 * m2 - m10 * m1, c1y = m10 * m0 - m8 * m2, c1z = m8 * m1 - m9 * m0;
        double c2x = m1 * m6 - m2 * m5, c2y = m2 * m4 - m0 * m6, c2z = m0 * m5 - m1 * m4;
        double wx = c0x * nx + c0y * ny + c0z * nz;
        double wy = c1x * nx + c1y * ny + c1z * nz;
        double wz = c2x * nx + c2y * ny + c2z * nz;
        var len = Math.Sqrt(wx * wx + wy * wy + wz * wz);
        return len <= 1e-8 ? (0.0, 1.0, 0.0) : (wx / len, wy / len, wz / len);
    }

    private static (uint[] Indices, int[] TriSections) BuildSectionIndices(MeshData mesh)
    {
        var maxClusters = mesh.Clusters.Length / 4;
        if (maxClusters == 0) return ([], []);

        var sections = mesh.Sections;
        var sectionCount = sections.Count;
        var ranges = new (int First, int Count)[sectionCount > 0 ? sectionCount : 1];
        if (sectionCount > 0)
        {
            for (var s = 0; s < sectionCount; s++)
            {
                var sec = sections[s];
                var first = Math.Clamp(sec.FirstCluster, 0, maxClusters);
                var rawCount = sec.LeafClusterCount is int leaf && leaf > 0
                    ? Math.Min(leaf, sec.ClusterCount)
                    : sec.ClusterCount;
                var count = Math.Clamp(rawCount, 0, maxClusters - first);
                ranges[s] = (first, count);
            }
        }
        else
        {
            ranges[0] = (0, maxClusters);
        }

        var totalTris = 0;
        for (var s = 0; s < ranges.Length; s++)
        {
            var (first, count) = ranges[s];
            for (var c = first; c < first + count; c++)
                totalTris += (int)mesh.Clusters[c * 4 + 3];
        }
        var indices = new uint[totalTris * 3];
        var triSections = new int[totalTris];
        var o = 0;
        var ti = 0;
        for (var s = 0; s < ranges.Length; s++)
        {
            var (first, count) = ranges[s];
            for (var c = first; c < first + count; c++)
            {
                var firstVertex = (int)mesh.Clusters[c * 4];
                var firstTriByte = (int)mesh.Clusters[c * 4 + 1];
                var triCount = (int)mesh.Clusters[c * 4 + 3];
                for (var t = 0; t < triCount; t++)
                {
                    var tb = firstTriByte + t * 3;
                    var k0 = tb < mesh.ClusterTriangles.Length ? mesh.ClusterTriangles[tb] : 0;
                    var k1 = tb + 1 < mesh.ClusterTriangles.Length ? mesh.ClusterTriangles[tb + 1] : 0;
                    var k2 = tb + 2 < mesh.ClusterTriangles.Length ? mesh.ClusterTriangles[tb + 2] : 0;
                    indices[o++] = firstVertex + k0 < mesh.ClusterVertices.Length ? mesh.ClusterVertices[firstVertex + k0] : 0u;
                    indices[o++] = firstVertex + k1 < mesh.ClusterVertices.Length ? mesh.ClusterVertices[firstVertex + k1] : 0u;
                    indices[o++] = firstVertex + k2 < mesh.ClusterVertices.Length ? mesh.ClusterVertices[firstVertex + k2] : 0u;
                    triSections[ti++] = s;
                }
            }
        }
        return (indices, triSections);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (double R, double G, double B) ReadTexelRgb(byte[] pixels, int width, int x, int y, bool isSrgb)
    {
        var o = (y * width + x) * 4;
        if (isSrgb)
            return (SrgbToLinearLut[pixels[o]], SrgbToLinearLut[pixels[o + 1]], SrgbToLinearLut[pixels[o + 2]]);
        return (pixels[o] * (1.0 / 255.0), pixels[o + 1] * (1.0 / 255.0), pixels[o + 2] * (1.0 / 255.0));
    }

    private static (double R, double G, double B) SampleBakedTexture(BakedTexture tex, double u, double v)
    {
        if (!double.IsFinite(u)) u = 0.0;
        if (!double.IsFinite(v)) v = 0.0;
        if (tex.Levels.Count == 0 || tex.Width <= 0 || tex.Height <= 0)
            return (1.0, 1.0, 1.0);
        var (w, h) = tex.FirstSize;
        var pixels = tex.EffectiveFormat.IsCompressed()
            ? BlockTextureCodec.Decode(tex.Levels[0], w, h, tex.EffectiveFormat)
            : tex.Levels[0];
        if (pixels.Length < w * h * 4)
            return (1.0, 1.0, 1.0);

        var isSrgb = tex.ColorSpace == TextureColorSpace.Srgb;
        var isClamp = tex.Usage == TextureUsage.Atlas || tex.Sampler is SamplerKind.LinearClamp or SamplerKind.NearestClamp;
        var isNearest = tex.Sampler is SamplerKind.NearestRepeat or SamplerKind.NearestClamp;

        if (isClamp)
        {
            u = Math.Clamp(u, 0.0, 1.0);
            v = Math.Clamp(v, 0.0, 1.0);
        }
        else
        {
            u -= Math.Floor(u);
            v -= Math.Floor(v);
        }

        if (isNearest)
        {
            var nx = Math.Clamp((int)Math.Floor(u * w), 0, w - 1);
            var ny = Math.Clamp((int)Math.Floor(v * h), 0, h - 1);
            return ReadTexelRgb(pixels, w, nx, ny, isSrgb);
        }

        var fx = u * w - 0.5;
        var fy = v * h - 0.5;
        var ix0 = (int)Math.Floor(fx);
        var iy0 = (int)Math.Floor(fy);
        var tx = fx - ix0;
        var ty = fy - iy0;

        int x0, x1, y0, y1;
        if (isClamp)
        {
            x0 = Math.Clamp(ix0, 0, w - 1);
            x1 = Math.Clamp(ix0 + 1, 0, w - 1);
            y0 = Math.Clamp(iy0, 0, h - 1);
            y1 = Math.Clamp(iy0 + 1, 0, h - 1);
        }
        else
        {
            x0 = ((ix0 % w) + w) % w;
            x1 = (x0 + 1) % w;
            y0 = ((iy0 % h) + h) % h;
            y1 = (y0 + 1) % h;
        }

        var c00 = ReadTexelRgb(pixels, w, x0, y0, isSrgb);
        var c10 = ReadTexelRgb(pixels, w, x1, y0, isSrgb);
        var c01 = ReadTexelRgb(pixels, w, x0, y1, isSrgb);
        var c11 = ReadTexelRgb(pixels, w, x1, y1, isSrgb);
        double w00 = (1.0 - tx) * (1.0 - ty);
        double w10 = tx * (1.0 - ty);
        double w01 = (1.0 - tx) * ty;
        double w11 = tx * ty;
        return (
            c00.R * w00 + c10.R * w10 + c01.R * w01 + c11.R * w11,
            c00.G * w00 + c10.G * w10 + c01.G * w01 + c11.G * w11,
            c00.B * w00 + c10.B * w10 + c01.B * w01 + c11.B * w11);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (double U, double V) TextureUv(
        ref readonly WorldTriangle tri,
        ref readonly BakeMaterial mat,
        bool uv1,
        double b0, double b1, double b2)
    {
        var u = uv1 ? tri.U0 * b0 + tri.U1 * b1 + tri.U2 * b2 : tri.Uv0x0 * b0 + tri.Uv0x1 * b1 + tri.Uv0x2 * b2;
        var v = uv1 ? tri.V0 * b0 + tri.V1 * b1 + tri.V2 * b2 : tri.Uv0y0 * b0 + tri.Uv0y1 * b1 + tri.Uv0y2 * b2;
        return (u * mat.UvScaleX + mat.UvOffsetX, v * mat.UvScaleY + mat.UvOffsetY);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (double R, double G, double B) EvalTriangleAlbedo(
        ref readonly WorldTriangle tri,
        ref readonly BakeMaterial mat,
        double b0, double b1, double b2)
    {
        if (mat.BaseColorTexture is null) return (mat.Ar, mat.Ag, mat.Ab);
        var (u, v) = TextureUv(in tri, in mat, mat.BaseColorUv1, b0, b1, b2);
        var t = SampleBakedTexture(mat.BaseColorTexture, u, v);
        return (mat.Ar * t.R, mat.Ag * t.G, mat.Ab * t.B);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (double R, double G, double B) EvalTriangleEmissive(
        ref readonly WorldTriangle tri,
        ref readonly BakeMaterial mat,
        double b0, double b1, double b2)
    {
        if (mat.EmissiveTexture is null) return (mat.Er, mat.Eg, mat.Eb);
        var (u, v) = TextureUv(in tri, in mat, mat.EmissiveUv1, b0, b1, b2);
        var t = SampleBakedTexture(mat.EmissiveTexture, u, v);
        return (mat.Er * t.R, mat.Eg * t.G, mat.Eb * t.B);
    }

    private static (double Tx, double Ty, double Tz, double Bx, double By, double Bz) OrthonormalBasis(double nx, double ny, double nz)
    {
        var sign = nz >= 0.0 ? 1.0 : -1.0;
        var a = -1.0 / (sign + nz);
        var b = nx * ny * a;
        return (1.0 + sign * nx * nx * a, sign * b, -sign * nx, b, sign + ny * ny * a, -ny);
    }

    /// <summary>A direction off a surface that reflects evenly: ray <paramref name="si"/> of <paramref name="rayCount"/>, each in its own slice of the circle.</summary>
    private static (double X, double Y, double Z) ScatterDirection(double nx, double ny, double nz, uint seed, int si, int rayCount)
    {
        var r1 = (si + PcgHash(seed)) / rayCount;
        var r2 = PcgHash(seed ^ 0x9e3779b9u);
        var phi = TwoPi * r1;
        var sinTheta = Math.Sqrt(Math.Max(0.0, r2));
        var cosTheta = Math.Sqrt(Math.Max(0.0, 1.0 - r2));
        double lx = Math.Cos(phi) * sinTheta, ly = Math.Sin(phi) * sinTheta, lz = cosTheta;
        var (tx, ty, tz, bx, by, bz) = OrthonormalBasis(nx, ny, nz);
        return (tx * lx + bx * ly + nx * lz, ty * lx + by * ly + ny * lz, tz * lx + bz * ly + nz * lz);
    }

    private static (double R, double G, double B) EvalHemisphereSky(
        double dy,
        (float R, float G, float B) sky,
        (float R, float G, float B) ground)
    {
        var t = Math.Clamp(dy * 0.5 + 0.5, 0.0, 1.0);
        return (
            ground.R + (sky.R - ground.R) * t,
            ground.G + (sky.G - ground.G) * t,
            ground.B + (sky.B - ground.B) * t);
    }

    private static void DilateChart(float[] linear, byte[] valid, int size, int x0, int y0, int x1, int y1, int iterations)
    {
        int minX = Math.Max(0, x0), minY = Math.Max(0, y0);
        int maxX = Math.Min(size - 1, x1), maxY = Math.Min(size - 1, y1);
        var pendingIdx = new List<int>();
        var pendingRgb = new List<(float R, float G, float B)>();

        for (var it = 0; it < iterations; it++)
        {
            pendingIdx.Clear();
            pendingRgb.Clear();
            for (var y = minY; y <= maxY; y++)
            {
                for (var x = minX; x <= maxX; x++)
                {
                    var idx = y * size + x;
                    if (valid[idx] != 0) continue;
                    double sr = 0, sg = 0, sb = 0;
                    var count = 0;
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        var ny = y + dy;
                        if (ny < minY || ny > maxY) continue;
                        for (var dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            var nx = x + dx;
                            if (nx < minX || nx > maxX) continue;
                            var nIdx = ny * size + nx;
                            if (valid[nIdx] == 0) continue;
                            sr += linear[nIdx * 3];
                            sg += linear[nIdx * 3 + 1];
                            sb += linear[nIdx * 3 + 2];
                            count++;
                        }
                    }
                    if (count > 0)
                    {
                        pendingIdx.Add(idx);
                        pendingRgb.Add(((float)(sr / count), (float)(sg / count), (float)(sb / count)));
                    }
                }
            }
            if (pendingIdx.Count == 0) break;
            for (var i = 0; i < pendingIdx.Count; i++)
            {
                var idx = pendingIdx[i];
                var (r, g, b) = pendingRgb[i];
                linear[idx * 3] = r;
                linear[idx * 3 + 1] = g;
                linear[idx * 3 + 2] = b;
                valid[idx] = 1;
            }
        }
    }

    private static void DenoiseChart(float[] linear, byte[] valid, int size, int x0, int y0, int x1, int y1)
    {
        var w = x1 - x0 + 1;
        var h = y1 - y0 + 1;
        if (w <= 2 || h <= 2) return;
        var copy = new float[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var si = ((y0 + y) * size + (x0 + x)) * 3;
                var di = (y * w + x) * 3;
                copy[di] = linear[si];
                copy[di + 1] = linear[si + 1];
                copy[di + 2] = linear[si + 2];
            }
        }
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var gi = (y0 + y) * size + (x0 + x);
                if (valid[gi] == 0) continue;
                var ci = (y * w + x) * 3;
                double cr = copy[ci], cg = copy[ci + 1], cb = copy[ci + 2];
                var cl = 0.2126 * cr + 0.7152 * cg + 0.0722 * cb;
                var sigma = Math.Max(0.15, cl * 0.45);
                var inv2Sig2 = 1.0 / (2.0 * sigma * sigma);
                double sr = 0, sg = 0, sb = 0, sw = 0;
                for (var dy = -1; dy <= 1; dy++)
                {
                    var ny = y + dy;
                    if (ny < 0 || ny >= h) continue;
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        var nx = x + dx;
                        if (nx < 0 || nx >= w) continue;
                        if (valid[(y0 + ny) * size + (x0 + nx)] == 0) continue;
                        var ni = (ny * w + nx) * 3;
                        double nr = copy[ni], ng = copy[ni + 1], nb = copy[ni + 2];
                        var nl = 0.2126 * nr + 0.7152 * ng + 0.0722 * nb;
                        var diff = nl - cl;
                        var spatial = dx == 0 && dy == 0 ? 1.0 : dx == 0 || dy == 0 ? 0.5 : 0.25;
                        var weight = spatial * Math.Exp(-(diff * diff) * inv2Sig2);
                        sr += nr * weight;
                        sg += ng * weight;
                        sb += nb * weight;
                        sw += weight;
                    }
                }
                if (sw > 1e-6)
                {
                    linear[gi * 3] = (float)(sr / sw);
                    linear[gi * 3 + 1] = (float)(sg / sw);
                    linear[gi * 3 + 2] = (float)(sb / sw);
                }
            }
        }
    }

    /// <summary>The light at <paramref name="worldPos"/> between the probes of the first grid it lies in, or else that at the edge of the last grid.</summary>
    public static ProbeSample SampleProbes(IReadOnlyList<LightmapProbeGrid> grids, (float X, float Y, float Z) worldPos)
    {
        ProbeSample sample = default;
        foreach (var grid in grids)
        {
            sample = SampleProbeGrid(grid, worldPos);
            if (sample.InsideBounds) break;
        }
        return sample;
    }

    private static ProbeSample SampleProbeGrid(LightmapProbeGrid grid, (float X, float Y, float Z) worldPos)
    {
        var (dx, dy, dz) = grid.Dims;
        var (ox, oy, oz) = grid.Origin;
        var (sx, sy, sz) = grid.Spacing;
        var fxRaw = sx > 1e-6f ? (worldPos.X - ox) / (double)sx : 0.0;
        var fyRaw = sy > 1e-6f ? (worldPos.Y - oy) / (double)sy : 0.0;
        var fzRaw = sz > 1e-6f ? (worldPos.Z - oz) / (double)sz : 0.0;
        var inside =
            fxRaw >= -1e-4 && fxRaw <= dx - 1 + 1e-4 &&
            fyRaw >= -1e-4 && fyRaw <= dy - 1 + 1e-4 &&
            fzRaw >= -1e-4 && fzRaw <= dz - 1 + 1e-4;

        var fx = Math.Clamp(fxRaw, 0.0, Math.Max(0, dx - 1));
        var fy = Math.Clamp(fyRaw, 0.0, Math.Max(0, dy - 1));
        var fz = Math.Clamp(fzRaw, 0.0, Math.Max(0, dz - 1));
        var x0 = (int)Math.Floor(fx);
        var y0 = (int)Math.Floor(fy);
        var z0 = (int)Math.Floor(fz);
        var x1 = Math.Min(dx - 1, x0 + 1);
        var y1 = Math.Min(dy - 1, y0 + 1);
        var z1 = Math.Min(dz - 1, z0 + 1);
        double tx = fx - x0, ty = fy - y0, tz = fz - z0;

        double r = 0, g = 0, b = 0;
        var data = grid.Irradiance;
        for (var iz = 0; iz < 2; iz++)
        {
            var wz = iz == 0 ? 1.0 - tz : tz;
            var z = iz == 0 ? z0 : z1;
            for (var iy = 0; iy < 2; iy++)
            {
                var wy = iy == 0 ? 1.0 - ty : ty;
                var y = iy == 0 ? y0 : y1;
                for (var ix = 0; ix < 2; ix++)
                {
                    var w = (ix == 0 ? 1.0 - tx : tx) * wy * wz;
                    var x = ix == 0 ? x0 : x1;
                    var off = ((z * dy + y) * dx + x) * 3;
                    if (off + 2 < data.Length)
                    {
                        r += data[off] * w;
                        g += data[off + 1] * w;
                        b += data[off + 2] * w;
                    }
                }
            }
        }
        return new ProbeSample(((float)r, (float)g, (float)b), inside);
    }

    /// <summary>Runs a deterministic CPU multi-bounce raytraced bake returning RGBM atlases, chart UV rects, and a 3D probe grid.</summary>
    public static LightmapBakeResult Bake(LightmapBakeInput input)
    {
        var s = input.Settings;
        var atlasSize = Math.Clamp(s.AtlasSize, 16, 2048);
        var maxRange = MathF.Max(1f, s.MaxRange > 0f ? s.MaxRange : LightmapUv.DefaultRgbMMax);
        var bounces = Math.Clamp(s.Bounces, 0, 6);
        var samples = Math.Clamp(s.Samples, 1, 512);
        var texelsPerUnit = MathF.Max(0.25f, s.TexelsPerUnit);
        var bakeDirect = s.BakeDirect;
        var denoise = s.Denoise;
        var gutter = Math.Clamp(atlasSize / 32, 1, 4);

        var sortedInstances = input.Instances.OrderBy(static i => i.Id).ToArray();
        var allTris = new List<WorldTriangle>();
        var materialsList = new List<BakeMaterial>();
        var decodedTextures = new Dictionary<BakedTexture, BakedTexture>(ReferenceEqualityComparer.Instance);
        BakedTexture? EnsureDecodedMip0(BakedTexture? tex)
        {
            if (tex is null || !tex.EffectiveFormat.IsCompressed() || tex.Levels.Count == 0)
                return tex;
            if (decodedTextures.TryGetValue(tex, out var cached))
                return cached;
            var rgba0 = BlockTextureCodec.Decode(tex.Levels[0], tex.FirstSize.Width, tex.FirstSize.Height, tex.EffectiveFormat);
            var decoded = tex with { Format = GpuTextureFormat.Undefined, Levels = [rgba0] };
            decodedTextures[tex] = decoded;
            return decoded;
        }
        var instanceArea = new Dictionary<ulong, double>();
        var instanceBounds = new Dictionary<ulong, double[]>();
        var instanceTris = new Dictionary<ulong, List<WorldTriangle>>();

        double sceneMinX = double.PositiveInfinity, sceneMinY = double.PositiveInfinity, sceneMinZ = double.PositiveInfinity;
        double sceneMaxX = double.NegativeInfinity, sceneMaxY = double.NegativeInfinity, sceneMaxZ = double.NegativeInfinity;

        foreach (var inst in sortedInstances)
        {
            var mesh = inst.Mesh;
            var m = inst.World;
            var (indices, triSections) = BuildSectionIndices(mesh);
            if (indices.Length < 3) continue;
            var vertCount = mesh.Positions.Length / 3;
            var uv1 = mesh.Uv1 is { } existingUv1 && existingUv1.Length >= vertCount * 2
                ? existingUv1
                : LightmapUv.GenerateBoxChartUv1(mesh.Positions, mesh.Normals, indices);
            var nStride = mesh.Normals.Length >= vertCount * 7 ? 7 : 3;
            var attrs = mesh.Attributes;
            var hasUv0 = attrs.Length >= vertCount * 3;

            var secCount = Math.Max(1, mesh.Sections.Count);
            var secMatIndices = new int[secCount];
            var secTransparent = new bool[secCount];
            var secMats = inst.SectionMaterials;
            for (var secIdx = 0; secIdx < secCount; secIdx++)
            {
                var sm = secMats is { Count: > 0 }
                    ? secMats[Math.Min(secIdx, secMats.Count - 1)]
                    : null;
                var bm = sm is not null
                    ? new BakeMaterial(
                        Math.Max(0.0, sm.Albedo.R), Math.Max(0.0, sm.Albedo.G), Math.Max(0.0, sm.Albedo.B),
                        Math.Max(0.0, sm.Emissive.R), Math.Max(0.0, sm.Emissive.G), Math.Max(0.0, sm.Emissive.B),
                        EnsureDecodedMip0(sm.BaseColorTexture),
                        EnsureDecodedMip0(sm.EmissiveTexture),
                        sm.UvScale.X, sm.UvScale.Y,
                        sm.UvOffset.X, sm.UvOffset.Y,
                        sm.BaseColorUvSet == 1u, sm.EmissiveUvSet == 1u,
                        sm.DoubleSided)
                    : new BakeMaterial(
                        Math.Max(0.0, inst.Albedo.R), Math.Max(0.0, inst.Albedo.G), Math.Max(0.0, inst.Albedo.B),
                        Math.Max(0.0, inst.Emissive.R), Math.Max(0.0, inst.Emissive.G), Math.Max(0.0, inst.Emissive.B),
                        null, null, 1.0, 1.0, 0.0, 0.0, false, false, false);
                secTransparent[secIdx] = sm is { Transparent: true };
                secMatIndices[secIdx] = materialsList.Count;
                materialsList.Add(bm);
            }

            double m0 = m[0], m1 = m[1], m2 = m[2], m3 = m[3];
            double m4 = m[4], m5 = m[5], m6 = m[6], m7 = m[7];
            double m8 = m[8], m9 = m[9], m10 = m[10], m11 = m[11];

            double areaSum = 0;
            double iMinX = double.PositiveInfinity, iMinY = double.PositiveInfinity, iMinZ = double.PositiveInfinity;
            double iMaxX = double.NegativeInfinity, iMaxY = double.NegativeInfinity, iMaxZ = double.NegativeInfinity;
            var bucket = new List<WorldTriangle>();

            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                int i0 = (int)indices[i], i1 = (int)indices[i + 1], i2 = (int)indices[i + 2];
                if ((uint)i0 >= (uint)vertCount || (uint)i1 >= (uint)vertCount || (uint)i2 >= (uint)vertCount) continue;
                double lx0 = mesh.Positions[i0 * 3], ly0 = mesh.Positions[i0 * 3 + 1], lz0 = mesh.Positions[i0 * 3 + 2];
                double lx1 = mesh.Positions[i1 * 3], ly1 = mesh.Positions[i1 * 3 + 1], lz1 = mesh.Positions[i1 * 3 + 2];
                double lx2 = mesh.Positions[i2 * 3], ly2 = mesh.Positions[i2 * 3 + 1], lz2 = mesh.Positions[i2 * 3 + 2];

                double p0x = m0 * lx0 + m1 * ly0 + m2 * lz0 + m3;
                double p0y = m4 * lx0 + m5 * ly0 + m6 * lz0 + m7;
                double p0z = m8 * lx0 + m9 * ly0 + m10 * lz0 + m11;
                double p1x = m0 * lx1 + m1 * ly1 + m2 * lz1 + m3;
                double p1y = m4 * lx1 + m5 * ly1 + m6 * lz1 + m7;
                double p1z = m8 * lx1 + m9 * ly1 + m10 * lz1 + m11;
                double p2x = m0 * lx2 + m1 * ly2 + m2 * lz2 + m3;
                double p2y = m4 * lx2 + m5 * ly2 + m6 * lz2 + m7;
                double p2z = m8 * lx2 + m9 * ly2 + m10 * lz2 + m11;

                double e1x = p1x - p0x, e1y = p1y - p0y, e1z = p1z - p0z;
                double e2x = p2x - p0x, e2y = p2y - p0y, e2z = p2z - p0z;
                double fx = e1y * e2z - e1z * e2y;
                double fy = e1z * e2x - e1x * e2z;
                double fz = e1x * e2y - e1y * e2x;
                var fLen = Math.Sqrt(fx * fx + fy * fy + fz * fz);
                if (fLen <= 1e-10) continue;
                var triArea = 0.5 * fLen;
                areaSum += triArea;
                double fnx = fx / fLen, fny = fy / fLen, fnz = fz / fLen;

                var (n0x, n0y, n0z) = TransformNormal3x4(m, mesh.Normals[i0 * nStride], mesh.Normals[i0 * nStride + 1], mesh.Normals[i0 * nStride + 2]);
                var (n1x, n1y, n1z) = TransformNormal3x4(m, mesh.Normals[i1 * nStride], mesh.Normals[i1 * nStride + 1], mesh.Normals[i1 * nStride + 2]);
                var (n2x, n2y, n2z) = TransformNormal3x4(m, mesh.Normals[i2 * nStride], mesh.Normals[i2 * nStride + 1], mesh.Normals[i2 * nStride + 2]);

                double minX = Math.Min(p0x, Math.Min(p1x, p2x)), maxX = Math.Max(p0x, Math.Max(p1x, p2x));
                double minY = Math.Min(p0y, Math.Min(p1y, p2y)), maxY = Math.Max(p0y, Math.Max(p1y, p2y));
                double minZ = Math.Min(p0z, Math.Min(p1z, p2z)), maxZ = Math.Max(p0z, Math.Max(p1z, p2z));
                if (minX < iMinX) iMinX = minX; if (minY < iMinY) iMinY = minY; if (minZ < iMinZ) iMinZ = minZ;
                if (maxX > iMaxX) iMaxX = maxX; if (maxY > iMaxY) iMaxY = maxY; if (maxZ > iMaxZ) iMaxZ = maxZ;

                double uv0x0 = 0, uv0y0 = 0, uv0x1 = 0, uv0y1 = 0, uv0x2 = 0, uv0y2 = 0;
                if (hasUv0)
                {
                    uv0x0 = BitConverter.UInt32BitsToSingle(attrs[i0 * 3]);
                    uv0y0 = BitConverter.UInt32BitsToSingle(attrs[i0 * 3 + 1]);
                    uv0x1 = BitConverter.UInt32BitsToSingle(attrs[i1 * 3]);
                    uv0y1 = BitConverter.UInt32BitsToSingle(attrs[i1 * 3 + 1]);
                    uv0x2 = BitConverter.UInt32BitsToSingle(attrs[i2 * 3]);
                    uv0y2 = BitConverter.UInt32BitsToSingle(attrs[i2 * 3 + 1]);
                }

                var secIdx = triSections[i / 3];
                secIdx = Math.Min(secIdx, secMatIndices.Length - 1);
                var matIdx = secMatIndices[secIdx];
                // Rays meet only what casts shadows or glows, so a transparent section is neither.
                var transparent = secTransparent[secIdx];
                var isEmissive = !transparent && materialsList[matIdx].IsEmissive;

                var tri = new WorldTriangle(
                    p0x, p0y, p0z, e1x, e1y, e1z, e2x, e2y, e2z,
                    n0x, n0y, n0z, n1x, n1y, n1z, n2x, n2y, n2z,
                    fnx, fny, fnz,
                    uv1[i0 * 2], uv1[i0 * 2 + 1],
                    uv1[i1 * 2], uv1[i1 * 2 + 1],
                    uv1[i2 * 2], uv1[i2 * 2 + 1],
                    uv0x0, uv0y0, uv0x1, uv0y1, uv0x2, uv0y2,
                    matIdx,
                    triArea,
                    inst.CastShadow && !transparent,
                    isEmissive,
                    minX, minY, minZ, maxX, maxY, maxZ,
                    (p0x + p1x + p2x) / 3.0, (p0y + p1y + p2y) / 3.0, (p0z + p1z + p2z) / 3.0);
                allTris.Add(tri);
                if (inst.ReceiveLightmap) bucket.Add(tri);
            }

            if (bucket.Count > 0)
            {
                instanceArea[inst.Id] = areaSum;
                instanceBounds[inst.Id] = [iMinX, iMinY, iMinZ, iMaxX, iMaxY, iMaxZ];
                instanceTris[inst.Id] = bucket;
            }
            if (iMinX < sceneMinX) sceneMinX = iMinX; if (iMinY < sceneMinY) sceneMinY = iMinY; if (iMinZ < sceneMinZ) sceneMinZ = iMinZ;
            if (iMaxX > sceneMaxX) sceneMaxX = iMaxX; if (iMaxY > sceneMaxY) sceneMaxY = iMaxY; if (iMaxZ > sceneMaxZ) sceneMaxZ = iMaxZ;
        }

        var allTrisArr = allTris.ToArray();
        var materialsArr = materialsList.ToArray();
        var (nodes, order, rayTris, rayCastShadow) = BuildBvh(allTrisArr);
        var stackLen = Math.Max(64, nodes.Length);

        // Pre-collect emissive triangles into a deterministic area * luminance CDF for direct NEE sampling.
        var emissiveList = new List<(int TriIndex, double Area, double Power)>();
        double totalEmissivePower = 0;
        for (var i = 0; i < allTrisArr.Length; i++)
        {
            ref readonly var t = ref allTrisArr[i];
            if (!t.IsEmissive || t.Area <= 1e-10) continue;
            ref readonly var mat = ref materialsArr[t.MaterialIndex];
            var factorLum = 0.2126 * mat.Er + 0.7152 * mat.Eg + 0.0722 * mat.Eb;
            double lum;
            if (mat.EmissiveTexture is not null)
            {
                var c0 = EvalTriangleEmissive(in t, in mat, 1.0, 0.0, 0.0);
                var c1 = EvalTriangleEmissive(in t, in mat, 0.0, 1.0, 0.0);
                var c2 = EvalTriangleEmissive(in t, in mat, 0.0, 0.0, 1.0);
                var cc = EvalTriangleEmissive(in t, in mat, 1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0);
                var avgR = 0.25 * (c0.R + c1.R + c2.R + cc.R);
                var avgG = 0.25 * (c0.G + c1.G + c2.G + cc.G);
                var avgB = 0.25 * (c0.B + c1.B + c2.B + cc.B);
                var texLum = 0.2126 * avgR + 0.7152 * avgG + 0.0722 * avgB;
                lum = Math.Max(texLum, 0.05 * factorLum);
            }
            else
            {
                lum = factorLum;
            }
            var power = t.Area * lum;
            if (power <= 1e-10) continue;
            emissiveList.Add((i, t.Area, power));
            totalEmissivePower += power;
        }
        var emissiveTris = new EmissiveTriangle[emissiveList.Count];
        if (emissiveList.Count > 0)
        {
            double running = 0;
            for (var i = 0; i < emissiveList.Count; i++)
            {
                var (tIdx, area, power) = emissiveList[i];
                var prob = power / totalEmissivePower;
                running += prob;
                emissiveTris[i] = new EmissiveTriangle(tIdx, area, prob, i == emissiveList.Count - 1 ? 1.0 : running);
            }
        }

        (double R, double G, double B) SampleEmissiveNee(
            double px, double py, double pz, double nx, double ny, double nz,
            bool isProbe, uint seed, int stratum, int strataCount, int[] stack, ref RayHit hit)
        {
            if (emissiveTris.Length == 0) return (0.0, 0.0, 0.0);
            var uTri = stratum >= 0
                ? (stratum + PcgHash(seed)) / strataCount
                : PcgHash(seed);
            var lo = 0;
            var hi = emissiveTris.Length - 1;
            while (lo < hi)
            {
                var mid = (lo + hi) >> 1;
                if (uTri <= emissiveTris[mid].Cdf) hi = mid;
                else lo = mid + 1;
            }
            ref readonly var et = ref emissiveTris[lo];
            ref readonly var tri = ref allTrisArr[et.TriIndex];
            ref readonly var mat = ref materialsArr[tri.MaterialIndex];

            var r1 = PcgHash(seed ^ 0x9e3779b9u);
            var r2 = PcgHash(seed ^ 0x85ebca6bu);
            var su0 = Math.Sqrt(Math.Max(0.0, r1));
            var b1 = 1.0 - su0;
            var b2 = r2 * su0;
            var b0 = 1.0 - b1 - b2;

            double ex = tri.P0x + tri.E1x * b1 + tri.E2x * b2;
            double ey = tri.P0y + tri.E1y * b1 + tri.E2y * b2;
            double ez = tri.P0z + tri.E1z * b1 + tri.E2z * b2;
            double vx = ex - px, vy = ey - py, vz = ez - pz;
            var d2 = vx * vx + vy * vy + vz * vz;
            if (d2 <= 1e-8) return (0.0, 0.0, 0.0);
            var dist = Math.Sqrt(d2);
            double lx = vx / dist, ly = vy / dist, lz = vz / dist;

            double ndl = 1.0;
            if (!isProbe)
            {
                ndl = nx * lx + ny * ly + nz * lz;
                if (ndl <= 1e-5) return (0.0, 0.0, 0.0);
            }

            double enx = tri.N0x * b0 + tri.N1x * b1 + tri.N2x * b2;
            double eny = tri.N0y * b0 + tri.N1y * b1 + tri.N2y * b2;
            double enz = tri.N0z * b0 + tri.N1z * b1 + tri.N2z * b2;
            var enLen = Math.Sqrt(enx * enx + eny * eny + enz * enz);
            if (enLen > 1e-6) { enx /= enLen; eny /= enLen; enz /= enLen; }
            else { enx = tri.Fnx; eny = tri.Fny; enz = tri.Fnz; }

            var rawCosEmit = -(enx * lx + eny * ly + enz * lz);
            var cosEmit = mat.DoubleSided ? Math.Abs(rawCosEmit) : rawCosEmit;
            if (cosEmit <= 1e-5) return (0.0, 0.0, 0.0);

            double ox = isProbe ? px : px + nx * 2e-3;
            double oy = isProbe ? py : py + ny * 2e-3;
            double oz = isProbe ? pz : pz + nz * 2e-3;
            var shadowMax = dist - 2e-3;
            if (shadowMax > RayEps && TraceBvh(rayTris, rayCastShadow, nodes, order, ox, oy, oz, lx, ly, lz, shadowMax, true, et.TriIndex, stack, ref hit))
                return (0.0, 0.0, 0.0);

            var (er, eg, eb) = EvalTriangleEmissive(in tri, in mat, b0, b1, b2);
            if (er <= 0.0 && eg <= 0.0 && eb <= 0.0) return (0.0, 0.0, 0.0);

            var rawOmega = (cosEmit * et.Area) / Math.Max(d2, 1e-4);
            var solidAngle = rawOmega / (1.0 + rawOmega / TwoPi);
            var scale = isProbe
                ? (solidAngle / (4.0 * Math.PI)) / et.Prob
                : (ndl * solidAngle * InvPi) / et.Prob;
            return (er * scale, eg * scale, eb * scale);
        }

        var lights = input.Lights.ToArray();

        // Bounced light stays behind a wall whatever the light's castShadows says, as in DDGI.
        (double R, double G, double B) EvalDirect(double px, double py, double pz, double nx, double ny, double nz, bool bounced, int[] stack, ref RayHit hit)
        {
            double dr = 0, dg = 0, db = 0;
            double ox = px + nx * 2e-3, oy = py + ny * 2e-3, oz = pz + nz * 2e-3;
            var point = new Vector3((float)px, (float)py, (float)pz);
            for (var i = 0; i < lights.Length; i++)
            {
                ref readonly var light = ref lights[i];
                var l = light.Arriving(point);
                if (!l.Any) continue;
                double lx = l.Toward.X, ly = l.Toward.Y, lz = l.Toward.Z;
                var ndl = nx * lx + ny * ly + nz * lz;
                if (ndl <= 0.0) continue;
                var reach = Math.Min(l.Distance - 2e-3, 1e6);
                if ((bounced || light.CastShadows) && TraceBvh(rayTris, rayCastShadow, nodes, order, ox, oy, oz, lx, ly, lz, reach, true, -1, stack, ref hit))
                    continue;
                var f = ndl * InvPi;
                dr += l.Color.X * f; dg += l.Color.Y * f; db += l.Color.Z * f;
            }
            return (dr, dg, db);
        }

        // Adds the light that arrives along a ray: what the sky sends, or what the surface it meets reflects, up to `bounces` surfaces far.
        void FollowRay(
            double ox, double oy, double oz, double dx, double dy, double dz,
            uint seedA, int seedB, int si, int rayCount, int[] stack, ref RayHit hit, ref double accR, ref double accG, ref double accB)
        {
            double thrR = 1, thrG = 1, thrB = 1;
            for (var b = 1; ; b++)
            {
                if (!TraceBvh(rayTris, rayCastShadow, nodes, order, ox, oy, oz, dx, dy, dz, 1e6, false, -1, stack, ref hit))
                {
                    var sky = EvalHemisphereSky(dy, input.SkyColor, input.GroundColor);
                    accR += thrR * sky.R; accG += thrG * sky.G; accB += thrB * sky.B;
                    return;
                }

                ref readonly var hTri = ref allTrisArr[hit.TriIndex];
                double hx = ox + dx * hit.T, hy = oy + dy * hit.T, hz = oz + dz * hit.T;
                double hu = hit.U, hv = hit.V;
                var w0 = 1.0 - hu - hv;
                double hnx = hTri.N0x * w0 + hTri.N1x * hu + hTri.N2x * hv;
                double hny = hTri.N0y * w0 + hTri.N1y * hu + hTri.N2y * hv;
                double hnz = hTri.N0z * w0 + hTri.N1z * hu + hTri.N2z * hv;
                var nLen = Math.Sqrt(hnx * hnx + hny * hny + hnz * hnz);
                if (nLen > 1e-6) { hnx /= nLen; hny /= nLen; hnz /= nLen; }
                else { hnx = hTri.Fnx; hny = hTri.Fny; hnz = hTri.Fnz; }
                if (hnx * dx + hny * dy + hnz * dz > 0.0) { hnx = -hnx; hny = -hny; hnz = -hnz; }

                // Emissive illumination is sampled via NEE at each vertex to avoid double-counting.
                ref readonly var hMat = ref materialsArr[hTri.MaterialIndex];
                if (!hMat.HasAlbedo) return;
                var (ar, ag, ab) = EvalTriangleAlbedo(in hTri, in hMat, w0, hu, hv);
                if (ar > 0.0 || ag > 0.0 || ab > 0.0)
                {
                    var dir = EvalDirect(hx, hy, hz, hnx, hny, hnz, bounced: true, stack, ref hit);
                    if (emissiveTris.Length > 0)
                    {
                        var nee = SampleEmissiveNee(
                            hx, hy, hz, hnx, hny, hnz,
                            isProbe: false,
                            seed: HashSeed(seedA, seedB, si, b + 100),
                            stratum: -1,
                            strataCount: 1,
                            stack, ref hit);
                        dir = (dir.R + nee.R, dir.G + nee.G, dir.B + nee.B);
                    }
                    accR += thrR * ar * dir.R;
                    accG += thrG * ag * dir.G;
                    accB += thrB * ab * dir.B;
                }

                thrR *= ar; thrG *= ag; thrB *= ab;
                if (b == bounces || thrR + thrG + thrB < 1e-4) return;
                (dx, dy, dz) = ScatterDirection(hnx, hny, hnz, HashSeed(seedA, seedB, si, b + 1), si, rayCount);
                ox = hx + hnx * 2e-3; oy = hy + hny * 2e-3; oz = hz + hnz * 2e-3;
            }
        }

        (double R, double G, double B) EvalIndirect(
            double px, double py, double pz, double nx, double ny, double nz,
            uint seedA, int seedB, int rayCount, int[] stack, ref RayHit hit)
        {
            if (bounces == 0)
            {
                var sky0 = EvalHemisphereSky(ny, input.SkyColor, input.GroundColor);
                if (emissiveTris.Length == 0) return sky0;
                double nr = 0, ng = 0, nb = 0;
                for (var si = 0; si < rayCount; si++)
                {
                    var (er, eg, eb) = SampleEmissiveNee(
                        px, py, pz, nx, ny, nz,
                        isProbe: false,
                        seed: HashSeed(seedA, seedB, si, 0),
                        stratum: si,
                        strataCount: rayCount,
                        stack, ref hit);
                    nr += er; ng += eg; nb += eb;
                }
                var inv0 = 1.0 / rayCount;
                return (sky0.R + nr * inv0, sky0.G + ng * inv0, sky0.B + nb * inv0);
            }
            double accR = 0, accG = 0, accB = 0;
            for (var si = 0; si < rayCount; si++)
            {
                if (emissiveTris.Length > 0)
                {
                    var (er, eg, eb) = SampleEmissiveNee(
                        px, py, pz, nx, ny, nz,
                        isProbe: false,
                        seed: HashSeed(seedA, seedB, si, 0),
                        stratum: si,
                        strataCount: rayCount,
                        stack, ref hit);
                    accR += er; accG += eg; accB += eb;
                }
                var (dx, dy, dz) = ScatterDirection(nx, ny, nz, HashSeed(seedA, seedB, si, 1), si, rayCount);
                FollowRay(px + nx * 2e-3, py + ny * 2e-3, pz + nz * 2e-3, dx, dy, dz, seedA, seedB, si, rayCount, stack, ref hit, ref accR, ref accG, ref accB);
            }
            var inv = 1.0 / rayCount;
            return (accR * inv, accG * inv, accB * inv);
        }

        // Shelf-pack receiving instance charts.
        var maxChartPx = Math.Max(8, atlasSize - 2 * gutter);
        var charts = new List<(ulong Id, int SizePx)>();
        foreach (var inst in sortedInstances)
        {
            if (!instanceArea.TryGetValue(inst.Id, out var area) || area <= 0.0) continue;
            var importanceScale = 1.0;
            if (instanceBounds.TryGetValue(inst.Id, out var b) && input.ImportanceVolumes.Count > 0)
            {
                var best = 0.0;
                foreach (var iv in input.ImportanceVolumes)
                {
                    var ib = iv.Bounds;
                    if (b[3] >= ib[0] && b[0] <= ib[3] && b[4] >= ib[1] && b[1] <= ib[4] && b[5] >= ib[2] && b[2] <= ib[5])
                        best = Math.Max(best, Math.Max(0.1, iv.TexelScale));
                }
                if (best > 0.0) importanceScale = best;
            }
            var raw = (int)Math.Ceiling(Math.Sqrt(area) * texelsPerUnit * Math.Max(0.1, inst.Scale) * importanceScale);
            charts.Add((inst.Id, Math.Clamp(raw, 8, maxChartPx)));
        }
        charts.Sort(static (a, b) =>
        {
            var c = b.SizePx.CompareTo(a.SizePx);
            return c != 0 ? c : a.Id.CompareTo(b.Id);
        });

        var working = new List<WorkingAtlas>();
        var allocations = new Dictionary<ulong, LightmapAllocation>();
        var chartRects = new Dictionary<ulong, (int Atlas, int X, int Y, int Size)>();

        foreach (var (id, sizePx) in charts)
        {
            var need = sizePx + gutter;
            var chosen = -1;
            for (var ai = 0; ai < working.Count; ai++)
            {
                var w = working[ai];
                if (w.CursorX + need <= atlasSize && w.CursorY + need <= atlasSize) { chosen = ai; break; }
                if (gutter + need <= atlasSize && w.CursorY + w.RowHeight + gutter + need <= atlasSize)
                {
                    w.CursorX = gutter;
                    w.CursorY += w.RowHeight + gutter;
                    w.RowHeight = 0;
                    chosen = ai;
                    break;
                }
            }
            if (chosen < 0)
            {
                working.Add(new WorkingAtlas(atlasSize, gutter));
                chosen = working.Count - 1;
            }
            var wa = working[chosen];
            int rx = wa.CursorX, ry = wa.CursorY;
            wa.CursorX += need;
            if (sizePx > wa.RowHeight) wa.RowHeight = sizePx;
            chartRects[id] = (chosen, rx, ry, sizePx);
            var invSize = 1f / atlasSize;
            allocations[id] = new LightmapAllocation(chosen, (sizePx * invSize, sizePx * invSize, rx * invSize, ry * invSize), sizePx, sizePx);
        }

        double irrSum = 0;
        var irrCount = 0;
        var chartTexels = new List<BakeTexel>();
        double[] texelIrr = [];
        foreach (var (id, _) in charts)
        {
            if (!chartRects.TryGetValue(id, out var rect) || !instanceTris.TryGetValue(id, out var tris)) continue;
            var wa = working[rect.Atlas];
            var cs = rect.Size;
            var seedId = unchecked((uint)(id ^ (id >> 32)));
            chartTexels.Clear();

            var triSpan = CollectionsMarshal.AsSpan(tris);
            for (var tIdx = 0; tIdx < triSpan.Length; tIdx++)
            {
                ref readonly var tri = ref triSpan[tIdx];
                double tu0 = tri.U0 * cs, tv0 = tri.V0 * cs;
                double tu1 = tri.U1 * cs, tv1 = tri.V1 * cs;
                double tu2 = tri.U2 * cs, tv2 = tri.V2 * cs;
                var minTx = Math.Max(0, (int)Math.Floor(Math.Min(tu0, Math.Min(tu1, tu2)) - 0.5));
                var maxTx = Math.Min(cs - 1, (int)Math.Ceiling(Math.Max(tu0, Math.Max(tu1, tu2)) + 0.5));
                var minTy = Math.Max(0, (int)Math.Floor(Math.Min(tv0, Math.Min(tv1, tv2)) - 0.5));
                var maxTy = Math.Min(cs - 1, (int)Math.Ceiling(Math.Max(tv0, Math.Max(tv1, tv2)) + 0.5));
                var denom = (tv1 - tv2) * (tu0 - tu2) + (tu2 - tu1) * (tv0 - tv2);
                if (Math.Abs(denom) < 1e-8) continue;
                var invDenom = 1.0 / denom;

                for (var ty = minTy; ty <= maxTy; ty++)
                {
                    var pyUv = ty + 0.5;
                    for (var tx = minTx; tx <= maxTx; tx++)
                    {
                        var pxUv = tx + 0.5;
                        var b0 = ((tv1 - tv2) * (pxUv - tu2) + (tu2 - tu1) * (pyUv - tv2)) * invDenom;
                        var b1 = ((tv2 - tv0) * (pxUv - tu2) + (tu0 - tu2) * (pyUv - tv2)) * invDenom;
                        var b2 = 1.0 - b0 - b1;
                        const double margin = 0.04;
                        if (b0 < -margin || b1 < -margin || b2 < -margin) continue;
                        if (b0 < 0 || b1 < 0 || b2 < 0)
                        {
                            b0 = Math.Max(0, b0); b1 = Math.Max(0, b1); b2 = Math.Max(0, b2);
                            var sum = b0 + b1 + b2;
                            if (sum <= 1e-6) continue;
                            b0 /= sum; b1 /= sum; b2 /= sum;
                        }

                        var idx = (rect.Y + ty) * atlasSize + (rect.X + tx);
                        if (wa.Valid[idx] != 0) continue;
                        wa.Valid[idx] = 1;

                        double wx = tri.P0x + tri.E1x * b1 + tri.E2x * b2;
                        double wy = tri.P0y + tri.E1y * b1 + tri.E2y * b2;
                        double wz = tri.P0z + tri.E1z * b1 + tri.E2z * b2;
                        double nx = tri.N0x * b0 + tri.N1x * b1 + tri.N2x * b2;
                        double ny = tri.N0y * b0 + tri.N1y * b1 + tri.N2y * b2;
                        double nz = tri.N0z * b0 + tri.N1z * b1 + tri.N2z * b2;
                        var nLen = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                        if (nLen > 1e-6) { nx /= nLen; ny /= nLen; nz /= nLen; }
                        else { nx = tri.Fnx; ny = tri.Fny; nz = tri.Fnz; }

                        chartTexels.Add(new BakeTexel(idx, tx, ty, wx, wy, wz, nx, ny, nz));
                    }
                }
            }

            var tCount = chartTexels.Count;
            if (tCount > 0)
            {
                if (texelIrr.Length < tCount) texelIrr = new double[tCount];
                var irrBuf = texelIrr;
                var linear = wa.Linear;
                ForWithStack(tCount, stackLen, (k, localStack) =>
                {
                    var bt = chartTexels[k];
                    var localHit = default(RayHit);
                    var (outR, outG, outB) = EvalIndirect(bt.Wx, bt.Wy, bt.Wz, bt.Nx, bt.Ny, bt.Nz, seedId, bt.Ty * atlasSize + bt.Tx, samples, localStack, ref localHit);
                    if (bakeDirect)
                    {
                        var dir = EvalDirect(bt.Wx, bt.Wy, bt.Wz, bt.Nx, bt.Ny, bt.Nz, bounced: false, localStack, ref localHit);
                        outR += dir.R; outG += dir.G; outB += dir.B;
                    }
                    var o = bt.AtlasIdx * 3;
                    linear[o] = (float)Math.Clamp(outR, 0.0, maxRange);
                    linear[o + 1] = (float)Math.Clamp(outG, 0.0, maxRange);
                    linear[o + 2] = (float)Math.Clamp(outB, 0.0, maxRange);
                    irrBuf[k] = (outR + outG + outB) / 3.0;
                });

                for (var k = 0; k < tCount; k++) irrSum += texelIrr[k];
                irrCount += tCount;
            }

            if (denoise)
                DenoiseChart(wa.Linear, wa.Valid, atlasSize, rect.X, rect.Y, rect.X + cs - 1, rect.Y + cs - 1);
            DilateChart(wa.Linear, wa.Valid, atlasSize, rect.X - gutter, rect.Y - gutter, rect.X + cs - 1 + gutter, rect.Y + cs - 1 + gutter, gutter + 2);
        }

        var atlases = new BakedLightmapAtlas[working.Count];
        for (var i = 0; i < working.Count; i++)
        {
            var wa = working[i];
            var texture = LightmapUv.BuildRgbmBakedTexture(wa.Linear, atlasSize, atlasSize, maxRange);
            var rgbm = texture.Width == atlasSize && texture.Height == atlasSize
                ? texture.Levels[0]
                : LightmapUv.EncodeLinearAtlasToRgbm(wa.Linear, atlasSize, atlasSize, maxRange);
            atlases[i] = new BakedLightmapAtlas(atlasSize, wa.Linear, rgbm, texture, maxRange);
        }

        // Light probes: a grid for each box that names a distance, the closest first, and last one around them all.
        var probes = new List<LightmapProbeGrid>();
        void BakeProbes(double pMinX, double pMinY, double pMinZ, double pMaxX, double pMaxY, double pMaxZ, double spacingTarget)
        {
            double extX = Math.Max(0.1, pMaxX - pMinX), extY = Math.Max(0.1, pMaxY - pMinY), extZ = Math.Max(0.1, pMaxZ - pMinZ);
            int budget = Math.Clamp(s.ProbeBudget, 8, 65536);
            // Each of the other axes needs at least two samples for trilinear interpolation.
            int Count(double extent) =>
                (int)Math.Clamp(Math.Round(extent / spacingTarget, MidpointRounding.AwayFromZero) + 1, 2, budget / 4);
            int nx = Count(extX), ny = Count(extY), nz = Count(extZ);
            while ((long)nx * ny * nz > budget)
            {
                if (nx >= ny && nx >= nz && nx > 2) nx--;
                else if (ny >= nz && ny > 2) ny--;
                else if (nz > 2) nz--;
                else break;
            }
            double sx = extX / Math.Max(1, nx - 1), sy = extY / Math.Max(1, ny - 1), sz = extZ / Math.Max(1, nz - 1);
            var probeCount = nx * ny * nz;
            var data = new float[probeCount * 3];
            var probeRays = Math.Clamp(samples, 8, 32);
            var goldenAngle = Math.PI * (3.0 - Math.Sqrt(5.0));

            ForWithStack(probeCount, stackLen, (pi, localStack) =>
            {
                var ix = pi % nx;
                var rem = pi / nx;
                var iy = rem % ny;
                var iz = rem / ny;
                var px = pMinX + ix * sx;
                var py = pMinY + iy * sy;
                var pz = pMinZ + iz * sz;
                var localHit = default(RayHit);
                double sr = 0, sg = 0, sb = 0;
                for (var r = 0; r < probeRays; r++)
                {
                    if (emissiveTris.Length > 0)
                    {
                        var (er, eg, eb) = SampleEmissiveNee(
                            px, py, pz, 0.0, 1.0, 0.0,
                            isProbe: true,
                            seed: HashSeed(0x517cc1b7u, pi, r, 0),
                            stratum: r,
                            strataCount: probeRays,
                            localStack, ref localHit);
                        sr += er; sg += eg; sb += eb;
                    }
                    var dy = 1.0 - ((r + 0.5) / probeRays) * 2.0;
                    var rad = Math.Sqrt(Math.Max(0.0, 1.0 - dy * dy));
                    var phi = goldenAngle * r;
                    double dx = Math.Cos(phi) * rad, dz = Math.Sin(phi) * rad;
                    if (bounces == 0)
                    {
                        var sky = EvalHemisphereSky(dy, input.SkyColor, input.GroundColor);
                        sr += sky.R; sg += sky.G; sb += sky.B;
                        continue;
                    }
                    FollowRay(px, py, pz, dx, dy, dz, 0x517cc1b7u, pi, r, probeRays, localStack, ref localHit, ref sr, ref sg, ref sb);
                }
                var off = pi * 3;
                data[off] = (float)Math.Clamp(sr / probeRays, 0.0, maxRange);
                data[off + 1] = (float)Math.Clamp(sg / probeRays, 0.0, maxRange);
                data[off + 2] = (float)Math.Clamp(sb / probeRays, 0.0, maxRange);
            });
            probes.Add(new LightmapProbeGrid(((float)pMinX, (float)pMinY, (float)pMinZ), ((float)sx, (float)sy, (float)sz), (nx, ny, nz), data));
        }

        if (allTris.Count > 0)
        {
            var spacing = Math.Max(0.25, s.ProbeSpacing > 0f ? s.ProbeSpacing : 2.0);
            if (input.ImportanceVolumes.Count == 0)
            {
                BakeProbes(sceneMinX - 0.5, sceneMinY - 0.5, sceneMinZ - 0.5, sceneMaxX + 0.5, sceneMaxY + 0.5, sceneMaxZ + 0.5, spacing);
            }
            else
            {
                static bool Holds(float[] outer, float[] inner) =>
                    Enumerable.Range(0, 3).All(axis => outer[axis] <= inner[axis] && outer[axis + 3] >= inner[axis + 3]);
                var own = new List<LightmapImportanceRegion>();
                foreach (var region in input.ImportanceVolumes.Where(static region => region.ProbeSpacing > 0f).OrderBy(static region => region.ProbeSpacing))
                {
                    // Inside a box with closer probes its own would never be looked at.
                    if (!own.Exists(closer => Holds(closer.Bounds, region.Bounds))) own.Add(region);
                }
                foreach (var region in own)
                    BakeProbes(region.Bounds[0], region.Bounds[1], region.Bounds[2], region.Bounds[3], region.Bounds[4], region.Bounds[5], Math.Max(0.25, region.ProbeSpacing));
                float[] all =
                [
                    .. Enumerable.Range(0, 3).Select(axis => input.ImportanceVolumes.Min(region => region.Bounds[axis])),
                    .. Enumerable.Range(3, 3).Select(axis => input.ImportanceVolumes.Max(region => region.Bounds[axis])),
                ];
                if (own.Count == 0 || !Holds(own[^1].Bounds, all)) BakeProbes(all[0], all[1], all[2], all[3], all[4], all[5], spacing);
            }
        }

        return new LightmapBakeResult(
            atlases,
            allocations,
            probes,
            new LightmapBakeStats(
                atlases.Length,
                atlasSize,
                allocations.Count,
                probes.Sum(static grid => grid.Irradiance.Length / 3),
                allTris.Count,
                irrCount,
                irrCount > 0 ? irrSum / irrCount : 0.0,
                bakeDirect));
    }

    private static void ForWithStack(int count, int stackLen, Action<int, int[]> body)
    {
        if (count <= 1
            || OperatingSystem.IsBrowser()
            || !System.Runtime.CompilerServices.RuntimeFeature.IsMultithreadingSupported
            || Environment.ProcessorCount <= 1)
        {
            var stack = new int[stackLen];
            for (var i = 0; i < count; i++)
                body(i, stack);
            return;
        }
        Parallel.For(
            0,
            count,
            () => new int[stackLen],
            (i, _, localStack) =>
            {
                body(i, localStack);
                return localStack;
            },
            static _ => { });
    }
}
