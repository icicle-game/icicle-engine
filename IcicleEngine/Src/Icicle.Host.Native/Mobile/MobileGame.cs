using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;

namespace Icicle.Host.Native;

/// <summary>One mobile game session. Surface replacement does not reload the game or its save slots.</summary>
public sealed class MobileGame : IAsyncDisposable
{
    private OpenedContentBundle? _bundle;
    private Task<IGpuDevice>? _device;
    private Func<Task<IGpuDevice>>? _create;
    public MobileLifecycle Lifecycle { get; } = new();
    public MobileSurface Surface { get; } = new(OperatingSystem.IsAndroid() ? GpuTextureFormat.Rgba8Unorm : GpuTextureFormat.Bgra8Unorm);
    public App? App { get; private set; }
    public IHostAudio? Audio { get; set; }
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

    public async Task StartAsync(string root, string storage, IPlugin game, IReadOnlyList<PluginRef> extras, CancellationToken ct)
    {
        if (_bundle is not null) throw new InvalidOperationException("The mobile game has already started.");
        _bundle = await ContentPackStore.OpenPackBundleAsync(root, game, ct);
        var scene = await _bundle.ReadSceneAsync(cancellationToken: ct);
        var backend = new NativeStorage(storage);
        var settings = OperatingSystem.IsIOS() ? new EcsSettings(ExecutorMode.Single) :
            await PublishedGame.ResolveEcsAsync(null, RuntimeDirectory ?? storage,
                PlayerStorage.ForProject(backend, _bundle.Project.Manifest.StorageId), ct);
        var host = new NativeHost(new()
        {
            Name = "mobile", Root = root, Files = _bundle.HostFiles, Storage = backend,
            Input = Lifecycle.Input, Audio = Audio, GpuDevice = GetDevice, GpuBackend = OperatingSystem.IsIOS() ? "metal" : "vulkan",
            PresentationTargets = new Dictionary<string, IPresentationTarget> { ["main"] = Surface },
        });
        App = App.Create(new AppOptions(
        [
            InspectionPlugin.Instance,
            StoragePlugin.ForProject(_bundle.Project.Manifest.StorageId),
            PluginRef.From(_bundle.AssetPlugin),
            .. extras,
            PluginRef.From(game),
        ], Host: host, Mode: AppMode.Play, ExecutorMode: settings.Mode, Workers: settings.Workers));
        await App.StartAsync(ct);
        if (scene is not null) SceneCodec.LoadScene(App.World, scene, SceneLoadMode.Replace);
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
            _bundle?.Dispose();
            if (_device is { IsCompletedSuccessfully: true }) _device.Result.Dispose();
            Audio?.Dispose();
            App = null;
            _device = null;
            _bundle = null;
        }
    }
}
