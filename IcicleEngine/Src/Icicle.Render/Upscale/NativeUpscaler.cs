using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Extract;

namespace Icicle.Render.Upscale;

public sealed record NativeUpscalerCapabilities(
    bool Temporal,
    bool SupportsReactiveMask,
    bool SupportsSharpness,
    bool PreservesAlpha,
    bool RequiresCameraParams);

public sealed record NativeUpscalerConfig(
    (uint Width, uint Height) RenderSize,
    (uint Width, uint Height) DisplaySize,
    GpuTextureFormat ColorFormat,
    GpuTextureFormat DepthFormat,
    GpuTextureFormat MotionFormat,
    UpscaleQuality Quality,
    bool Hdr,
    bool DepthInverted);

public sealed record NativeUpscalerDispatchInputs(
    IGpuTexture Color,
    IGpuTexture Depth,
    IGpuTexture MotionVectors,
    IGpuTexture? ReactiveMask,
    IGpuTexture Output,
    (uint Width, uint Height) RenderSize,
    (uint Width, uint Height) DisplaySize,
    (float X, float Y) JitterPx,
    (float X, float Y) MotionVectorScale,
    double DeltaTimeMs,
    float PreExposure,
    float ExposureScale,
    bool ResetHistory,
    float CameraNear,
    float CameraFar,
    float CameraFovY,
    float Sharpness);

/// <summary>Active native upscaler instance bound to one View's dimensions for a GPU session.</summary>
public interface INativeUpscalerContext : IDisposable
{
    /// <summary>Executes native upscaling into <see cref="NativeUpscalerDispatchInputs.Output"/>. Returning <see langword="false"/> (or throwing) fails the frame with an <see cref="Icicle.Core.IcicleError"/>.</summary>
    bool Evaluate(NativeUpscalerDispatchInputs inputs);
}

/// <summary>Host-provided native upscaler backend (DLSS, FSR3/4, XeSS, DirectSR, MetalFX).</summary>
public interface INativeUpscaler
{
    UpscaleKind Kind { get; }
    NativeUpscalerCapabilities Capabilities { get; }
    bool IsSupported(GpuAdapterInfo? adapterInfo = null);
    UpscaleRecommendation QueryOptimalResolution(UpscaleResolutionQuery query);
    INativeUpscalerContext CreateContext(IGpuDevice device, NativeUpscalerConfig config);
}

/// <summary>Canonical upscaler backend selection and resolution computation rules.</summary>
public static class UpscaleSelection
{
    public static UpscaleKind? ResolveRequestedBackend(
        string? requested,
        INativeUpscaler? nativeUpscaler = null,
        GpuAdapterInfo? adapterInfo = null)
    {
        var req = string.IsNullOrWhiteSpace(requested) ? "auto" : requested.Trim().ToLowerInvariant();
        if (req == "none") return null;
        if (req == "tsr") return UpscaleKind.Tsr;
        if (req == "wgsl-fsr") return UpscaleKind.WgslFsr;
        if (req == "wgsl-fsr1") return UpscaleKind.WgslFsr1;

        var nativeReady = nativeUpscaler is not null && nativeUpscaler.IsSupported(adapterInfo);
        if (req == "auto")
            return nativeReady ? nativeUpscaler!.Kind : UpscaleKind.Tsr;

        return nativeReady && string.Equals(nativeUpscaler!.Kind.ToWireName(), req, StringComparison.Ordinal)
            ? nativeUpscaler.Kind
            : null;
    }

    public static string[] AvailableBackends(
        INativeUpscaler? nativeUpscaler = null,
        GpuAdapterInfo? adapterInfo = null)
    {
        if (nativeUpscaler is not null && nativeUpscaler.IsSupported(adapterInfo))
            return [nativeUpscaler.Kind.ToWireName(), "tsr", "wgsl-fsr", "wgsl-fsr1"];
        return ["tsr", "wgsl-fsr", "wgsl-fsr1"];
    }

    public static ((uint Width, uint Height) RenderSize, ResolvedUpscaling Upscaling)? ResolveFor(
        UpscalingSettings? settings,
        int width,
        int height,
        INativeUpscaler? nativeUpscaler = null,
        GpuAdapterInfo? adapterInfo = null)
    {
        if (settings is null || width <= 0 || height <= 0) return null;
        var requested = string.IsNullOrWhiteSpace(settings.Backend) ? "auto" : settings.Backend.Trim().ToLowerInvariant();
        var backendOpt = ResolveRequestedBackend(requested, nativeUpscaler, adapterInfo);
        if (backendOpt is not { } backend) return null;

        var nativeReady = nativeUpscaler is not null && nativeUpscaler.IsSupported(adapterInfo);
        var sharpness = Math.Clamp(settings.Sharpness, 0f, 1f);
        int renderWidth;
        int renderHeight;
        double mipBias;
        int phaseCount;

        if (settings.RenderScale is float explicitScale)
        {
            var scale = Math.Clamp(explicitScale, 0.1f, 1f);
            renderWidth = Math.Clamp((int)MathF.Round(width * scale, MidpointRounding.AwayFromZero), 1, width);
            renderHeight = Math.Clamp((int)MathF.Round(height * scale, MidpointRounding.AwayFromZero), 1, height);
            mipBias = UpscaleMath.RecommendedMipBias(renderWidth, width, backend);
            phaseCount = UpscaleMath.JitterPhaseCount(renderWidth, width);
        }
        else
        {
            var query = new UpscaleResolutionQuery(width, height, settings.Quality);
            var rec = nativeReady && nativeUpscaler!.Kind == backend
                ? nativeUpscaler.QueryOptimalResolution(query)
                : UpscaleMath.QueryDefaultResolution(query, backend);
            renderWidth = Math.Clamp(rec.RenderWidth, 1, width);
            renderHeight = Math.Clamp(rec.RenderHeight, 1, height);
            mipBias = rec.RecommendedMipBias;
            phaseCount = rec.JitterPhaseCount;
        }

        var renderScale = (float)renderWidth / Math.Max(1, width);
        var temporal = backend == UpscaleKind.WgslFsr1
            ? false
            : nativeUpscaler is not null && backend == nativeUpscaler.Kind
                ? nativeUpscaler.Capabilities.Temporal
                : true;
        var wire = backend.ToWireName();

        return (
            ((uint)renderWidth, (uint)renderHeight),
            new ResolvedUpscaling(
                backend,
                string.Equals(requested, wire, StringComparison.Ordinal) ? null : requested,
                settings.Quality,
                renderScale,
                sharpness,
                (float)mipBias,
                phaseCount,
                temporal));
    }
}
