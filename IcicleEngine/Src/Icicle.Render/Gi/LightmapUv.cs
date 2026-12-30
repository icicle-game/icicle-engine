using Icicle.Render.Textures;

namespace Icicle.Render.Gi;

/// <summary>
/// RGBM HDR lightmap encoding/decoding (<c>rgb * (a * maxRange)</c>), linear mip-chain generation
/// into <see cref="TexturePages"/> wrap tiers (<c>256 | 512 | 1024 | 2048</c>), and deterministic
/// 6-axis box-projection <c>uv1</c> generation for static meshes lacking authored <c>uv1</c>.
/// </summary>
public static class LightmapUv
{
    public const float DefaultRgbMMax = 16.0f;
    private static readonly int[] WrapPageTiers = [256, 512, 1024, 2048];

    /// <summary>Encodes non-negative linear RGB irradiance into 8-bit RGBM (<c>(r8, g8, b8, a8)</c>).</summary>
    public static (byte R, byte G, byte B, byte A) EncodeRgbm(float r, float g, float b, float maxRange = DefaultRgbMMax)
    {
        var safeRange = Math.Max(1e-4, maxRange);
        var cr = Math.Max(0.0, float.IsFinite(r) ? r : 0.0) / safeRange;
        var cg = Math.Max(0.0, float.IsFinite(g) ? g : 0.0) / safeRange;
        var cb = Math.Max(0.0, float.IsFinite(b) ? b : 0.0) / safeRange;
        var peak = Math.Max(cr, Math.Max(cg, cb));
        if (peak <= 1e-6) return (0, 0, 0, 0);
        var mRaw = Math.Min(1.0, peak);
        var a8 = Math.Clamp((int)Math.Ceiling(mRaw * 255.0), 1, 255);
        var m = a8 / 255.0;
        var r8 = Math.Clamp((int)Math.Floor(Math.Min(1.0, cr / m) * 255.0 + 0.5), 0, 255);
        var g8 = Math.Clamp((int)Math.Floor(Math.Min(1.0, cg / m) * 255.0 + 0.5), 0, 255);
        var b8 = Math.Clamp((int)Math.Floor(Math.Min(1.0, cb / m) * 255.0 + 0.5), 0, 255);
        return ((byte)r8, (byte)g8, (byte)b8, (byte)a8);
    }

    /// <summary>Decodes an 8-bit RGBM texel back to linear RGB irradiance.</summary>
    public static (float R, float G, float B) DecodeRgbm(byte r8, byte g8, byte b8, byte a8, float maxRange = DefaultRgbMMax)
    {
        var scale = (a8 / 255.0) * maxRange * (1.0 / 255.0);
        return ((float)(r8 * scale), (float)(g8 * scale), (float)(b8 * scale));
    }

    /// <summary>Encodes an interleaved linear RGB float buffer (<c>width * height * 3</c>) into RGBA8 RGBM bytes.</summary>
    public static byte[] EncodeLinearAtlasToRgbm(ReadOnlySpan<float> linearRgb, int width, int height, float maxRange = DefaultRgbMMax)
    {
        var pixels = width * height;
        var output = new byte[pixels * 4];
        for (var i = 0; i < pixels; i++)
        {
            var baseIdx = i * 3;
            var r = baseIdx < linearRgb.Length ? linearRgb[baseIdx] : 0f;
            var g = baseIdx + 1 < linearRgb.Length ? linearRgb[baseIdx + 1] : 0f;
            var b = baseIdx + 2 < linearRgb.Length ? linearRgb[baseIdx + 2] : 0f;
            var (r8, g8, b8, a8) = EncodeRgbm(r, g, b, maxRange);
            var o = i * 4;
            output[o] = r8;
            output[o + 1] = g8;
            output[o + 2] = b8;
            output[o + 3] = a8;
        }
        return output;
    }

    private static int NearestWrapTier(int dim)
    {
        foreach (var tier in WrapPageTiers)
        {
            if (dim <= tier) return tier;
        }
        return 2048;
    }

    private static float[] ResampleLinearRgb(ReadOnlySpan<float> src, int sw, int sh, int dw, int dh)
    {
        if (sw == dw && sh == dh) return src.ToArray();
        var dst = new float[dw * dh * 3];
        for (var y = 0; y < dh; y++)
        {
            var sy = ((y + 0.5) / dh) * sh - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(sy), 0, sh - 1);
            var y1 = Math.Clamp(y0 + 1, 0, sh - 1);
            var fy = Math.Clamp(sy - y0, 0.0, 1.0);
            for (var x = 0; x < dw; x++)
            {
                var sx = ((x + 0.5) / dw) * sw - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(sx), 0, sw - 1);
                var x1 = Math.Clamp(x0 + 1, 0, sw - 1);
                var fx = Math.Clamp(sx - x0, 0.0, 1.0);
                var i00 = (y0 * sw + x0) * 3;
                var i10 = (y0 * sw + x1) * 3;
                var i01 = (y1 * sw + x0) * 3;
                var i11 = (y1 * sw + x1) * 3;
                var o = (y * dw + x) * 3;
                for (var c = 0; c < 3; c++)
                {
                    var top = src[i00 + c] * (1.0 - fx) + src[i10 + c] * fx;
                    var bot = src[i01 + c] * (1.0 - fx) + src[i11 + c] * fx;
                    dst[o + c] = (float)(top * (1.0 - fy) + bot * fy);
                }
            }
        }
        return dst;
    }

    /// <summary>Builds a full-mip linear <c>rgba8unorm</c> RGBM <see cref="BakedTexture"/> of the nearest of a few square sizes.</summary>
    public static BakedTexture BuildRgbmBakedTexture(
        ReadOnlySpan<float> linearRgb,
        int width,
        int height,
        float maxRange = DefaultRgbMMax)
    {
        var tier = NearestWrapTier(Math.Max(width, height));
        var mip0 = width == tier && height == tier
            ? linearRgb
            : ResampleLinearRgb(linearRgb, width, height, tier, tier);
        var levels = new List<byte[]> { EncodeLinearAtlasToRgbm(mip0, tier, tier, maxRange) };

        var curSize = tier;
        float[]? curBuf = null;
        float[]? nextBuf = null;
        while (curSize > 1)
        {
            var nextSize = curSize >> 1;
            var needed = nextSize * nextSize * 3;
            nextBuf ??= new float[needed];
            var src = curBuf is not null ? curBuf.AsSpan() : mip0;
            for (var y = 0; y < nextSize; y++)
            {
                for (var x = 0; x < nextSize; x++)
                {
                    var o = (y * nextSize + x) * 3;
                    var a = (y * 2 * curSize + x * 2) * 3;
                    var b = a + 3;
                    var c = ((y * 2 + 1) * curSize + x * 2) * 3;
                    var d = c + 3;
                    for (var k = 0; k < 3; k++)
                        nextBuf[o + k] = 0.25f * (src[a + k] + src[b + k] + src[c + k] + src[d + k]);
                }
            }
            levels.Add(EncodeLinearAtlasToRgbm(nextBuf.AsSpan(0, needed), nextSize, nextSize, maxRange));
            (curBuf, nextBuf) = (nextBuf, curBuf);
            curSize = nextSize;
        }
        return new BakedTexture
        {
            ColorSpace = TextureColorSpace.Linear,
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearClamp,
            SourceSize = (tier, tier),
            PixelsPerUnit = 1f,
            Anchor = (0.5f, 0.5f),
            Width = tier,
            Height = tier,
            Levels = levels,
        };
    }

    /// <summary>Deterministic 6-axis box-projection <c>uv1</c> generator (3x2 padded grid) for meshes without authored <c>uv1</c>. Sides that face the same way share a cell, so those of a hollow shape can lie on top of each other.</summary>
    public static float[] GenerateBoxChartUv1(
        ReadOnlySpan<float> positions,
        ReadOnlySpan<float> normals,
        ReadOnlySpan<uint> indices,
        float gutter = 0.03f)
    {
        var vertCount = positions.Length / 3;
        var uv1 = new float[vertCount * 2];
        if (vertCount == 0) return uv1;

        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
        for (var i = 0; i < vertCount; i++)
        {
            float x = positions[i * 3], y = positions[i * 3 + 1], z = positions[i * 3 + 2];
            if (x < minX) minX = x; if (y < minY) minY = y; if (z < minZ) minZ = z;
            if (x > maxX) maxX = x; if (y > maxY) maxY = y; if (z > maxZ) maxZ = z;
        }
        var spanX = MathF.Max(maxX - minX, 1e-5f);
        var spanY = MathF.Max(maxY - minY, 1e-5f);
        var spanZ = MathF.Max(maxZ - minZ, 1e-5f);
        var normalStride = normals.Length >= vertCount * 7 ? 7 : 3;

        const float cellW = 1f / 3f;
        const float cellH = 1f / 2f;
        var g = Math.Clamp(gutter, 0f, 0.25f);
        var padU = g * cellW;
        var padV = g * cellH;
        var su = cellW - 2f * padU;
        var sv = cellH - 2f * padV;

        var assigned = new byte[vertCount];
        void ProjectVertex(int vi, float nx, float ny, float nz, ReadOnlySpan<float> pos)
        {
            float x = pos[vi * 3], y = pos[vi * 3 + 1], z = pos[vi * 3 + 2];
            float ax = MathF.Abs(nx), ay = MathF.Abs(ny), az = MathF.Abs(nz);
            int cell;
            float lu, lv;
            if (ax >= ay && ax >= az)
            {
                cell = nx >= 0f ? 0 : 1;
                lu = (z - minZ) / spanZ;
                lv = (y - minY) / spanY;
            }
            else if (ay >= az)
            {
                cell = ny >= 0f ? 2 : 3;
                lu = (x - minX) / spanX;
                lv = (z - minZ) / spanZ;
            }
            else
            {
                cell = nz >= 0f ? 4 : 5;
                lu = (x - minX) / spanX;
                lv = (y - minY) / spanY;
            }
            var col = cell % 3;
            var row = cell / 3;
            uv1[vi * 2] = col * cellW + padU + Math.Clamp(lu, 0f, 1f) * su;
            uv1[vi * 2 + 1] = row * cellH + padV + Math.Clamp(lv, 0f, 1f) * sv;
            assigned[vi] = 1;
        }

        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            int i0 = (int)indices[i], i1 = (int)indices[i + 1], i2 = (int)indices[i + 2];
            if ((uint)i0 >= (uint)vertCount || (uint)i1 >= (uint)vertCount || (uint)i2 >= (uint)vertCount) continue;
            float x0 = positions[i0 * 3], y0 = positions[i0 * 3 + 1], z0 = positions[i0 * 3 + 2];
            float e1x = positions[i1 * 3] - x0, e1y = positions[i1 * 3 + 1] - y0, e1z = positions[i1 * 3 + 2] - z0;
            float e2x = positions[i2 * 3] - x0, e2y = positions[i2 * 3 + 1] - y0, e2z = positions[i2 * 3 + 2] - z0;
            float fnx = e1y * e2z - e1z * e2y;
            float fny = e1z * e2x - e1x * e2z;
            float fnz = e1x * e2y - e1y * e2x;
            if (assigned[i0] == 0) ProjectVertex(i0, fnx, fny, fnz, positions);
            if (assigned[i1] == 0) ProjectVertex(i1, fnx, fny, fnz, positions);
            if (assigned[i2] == 0) ProjectVertex(i2, fnx, fny, fnz, positions);
        }

        for (var i = 0; i < vertCount; i++)
        {
            if (assigned[i] != 0) continue;
            var nb = i * normalStride;
            var nx = nb < normals.Length ? normals[nb] : 0f;
            var ny = nb + 1 < normals.Length ? normals[nb + 1] : 1f;
            var nz = nb + 2 < normals.Length ? normals[nb + 2] : 0f;
            ProjectVertex(i, nx, ny, nz, positions);
        }
        return uv1;
    }
}
