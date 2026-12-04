using System.Runtime.Versioning;
using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Host.Browser;

/// <summary>
/// Browser <see cref="IHost"/> wired to <see cref="IBrowserBridge"/>.
/// Caps <see cref="CoreBudget"/> at 10 to stay within browser WebAssembly memory limits,
/// reports <see cref="SharedMemory"/> from <c>crossOriginIsolated</c>, gates <see cref="Threads"/>
/// on managed thread availability, and disables <see cref="CanBlock"/> on the browser main thread.
/// </summary>
public sealed class BrowserHost : IHost, IDisposable
{
    public const int MaxCoreBudget = 10;

    private static readonly bool s_managedThreadsSupported = DetectManagedThreads();
    private readonly IBrowserBridge _bridge;
    private readonly BrowserEnvironmentInfo _env;
    private readonly bool _managedThreads;
    private readonly bool _canBlockOnThread;
    private readonly Dictionary<string, BrowserPresentationTarget> _targets = new(StringComparer.Ordinal);
    private readonly bool _ownsInput;
    private readonly bool _ownsAudio;
    private bool _disposed;

    public BrowserHost(
        IBrowserBridge bridge,
        IHostFiles? files = null,
        bool assignIds = false,
        BrowserInput? input = null,
        BrowserAudio? audio = null,
        BrowserStorage? storage = null,
        bool enableAudio = true,
        bool? managedThreads = null,
        bool? canBlockOnThread = null)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
        _env = bridge.GetEnvironmentInfo();
        _managedThreads = managedThreads ?? s_managedThreadsSupported;
        _canBlockOnThread = canBlockOnThread ?? !OperatingSystem.IsBrowser();
        Files = files;
        AssignIds = assignIds;

        if (input is not null)
        {
            BrowserInput = input;
        }
        else
        {
            BrowserInput = new BrowserInput(bridge);
            _ownsInput = true;
        }

        if (audio is not null)
        {
            BrowserAudio = audio;
        }
        else if (enableAudio)
        {
            BrowserAudio = new BrowserAudio(bridge);
            _ownsAudio = true;
        }

        BrowserStorage = storage ?? new BrowserStorage(bridge);
        Gpu = _env.HasGpu ? new BrowserWebGpu(bridge) : null;
    }

    [SupportedOSPlatform("browser")]
    public static async Task<BrowserHost> CreateAsync(
        string moduleUrl = "../icicle-browser.js",
        IHostFiles? files = null,
        bool assignIds = false,
        bool enableAudio = true)
    {
        var bridge = await BrowserInterop.CreateBridgeAsync(moduleUrl).ConfigureAwait(false);
        return new BrowserHost(bridge, files, assignIds, enableAudio: enableAudio);
    }

    public IBrowserBridge Bridge => _bridge;
    public BrowserEnvironmentInfo Environment => _env;

    public string Name => "browser";
    public bool SharedMemory => _env.CrossOriginIsolated;
    public bool Threads => _env.HasWorker && _managedThreads;
    public bool CanBlock => _env.CrossOriginIsolated && _canBlockOnThread;

    private static bool DetectManagedThreads()
    {
        if (!OperatingSystem.IsBrowser())
            return true;
        try
        {
            var probe = new Thread(static () => { });
            probe.Start();
            return true;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }
    public int CoreBudget => Math.Clamp(_env.HardwareConcurrency, 1, MaxCoreBudget);
    public double? TimeOrigin => _env.TimeOrigin;
    public IHostFiles? Files { get; }
    public bool AssignIds { get; }
    public IHostInput? Input => BrowserInput;
    public IHostAudio? Audio => BrowserAudio;
    public IHostStorage? Storage => BrowserStorage;

    public BrowserInput BrowserInput { get; }
    public BrowserAudio? BrowserAudio { get; }
    public BrowserStorage BrowserStorage { get; }
    public BrowserWebGpu? Gpu { get; }
    public IReadOnlyDictionary<string, BrowserPresentationTarget> PresentationTargets => _targets;

    public double? Now() => _bridge.PerfNow();

    /// <summary>Attaches a canvas for presentation and optionally DOM input under <paramref name="windowId"/>.</summary>
    public BrowserPresentationTarget AttachWindow(
        string windowId,
        string selectorOrId,
        bool attachInput = true,
        bool syncDevicePixelRatio = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        DetachWindow(windowId);
        var metrics = _bridge.CanvasAttach(windowId, selectorOrId, syncDevicePixelRatio);
        var format = Gpu?.GetPreferredCanvasFormat() ?? GpuTextureFormat.Bgra8Unorm;
        var target = new BrowserPresentationTarget(_bridge, windowId, metrics, format);
        _targets[windowId] = target;
        if (attachInput) BrowserInput.AttachWindow(windowId, selectorOrId);
        return target;
    }

    public bool DetachWindow(string windowId)
    {
        BrowserInput.DetachWindow(windowId);
        if (!_targets.Remove(windowId, out var target)) return false;
        target.Dispose();
        return true;
    }

    /// <summary>Encodes 8-bit RGBA pixels to PNG via <c>OffscreenCanvas</c> 2D and writes them via <see cref="Files"/>.</summary>
    public async Task WriteImageAsync(
        string path,
        int width,
        int height,
        ReadOnlyMemory<byte> rgbaPixels,
        CancellationToken cancellationToken = default)
    {
        if (Files is null)
            throw new InvalidOperationException("Cannot write image: BrowserHost has no Files backend.");
        var png = await _bridge.EncodePngAsync(width, height, rgbaPixels.ToArray()).ConfigureAwait(false);
        await Files.WriteAsync(path, png, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var target in _targets.Values) target.Dispose();
        _targets.Clear();
        if (_ownsInput) BrowserInput.Dispose();
        if (_ownsAudio) BrowserAudio?.Dispose();
        Gpu?.Dispose();
    }
}
