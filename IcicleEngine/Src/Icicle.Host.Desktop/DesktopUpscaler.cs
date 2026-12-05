using System.Runtime.CompilerServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Upscale;
using RenderUpscalerConfig = Icicle.Render.Upscale.NativeUpscalerConfig;

namespace Icicle.Host.Desktop;

public sealed record DesktopUpscalerProbeSummary(
    VulkanProbeResult Vulkan,
    UpscalerProbeReport Upscalers);

public sealed record DesktopUpscalerDiagnostic(
    string Requested,
    bool Available,
    UpscaleKind? Resolved,
    IReadOnlyList<UpscaleKind> AvailableBackends,
    string? Reason = null,
    string? LibraryName = null,
    string? HardwareSummary = null);

public sealed record UpscalerCapabilities(
    UpscaleKind Kind,
    string DisplayName,
    bool Temporal,
    bool SupportsDynamicResolution,
    bool SupportsReactiveMask,
    bool SupportsExposureTexture,
    bool SupportsAutoExposure,
    bool SupportsSharpness,
    bool PreservesAlpha,
    bool RequiresCameraParams);

public sealed record NativeUpscalerConfig(
    (uint Width, uint Height) RenderSize,
    (uint Width, uint Height) DisplaySize,
    UpscaleQuality Quality,
    bool Hdr = true,
    bool DepthInverted = false);

public sealed record NativeUpscalerInputs(
    (uint Width, uint Height) RenderSize,
    (uint Width, uint Height) DisplaySize,
    (float X, float Y) JitterPx,
    (float X, float Y) MotionVectorScale,
    float DeltaTimeMs,
    float PreExposure,
    float ExposureScale,
    bool ResetHistory,
    float CameraNear,
    float CameraFar,
    float CameraFovY,
    IGpuTexture Color,
    IGpuTexture Output,
    IGpuTexture? Depth = null,
    IGpuTexture? MotionVectors = null,
    IGpuTexture? ReactiveMask = null,
    float Sharpness = 0f);

/// <summary>
/// Probes Vulkan capabilities and the 6 native upscaler backends (<c>dlss -> xess -> fsr4 -> fsr3 -> directsr -> metalfx</c>),
/// diagnoses preferences without silent downgrade on explicit requests (skipping <c>builtin-vulkan-compute</c> under
/// <c>"auto"</c> so it falls back to <see cref="UpscaleKind.Tsr"/>), and executes zero-copy Vulkan interop with a
/// 3-frame in-flight ring buffer.
/// </summary>
public sealed class DesktopUpscaler : INativeUpscaler
{
    public const string BuiltinVulkanComputeLib = "builtin-vulkan-compute";
    public const int InFlightRingSize = 3;

    /// <summary>Priority order for <c>"auto"</c> vendor SDK selection.</summary>
    public static IReadOnlyList<UpscaleKind> AutoPriority { get; } =
    [
        UpscaleKind.Dlss,
        UpscaleKind.Xess,
        UpscaleKind.Fsr4,
        UpscaleKind.Fsr3,
        UpscaleKind.DirectSr,
        UpscaleKind.MetalFx,
    ];

    private static readonly UpscalerCapabilities FallbackCapabilities = new(
        UpscaleKind.None,
        "Unavailable Native Upscaler",
        Temporal: true,
        SupportsDynamicResolution: true,
        SupportsReactiveMask: true,
        SupportsExposureTexture: true,
        SupportsAutoExposure: true,
        SupportsSharpness: false,
        PreservesAlpha: false,
        RequiresCameraParams: false);

    private readonly IDesktopNativeAddon _addon;
    private readonly DesktopWindowThread? _thread;
    private readonly string _preference;
    private readonly NativeUpscalerProbeEntry? _selected;
    private readonly NativeUpscalerCapabilities _renderCapabilities;

    private DesktopUpscaler(
        IDesktopNativeAddon addon,
        string preference,
        NativeUpscalerProbeEntry? selected,
        DesktopWindowThread? thread)
    {
        _addon = addon;
        _thread = thread;
        _preference = preference;
        _selected = selected;
        Kind = selected?.Kind ?? UpscaleKind.None;
        Capabilities = selected is not null
            ? new UpscalerCapabilities(
                selected.Kind,
                selected.DisplayName,
                selected.Temporal,
                selected.SupportsDynamicResolution,
                selected.SupportsReactiveMask,
                selected.SupportsExposureTexture,
                selected.SupportsAutoExposure,
                selected.SupportsSharpness,
                selected.PreservesAlpha,
                selected.RequiresCameraParams)
            : FallbackCapabilities;
        _renderCapabilities = new NativeUpscalerCapabilities(
            Temporal: Capabilities.Temporal,
            SupportsReactiveMask: Capabilities.SupportsReactiveMask,
            SupportsSharpness: Capabilities.SupportsSharpness,
            PreservesAlpha: Capabilities.PreservesAlpha,
            RequiresCameraParams: Capabilities.RequiresCameraParams);
    }

    public UpscaleKind Kind { get; }
    public UpscalerCapabilities Capabilities { get; }
    NativeUpscalerCapabilities INativeUpscaler.Capabilities => _renderCapabilities;

    public static VulkanProbeResult ProbeVulkan(IDesktopNativeAddon? addon = null) =>
        (addon ?? DesktopNativeAddon.Load()).ProbeVulkan();

    public static UpscalerProbeReport ProbeUpscalers(IDesktopNativeAddon? addon = null) =>
        (addon ?? DesktopNativeAddon.Load()).ProbeUpscalers();

    public static DesktopUpscalerProbeSummary Probe(IDesktopNativeAddon? addon = null)
    {
        var native = addon ?? DesktopNativeAddon.Load();
        return new DesktopUpscalerProbeSummary(native.ProbeVulkan(), native.ProbeUpscalers());
    }

    public static bool IsExternalVendorSdk(NativeUpscalerProbeEntry? entry) =>
        entry is { Available: true, HardwareMatch: true } &&
        !string.Equals(entry.LibraryName, BuiltinVulkanComputeLib, StringComparison.Ordinal);

    public static bool IsWgslOrNone(string preference) =>
        preference is "none" or "tsr" or "wgsl-fsr" or "wgsl-fsr1";

    /// <summary>
    /// Evaluates <paramref name="preference"/> (<c>"auto"</c> or a wire <see cref="UpscaleKind"/> name) against
    /// <paramref name="probe"/>. <c>"auto"</c> skips <c>builtin-vulkan-compute</c> and falls back to <c>tsr</c>;
    /// explicit native backends never silently downgrade.
    /// </summary>
    public static DesktopUpscalerDiagnostic Diagnose(
        string preference,
        DesktopUpscalerProbeSummary probe,
        GpuAdapterPreference adapter = GpuAdapterPreference.Hardware)
    {
        ArgumentException.ThrowIfNullOrEmpty(preference);
        ArgumentNullException.ThrowIfNull(probe);

        var isSoftware = adapter == GpuAdapterPreference.Software;
        var available = new List<UpscaleKind>();
        if (!isSoftware)
        {
            foreach (var b in probe.Upscalers.Backends)
            {
                if (b.Available && b.HardwareMatch)
                    available.Add(b.Kind);
            }
        }
        available.Add(UpscaleKind.Tsr);
        available.Add(UpscaleKind.WgslFsr);
        available.Add(UpscaleKind.WgslFsr1);

        var hwSummary = SummarizeHardware(probe.Vulkan);

        if (IsWgslOrNone(preference) && DesktopNativeAddon.TryParseUpscaleKind(preference, out var wgslKind))
            return new DesktopUpscalerDiagnostic(preference, true, wgslKind, available, HardwareSummary: hwSummary);

        var byKind = new Dictionary<UpscaleKind, NativeUpscalerProbeEntry>();
        foreach (var b in probe.Upscalers.Backends)
            byKind[b.Kind] = b;

        if (string.Equals(preference, "auto", StringComparison.Ordinal))
        {
            NativeUpscalerProbeEntry? chosen = null;
            if (!isSoftware)
            {
                if (probe.Upscalers.PreferredNative is { } prefKind &&
                    byKind.TryGetValue(prefKind, out var prefEntry) &&
                    IsExternalVendorSdk(prefEntry))
                {
                    chosen = prefEntry;
                }
                else
                {
                    foreach (var k in AutoPriority)
                    {
                        if (byKind.TryGetValue(k, out var candidate) && IsExternalVendorSdk(candidate))
                        {
                            chosen = candidate;
                            break;
                        }
                    }
                }
            }

            return new DesktopUpscalerDiagnostic(
                "auto",
                true,
                chosen?.Kind ?? UpscaleKind.Tsr,
                available,
                LibraryName: chosen?.LibraryName,
                HardwareSummary: hwSummary);
        }

        NativeUpscalerProbeEntry? entry = null;
        if (DesktopNativeAddon.TryParseUpscaleKind(preference, out var explicitKind))
            byKind.TryGetValue(explicitKind, out entry);

        var libName = string.IsNullOrEmpty(entry?.LibraryName) ? null : entry.LibraryName;
        var availNames = string.Join(", ", available.Select(static k => k.ToWireName()));

        if (isSoftware)
        {
            return new DesktopUpscalerDiagnostic(
                preference,
                false,
                null,
                available,
                $"Upscaler \"{preference}\" requires a hardware GPU adapter and cannot run with --adapter software. Available backends: {availNames}. Please choose another upscaler.",
                libName,
                hwSummary);
        }

        if (entry is { Available: true, HardwareMatch: true })
        {
            return new DesktopUpscalerDiagnostic(
                preference,
                true,
                entry.Kind,
                available,
                LibraryName: libName,
                HardwareSummary: hwSummary);
        }

        var baseReason = entry is { Available: true, HardwareMatch: false }
            ? $"GPU hardware does not match \"{preference}\" requirements"
            : (!string.IsNullOrEmpty(entry?.Reason)
                ? entry.Reason
                : $"Backend \"{preference}\" is not supported on platform \"{probe.Upscalers.Platform}\".");
        var libDetail = libName is not null ? $" (expected library: {libName})" : string.Empty;
        var hwDetail = hwSummary is not null ? $" on {hwSummary}" : string.Empty;

        return new DesktopUpscalerDiagnostic(
            preference,
            false,
            null,
            available,
            $"Upscaler \"{preference}\" is unavailable{hwDetail}: {baseReason}{libDetail}. Available backends: {availNames}. Please choose another upscaler.",
            libName,
            hwSummary);
    }

    public static DesktopUpscaler Create(string preference = "auto", IDesktopNativeAddon? addon = null) =>
        Create(preference, addon, thread: null);

    internal static DesktopUpscaler Create(string preference, IDesktopNativeAddon? addon, DesktopWindowThread? thread)
    {
        (IDesktopNativeAddon Native, UpscalerProbeReport Report) probe()
        {
            var n = addon ?? DesktopNativeAddon.Load();
            return (n, n.ProbeUpscalers());
        }

        var (native, report) = thread is not null ? thread.Invoke(probe) : probe();
        var byKind = new Dictionary<UpscaleKind, NativeUpscalerProbeEntry>();
        foreach (var b in report.Backends)
            byKind[b.Kind] = b;

        NativeUpscalerProbeEntry? selected = null;
        if (string.Equals(preference, "auto", StringComparison.Ordinal))
        {
            foreach (var k in AutoPriority)
            {
                if (byKind.TryGetValue(k, out var candidate) && IsExternalVendorSdk(candidate))
                {
                    selected = candidate;
                    break;
                }
            }
        }
        else if (DesktopNativeAddon.TryParseUpscaleKind(preference, out var reqKind))
        {
            byKind.TryGetValue(reqKind, out selected);
        }

        return new DesktopUpscaler(native, preference, selected, thread);
    }

    public bool IsSupported(GpuAdapterInfo? adapterInfo = null)
    {
        if (_selected is not { Available: true } || IsWgslOrNone(_preference))
            return false;
        if (adapterInfo is null) return true;
        if (adapterInfo.IsFallbackAdapter) return false;
        var vendor = (adapterInfo.Vendor ?? string.Empty).ToLowerInvariant();
        return _selected.Kind switch
        {
            UpscaleKind.Dlss => vendor.Contains("nvidia", StringComparison.Ordinal),
            UpscaleKind.Fsr4 => vendor.Contains("amd", StringComparison.Ordinal) || vendor.Contains("ati", StringComparison.Ordinal),
            UpscaleKind.DirectSr => OperatingSystem.IsWindows(),
            UpscaleKind.MetalFx => OperatingSystem.IsMacOS(),
            _ => true,
        };
    }

    public UpscaleRecommendation QueryOptimalResolution(UpscaleResolutionQuery query) =>
        UpscaleMath.QueryDefaultResolution(query, Kind);

    public DesktopUpscalerContext CreateContext(IGpuDevice device, NativeUpscalerConfig config)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        var nativeDev = TryUnwrap<INativeGpuDevice>(device);
        var vulkan = nativeDev?.GetVulkanHandles();

        var req = new UpscalerContextCreateRequest(
            Kind.ToWireName(),
            config.RenderSize.Width,
            config.RenderSize.Height,
            config.DisplaySize.Width,
            config.DisplaySize.Height,
            QualityWireName(config.Quality),
            config.Hdr,
            config.DepthInverted,
            vulkan);
        var contextId = _thread is not null
            ? _thread.Invoke(() => _addon.CreateUpscalerContext(req))
            : _addon.CreateUpscalerContext(req);

        return new DesktopUpscalerContext(_addon, device, contextId, vulkan, _thread);
    }

    INativeUpscalerContext INativeUpscaler.CreateContext(IGpuDevice device, RenderUpscalerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return CreateContext(device, new NativeUpscalerConfig(
            config.RenderSize,
            config.DisplaySize,
            config.Quality,
            config.Hdr,
            config.DepthInverted));
    }

    private static string QualityWireName(UpscaleQuality q) => q switch
    {
        UpscaleQuality.NativeAA => "native",
        UpscaleQuality.UltraQuality => "ultra-quality",
        UpscaleQuality.Quality => "quality",
        UpscaleQuality.Balanced => "balanced",
        UpscaleQuality.Performance => "performance",
        UpscaleQuality.UltraPerformance => "ultra-performance",
        _ => "quality",
    };

    private static string? SummarizeHardware(VulkanProbeResult vulkan)
    {
        var primary = vulkan.Devices.FirstOrDefault(static d => d.DeviceType == "discrete")
            ?? vulkan.Devices.FirstOrDefault(static d => d.DeviceType == "integrated")
            ?? vulkan.Devices.FirstOrDefault();
        if (primary is null) return null;
        var caps = new List<string>(2);
        if (primary.CooperativeMatrix)
            caps.Add($"CooperativeMatrix({primary.CooperativeMatrixConfigs.Count})");
        if (primary.Dp4a)
            caps.Add("DP4a");
        return caps.Count > 0 ? $"{primary.DeviceName} [{string.Join(", ", caps)}]" : primary.DeviceName;
    }

    internal static T? TryUnwrap<T>(object instance) where T : class
    {
        var cur = instance;
        while (true)
        {
            if (cur is T match) return match;
            if (cur is IGpuUnwrappable wrap) cur = wrap.Inner;
            else return null;
        }
    }
}

/// <summary>Live native upscaler context holding cached Vulkan image views and a 3-frame in-flight ring buffer.</summary>
public sealed class DesktopUpscalerContext : INativeUpscalerContext
{
    private sealed record CachedView(IGpuTextureView View, ulong Image, ulong ViewHandle);

    private readonly IDesktopNativeAddon _addon;
    private readonly DesktopWindowThread? _thread;
    private readonly IGpuDevice _device;
    private readonly ulong _contextId;
    private readonly NativeVulkanHandles? _vulkan;
    private readonly ConditionalWeakTable<IGpuTexture, CachedView> _views = new();
    private readonly ConditionalWeakTable<IGpuTexture, object> _initializedOutputs = new();
    private readonly object?[][] _inFlightRing = new object?[DesktopUpscaler.InFlightRingSize][];
    private int _frameIndex;
    private int _destroyed;

    internal DesktopUpscalerContext(
        IDesktopNativeAddon addon,
        IGpuDevice device,
        ulong contextId,
        NativeVulkanHandles? vulkan,
        DesktopWindowThread? thread = null)
    {
        _addon = addon;
        _thread = thread;
        _device = device;
        _contextId = contextId;
        _vulkan = vulkan;

        _ = device.Lost.ContinueWith(
            _ => Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public bool IsDisposed => Volatile.Read(ref _destroyed) != 0;

    bool INativeUpscalerContext.Evaluate(NativeUpscalerDispatchInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        return Evaluate(new NativeUpscalerInputs(
            RenderSize: inputs.RenderSize,
            DisplaySize: inputs.DisplaySize,
            JitterPx: inputs.JitterPx,
            MotionVectorScale: inputs.MotionVectorScale,
            DeltaTimeMs: (float)inputs.DeltaTimeMs,
            PreExposure: inputs.PreExposure,
            ExposureScale: inputs.ExposureScale,
            ResetHistory: inputs.ResetHistory,
            CameraNear: inputs.CameraNear,
            CameraFar: inputs.CameraFar,
            CameraFovY: inputs.CameraFovY,
            Color: inputs.Color,
            Output: inputs.Output,
            Depth: inputs.Depth,
            MotionVectors: inputs.MotionVectors,
            ReactiveMask: inputs.ReactiveMask,
            Sharpness: inputs.Sharpness));
    }

    public bool Evaluate(NativeUpscalerInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (IsDisposed) return false;

        var baseReq = new UpscalerEvaluateRequest(
            inputs.RenderSize.Width,
            inputs.RenderSize.Height,
            inputs.DisplaySize.Width,
            inputs.DisplaySize.Height,
            inputs.JitterPx.X,
            inputs.JitterPx.Y,
            inputs.MotionVectorScale.X,
            inputs.MotionVectorScale.Y,
            inputs.DeltaTimeMs,
            inputs.PreExposure,
            inputs.ExposureScale,
            inputs.ResetHistory,
            inputs.CameraNear,
            inputs.CameraFar,
            inputs.CameraFovY,
            inputs.Sharpness);

        if (_vulkan is null)
            return EvaluateOnThread(baseReq);

        if (inputs.Color.Format != GpuTextureFormat.Rgba16Float ||
            inputs.Output.Format != GpuTextureFormat.Rgba16Float)
        {
            return false;
        }

        var color = ResolveView(inputs.Color);
        var output = ResolveView(inputs.Output);
        if (color is null || output is null) return false;

        var depth = ResolveView(inputs.Depth);
        var motion = ResolveView(inputs.MotionVectors);
        var reactive = ResolveView(inputs.ReactiveMask);

        using var enc = _device.CreateCommandEncoder(new GpuCommandEncoderDescriptor
        {
            Label = "native-upscaler-transition",
        });

        // Mark newly allocated output textures initialized in wgpu-core so later passes preserve external writes.
        if (!_initializedOutputs.TryGetValue(inputs.Output, out _) &&
            (inputs.Output.Usage & GpuTextureUsage.RenderAttachment) != 0)
        {
            using var pass = enc.BeginRenderPass(new GpuRenderPassDescriptor
            {
                Label = "native-upscaler-init-output",
                ColorAttachments =
                [
                    new GpuRenderPassColorAttachment
                    {
                        View = output.View,
                        LoadOp = GpuLoadOp.Clear,
                        StoreOp = GpuStoreOp.Store,
                        ClearValue = new GpuColor(0, 0, 0, 0),
                    },
                ],
            });
            pass.End();
            _initializedOutputs.AddOrUpdate(inputs.Output, new object());
        }

        var nativeEnc = DesktopUpscaler.TryUnwrap<INativeGpuCommandEncoder>(enc);
        if (nativeEnc is not null)
        {
            var reads = new List<IGpuTexture>(4) { inputs.Color };
            if (depth is not null && inputs.Depth is not null) reads.Add(inputs.Depth);
            if (motion is not null && inputs.MotionVectors is not null) reads.Add(inputs.MotionVectors);
            if (reactive is not null && inputs.ReactiveMask is not null) reads.Add(inputs.ReactiveMask);
            nativeEnc.TransitionTextures(reads.ToArray(), [inputs.Output]);
        }

        using var cmd = enc.Finish();
        _device.Queue.Submit([cmd]);

        // Retain texture and view wrappers for 3 frames while the external Vulkan command buffer is in flight.
        _inFlightRing[_frameIndex % DesktopUpscaler.InFlightRingSize] =
        [
            inputs.Color, color.View,
            inputs.Depth, depth?.View,
            inputs.MotionVectors, motion?.View,
            inputs.ReactiveMask, reactive?.View,
            inputs.Output, output.View,
        ];
        _frameIndex++;

        return EvaluateOnThread(baseReq with
        {
            Vulkan = new UpscalerEvaluateVulkanHandles(
                color.Image,
                color.ViewHandle,
                output.Image,
                output.ViewHandle,
                depth?.Image ?? 0UL,
                depth?.ViewHandle ?? 0UL,
                motion?.Image ?? 0UL,
                motion?.ViewHandle ?? 0UL,
                reactive?.Image ?? 0UL,
                reactive?.ViewHandle ?? 0UL),
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _destroyed, 1) != 0) return;
        try
        {
            if (_thread is not null)
                _thread.Invoke(() => _addon.DestroyUpscalerContext(_contextId));
            else
                _addon.DestroyUpscalerContext(_contextId);
        }
        catch (ObjectDisposedException)
        {
            // Window thread already stopped (e.g. late device.Lost continuation).
        }
        Array.Clear(_inFlightRing);
    }

    private bool EvaluateOnThread(UpscalerEvaluateRequest req)
    {
        if (_thread is null || _thread.IsCurrentThread)
        {
            if (IsDisposed) return false;
            var res = _addon.EvaluateUpscaler(_contextId, req);
            return res.Ok && res.Executed;
        }
        return _thread.Invoke(() =>
        {
            if (IsDisposed) return false;
            var res = _addon.EvaluateUpscaler(_contextId, req);
            return res.Ok && res.Executed;
        });
    }

    private CachedView? ResolveView(IGpuTexture? texture)
    {
        if (texture is null) return null;
        var nativeTex = DesktopUpscaler.TryUnwrap<INativeGpuTexture>(texture);
        if (nativeTex is null) return null;
        var image = nativeTex.GetVulkanImage();
        if (image == 0UL) return null;

        if (_views.TryGetValue(texture, out var cached) && cached.Image == image && cached.ViewHandle != 0UL)
            return cached;

        var view = texture.CreateView();
        var nativeView = DesktopUpscaler.TryUnwrap<INativeGpuTextureView>(view);
        var viewHandle = nativeView?.GetVulkanImageView() ?? 0UL;
        if (viewHandle == 0UL)
        {
            view.Dispose();
            return null;
        }
        var entry = new CachedView(view, image, viewHandle);
        _views.AddOrUpdate(texture, entry);
        return entry;
    }
}
