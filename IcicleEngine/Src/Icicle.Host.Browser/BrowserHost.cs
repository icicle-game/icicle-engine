using System.Runtime.CompilerServices;
using System.Text.Json;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render;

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
    private readonly Dictionary<string, IPresentationTarget> _interfaceTargets = new(StringComparer.Ordinal);
    private bool _disposed;

    public BrowserHost(
        IBrowserBridge bridge,
        IHostFiles? files = null,
        bool? managedThreads = null,
        bool? canBlockOnThread = null)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
        _env = bridge.GetEnvironmentInfo();
        _managedThreads = managedThreads ?? s_managedThreadsSupported;
        _canBlockOnThread = canBlockOnThread ?? ResolveCanBlockOnThread(OperatingSystem.IsBrowser(), _env.IsWorker);
        Files = files;

        BrowserInput = new BrowserInput(bridge);
        BrowserAudio = new BrowserAudio(bridge);
        BrowserStorage = new BrowserStorage(bridge);
        Gpu = _env.HasGpu ? new BrowserWebGpu(bridge) : null;
    }

    public string Name => "browser";
    public bool IsWorker => _env.IsWorker;
    public bool SharedMemory => _env.CrossOriginIsolated;
    public bool Threads => _env.HasWorker && _managedThreads;
    public bool CanBlock => _env.CrossOriginIsolated && _canBlockOnThread;

    public static bool ResolveCanBlockOnThread(bool isBrowser, bool isWorker) => !isBrowser || isWorker;

    public static BrowserEnvironmentInfo ParseEnvironmentInfo(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return new BrowserEnvironmentInfo(
            CrossOriginIsolated: r.TryGetProperty("crossOriginIsolated", out var coi) && coi.ValueKind == JsonValueKind.True,
            HardwareConcurrency: r.TryGetProperty("hardwareConcurrency", out var hc) && hc.TryGetInt32(out var hcv) ? hcv : 1,
            HasWorker: r.TryGetProperty("hasWorker", out var hw) && hw.ValueKind == JsonValueKind.True,
            HasGpu: r.TryGetProperty("hasGpu", out var hg) && hg.ValueKind == JsonValueKind.True,
            TimeOrigin: r.TryGetProperty("timeOrigin", out var to) && to.TryGetDouble(out var tov) ? tov : 0,
            DevicePixelRatio: r.TryGetProperty("devicePixelRatio", out var dpr) && dpr.TryGetDouble(out var dprv) ? dprv : 1,
            IsWorker: r.TryGetProperty("isWorker", out var iw) && iw.ValueKind == JsonValueKind.True);
    }

    private static bool DetectManagedThreads() =>
        !OperatingSystem.IsBrowser() || RuntimeFeature.IsMultithreadingSupported;
    public int CoreBudget => Math.Clamp(_env.HardwareConcurrency, 1, MaxCoreBudget);
    public double? TimeOrigin => _env.TimeOrigin;
    public IHostFiles? Files { get; }
    public IHostInput? Input => BrowserInput;
    public IHostAudio? Audio => BrowserAudio;
    public HostStorage? Storage => BrowserStorage;

    /// <summary>What the App of this Host is to begin with, null for what its options say.</summary>
    public StartData? Start { get; init; }

    /// <summary>Backs <see cref="StartAgainAsync"/>; null when the App runs only once.</summary>
    internal Func<StartData, Task>? StartAgain { get; init; }

    public IHostConnection Connect(Uri address) => OperatingSystem.IsBrowser() ? new BrowserConnection(address)
        : throw new IcicleError(IcicleErrorCodes.BadState, "Only a browser has the network of this Host.");

    public Task StartAgainAsync(StartData start) => Retakes.WhenCertain(() => (StartAgain ?? ((IHost)NoHost.Instance).StartAgainAsync)(start));

    public BrowserInput BrowserInput { get; }
    public BrowserAudio BrowserAudio { get; }
    public BrowserStorage BrowserStorage { get; }
    public BrowserWebGpu? Gpu { get; }
    public IReadOnlyDictionary<string, BrowserPresentationTarget> PresentationTargets => _targets;
    internal IReadOnlyDictionary<string, IPresentationTarget> InterfaceTargets => _interfaceTargets;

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
        _interfaceTargets[windowId] = target;
        if (attachInput) BrowserInput.AttachWindow(windowId, selectorOrId);
        return target;
    }

    public bool DetachWindow(string windowId)
    {
        BrowserInput.DetachWindow(windowId);
        if (!_targets.Remove(windowId, out var target)) return false;
        _interfaceTargets.Remove(windowId);
        target.Dispose();
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var target in _targets.Values) target.Dispose();
        _targets.Clear();
        _interfaceTargets.Clear();
        BrowserInput.Dispose();
        BrowserAudio.Dispose();
        Gpu?.Dispose();
    }
}

/// <summary>Shared <see cref="IRenderHost"/> adapter wrapping a <see cref="BrowserHost"/> without per-read dictionary allocations.</summary>
/// <param name="content">What <see cref="IHost.Build"/> is worked out from.</param>
public sealed class BrowserRenderHostAdapter(BrowserHost inner, ContentPackIndex? content = null) : IRenderHost
{
    private readonly BrowserHost _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public string? Name => _inner.Name;
    public bool SharedMemory => _inner.SharedMemory;
    public bool Threads => _inner.Threads;
    public bool CanBlock => _inner.CanBlock;
    public int CoreBudget => _inner.CoreBudget;
    public double? Now() => _inner.Now();
    public double? TimeOrigin => _inner.TimeOrigin;
    public IHostFiles? Files => _inner.Files;
    public IHostInput? Input => _inner.Input;
    public IHostAudio? Audio => _inner.Audio;
    public HostStorage? Storage => _inner.Storage;
    public IGpu? Gpu => _inner.Gpu;
    public string GpuBackend => "webgpu";
    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets => _inner.InterfaceTargets;
    public string? Build => content?.GameBuild;
    public IHostConnection Connect(Uri address) => _inner.Connect(address);
    public Task StartAgainAsync(StartData start) => _inner.StartAgainAsync(start);
}
