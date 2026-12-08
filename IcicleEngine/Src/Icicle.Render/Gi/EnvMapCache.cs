using System.Numerics;
using System.Runtime.CompilerServices;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Textures;

namespace Icicle.Render.Gi;

/// <summary>Quantized cache key for a baked octahedral RGBM sky environment map.</summary>
public readonly record struct EnvMapKey(
    SkyMode Mode,
    int ZenithR, int ZenithG, int ZenithB,
    int HorizonR, int HorizonG, int HorizonB,
    int GroundR, int GroundG, int GroundB,
    int SunSizeQ,
    int SunIntensityQ,
    int SunDirX, int SunDirY, int SunDirZ,
    int SunColR, int SunColG, int SunColB);

/// <summary>
/// Session-scoped cache of a 256x256 linear <c>rgba8unorm</c> RGBM (<c>maxRange = 32</c>) octahedral
/// GGX-prefiltered environment map stored inside <see cref="TexturePages"/> with zero extra bindings.
/// </summary>
public sealed class EnvMapCache : IDisposable
{
    public const int Size = 256;
    public const int MaxRoughnessMip = 7;
    public const float RgbMMaxRange = 32.0f;
    private const string EnvTextureKey = "icicle.ibl:sky-env";
    private const int ElevationSamples = 65;
    private const int GgxSampleCount = 64;

    private static readonly ConditionalWeakTable<GpuSession, EnvMapCache> BySession = new();
    private static readonly (float Xi1, float Xi2)[] Hammersley = BuildHammersley(GgxSampleCount);

    private readonly TexturePages _pages;
    private readonly TextureTable _textures;
    private EnvMapKey? _cachedKey;
    private TextureTableEntry? _entry;
    private uint _handle;

    public int BakeCount { get; private set; }

    public EnvMapCache(TexturePages pages, TextureTable textures)
    {
        _pages = pages;
        _textures = textures;
    }

    /// <summary>Returns the session's shared <see cref="EnvMapCache"/>, auto-recreated on device loss.</summary>
    public static EnvMapCache ForSession(GpuSession session, TexturePages pages, TextureTable textures) =>
        BySession.GetValue(session, _ => new EnvMapCache(pages, textures));

    private static (float, float)[] BuildHammersley(int count)
    {
        var arr = new (float, float)[count];
        for (var i = 0; i < count; i++)
        {
            var bits = (uint)i;
            bits = (bits << 16) | (bits >> 16);
            bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
            bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
            bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
            bits = ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
            arr[i] = ((i + 0.5f) / count, bits * 2.3283064365386963e-10f);
        }
        return arr;
    }

    private static float SignNotZero(float v) => v >= 0f ? 1f : -1f;

    /// <summary>Octahedral unit-vector encode to <c>[-1, 1]^2</c>, matching WGSL <c>ddgi_oct_encode</c>.</summary>
    public static Vector2 OctEncode(Vector3 dir)
    {
        var l1 = MathF.Abs(dir.X) + MathF.Abs(dir.Y) + MathF.Abs(dir.Z);
        var inv = 1f / MathF.Max(l1, 1e-6f);
        var px = dir.X * inv;
        var py = dir.Y * inv;
        if (dir.Z < 0f)
        {
            var fx = (1f - MathF.Abs(py)) * SignNotZero(px);
            var fy = (1f - MathF.Abs(px)) * SignNotZero(py);
            px = fx;
            py = fy;
        }
        return new Vector2(px, py);
    }

    /// <summary>Octahedral decode from <c>[-1, 1]^2</c> to a unit vector, matching WGSL <c>ddgi_oct_decode</c>.</summary>
    public static Vector3 OctDecode(float x, float y)
    {
        var z = 1f - MathF.Abs(x) - MathF.Abs(y);
        if (z < 0f)
        {
            var fx = (1f - MathF.Abs(y)) * SignNotZero(x);
            var fy = (1f - MathF.Abs(x)) * SignNotZero(y);
            x = fx;
            y = fy;
        }
        return Vector3.Normalize(new Vector3(x, y, z));
    }

    public static (byte R, byte G, byte B, byte A) EncodeRgbm(float r, float g, float b) =>
        LightmapUv.EncodeRgbm(r, g, b, RgbMMaxRange);

    public static Vector3 DecodeRgbm(byte r, byte g, byte b, byte a)
    {
        var (dr, dg, db) = LightmapUv.DecodeRgbm(r, g, b, a, RgbMMaxRange);
        return new Vector3(dr, dg, db);
    }

    public static EnvMapKey ComputeKey(SkySettings sky, Lighting lighting)
    {
        static int Q(float v, float scale) => float.IsFinite(v) ? (int)MathF.Round(v * scale) : 0;
        var isProc = sky.Mode == SkyMode.Procedural;
        var sunDir = isProc ? NormalizeOr(ToVec3(lighting.SunDirection), Vector3.UnitY) : Vector3.Zero;
        var sunTint = isProc ? SunTintFromColor(ToVec3(lighting.SunColor)) : Vector3.Zero;
        return new EnvMapKey(
            sky.Mode,
            Q(sky.ZenithColor[0], 255f), Q(sky.ZenithColor[1], 255f), Q(sky.ZenithColor[2], 255f),
            Q(sky.HorizonColor[0], 255f), Q(sky.HorizonColor[1], 255f), Q(sky.HorizonColor[2], 255f),
            Q(sky.GroundColor[0], 255f), Q(sky.GroundColor[1], 255f), Q(sky.GroundColor[2], 255f),
            isProc ? Q(sky.SunDiscSize, 500f) : 0,
            isProc ? Q(sky.SunDiscIntensity, 10f) : 0,
            isProc ? Q(sunDir.X, 20f) : 0, isProc ? Q(sunDir.Y, 20f) : 0, isProc ? Q(sunDir.Z, 20f) : 0,
            isProc ? Q(sunTint.X, 64f) : 0, isProc ? Q(sunTint.Y, 64f) : 0, isProc ? Q(sunTint.Z, 64f) : 0);
    }

    /// <summary>Returns the cached GPU texture handle for <paramref name="sky"/>, baking only when the quantized key changes.</summary>
    public (uint Handle, float MaxMip, float Intensity) Resolve(SkySettings sky, Lighting lighting)
    {
        var key = ComputeKey(sky, lighting);
        if (_cachedKey == key && _entry is not null && _handle != 0u)
            return (_handle, MaxRoughnessMip, sky.AmbientIntensity);

        if (_entry is not null) _pages.Remove(_entry);
        var baked = BakeSkyEnvMap(sky, ToVec3(lighting.SunDirection), ToVec3(lighting.SunColor));
        _entry = _pages.Add(baked);
        _textures.Place(EnvTextureKey, _entry);
        _handle = _textures.HandleOf(EnvTextureKey);
        _cachedKey = key;
        BakeCount++;
        return (_handle, MaxRoughnessMip, sky.AmbientIntensity);
    }

    public void Release()
    {
        if (_entry is not null)
        {
            _pages.Remove(_entry);
            _entry = null;
        }
        _cachedKey = null;
        _handle = 0u;
    }

    public void Dispose() => Release();

    /// <summary>Bakes a 256x256 octahedral linear RGBM (<c>maxRange = 32</c>) GGX-prefiltered mip chain (mips 0..8).</summary>
    public static BakedTexture BakeSkyEnvMap(SkySettings sky, Vector3 sunDirection, Vector3 sunColor)
    {
        var zenith = ToVec3(sky.ZenithColor);
        var horizon = ToVec3(sky.HorizonColor);
        var ground = ToVec3(sky.GroundColor);
        var sunDir = NormalizeOr(sunDirection, Vector3.UnitY);
        var sunTint = sky.Mode == SkyMode.Procedural ? SunTintFromColor(sunColor) : Vector3.Zero;
        var hasSun = sky.Mode == SkyMode.Procedural && (sunTint.X > 1e-5f || sunTint.Y > 1e-5f || sunTint.Z > 1e-5f);
        var sunRadius = MathF.Max(sky.SunDiscSize, 1e-4f);
        var sunIntensity = MathF.Max(sky.SunDiscIntensity, 0f);

        const int mipCount = 9; // 256 down to 1
        var levels = new byte[mipCount][];
        var elevTable = new Vector3[ElevationSamples];

        for (var mip = 0; mip <= MaxRoughnessMip; mip++)
        {
            var dim = Size >> mip;
            var pixels = new byte[dim * dim * 4];
            var roughness = mip / (float)MaxRoughnessMip;
            var alpha = roughness * roughness;

            if (sky.Mode != SkyMode.Solid && mip > 0)
            {
                PrefilterElevationTable(elevTable, zenith, horizon, ground, alpha);
            }

            for (var y = 0; y < dim; y++)
            {
                var oy = ((y + 0.5f) / dim) * 2f - 1f;
                for (var x = 0; x < dim; x++)
                {
                    var ox = ((x + 0.5f) / dim) * 2f - 1f;
                    var dir = OctDecode(ox, oy);

                    Vector3 col;
                    if (sky.Mode == SkyMode.Solid)
                    {
                        col = horizon;
                    }
                    else if (mip == 0)
                    {
                        col = EvaluateSkyGradient(dir.Y, zenith, horizon, ground);
                    }
                    else
                    {
                        col = SampleElevationTable(elevTable, dir.Y);
                    }

                    if (hasSun)
                    {
                        col += mip == 0
                            ? EvaluateSunMip0(dir, sunDir, sunTint, sunRadius, sunIntensity)
                            : EvaluateSunPrefiltered(dir, sunDir, sunTint, sunRadius, sunIntensity, alpha);
                    }

                    var (r8, g8, b8, a8) = EncodeRgbm(col.X, col.Y, col.Z);
                    var o = (y * dim + x) * 4;
                    pixels[o] = r8;
                    pixels[o + 1] = g8;
                    pixels[o + 2] = b8;
                    pixels[o + 3] = a8;
                }
            }

            levels[mip] = pixels;
        }

        // Mip 8 (1x1): average the 4 linear texels of mip 7 (2x2).
        var m7 = levels[MaxRoughnessMip];
        var avg = Vector3.Zero;
        for (var i = 0; i < 16; i += 4)
            avg += DecodeRgbm(m7[i], m7[i + 1], m7[i + 2], m7[i + 3]);
        avg *= 0.25f;
        var (ar, ag, ab, aa) = EncodeRgbm(avg.X, avg.Y, avg.Z);
        levels[mipCount - 1] = [ar, ag, ab, aa];

        return new BakedTexture
        {
            ColorSpace = TextureColorSpace.Linear,
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearClamp,
            SourceSize = (Size, Size),
            PixelsPerUnit = 1f,
            Anchor = (0.5f, 0.5f),
            Width = Size,
            Height = Size,
            Levels = levels,
        };
    }

    private static Vector3 EvaluateSkyGradient(float up, Vector3 zenith, Vector3 horizon, Vector3 ground)
    {
        if (up >= 0f)
        {
            var t = MathF.Pow(Math.Clamp(up, 0f, 1f), 0.55f);
            return Vector3.Lerp(horizon, zenith, t);
        }
        var tg = MathF.Pow(Math.Clamp(-up, 0f, 1f), 0.45f);
        return Vector3.Lerp(horizon, ground, tg);
    }

    private static void PrefilterElevationTable(
        Vector3[] table,
        Vector3 zenith,
        Vector3 horizon,
        Vector3 ground,
        float alpha)
    {
        var a2 = MathF.Max(alpha * alpha, 1e-4f);
        for (var i = 0; i < table.Length; i++)
        {
            var ny = (i / (float)(table.Length - 1)) * 2f - 1f;
            var nz = MathF.Sqrt(MathF.Max(0f, 1f - ny * ny));
            var sum = Vector3.Zero;
            var weightSum = 0f;

            for (var s = 0; s < Hammersley.Length; s++)
            {
                var (xi1, xi2) = Hammersley[s];
                var phi = 2f * MathF.PI * xi1;
                var cosTheta = MathF.Sqrt((1f - xi2) / (1f + (a2 - 1f) * xi2));
                var sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - cosTheta * cosTheta));
                var ndl = 2f * cosTheta * cosTheta - 1f;
                if (ndl <= 0f) continue;
                var hy = nz * sinTheta * MathF.Sin(phi) + ny * cosTheta;
                var ly = Math.Clamp(2f * cosTheta * hy - ny, -1f, 1f);
                sum += EvaluateSkyGradient(ly, zenith, horizon, ground) * ndl;
                weightSum += ndl;
            }

            table[i] = weightSum > 1e-5f
                ? sum / weightSum
                : EvaluateSkyGradient(ny, zenith, horizon, ground);
        }
    }

    private static Vector3 SampleElevationTable(Vector3[] table, float up)
    {
        var f = Math.Clamp(up * 0.5f + 0.5f, 0f, 1f) * (table.Length - 1);
        var i0 = (int)MathF.Floor(f);
        var i1 = Math.Min(i0 + 1, table.Length - 1);
        return Vector3.Lerp(table[i0], table[i1], f - i0);
    }

    private static Vector3 EvaluateSunMip0(Vector3 dir, Vector3 sunDir, Vector3 sunTint, float sunRadius, float sunIntensity)
    {
        var cosAngle = Vector3.Dot(dir, sunDir);
        var angle = MathF.Acos(Math.Clamp(cosAngle, -1f, 1f));
        var c = Math.Clamp(cosAngle, 0f, 1f);
        var halo = MathF.Pow(c, 24f) * 0.35f + MathF.Pow(c, 256f) * 0.8f;
        var horizonFade = Smoothstep(-0.05f, 0.05f, dir.Y);
        var disc = (1f - Smoothstep(sunRadius * 0.85f, sunRadius * 1.15f, angle)) * sunIntensity;
        return sunTint * ((halo + disc) * horizonFade);
    }

    private static Vector3 EvaluateSunPrefiltered(
        Vector3 dir,
        Vector3 sunDir,
        Vector3 sunTint,
        float sunRadius,
        float sunIntensity,
        float alpha)
    {
        var cosAngle = Vector3.Dot(dir, sunDir);
        var c = Math.Clamp(cosAngle, 0f, 1f);
        var aEff2 = alpha * alpha + sunRadius * sunRadius;
        var k = c * c * (aEff2 - 1f) + 1f;
        var hemiMask = Smoothstep(-0.15f, 0.15f, cosAngle);
        var discLobe = sunIntensity * ((sunRadius * sunRadius * aEff2) / MathF.Max(k * k, 1e-8f)) * hemiMask;

        var eff24 = 24f / (1f + 12f * alpha * alpha);
        var eff256 = 256f / (1f + 128f * alpha * alpha);
        var halo = 0.35f * ((eff24 + 1f) / 25f) * MathF.Pow(c, eff24)
                 + 0.8f * ((eff256 + 1f) / 257f) * MathF.Pow(c, eff256);

        var horizonFade = Smoothstep(-0.05f - alpha, 0.05f + alpha, dir.Y);
        return sunTint * ((halo + discLobe) * horizonFade);
    }

    private static float Smoothstep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / MathF.Max(e1 - e0, 1e-6f), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static Vector3 ToVec3(float[] v) => new(v[0], v[1], v[2]);

    private static Vector3 NormalizeOr(Vector3 v, Vector3 fallback)
    {
        var len = v.Length();
        return !float.IsFinite(len) || len < 1e-6f ? fallback : v / len;
    }

    private static Vector3 SunTintFromColor(Vector3 sunColor)
    {
        var peak = MathF.Max(sunColor.X, MathF.Max(sunColor.Y, sunColor.Z));
        if (!float.IsFinite(peak) || peak <= 1e-5f) return Vector3.Zero;
        var scale = 1f / MathF.Max(peak, 1f);
        return new Vector3(
            MathF.Max(0f, sunColor.X) * scale * 1.0f,
            MathF.Max(0f, sunColor.Y) * scale * 0.96f,
            MathF.Max(0f, sunColor.Z) * scale * 0.88f);
    }
}
