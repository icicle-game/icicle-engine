using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render;

namespace Icicle.Host.Native;

/// <summary>One mobile game session. Surface replacement does not reload the game or its save slots.</summary>
public sealed class MobileGame : IAsyncDisposable
{
    private PublishedGame? _published;
    private OpenedLaunch? _launch;
    private Task<IGpuDevice>? _device;
    private Func<Task<IGpuDevice>>? _create;
    private SplashScreen? _splash;
    private Task _replaced = Task.CompletedTask;
    public MobileLifecycle Lifecycle { get; } = new();
    public MobileSurface Surface { get; } = new(OperatingSystem.IsAndroid() ? GpuTextureFormat.Rgba8Unorm : GpuTextureFormat.Bgra8Unorm);
    public App? App { get; private set; }
    public IHostAudio? Audio { get; internal set; }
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

    /// <summary>Has the Game play its sounds through <see cref="MobileAudio"/>, whose library its project links. To call before <see cref="StartAsync"/>.</summary>
    public void UseAudio() => Audio = new MobileAudio(Lifecycle);

    /// <summary>Starts the published Game in <paramref name="root"/>. When it asks to start again, its App ends and another takes its place: the surface has room for one.</summary>
    /// <param name="game">Makes the Plugin of the Game, once for each start.</param>
    /// <param name="splash">Whether the logo and the name of the engine are there until the first picture of the Game is whole.</param>
    public async Task StartAsync(string root, string storage, Func<IPlugin> game, EnginePlugins engine, bool splash, CancellationToken ct)
    {
        if (_published is not null) throw new InvalidOperationException("The mobile game has already started.");
        var backend = new NativeStorage(storage);
        HostStorage PlayerStorageOf(string storageId) => PlayerStorage.ForProject(backend, storageId);
        _published = await PublishedGame.OpenAsync(new PublishedGameOptions
        {
            BundleDir = root,
            Game = game,
            Engine = engine,
            SettingsDir = RuntimeDirectory ?? storage,
            PlayerStorage = PlayerStorageOf,
        }, ct);
        if (splash)
        {
            _splash = new SplashScreen(Surface, await GetDevice());
            _splash.Present();
        }
        var (screen, picture) = (_splash, Task.CompletedTask);
        var launch = _launch = await OpenedLaunch.OpenAsync(_published.Launch, ct);
        await BuildAsync(null);
        if (screen is not null)
        {
            await screen.HoldAsync(App!.Assets.SettledAsync(), () => !ct.IsCancellationRequested);
            ct.ThrowIfCancellationRequested();
            picture = screen.FadeOverAsync(App);
            _splash = null;
        }
        Lifecycle.Start(App!);

        async Task BuildAsync(StartData? start)
        {
            var ends = 0;
            (App, _, _) = await launch.StartAppAsync(new AppStart
            {
                GpuDevice = GetDevice,
                // The sound is this session's, and the next App goes on with it.
                Lent = new PlayerSide(open: true).Of(new LentHostOptions
                {
                    Name = "mobile",
                    Input = Lifecycle.Input,
                    Audio = Audio,
                    Storage = backend,
                    ProjectStorage = PlayerStorageOf,
                    GpuBackend = OperatingSystem.IsIOS() ? "metal" : "vulkan",
                    PresentationTargets = new Dictionary<string, IPresentationTarget> { ["main"] = Surface },
                }),
                Start = start,
                StartAgain = next =>
                {
                    ArgumentNullException.ThrowIfNull(next);
                    if (Interlocked.Exchange(ref ends, 1) != 0)
                        return Task.FromException(new IcicleError(IcicleErrorCodes.BadState, "This App has ended, or starts again already."));
                    var done = new TaskCompletionSource();
                    // The Step that asks for it ends first.
                    Lifecycle.Stop(() => _replaced = ReplaceAsync(next, done));
                    return done.Task;
                },
                Adopt = app => launch.LoadStartSceneAsync(app, null, ct),
            }, ct);
        }

        async Task ReplaceAsync(StartData start, TaskCompletionSource done)
        {
            try
            {
                await App!.DisposeAsync();
                await BuildAsync(start);
                if (!picture.IsCompleted) picture = screen!.FadeOverAsync(App);
                Lifecycle.Start(App);
                done.SetResult();
            }
            catch (Exception ex)
            {
                Lifecycle.Fail("ICICLE-START");
                done.SetException(ex);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Lifecycle.Dispose();
        // It does not fail: what goes wrong is said to the Game.
        await _replaced;
        try
        {
            _splash?.Dispose();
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
