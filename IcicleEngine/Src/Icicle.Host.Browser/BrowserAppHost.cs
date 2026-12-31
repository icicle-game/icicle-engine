using Icicle.Core;

namespace Icicle.Host.Browser;

/// <param name="CanvasSelector">The canvas the App draws to and takes input from, or <see langword="null"/> for none.</param>
/// <param name="Paused">Keeps the first App from stepping until <see cref="BrowserAppHost.Resume"/>.</param>
/// <param name="OnFailure">Receives the safe failure code of a Step that failed and paused the App, or of a start that failed when the game asked to start again.</param>
/// <param name="Begin">Runs on each App once it has started, before its first Step.</param>
public sealed record BrowserAppMountOptions(
    Func<BrowserHost, App> CreateApp,
    string? CanvasSelector = null,
    bool Paused = false,
    IHostFiles? Files = null,
    Action<string>? OnFailure = null,
    Func<App, Task>? Begin = null);

/// <summary>
/// One <see cref="App"/> mounted on one canvas of the page: started, stepped on every animation frame its
/// <see cref="IFramePacing"/> accepts, and disposed together with its <see cref="BrowserHost"/>. A game that starts again gets
/// both anew: one canvas has room for one App.
/// </summary>
public sealed class BrowserAppHost : IAsyncDisposable
{
    private readonly IBrowserBridge _bridge;
    private readonly BrowserAppMountOptions _options;
    private AppDriver _driver = null!;
    private bool _ends;

    private BrowserAppHost(IBrowserBridge bridge, BrowserAppMountOptions options) => (_bridge, _options) = (bridge, options);

    public BrowserHost Host { get; private set; } = null!;
    public App App { get; private set; } = null!;
    public bool Paused => _driver.Paused;

    /// <summary>Attaches the canvas, builds the App and starts it. Releases everything when any of it fails.</summary>
    public static async Task<BrowserAppHost> MountAsync(IBrowserBridge bridge, BrowserAppMountOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var mounted = new BrowserAppHost(bridge, options);
        await mounted.BuildAsync(null).ConfigureAwait(false);
        return mounted;
    }

    private async Task BuildAsync(StartData? start)
    {
        var host = new BrowserHost(_bridge, _options.Files) { Start = start, StartAgain = StartAgainAsync };
        App? app = null;
        try
        {
            if (_options.CanvasSelector is { } canvas) host.AttachWindow("main", canvas);
            app = _options.CreateApp(host);
            await app.StartAsync().ConfigureAwait(false);
            if (_options.Begin is { } begin) await begin(app).ConfigureAwait(false);
        }
        catch
        {
            if (app is not null)
            {
                try { await app.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            host.Dispose();
            throw;
        }
        (Host, App, _ends) = (host, app, false);
        _driver = AppDriver.Start(
            app,
            _bridge.RequestAnimationFrame,
            new DriveOptions(
                Paused: start is null && _options.Paused,
                OnPausedChange: (_, reason) =>
                {
                    if (reason is null) return;
                    if (_options.OnFailure is not null && _driver.FailureCode is { } code) _options.OnFailure(code);
                    else if (OperatingSystem.IsBrowser()) Console.Error.WriteLine($"[icicle] {reason}");
                }));
    }

    private Task StartAgainAsync(StartData start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (_ends) return Task.FromException(new IcicleError(IcicleErrorCodes.BadState, "This App has ended, or starts again already."));
        _ends = true;
        var done = new TaskCompletionSource();
        // The Step that asks for it ends first.
        _bridge.RequestAnimationFrame(async _ =>
        {
            try
            {
                await EndAsync().ConfigureAwait(false);
                await BuildAsync(start).ConfigureAwait(false);
                done.SetResult();
            }
            catch (Exception ex)
            {
                if (OperatingSystem.IsBrowser()) Console.Error.WriteLine($"[icicle] The game did not start again: {ex.Message}");
                _options.OnFailure?.Invoke("ICICLE-START");
                done.SetException(ex);
            }
        });
        return done.Task;
    }

    /// <summary>Starts stepping an App mounted paused, for example once its start Scene is loaded.</summary>
    public void Resume() => _driver.Resume();

    public ValueTask DisposeAsync()
    {
        _ends = true;
        return EndAsync();
    }

    private async ValueTask EndAsync()
    {
        _driver.Stop();
        try { await App.DisposeAsync().ConfigureAwait(false); }
        finally { Host.Dispose(); }
    }
}
