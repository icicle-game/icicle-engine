namespace Icicle.Core;

public enum UpscaleKind
{
    None,
    Tsr,
    WgslFsr1,
    WgslFsr,
    Dlss,
    Fsr3,
    Fsr4,
    Xess,
    DirectSr,
    MetalFx,
}

/// <summary>
/// How much smaller than the window the 3D picture is drawn before it is scaled up; most ways of scaling use the shares given
/// here.
/// </summary>
public enum UpscaleQuality
{
    /// <summary>At full size: only the edges get smoother.</summary>
    NativeAA,
    /// <summary>1/1.3 of the width and height.</summary>
    UltraQuality,
    /// <summary>1/1.5 of the width and height.</summary>
    Quality,
    /// <summary>1/1.7 of the width and height.</summary>
    Balanced,
    /// <summary>Half the width and height.</summary>
    Performance,
    /// <summary>A third of the width and height.</summary>
    UltraPerformance,
}

public sealed record UpscaleResolutionQuery(int OutputWidth, int OutputHeight, UpscaleQuality Quality);

public sealed record UpscaleRecommendation(
    int RenderWidth,
    int RenderHeight,
    int MinRenderWidth,
    int MinRenderHeight,
    int MaxRenderWidth,
    int MaxRenderHeight,
    double RecommendedMipBias,
    int JitterPhaseCount);

/// <summary>Resolution divisor, mip bias, Halton(2,3) jitter, and projection shear helpers for upscaling.</summary>
public static class UpscaleMath
{
    /// <summary>What a request may name as its upscaler: "auto", or a kind by its wire name.</summary>
    public static IReadOnlyList<string> PreferenceNames { get; } =
        ["auto", .. Enum.GetValues<UpscaleKind>().Select(static k => k.ToWireName())];

    public static IReadOnlyList<string> QualityNames { get; } =
        [.. Enum.GetValues<UpscaleQuality>().Select(static q => q.ToWireName())];

    /// <summary>The quality of one of the <see cref="QualityNames"/>.</summary>
    public static UpscaleQuality ParseQuality(string wireName) =>
        Enum.GetValues<UpscaleQuality>().Single(q => q.ToWireName() == wireName);

    public static string ToWireName(this UpscaleKind kind) => kind switch
    {
        UpscaleKind.None => "none",
        UpscaleKind.Tsr => "tsr",
        UpscaleKind.WgslFsr1 => "wgsl-fsr1",
        UpscaleKind.WgslFsr => "wgsl-fsr",
        UpscaleKind.Dlss => "dlss",
        UpscaleKind.Fsr3 => "fsr3",
        UpscaleKind.Fsr4 => "fsr4",
        UpscaleKind.Xess => "xess",
        UpscaleKind.DirectSr => "directsr",
        UpscaleKind.MetalFx => "metalfx",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static string ToWireName(this UpscaleQuality quality) => quality switch
    {
        UpscaleQuality.NativeAA => "nativeAA",
        UpscaleQuality.UltraQuality => "ultraQuality",
        UpscaleQuality.Quality => "quality",
        UpscaleQuality.Balanced => "balanced",
        UpscaleQuality.Performance => "performance",
        UpscaleQuality.UltraPerformance => "ultraPerformance",
        _ => throw new ArgumentOutOfRangeException(nameof(quality), quality, null),
    };

    public static double DefaultScaleDivisor(UpscaleQuality quality, UpscaleKind kind = UpscaleKind.Tsr) =>
        kind == UpscaleKind.Xess
            ? quality switch
            {
                UpscaleQuality.NativeAA => 1.0,
                UpscaleQuality.UltraQuality => 1.5,
                UpscaleQuality.Quality => 1.7,
                UpscaleQuality.Balanced => 2.0,
                UpscaleQuality.Performance => 2.3,
                UpscaleQuality.UltraPerformance => 3.0,
                _ => throw new ArgumentOutOfRangeException(nameof(quality), quality, null),
            }
            : quality switch
            {
                UpscaleQuality.NativeAA => 1.0,
                UpscaleQuality.UltraQuality => 1.3,
                UpscaleQuality.Quality => 1.5,
                UpscaleQuality.Balanced => 1.7,
                UpscaleQuality.Performance => 2.0,
                UpscaleQuality.UltraPerformance => 3.0,
                _ => throw new ArgumentOutOfRangeException(nameof(quality), quality, null),
            };

    public static int JitterPhaseCount(int renderWidth, int outputWidth)
    {
        var ratio = Math.Max(1.0, (double)outputWidth / Math.Max(1, renderWidth));
        return Math.Max(8, (int)Math.Ceiling(8.0 * ratio * ratio));
    }

    public static double RecommendedMipBias(int renderWidth, int outputWidth, UpscaleKind kind = UpscaleKind.Tsr)
    {
        var scale = Math.Max(1.0, (double)outputWidth / Math.Max(1, renderWidth));
        if (scale <= 1.0) return 0.0;
        var baseBias = -Math.Log2(scale);
        return kind is UpscaleKind.Xess or UpscaleKind.MetalFx or UpscaleKind.WgslFsr1
            ? baseBias
            : baseBias - 1.0;
    }

    public static UpscaleRecommendation QueryDefaultResolution(
        UpscaleResolutionQuery query,
        UpscaleKind kind = UpscaleKind.Tsr)
    {
        var divisor = DefaultScaleDivisor(query.Quality, kind);
        static int ClampDim(double v, int max) => Math.Max(1, Math.Min(Math.Max(1, max), (int)Math.Round(v, MidpointRounding.AwayFromZero)));
        var rw = ClampDim(query.OutputWidth / divisor, query.OutputWidth);
        var rh = ClampDim(query.OutputHeight / divisor, query.OutputHeight);
        return new UpscaleRecommendation(
            rw,
            rh,
            ClampDim(query.OutputWidth / 3.0, query.OutputWidth),
            ClampDim(query.OutputHeight / 3.0, query.OutputHeight),
            Math.Max(1, query.OutputWidth),
            Math.Max(1, query.OutputHeight),
            RecommendedMipBias(rw, query.OutputWidth, kind),
            JitterPhaseCount(rw, query.OutputWidth));
    }

    private static double Halton(int index, int @base)
    {
        var factor = 1.0;
        var result = 0.0;
        var n = index;
        while (n > 0)
        {
            factor /= @base;
            result += factor * (n % @base);
            n /= @base;
        }
        return result;
    }

    /// <summary>1-based Halton(2, 3) sub-pixel offset centered in [-0.5, 0.5] render pixels.</summary>
    public static (double X, double Y) HaltonJitterPx(int frameIndex, int phaseCount)
    {
        var safePhase = Math.Max(1, phaseCount);
        var wrapped = ((frameIndex % safePhase) + safePhase) % safePhase;
        var sample = wrapped + 1;
        return (Halton(sample, 2) - 0.5, Halton(sample, 3) - 0.5);
    }

    /// <summary>Applies top-left pixel jitter to any column-major 4x4 projection matrix (perspective, orthographic or custom).</summary>
    public static float[] ApplyProjectionJitter(ReadOnlySpan<float> projection, (double X, double Y) jitterPx, (int Width, int Height) renderSize)
    {
        var output = projection.ToArray();
        if (renderSize.Width <= 0 || renderSize.Height <= 0 || (jitterPx.X == 0.0 && jitterPx.Y == 0.0) || output.Length < 16)
            return output;
        // Adds the NDC offset times clip w to clip x/y, so every projection moves by exactly jitterPx.
        var dx = 2.0 * jitterPx.X / renderSize.Width;
        var dy = -2.0 * jitterPx.Y / renderSize.Height;
        for (var c = 0; c < 4; c++)
        {
            output[c * 4] = (float)(output[c * 4] + dx * output[c * 4 + 3]);
            output[c * 4 + 1] = (float)(output[c * 4 + 1] + dy * output[c * 4 + 3]);
        }
        return output;
    }
}
