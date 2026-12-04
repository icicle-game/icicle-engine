using System.Text;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Host.Native;
using Icicle.Importers;
using Icicle.Physics;
using Icicle.Physics.Bepu;
using Icicle.Render;
using Icicle.Render.Extract;
using Icicle.Render.Upscale;
using Icicle.UI;
using DesktopUpscalerConfig = Icicle.Host.Desktop.NativeUpscalerConfig;
using RenderUpscalerConfig = Icicle.Render.Upscale.NativeUpscalerConfig;

namespace Icicle.Cli;

/// <summary>
/// Adapts <see cref="DesktopUpscaler"/> from <c>Icicle.Host.Desktop</c> to
/// <see cref="INativeUpscaler"/> in <c>Icicle.Render</c> without introducing a cross-package edge.
/// </summary>
public sealed class UpscalerBridge : INativeUpscaler
{
    private readonly DesktopUpscaler _inner;

    public UpscalerBridge(DesktopUpscaler inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        var caps = inner.Capabilities;
        Capabilities = new NativeUpscalerCapabilities(
            Temporal: caps.Temporal,
            SupportsReactiveMask: caps.SupportsReactiveMask,
            SupportsSharpness: caps.SupportsSharpness,
            PreservesAlpha: caps.PreservesAlpha,
            RequiresCameraParams: caps.RequiresCameraParams);
    }

    public UpscaleKind Kind => _inner.Kind;
    public NativeUpscalerCapabilities Capabilities { get; }

    public bool IsSupported(GpuAdapterInfo? adapterInfo = null) => _inner.IsSupported(adapterInfo);

    public UpscaleRecommendation QueryOptimalResolution(UpscaleResolutionQuery query) =>
        _inner.QueryOptimalResolution(query);

    public INativeUpscalerContext CreateContext(IGpuDevice device, RenderUpscalerConfig config)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        var desktopConfig = new DesktopUpscalerConfig(
            config.RenderSize,
            config.DisplaySize,
            config.Quality,
            config.Hdr,
            config.DepthInverted);
        return new UpscalerContextBridge(_inner.CreateContext(device, desktopConfig));
    }

    private sealed class UpscalerContextBridge(DesktopUpscalerContext inner) : INativeUpscalerContext
    {
        public bool Evaluate(NativeUpscalerDispatchInputs inputs)
        {
            ArgumentNullException.ThrowIfNull(inputs);
            return inner.Evaluate(new NativeUpscalerInputs(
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

        public void Dispose() => inner.Dispose();
    }
}

/// <summary>Wraps a <see cref="NativeHost"/> as <see cref="IRenderHost"/> so render and UI plugins receive GPU, surface, font fallback, and native upscaler handles.</summary>
public sealed class CliRenderHost : IRenderHost
{
    private readonly NativeHost _inner;
    private readonly INativeUpscaler? _upscaler;

    public CliRenderHost(NativeHost inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _upscaler = inner.Upscaler switch
        {
            INativeUpscaler native => native,
            DesktopUpscaler desktop => new UpscalerBridge(desktop),
            _ => null,
        };
    }

    public static IHost Wrap(NativeHost host) => new CliRenderHost(host);

    public string? Name => _inner.Name;
    public bool SharedMemory => _inner.SharedMemory;
    public bool Threads => _inner.Threads;
    public bool CanBlock => _inner.CanBlock;
    public int CoreBudget => _inner.CoreBudget;
    public double? Now() => _inner.Now();
    public double? TimeOrigin => _inner.TimeOrigin;
    public IHostFiles? Files => _inner.Files;
    public bool AssignIds => _inner.AssignIds;
    public IHostInput? Input => _inner.Input;
    public IHostAudio? Audio => _inner.Audio;
    public IHostStorage? Storage => _inner.Storage;
    public Func<Task<IGpuDevice>>? SharedDeviceFactory => _inner.GpuDevice;
    public string GpuBackend => _inner.GpuBackend;
    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets => _inner.PresentationTargets;
    public Func<string, Icicle.Render.Extract.RgbaImage, Task>? WriteImageAsync =>
        _inner.Files is null
            ? null
            : (path, image) => _inner.WriteImageAsync(path, new Icicle.Host.Native.RgbaImage(image.Width, image.Height, image.Pixels));
    public Func<string, Task<HostFontFile?>>? FallbackFontAsync =>
        _inner.FontFallback is null
            ? null
            : text =>
            {
                if (string.IsNullOrEmpty(text) || Rune.DecodeFromUtf16(text, out var rune, out _) != System.Buffers.OperationStatus.Done)
                    return Task.FromResult<HostFontFile?>(null);
                return _inner.FontFallback((uint)rune.Value);
            };
    public INativeUpscaler? Upscaler => _upscaler;
}

/// <summary>Default engine plugin bundles supplied by CLI commands.</summary>
public static class CliEnginePlugins
{
    /// <summary>Full engine runtime plugin bundle (all members removable via <c>--without</c>).</summary>
    public static IReadOnlyList<PluginRef> Default { get; } =
    [
        RenderPlugins.Default,
        new PluginGroup(
            "icicle.cli.defaults",
            [
                ImportersPlugin.Instance,
                AudioPlugin.Instance,
                PhysicsPlugin.Instance,
                BepuPhysicsPlugin.Instance,
                UiPlugin.Plugin,
            ]),
    ];

    /// <summary>Lightweight offline plugin list for <c>bake</c> and <c>ids</c> (registers importers without starting a GPU).</summary>
    public static IReadOnlyList<PluginRef> OfflineAssets { get; } =
    [
        ImportersPlugin.Instance,
        AudioPlugin.Instance,
    ];
}
