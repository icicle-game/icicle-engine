using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Host.Native;

/// <summary>One mobile game session. Surface replacement does not reload the game or its save slots.</summary>
public sealed class MobileGame : IAsyncDisposable
{
    private PublishedGame? _published;
    private OpenedLaunch? _launch;
    private Task<IGpuDevice>? _device;
    private Func<Task<IGpuDevice>>? _create;
    public MobileLifecycle Lifecycle { get; } = new();
    public MobileSurface Surface { get; } = new(OperatingSystem.IsAndroid() ? GpuTextureFormat.Rgba8Unorm : GpuTextureFormat.Bgra8Unorm);
    public App? App { get; private set; }
    public IHostAudio? Audio { get; private set; }
    public string? RuntimeDirectory { get; init; }

    private static INativeGpu Gpu => NativeGpuFactory.Create(GpuAdapterPreference.Hardware);

    private Task<IGpuDevice> GetDevice()
    {
        _create ??= SharedGpuDevice.Create(Gpu);
        return _device = _create();
    }

    public void Attach(NativeWindowHandle window, uint width, uint height, float scale)
    {
        Detach();
        Surface.Attach(Gpu.CreateCanvasContext(window), width, height, scale);
        Lifecycle.SetSurfaceReady(width > 0 && height > 0);
    }

    public void Resize(uint width, uint height, float scale)
    {
        Surface.Resize(width, height, scale);
        Lifecycle.SetSurfaceReady(width > 0 && height > 0);
    }

    public void Detach()
    {
        Lifecycle.SetSurfaceReady(false);
        Surface.Detach();
    }

    /// <summary>Starts the published Game in <paramref name="root"/>; <paramref name="audio"/> plays it through <see cref="MobileAudio"/>.</summary>
    public async Task StartAsync(string root, string storage, IPlugin game, IReadOnlyList<PluginRef> extras, bool audio, CancellationToken ct)
    {
        if (_published is not null) throw new InvalidOperationException("The mobile game has already started.");
        if (audio) Audio = new MobileAudio(Lifecycle);
        var backend = new NativeStorage(storage);
        IHostStorage PlayerStorageOf(string? storageId) => PlayerStorage.ForProject(backend, storageId);
        _published = await PublishedGame.OpenAsync(new PublishedGameOptions
        {
            BundleDir = root,
            Game = game,
            ExtraPlugins = extras,
            SettingsDir = RuntimeDirectory ?? storage,
            PlayerStorage = launch => PlayerStorageOf(launch.StorageId),
        }, ct);
        var launch = _launch = await OpenedLaunch.OpenAsync(_published.Launch, ct);
        (App, _) = await launch.StartAppAsync(new AppStart
        {
            GpuDevice = GetDevice,
            Lent = new LentHostOptions
            {
                Name = "mobile",
                Input = Lifecycle.Input,
                Audio = Audio,
                Storage = backend,
                ProjectStorage = id => PlayerStorageOf(id),
                GpuBackend = OperatingSystem.IsIOS() ? "metal" : "vulkan",
                PresentationTargets = new Dictionary<string, IPresentationTarget> { ["main"] = Surface },
            },
            Adopt = app => launch.LoadStartSceneAsync(app, null, ct),
        }, ct);
        Lifecycle.Start(App);
    }

    public async ValueTask DisposeAsync()
    {
        Lifecycle.Dispose();
        try
        {
            if (App is not null) await App.DisposeAsync();
        }
        finally
        {
            Surface.Dispose();
            _launch?.Dispose();
            _published?.Dispose();
            if (_device is { IsCompletedSuccessfully: true }) _device.Result.Dispose();
            Audio?.Dispose();
            App = null;
            _device = null;
            _launch = null;
            _published = null;
        }
    }
}
