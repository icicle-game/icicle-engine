using Icicle.Core;

namespace Icicle.Host.Browser;

/// <param name="CanvasSelector">The canvas the App draws to and takes input from, or <see langword="null"/> for none.</param>
/// <param name="Paused">Keeps the App from stepping until <see cref="BrowserAppHost.Resume"/>.</param>
/// <param name="OnFailure">Receives the safe failure code of a Step that failed and paused the App.</param>
public sealed record BrowserAppMountOptions(
    Func<BrowserHost, App> CreateApp,
    string? CanvasSelector = null,
    bool Paused = false,
    IHostFiles? Files = null,
    Action<string>? OnFailure = null);

/// <summary>
/// One <see cref="App"/> mounted on one canvas of the page: started, stepped on every animation frame its
/// <see cref="IFramePacing"/> accepts, and disposed together with its <see cref="BrowserHost"/>.
/// </summary>
public sealed class BrowserAppHost : IAsyncDisposable
{
    private readonly AppDriver _driver;

    private BrowserAppHost(BrowserHost host, App app, IBrowserBridge bridge, BrowserAppMountOptions options)
    {
        Host = host;
        App = app;
        _driver = AppDriver.Start(
            app,
            bridge.RequestAnimationFrame,
            new DriveOptions(
                Paused: options.Paused,
                OnPausedChange: (_, reason) =>
                {
                    if (reason is null) return;
                    if (options.OnFailure is not null && _driver!.FailureCode is { } code) options.OnFailure(code);
                    else if (OperatingSystem.IsBrowser()) Console.Error.WriteLine($"[icicle] {reason}");
                }));
    }

    public BrowserHost Host { get; }
    public App App { get; }
    public bool Paused => _driver.Paused;

    /// <summary>Attaches the canvas, builds the App and starts it. Releases everything when any of it fails.</summary>
    public static async Task<BrowserAppHost> MountAsync(IBrowserBridge bridge, BrowserAppMountOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var host = new BrowserHost(bridge, options.Files);
        App? app = null;
        try
        {
            if (options.CanvasSelector is { } canvas) host.AttachWindow("main", canvas);
            app = options.CreateApp(host);
            await app.StartAsync().ConfigureAwait(false);
            return new BrowserAppHost(host, app, bridge, options);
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
    }

    /// <summary>Starts stepping an App mounted paused, for example once its start Scene is loaded.</summary>
    public void Resume() => _driver.Resume();

    public async ValueTask DisposeAsync()
    {
        _driver.Stop();
        try { await App.DisposeAsync().ConfigureAwait(false); }
        finally { Host.Dispose(); }
    }
}
