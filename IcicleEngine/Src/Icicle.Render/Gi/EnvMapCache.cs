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

    private static readonly (float Xi1, float Xi2)[] Hammersley = BuildHammersley(GgxSampleCount);

    private readonly TexturePlacement _placement;
    private readonly HashSet<IFrameInputs> _framesWithSky = [];
    private EnvMapKey? _cachedKey;
    private BakedEnvMap? _cachedEnvMap;

    public int BakeCount { get; private set; }
    public int UploadCount { get; private set; }

    public EnvMapCache(TexturePages pages, TextureTable textures)
    {
        _placement = new TexturePlacement(pages, textures, EnvTextureKey);
    }

    private static readonly SharedKey<EnvMapCache, (TexturePages Pages, TextureTable Textures)> SessionKey =
        new(static (_, from) => new EnvMapCache(from.Pages, from.Textures));

    /// <summary>Returns the session's shared <see cref="EnvMapCache"/>, auto-recreated on device loss.</summary>
    public static EnvMapCache ForSession(GpuSession session, TexturePages pages, TextureTable textures) =>
        session.Shared(SessionKey, (pages, textures));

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

    /// <summary>
    /// Resolves the Sky of <paramref name="frame"/>, or returns zeros when it has none. The map is released when a frame that
    /// had a Sky loses it; one that never had any, such as a thumbnail studio's, leaves the others' map alone.
    /// </summary>
    public (uint Handle, float MaxMip, float Intensity) Resolve(IFrameInputs frame)
    {
        if (frame.Sky is { } sky)
        {
            var resolved = Resolve(sky, frame.Lighting);
            _framesWithSky.Add(frame);
            return resolved;
        }
        if (_framesWithSky.Remove(frame)) Release();
        return default;
    }

    /// <summary>Returns the cached GPU texture handle for <paramref name="sky"/>, baking only when the quantized key changes.</summary>
    public (uint Handle, float MaxMip, float Intensity) Resolve(SkySettings sky, Lighting lighting)
    {
        if (sky.Mode == SkyMode.Hdri)
        {
            if (sky.ResolvedEnvMap is { } bakedEnv)
                return ResolveBaked(bakedEnv, sky.AmbientIntensity);
            sky = sky with { Mode = SkyMode.Procedural };
        }

        var key = ComputeKey(sky, lighting);
        if (_cachedKey == key && _placement.Handle != 0u)
            return (_placement.Handle, MaxRoughnessMip, sky.AmbientIntensity);

        var baked = BakeSkyEnvMap(sky, ToVec3(lighting.SunDirection), ToVec3(lighting.SunColor));
        Place(baked);
        _cachedKey = key;
        _cachedEnvMap = null;
        BakeCount++;
        return (_placement.Handle, MaxRoughnessMip, sky.AmbientIntensity);
    }

    /// <summary>Returns the cached GPU texture handle for a pre-baked <see cref="BakedEnvMap"/> without CPU re-baking.</summary>
    public (uint Handle, float MaxMip, float Intensity) ResolveBaked(BakedEnvMap envMap, float intensity)
    {
        ArgumentNullException.ThrowIfNull(envMap);
        if (ReferenceEquals(_cachedEnvMap, envMap) && _placement.Handle != 0u)
            return (_placement.Handle, envMap.MaxRoughnessMip, intensity);

        Place(envMap.ToBakedTexture());
        _cachedEnvMap = envMap;
        _cachedKey = null;
        UploadCount++;
        return (_placement.Handle, envMap.MaxRoughnessMip, intensity);
    }

    private void Place(BakedTexture tex)
    {
        var placed = _placement.Replace(tex);
        if (!placed.Placed)
            throw new ArgumentOutOfRangeException(null, placed.Reason);
    }

    public void Release()
    {
        _cachedKey = null;
        _cachedEnvMap = null;
        _placement.Release(TexturePlaceholder.White);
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

            ForRows(dim, y =>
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
            });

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

    /// <summary>
    /// Bakes an equirectangular linear HDR RGB image into a 256x256 octahedral RGBM GGX-prefiltered
    /// <see cref="BakedEnvMap"/> with SH9 irradiance and hemisphere ambient colors.
    /// </summary>
    public static BakedEnvMap BakeEquirectangularEnvMap(
        float[] linearRgb,
        int width,
        int height,
        float maxLuminance = RgbMMaxRange)
    {
        ArgumentNullException.ThrowIfNull(linearRgb);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (linearRgb.Length < checked(width * height * 3))
            throw new ArgumentException("Linear RGB buffer is smaller than width * height * 3.", nameof(linearRgb));

        var cap = ClampMaxLuminance(maxLuminance);
        var mip0Linear = new float[Size * Size * 3];
        ForRows(Size, y =>
        {
            var oy = ((y + 0.5f) / Size) * 2f - 1f;
            for (var x = 0; x < Size; x++)
            {
                var ox = ((x + 0.5f) / Size) * 2f - 1f;
                var dir = OctDecode(ox, oy);
                var u = 0.5f + MathF.Atan2(dir.X, -dir.Z) * (1f / (2f * MathF.PI));
                var v = MathF.Acos(Math.Clamp(dir.Y, -1f, 1f)) * (1f / MathF.PI);
                var col = SanitizeRadiance(SampleEquirectBilinear(linearRgb, width, height, u, v), cap);
                var o = (y * Size + x) * 3;
                mip0Linear[o] = col.X;
                mip0Linear[o + 1] = col.Y;
                mip0Linear[o + 2] = col.Z;
            }
        });
        return BakeFromOctahedralMip0(mip0Linear);
    }

    /// <summary>
    /// Bakes an equirectangular linear HDR RGB image into a 256x256 octahedral RGBM GGX-prefiltered
    /// <see cref="BakedEnvMap"/> with SH9 irradiance and hemisphere ambient colors.
    /// </summary>
    public static BakedEnvMap BakeEquirectangularEnvMap(
        ReadOnlySpan<float> linearRgb,
        int width,
        int height,
        float maxLuminance = RgbMMaxRange)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (linearRgb.Length < checked(width * height * 3))
            throw new ArgumentException("Linear RGB buffer is smaller than width * height * 3.", nameof(linearRgb));
        return BakeEquirectangularEnvMap(linearRgb.ToArray(), width, height, maxLuminance);
    }

    private static float ClampMaxLuminance(float maxLuminance) =>
        float.IsFinite(maxLuminance) && maxLuminance > 0f ? Math.Clamp(maxLuminance, 1f, RgbMMaxRange) : RgbMMaxRange;

    /// <summary>
    /// Bakes 6 cubemap faces (+X, -X, +Y, -Y, +Z, -Z; each <c>faceSize * faceSize * 3</c> linear RGB)
    /// into a 256x256 octahedral RGBM GGX-prefiltered <see cref="BakedEnvMap"/>.
    /// </summary>
    public static BakedEnvMap BakeCubemapEnvMap(
        IReadOnlyList<float[]> faces,
        int faceSize,
        float maxLuminance = RgbMMaxRange)
    {
        ArgumentNullException.ThrowIfNull(faces);
        if (faces.Count != 6)
            throw new ArgumentException("Expected exactly 6 cubemap faces (+X, -X, +Y, -Y, +Z, -Z).", nameof(faces));
        ArgumentOutOfRangeException.ThrowIfLessThan(faceSize, 1);
        var minLen = checked(faceSize * faceSize * 3);
        for (var f = 0; f < 6; f++)
        {
            if (faces[f] is null || faces[f].Length < minLen)
                throw new ArgumentException($"Cubemap face {f} is smaller than faceSize * faceSize * 3.", nameof(faces));
        }

        var cap = ClampMaxLuminance(maxLuminance);
        var mip0Linear = new float[Size * Size * 3];
        ForRows(Size, y =>
        {
            var oy = ((y + 0.5f) / Size) * 2f - 1f;
            for (var x = 0; x < Size; x++)
            {
                var ox = ((x + 0.5f) / Size) * 2f - 1f;
                var dir = OctDecode(ox, oy);
                var col = SanitizeRadiance(SampleCubemapBilinear(faces, faceSize, dir), cap);
                var o = (y * Size + x) * 3;
                mip0Linear[o] = col.X;
                mip0Linear[o + 1] = col.Y;
                mip0Linear[o + 2] = col.Z;
            }
        });
        return BakeFromOctahedralMip0(mip0Linear);
    }

    private static BakedEnvMap BakeFromOctahedralMip0(float[] mip0Linear)
    {
        const int mipCount = 9; // 256 down to 1
        var pyramid = BuildLinearPyramid(mip0Linear, Size, mipCount);
        var (skyAmbient, groundAmbient, sh9) = IntegrateIrradiance(pyramid[2], Size >> 2);

        var levels = new byte[mipCount][];

        // Mip 0: encode sharp base directly into RGBM.
        var mip0Rgbm = new byte[Size * Size * 4];
        for (var i = 0; i < Size * Size; i++)
        {
            var s = i * 3;
            var (r8, g8, b8, a8) = EncodeRgbm(mip0Linear[s], mip0Linear[s + 1], mip0Linear[s + 2]);
            var d = i * 4;
            mip0Rgbm[d] = r8;
            mip0Rgbm[d + 1] = g8;
            mip0Rgbm[d + 2] = b8;
            mip0Rgbm[d + 3] = a8;
        }
        levels[0] = mip0Rgbm;

        // Mips 1..7: filtered GGX importance sampling over the linear octahedral pyramid.
        const float saTexel = (4f * MathF.PI) / (Size * Size);
        for (var mip = 1; mip <= MaxRoughnessMip; mip++)
        {
            var dim = Size >> mip;
            var pixels = new byte[dim * dim * 4];
            var roughness = mip / (float)MaxRoughnessMip;
            var alpha = roughness * roughness;
            var a2 = MathF.Max(alpha * alpha, 1e-4f);

            ForRows(dim, y =>
            {
                var oy = ((y + 0.5f) / dim) * 2f - 1f;
                for (var x = 0; x < dim; x++)
                {
                    var ox = ((x + 0.5f) / dim) * 2f - 1f;
                    var n = OctDecode(ox, oy);
                    var up = MathF.Abs(n.Y) < 0.999f ? Vector3.UnitY : Vector3.UnitX;
                    var tangent = Vector3.Normalize(Vector3.Cross(up, n));
                    var bitangent = Vector3.Cross(n, tangent);

                    var sum = Vector3.Zero;
                    var weightSum = 0f;
                    for (var s = 0; s < Hammersley.Length; s++)
                    {
                        var (xi1, xi2) = Hammersley[s];
                        var phi = 2f * MathF.PI * xi1;
                        var cosTheta = MathF.Sqrt((1f - xi2) / (1f + (a2 - 1f) * xi2));
                        var sinTheta = MathF.Sqrt(MathF.Max(0f, 1f - cosTheta * cosTheta));
                        var h = tangent * (sinTheta * MathF.Cos(phi))
                              + bitangent * (sinTheta * MathF.Sin(phi))
                              + n * cosTheta;
                        var l = 2f * cosTheta * h - n;
                        var ndl = Vector3.Dot(n, l);
                        if (ndl <= 0f) continue;

                        var denom = cosTheta * cosTheta * (a2 - 1f) + 1f;
                        var pdf = MathF.Max(a2 / (4f * MathF.PI * denom * denom), 1e-6f);
                        var saSample = 1f / (GgxSampleCount * pdf);
                        var lod = Math.Clamp(0.5f * MathF.Log2(saSample / saTexel), 0f, MaxRoughnessMip);
                        sum += SampleOctPyramid(pyramid, Size, l, lod) * ndl;
                        weightSum += ndl;
                    }

                    var col = weightSum > 1e-5f
                        ? sum / weightSum
                        : SampleOctPyramid(pyramid, Size, n, mip);
                    var (r8, g8, b8, a8) = EncodeRgbm(col.X, col.Y, col.Z);
                    var o = (y * dim + x) * 4;
                    pixels[o] = r8;
                    pixels[o + 1] = g8;
                    pixels[o + 2] = b8;
                    pixels[o + 3] = a8;
                }
            });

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

        return new BakedEnvMap
        {
            Size = Size,
            MaxRange = RgbMMaxRange,
            Levels = levels,
            SkyAmbient = skyAmbient,
            GroundAmbient = groundAmbient,
            Sh9 = sh9,
        };
    }

    private static float[][] BuildLinearPyramid(float[] mip0, int baseSize, int mipCount)
    {
        var pyramid = new float[mipCount][];
        pyramid[0] = mip0;
        for (var mip = 1; mip < mipCount; mip++)
        {
            var prevDim = baseSize >> (mip - 1);
            var dim = Math.Max(1, baseSize >> mip);
            var prev = pyramid[mip - 1];
            var cur = new float[dim * dim * 3];
            for (var y = 0; y < dim; y++)
            {
                var sy0 = Math.Min(y * 2, prevDim - 1);
                var sy1 = Math.Min(sy0 + 1, prevDim - 1);
                for (var x = 0; x < dim; x++)
                {
                    var sx0 = Math.Min(x * 2, prevDim - 1);
                    var sx1 = Math.Min(sx0 + 1, prevDim - 1);
                    var i00 = (sy0 * prevDim + sx0) * 3;
                    var i10 = (sy0 * prevDim + sx1) * 3;
                    var i01 = (sy1 * prevDim + sx0) * 3;
                    var i11 = (sy1 * prevDim + sx1) * 3;
                    var d = (y * dim + x) * 3;
                    cur[d] = 0.25f * (prev[i00] + prev[i10] + prev[i01] + prev[i11]);
                    cur[d + 1] = 0.25f * (prev[i00 + 1] + prev[i10 + 1] + prev[i01 + 1] + prev[i11 + 1]);
                    cur[d + 2] = 0.25f * (prev[i00 + 2] + prev[i10 + 2] + prev[i01 + 2] + prev[i11 + 2]);
                }
            }
            pyramid[mip] = cur;
        }
        return pyramid;
    }

    private static Vector3 SampleOctPyramid(float[][] pyramid, int baseSize, Vector3 dir, float lod)
    {
        var oct = OctEncode(dir);
        var u = oct.X * 0.5f + 0.5f;
        var v = oct.Y * 0.5f + 0.5f;
        var maxLod = pyramid.Length - 1;
        var clamped = Math.Clamp(lod, 0f, maxLod);
        var m0 = (int)MathF.Floor(clamped);
        var m1 = Math.Min(m0 + 1, maxLod);
        var t = clamped - m0;
        var c0 = SampleRgbClampBilinear(pyramid[m0], Math.Max(1, baseSize >> m0), Math.Max(1, baseSize >> m0), u, v);
        if (m1 == m0 || t <= 1e-4f) return c0;
        var c1 = SampleRgbClampBilinear(pyramid[m1], Math.Max(1, baseSize >> m1), Math.Max(1, baseSize >> m1), u, v);
        return Vector3.Lerp(c0, c1, t);
    }

    private static Vector3 SampleEquirectBilinear(float[] rgb, int width, int height, float u, float v)
    {
        var fu = (u - MathF.Floor(u)) * width - 0.5f;
        var fv = Math.Clamp(v, 0f, 1f) * height - 0.5f;
        var x0 = ((int)MathF.Floor(fu) % width + width) % width;
        var x1 = (x0 + 1) % width;
        var y0 = Math.Clamp((int)MathF.Floor(fv), 0, height - 1);
        var y1 = Math.Clamp(y0 + 1, 0, height - 1);
        var fx = fu - MathF.Floor(fu);
        var fy = Math.Clamp(fv - y0, 0f, 1f);
        return BilinearRgb(rgb, width, x0, x1, y0, y1, fx, fy);
    }

    private static Vector3 SampleCubemapBilinear(IReadOnlyList<float[]> faces, int size, Vector3 dir)
    {
        var ax = MathF.Abs(dir.X);
        var ay = MathF.Abs(dir.Y);
        var az = MathF.Abs(dir.Z);
        int face;
        float ndcX;
        float ndcY;
        if (ax >= ay && ax >= az)
        {
            var inv = 1f / MathF.Max(ax, 1e-6f);
            if (dir.X >= 0f) { face = 0; ndcX = dir.Z * inv; ndcY = dir.Y * inv; }
            else { face = 1; ndcX = -dir.Z * inv; ndcY = dir.Y * inv; }
        }
        else if (ay >= az)
        {
            var inv = 1f / MathF.Max(ay, 1e-6f);
            if (dir.Y >= 0f) { face = 2; ndcX = dir.X * inv; ndcY = dir.Z * inv; }
            else { face = 3; ndcX = dir.X * inv; ndcY = -dir.Z * inv; }
        }
        else
        {
            var inv = 1f / MathF.Max(az, 1e-6f);
            if (dir.Z >= 0f) { face = 4; ndcX = -dir.X * inv; ndcY = dir.Y * inv; }
            else { face = 5; ndcX = dir.X * inv; ndcY = dir.Y * inv; }
        }
        var u = ndcX * 0.5f + 0.5f;
        var v = 0.5f - ndcY * 0.5f;
        return SampleRgbClampBilinear(faces[face], size, size, u, v);
    }

    private static Vector3 SampleRgbClampBilinear(float[] rgb, int width, int height, float u, float v)
    {
        var fu = Math.Clamp(u, 0f, 1f) * width - 0.5f;
        var fv = Math.Clamp(v, 0f, 1f) * height - 0.5f;
        var x0 = Math.Clamp((int)MathF.Floor(fu), 0, width - 1);
        var x1 = Math.Clamp(x0 + 1, 0, width - 1);
        var y0 = Math.Clamp((int)MathF.Floor(fv), 0, height - 1);
        var y1 = Math.Clamp(y0 + 1, 0, height - 1);
        var fx = Math.Clamp(fu - x0, 0f, 1f);
        var fy = Math.Clamp(fv - y0, 0f, 1f);
        return BilinearRgb(rgb, width, x0, x1, y0, y1, fx, fy);
    }

    private static Vector3 BilinearRgb(float[] rgb, int width, int x0, int x1, int y0, int y1, float fx, float fy)
    {
        var i00 = (y0 * width + x0) * 3;
        var i10 = (y0 * width + x1) * 3;
        var i01 = (y1 * width + x0) * 3;
        var i11 = (y1 * width + x1) * 3;
        var w00 = (1f - fx) * (1f - fy);
        var w10 = fx * (1f - fy);
        var w01 = (1f - fx) * fy;
        var w11 = fx * fy;
        return new Vector3(
            rgb[i00] * w00 + rgb[i10] * w10 + rgb[i01] * w01 + rgb[i11] * w11,
            rgb[i00 + 1] * w00 + rgb[i10 + 1] * w10 + rgb[i01 + 1] * w01 + rgb[i11 + 1] * w11,
            rgb[i00 + 2] * w00 + rgb[i10 + 2] * w10 + rgb[i01 + 2] * w01 + rgb[i11 + 2] * w11);
    }

    private static (Vector3 SkyAmbient, Vector3 GroundAmbient, Vector3[] Sh9) IntegrateIrradiance(float[] octLinear, int dim)
    {
        var shR = new double[BakedEnvMap.Sh9Count];
        var shG = new double[BakedEnvMap.Sh9Count];
        var shB = new double[BakedEnvMap.Sh9Count];
        double skyR = 0, skyG = 0, skyB = 0, skyW = 0;
        double gndR = 0, gndG = 0, gndB = 0, gndW = 0;
        double totalOmega = 0;
        var cell = 2.0 / dim;
        var cellArea = cell * cell;
        Span<float> basis = stackalloc float[BakedEnvMap.Sh9Count];

        for (var y = 0; y < dim; y++)
        {
            var oy = ((y + 0.5) / dim) * 2.0 - 1.0;
            for (var x = 0; x < dim; x++)
            {
                var ox = ((x + 0.5) / dim) * 2.0 - 1.0;
                double px = ox, py = oy;
                var pz = 1.0 - Math.Abs(px) - Math.Abs(py);
                if (pz < 0.0)
                {
                    var fx = (1.0 - Math.Abs(py)) * (px >= 0.0 ? 1.0 : -1.0);
                    var fy = (1.0 - Math.Abs(px)) * (py >= 0.0 ? 1.0 : -1.0);
                    px = fx;
                    py = fy;
                }
                var r = Math.Sqrt(px * px + py * py + pz * pz);
                var invR = 1.0 / Math.Max(r, 1e-8);
                var dir = new Vector3((float)(px * invR), (float)(py * invR), (float)(pz * invR));
                var dOmega = cellArea / (r * r * r);
                totalOmega += dOmega;

                var idx = (y * dim + x) * 3;
                double cr = Math.Max(0f, octLinear[idx]);
                double cg = Math.Max(0f, octLinear[idx + 1]);
                double cb = Math.Max(0f, octLinear[idx + 2]);

                BakedEnvMap.EvalSh9Basis(dir, basis);
                for (var k = 0; k < BakedEnvMap.Sh9Count; k++)
                {
                    var w = basis[k] * dOmega;
                    shR[k] += cr * w;
                    shG[k] += cg * w;
                    shB[k] += cb * w;
                }

                if (dir.Y > 0f)
                {
                    var wy = dir.Y * dOmega;
                    skyR += cr * wy;
                    skyG += cg * wy;
                    skyB += cb * wy;
                    skyW += wy;
                }
                else if (dir.Y < 0f)
                {
                    var wy = (-dir.Y) * dOmega;
                    gndR += cr * wy;
                    gndG += cg * wy;
                    gndB += cb * wy;
                    gndW += wy;
                }
            }
        }

        var omegaNorm = totalOmega > 1e-6 ? (4.0 * Math.PI) / totalOmega : 1.0;
        var sh9 = new Vector3[BakedEnvMap.Sh9Count];
        for (var k = 0; k < BakedEnvMap.Sh9Count; k++)
        {
            var bandMul = k == 0 ? 1.0 : (k <= 3 ? 2.0 / 3.0 : 0.25);
            var scale = bandMul * omegaNorm;
            sh9[k] = new Vector3((float)(shR[k] * scale), (float)(shG[k] * scale), (float)(shB[k] * scale));
        }

        var skyAmb = skyW > 1e-6 ? new Vector3((float)(skyR / skyW), (float)(skyG / skyW), (float)(skyB / skyW)) : Vector3.Zero;
        var gndAmb = gndW > 1e-6 ? new Vector3((float)(gndR / gndW), (float)(gndG / gndW), (float)(gndB / gndW)) : Vector3.Zero;
        return (skyAmb, gndAmb, sh9);
    }

    private static Vector3 SanitizeRadiance(Vector3 c, float cap) => new(
        float.IsFinite(c.X) ? Math.Clamp(c.X, 0f, cap) : 0f,
        float.IsFinite(c.Y) ? Math.Clamp(c.Y, 0f, cap) : 0f,
        float.IsFinite(c.Z) ? Math.Clamp(c.Z, 0f, cap) : 0f);

    private static void ForRows(int rows, Action<int> body)
    {
        if (!OperatingSystem.IsBrowser() && RuntimeFeature.IsMultithreadingSupported && Environment.ProcessorCount > 1 && rows > 1)
        {
            Parallel.For(0, rows, body);
            return;
        }
        for (var y = 0; y < rows; y++) body(y);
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
