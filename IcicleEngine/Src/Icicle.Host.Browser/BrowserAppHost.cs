using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Host.Browser;

public sealed record BrowserAppMountOptions(
    string AppId,
    Func<BrowserHost, AppMode, ExecutorMode, App> CreateApp,
    AppMode Mode = AppMode.Play,
    ExecutorMode ExecutorMode = ExecutorMode.Auto,
    string Role = "game",
    string GameName = "game",
    string? CanvasSelector = null,
    bool Paused = false,
    bool Inspect = true,
    double? FixedDt = null,
    bool SyncDevicePixelRatio = true,
    IHostFiles? Files = null,
    Action<string>? OnFailure = null);

public sealed record BrowserConnectOptions(
    bool ReadOnly = false,
    Action<string>? Notify = null,
    CancellationToken CancellationToken = default);

/// <summary>
/// Multi-App browser host managing mounted <see cref="App"/> instances, real-time rAF <see cref="AppDriver"/> loops
/// (respecting <see cref="IFramePacing"/>), <see cref="HostMethods"/> JSON-RPC routing, canvas windows, rebuilds,
/// and optional <see cref="BrowserRelayClient"/> dispatch.
/// </summary>
public sealed class BrowserAppHost : IAsyncDisposable
{
    private sealed class AppEntry
    {
        public required string AppId { get; init; }
        public required BrowserAppMountOptions Options { get; init; }
        public required BrowserHost Host { get; set; }
        public required App App { get; set; }
        public required AppDriver Driver { get; set; }
        public required int Generation { get; set; }
        public required bool Paused { get; set; }
        public string? LastError { get; set; }
        public Dictionary<string, string> ExtraWindows { get; } = new(StringComparer.Ordinal);
    }

    private readonly IBrowserBridge _bridge;
    private readonly Func<Task<ProjectInfo?>>? _projectProvider;
    private readonly Func<string, AppMode, ExecutorMode, BrowserHost, App>? _defaultAppFactory;
    private readonly Dictionary<string, AppEntry> _apps = new(StringComparer.Ordinal);
    private readonly List<Action<string>> _listeners = [];
    private readonly List<Action<IReadOnlyList<string>>> _fileWatchers = [];
    private readonly IReadOnlyList<HostMethodDefinition> _hostMethods;
    private BrowserRelayClient? _relay;
    private bool _disposed;

    public BrowserAppHost(
        IBrowserBridge bridge,
        Func<Task<ProjectInfo?>>? projectProvider = null,
        Func<string, AppMode, ExecutorMode, BrowserHost, App>? defaultAppFactory = null)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
        _projectProvider = projectProvider;
        _defaultAppFactory = defaultAppFactory;
        _hostMethods = HostMethods.Create(new HostHandlers
        {
            Apps = HandleAppsAsync,
            Project = HandleProjectAsync,
            CreateApp = HandleCreateAppAsync,
            DisposeApp = HandleDisposeAppAsync,
            RebuildApp = HandleRebuildAppAsync,
            AddWindow = HandleAddWindowAsync,
            RemoveWindow = HandleRemoveWindowAsync,
        });
    }

    public IBrowserBridge Bridge => _bridge;
    public BrowserRelayClient? Relay => _relay;

    public IDisposable OnFilesChanged(Action<IReadOnlyList<string>> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _fileWatchers.Add(listener);
        return new Unsub(() => _fileWatchers.Remove(listener));
    }

    /// <summary>Connects a WebSocket Relay client that announces inspectable apps, routes RPC, and forwards file changes.</summary>
    public BrowserRelayClient ConnectRelay(string url)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _relay?.Dispose();
        var relay = new BrowserRelayClient(_bridge);
        AttachRelay(relay);
        relay.Connect(url);
        return relay;
    }

    /// <summary>Binds an externally managed <see cref="BrowserRelayClient"/> (also useful for testing).</summary>
    public void AttachRelay(BrowserRelayClient relay)
    {
        ArgumentNullException.ThrowIfNull(relay);
        _relay = relay;
        relay.Connected += AnnounceRelay;
        relay.RpcRequested += HandleRelayRpcAsync;
        relay.FilesChanged += BroadcastFilesChanged;
        relay.GameChanged += () => _ = RebuildEditAppsAsync();
    }

    public async Task<HostAppInfo> MountAsync(BrowserAppMountOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_apps.ContainsKey(options.AppId))
            throw IcicleError.Conflict(options.AppId, "is already mounted");

        var (host, app, driver, entry) = await StartEntryAsync(options, generation: 1, options.Paused, previous: null, savedScene: null)
            .ConfigureAwait(false);
        _ = host;
        _ = app;
        _ = driver;
        _apps[options.AppId] = entry;
        NotifyTableChanged();
        return ToInfo(entry);
    }

    public App? TryGetApp(string appId) => _apps.TryGetValue(appId, out var entry) ? entry.App : null;

    /// <summary>Resumes a paused mounted App's <see cref="AppDriver"/> loop (e.g. after loading an initial Scene).</summary>
    public void Resume(string appId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_apps.TryGetValue(appId, out var entry))
            throw IcicleError.UnknownName("App", appId, _apps.Keys, "appId");
        entry.Driver.Resume();
    }

    public BrowserHost? TryGetHost(string appId) => _apps.TryGetValue(appId, out var entry) ? entry.Host : null;

    public IReadOnlyList<HostAppInfo> ListApps() =>
        _apps.Values.Select(ToInfo).ToArray();

    public async Task DisposeAppAsync(string appId)
    {
        if (!_apps.TryGetValue(appId, out var entry))
            throw IcicleError.UnknownName("App", appId, _apps.Keys, "appId");
        _apps.Remove(appId);
        await TearDownEntryAsync(entry).ConfigureAwait(false);
        NotifyTableChanged();
    }

    /// <summary>
    /// Rebuilds a mounted App in place: captures its Scene snapshot when <paramref name="keepWorld"/> is true,
    /// preserves paused state and extra windows, and stops the previous App's frame loop while the new App starts.
    /// If the rebuild fails, the previous App gets its canvas configurations and frame loop back and redraws once.
    /// </summary>
    public async Task<HostAppInfo> RebuildAppAsync(string appId, bool keepWorld = true)
    {
        if (!_apps.TryGetValue(appId, out var old))
            throw IcicleError.UnknownName("App", appId, _apps.Keys, "appId");
        if (string.Equals(old.Options.Role, "editor", StringComparison.Ordinal))
            throw new IcicleError(IcicleErrorCodes.BadState, "The Editor App cannot be rebuilt.");

        SavedScene? snapshot = keepWorld ? SceneCodec.SaveScene(old.App.World) : null;
        // The new App shares these canvases and may configure them for its own device before failing.
        var canvases = old.Host.PresentationTargets.Values
            .Select(static t => (Target: t, Config: t.CanvasContext?.GetConfiguration()))
            .ToArray();
        old.Driver.Stop();
        AppEntry next;
        try
        {
            (_, _, _, next) = await StartEntryAsync(
                old.Options,
                old.Generation + 1,
                old.Paused,
                old,
                snapshot).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            foreach (var (target, config) in canvases)
            {
                if (config is null) target.Unconfigure();
                else target.Configure(config.Device, config.Usage);
            }
            old.Driver = StartDriver(old.App, old.Options, old.Paused, () => old);
            // Reconfiguring cleared the canvas; a running loop redraws on its next frame, a paused one needs a request.
            old.Driver.Request();
            old.LastError = ex.Message;
            NotifyTableChanged();
            throw;
        }
        _apps[appId] = next;
        await TearDownEntryAsync(old).ConfigureAwait(false);
        NotifyTableChanged();
        return ToInfo(next);
    }

    public BrowserPresentationTarget AddWindow(string appId, string windowId, string selectorOrId, bool attachInput = true)
    {
        if (!_apps.TryGetValue(appId, out var entry))
            throw IcicleError.UnknownName("App", appId, _apps.Keys, "appId");
        var target = entry.Host.AttachWindow(windowId, selectorOrId, attachInput, entry.Options.SyncDevicePixelRatio);
        if (!string.Equals(windowId, "main", StringComparison.Ordinal))
            entry.ExtraWindows[windowId] = selectorOrId;
        RequestFrame(appId);
        return target;
    }

    public void RemoveWindow(string appId, string windowId)
    {
        if (!_apps.TryGetValue(appId, out var entry))
            throw IcicleError.UnknownName("App", appId, _apps.Keys, "appId");
        entry.ExtraWindows.Remove(windowId);
        entry.Host.DetachWindow(windowId);
    }

    /// <summary>Creates a JSON-RPC 2.0 <see cref="ProtocolSend"/> dynamically targeting <paramref name="appId"/> across rebuilds.</summary>
    public ProtocolSend Connect(string? appId = null, BrowserConnectOptions? options = null)
    {
        var opts = options ?? new BrowserConnectOptions();
        var targetId = string.IsNullOrEmpty(appId) ? "main" : appId;

        if (opts.Notify is not null)
        {
            _listeners.Add(opts.Notify);
            if (opts.CancellationToken.CanBeCanceled)
                opts.CancellationToken.Register(() => _listeners.Remove(opts.Notify));
        }

        ProtocolSend dynamicApp = (message, ct) =>
        {
            if (_disposed)
                return Task.FromException<string?>(new IcicleError(IcicleErrorCodes.Disconnected, "The BrowserAppHost is closed."));
            if (!_apps.TryGetValue(targetId, out var entry) || entry.App.Inspection is null)
                return Task.FromException<string?>(IcicleError.UnknownName("App", targetId, _apps.Keys, "appId"));
            var handler = entry.App.Inspection.CreateHandler(new InspectionServeOptions(opts.ReadOnly, opts.Notify, opts.CancellationToken));
            return handler(message, ct);
        };

        return (message, ct) =>
        {
            if (_disposed)
                return Task.FromException<string?>(new IcicleError(IcicleErrorCodes.Disconnected, "The BrowserAppHost is closed."));
            var hasApp = _apps.TryGetValue(targetId, out var entry) && entry.App.Inspection is not null;
            var router = HostMethods.ServeHost(_hostMethods, hasApp ? dynamicApp : null, opts.ReadOnly, opts.CancellationToken);
            return router(message, ct);
        };
    }

    public void BroadcastFilesChanged(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        foreach (var watcher in _fileWatchers.ToArray())
            watcher(paths);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _relay?.Dispose();
        _relay = null;
        _listeners.Clear();
        _fileWatchers.Clear();
        var entries = _apps.Values.ToArray();
        _apps.Clear();
        foreach (var entry in entries)
            await TearDownEntryAsync(entry).ConfigureAwait(false);
    }

    private async Task<(BrowserHost Host, App App, AppDriver Driver, AppEntry Entry)> StartEntryAsync(
        BrowserAppMountOptions options,
        int generation,
        bool paused,
        AppEntry? previous,
        SavedScene? savedScene)
    {
        // Only idle editors need a wake-up. A synchronous input callback can otherwise collide
        // with a running Step's JavaScript imports on a threaded WebAssembly host.
        var host = new BrowserHost(_bridge, options.Files,
            frameRequested: options.Mode == AppMode.Edit ? () => RequestFrame(options.AppId) : null);
        App? app = null;
        try
        {
            // A rebuild takes over the previous host's windows instead of re-attaching them, so neither host's
            // disposal detaches the canvas and input the surviving App still uses.
            if (previous is not null)
                previous.Host.TransferWindowsTo(host);
            else if (!string.IsNullOrEmpty(options.CanvasSelector))
                host.AttachWindow("main", options.CanvasSelector, attachInput: true, options.SyncDevicePixelRatio);

            app = options.CreateApp(host, options.Mode, options.ExecutorMode);
            await app.StartAsync().ConfigureAwait(false);
            if (savedScene is not null)
                SceneCodec.LoadScene(app.World, savedScene.Scene, SceneLoadMode.Replace);

            AppEntry? entryRef = null;
            var driver = StartDriver(app, options, paused, () => entryRef);

            entryRef = new AppEntry
            {
                AppId = options.AppId,
                Options = options,
                Host = host,
                App = app,
                Driver = driver,
                Generation = generation,
                Paused = paused,
            };
            if (previous is not null)
            {
                foreach (var kv in previous.ExtraWindows) entryRef.ExtraWindows[kv.Key] = kv.Value;
            }
            return (host, app, driver, entryRef);
        }
        catch
        {
            if (app is not null)
            {
                try { await app.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (previous is not null) host.TransferWindowsTo(previous.Host);
            host.Dispose();
            throw;
        }
    }

    // Paused and unknown Apps ignore it; a continuously running App ignores it inside AppDriver.Request.
    private void RequestFrame(string appId)
    {
        if (_apps.TryGetValue(appId, out var entry) && !entry.Driver.Paused)
            entry.Driver.Request();
    }

    private AppDriver StartDriver(App app, BrowserAppMountOptions options, bool paused, Func<AppEntry?> entry) =>
        AppDriver.Start(
            app,
            cb => _ = _bridge.RequestAnimationFrame(cb),
            new DriveOptions(
                Paused: paused,
                FixedDt: options.FixedDt,
                OnDemand: options.Mode == AppMode.Edit,
                OnPausedChange: (isPaused, reason) =>
                {
                    if (entry() is not { } e) return;
                    e.Paused = isPaused;
                    if (reason is not null)
                    {
                        e.LastError = reason;
                        if (options.OnFailure is not null && e.Driver.FailureCode is { } code)
                            options.OnFailure(code);
                        else if (OperatingSystem.IsBrowser())
                            Console.Error.WriteLine($"[icicle] app '{options.AppId}' paused: {reason}");
                    }
                    NotifyTableChanged();
                }));

    private static async Task TearDownEntryAsync(AppEntry entry)
    {
        entry.Driver.Stop();
        try { await entry.App.DisposeAsync().ConfigureAwait(false); }
        finally { entry.Host.Dispose(); }
    }

    private void NotifyTableChanged()
    {
        if (_listeners.Count > 0)
        {
            var notif = HostMethods.AppsChangedNotification(ListApps());
            foreach (var listener in _listeners.ToArray()) listener(notif);
        }
        AnnounceRelay();
    }

    private void AnnounceRelay()
    {
        if (_relay is null || !_relay.IsConnected) return;
        var inspectable = _apps.Values
            .Where(static e => e.Options.Inspect)
            .Select(static e => (e.AppId, e.App.Instance));
        _relay.AnnounceApps(inspectable, hasHost: _projectProvider is not null);
    }

    private Task<string?> HandleRelayRpcAsync(RelayRpcRequest request)
    {
        var send = Connect(request.AppId, new BrowserConnectOptions(ReadOnly: request.ReadOnly));
        return send(request.Message);
    }

    private async Task RebuildEditAppsAsync()
    {
        foreach (var entry in _apps.Values.ToArray())
        {
            if (entry.Options.Mode != AppMode.Edit) continue;
            try { await RebuildAppAsync(entry.AppId).ConfigureAwait(false); }
            catch { /* recorded in entry.LastError */ }
        }
    }

    private ValueTask<JsonNode?> HandleAppsAsync(JsonObject _)
    {
        var arr = new JsonArray();
        foreach (var info in ListApps()) arr.Add((JsonNode?)info.ToJson());
        return ValueTask.FromResult<JsonNode?>(arr);
    }

    private async ValueTask<JsonNode?> HandleProjectAsync(JsonObject _)
    {
        if (_projectProvider is null)
            throw new IcicleError(IcicleErrorCodes.BadState, "No Project is opened on this browser Host.");
        var info = await _projectProvider().ConfigureAwait(false)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "No Project is opened on this browser Host.");
        var obj = new JsonObject { ["manifest"] = info.Manifest.ToJson() };
        if (info.GamePath is not null) obj["game"] = info.GamePath;
        if (info.StartScenePath is not null) obj["startScene"] = info.StartScenePath;
        return obj;
    }

    private async ValueTask<JsonNode?> HandleCreateAppAsync(JsonObject p)
    {
        if (_defaultAppFactory is null)
            throw new IcicleError(IcicleErrorCodes.BadState, "This browser Host has no App factory for host.create_app.");
        var appId = p["appId"]!.GetValue<string>();
        var mode = string.Equals(p["mode"]!.GetValue<string>(), "edit", StringComparison.Ordinal) ? AppMode.Edit : AppMode.Play;
        var paused = p["paused"] is JsonValue pv && pv.TryGetValue<bool>(out var pb) && pb;
        var exec = p["executor"] is JsonValue ev && ev.TryGetValue<string>(out var es)
            ? es switch
            {
                "single" => ExecutorMode.Single,
                "parallel" => ExecutorMode.Parallel,
                _ => ExecutorMode.Auto,
            }
            : ExecutorMode.Auto;
        var sceneFrom = p["sceneFrom"] is JsonValue sfv && sfv.TryGetValue<string>(out var sf) ? sf : null;
        SavedScene? cloned = null;
        if (sceneFrom is not null)
        {
            if (!_apps.TryGetValue(sceneFrom, out var src))
                throw IcicleError.UnknownName("App", sceneFrom, _apps.Keys, "sceneFrom");
            cloned = SceneCodec.SaveScene(src.App.World);
        }

        var info = await MountAsync(new BrowserAppMountOptions(
            appId,
            (host, m, ex) => _defaultAppFactory(appId, m, ex, host),
            Mode: mode,
            ExecutorMode: exec,
            Paused: paused || cloned is not null)).ConfigureAwait(false);

        if (cloned is not null && _apps.TryGetValue(appId, out var created))
        {
            SceneCodec.LoadScene(created.App.World, cloned.Scene, SceneLoadMode.Replace);
            if (!paused)
            {
                created.Driver.Resume();
                info = ToInfo(created);
            }
        }
        return info.ToJson();
    }

    private async ValueTask<JsonNode?> HandleDisposeAppAsync(JsonObject p)
    {
        await DisposeAppAsync(p["appId"]!.GetValue<string>()).ConfigureAwait(false);
        return null;
    }

    private async ValueTask<JsonNode?> HandleRebuildAppAsync(JsonObject p)
    {
        var keepWorld = p["keepWorld"] is not JsonValue kv || !kv.TryGetValue<bool>(out var b) || b;
        var info = await RebuildAppAsync(p["appId"]!.GetValue<string>(), keepWorld).ConfigureAwait(false);
        return info.ToJson();
    }

    private ValueTask<JsonNode?> HandleAddWindowAsync(JsonObject p)
    {
        var appId = p["appId"]!.GetValue<string>();
        var windowId = p["window"]!.GetValue<string>();
        var selector = p["selector"] is JsonValue sv && sv.TryGetValue<string>(out var s) ? s : windowId;
        var target = AddWindow(appId, windowId, selector);
        return ValueTask.FromResult<JsonNode?>(new JsonObject
        {
            ["window"] = target.WindowId,
            ["width"] = target.Width,
            ["height"] = target.Height,
            ["scaleFactor"] = target.ScaleFactor,
        });
    }

    private ValueTask<JsonNode?> HandleRemoveWindowAsync(JsonObject p)
    {
        RemoveWindow(p["appId"]!.GetValue<string>(), p["window"]!.GetValue<string>());
        return ValueTask.FromResult<JsonNode?>(null);
    }

    private static HostAppInfo ToInfo(AppEntry e) => new(
        AppId: e.AppId,
        Mode: e.Options.Mode == AppMode.Edit ? "edit" : "play",
        Role: e.Options.Role,
        Game: e.Options.GameName,
        Executor: e.App.ExecutorKind,
        Generation: e.Generation,
        Instance: e.App.Instance,
        Status: e.Paused ? "paused" : "running",
        LastError: e.LastError);

    private sealed class Unsub(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
