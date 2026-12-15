using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.IO;
using Icicle.Render.Upscale;

namespace Icicle.Host.Native;

/// <summary>Per-App host fields lent by an embedding host such as Desktop.</summary>
public sealed record LentHostOptions
{
    public string? Name { get; init; }
    public IHostInput? Input { get; init; }
    public IHostAudio? Audio { get; init; }
    public IHostStorage? Storage { get; init; }
    public Func<string, IHostStorage>? ProjectStorage { get; init; }
    public Func<uint, Task<HostFontFile?>>? FontFallback { get; init; }
    public INativeUpscaler? Upscaler { get; init; }
    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets { get; init; }
}

/// <summary>Optional native window callbacks backing <c>host.window</c>, <c>host.window_control</c>, and <c>host.set_input_focus</c>.</summary>
public sealed class NativeWindowBridge
{
    public required Func<JsonObject, ValueTask<JsonNode?>> Window { get; init; }
    public required Func<JsonObject, ValueTask<JsonNode?>> WindowControl { get; init; }
    public required Func<JsonObject, ValueTask<JsonNode?>> SetInputFocus { get; init; }
}

/// <summary>Base inputs used to launch or reopen a Game or Project App.</summary>
public sealed record AppLaunchInputs
{
    /// <summary>Project directory path, standalone <c>.cs</c> file path, or <see langword="null"/> when supplying <see cref="GamePlugin"/> or starting editor-only.</summary>
    public string? GamePath { get; init; }
    public string? StorageId { get; init; }
    /// <summary>Pre-built static Game <see cref="IPlugin"/> (or bundled project plugin).</summary>
    public IPlugin? GamePlugin { get; init; }
    /// <summary>Optional factory invoked on each build/rebuild when hosting a programmatic plugin.</summary>
    public Func<int, IPlugin>? GameFactory { get; init; }
    /// <summary>Optional initial Scene file path (relative to root/Project or absolute).</summary>
    public string? ScenePath { get; init; }
    /// <summary>Optional inline initial Scene JSON document.</summary>
    public JsonObject? SceneDocument { get; init; }
    /// <summary>Optional override directory for Project assets (disables baked mode when set).</summary>
    public string? AssetsDir { get; init; }
    /// <summary>Explicit asset mounts (when not derived from a Project manifest).</summary>
    public IReadOnlyList<AssetMount>? Mounts { get; init; }
    /// <summary>Packaged content choice: <see langword="null"/> uses a Project's <c>*.icpak</c> packs when it has some and no <see cref="AssetsDir"/> is given, <see langword="true"/> requires them, <see langword="false"/> uses loose assets.</summary>
    public bool? Baked { get; init; }
    /// <summary>Project or working root directory for <see cref="IHost.Files"/>.</summary>
    public string? Root { get; init; }
    /// <summary>Optional custom <see cref="IHostFiles"/> (e.g. <see cref="ContentPackHostFiles"/> backed by the merged pack index).</summary>
    public IHostFiles? Files { get; init; }
    /// <summary>Default App execution mode.</summary>
    public AppMode Mode { get; init; } = AppMode.Play;
    /// <summary>Plugin names to omit during resolution.</summary>
    public IReadOnlyList<string>? Without { get; init; }
    /// <summary>Per-plugin configuration objects keyed by plugin name (<see cref="Seed"/> overrides <c>icicle.app.seed</c>).</summary>
    public IReadOnlyDictionary<string, JsonObject>? Configure { get; init; }
    /// <summary>Executor mode.</summary>
    public ExecutorMode ExecutorMode { get; init; } = ExecutorMode.Single;
    /// <summary>Optional Task Pool worker count forwarded to <see cref="AppOptions.Workers"/>.</summary>
    public int? Threads { get; init; }
    /// <summary>Deterministic RNG seed for <c>icicle.app</c>.</summary>
    public uint Seed { get; init; }
    /// <summary>GPU adapter preference for shared device creation.</summary>
    public GpuAdapterPreference GpuAdapter { get; init; } = GpuAdapterPreference.Software;
    /// <summary>Optional custom <see cref="IGpu"/> override (e.g. fake GPU in tests).</summary>
    public IGpu? Gpu { get; init; }
    /// <summary>Optional additional plugins added to each Game App.</summary>
    public IReadOnlyList<PluginRef>? ExtraPlugins { get; init; }
    /// <summary>Optional host wrapper (e.g. adapting <see cref="NativeHost"/> to render host capabilities).</summary>
    public Func<NativeHost, IHost>? WrapHost { get; init; }
}

public sealed record NativeAppHostOptions
{
    public AppLaunchInputs Launch { get; init; } = new();
    /// <summary>Optional Editor App plugin factory; creates <c>appId = "editor"</c> with <c>role = "editor"</c>.</summary>
    public Func<NativeAppHost, IPlugin>? Editor { get; init; }
    public bool ReadOnly { get; init; }
    public bool Paused { get; init; }
    public double? FixedDt { get; init; }
    public Action? OnAppsChanged { get; init; }
    /// <summary>Custom frame scheduler receiving <see cref="NativeAppHost.Tick"/>; defaults to a 60 Hz timer.</summary>
    public Action<Action<double>>? RequestFrame { get; init; }
    public ISystemFiles? SystemFiles { get; init; }
    public string? UserThemesDir { get; init; }
    public Func<string, LentHostOptions>? Lend { get; init; }
    public Action? BeforeDeviceDestroy { get; init; }
    public NativeWindowBridge? NativeWindow { get; init; }
    public bool WatchCode { get; init; } = true;
}

public sealed record CreateAppRequest
{
    public required string AppId { get; init; }
    public AppMode? Mode { get; init; }
    public string? ScenePath { get; init; }
    public JsonObject? SceneDocument { get; init; }
    public string? SceneFrom { get; init; }
    public bool? Paused { get; init; }
    public ExecutorMode? ExecutorMode { get; init; }
}

public sealed record AppConnectOptions(
    bool ReadOnly = false,
    Action<string>? Notify = null,
    CancellationToken CancellationToken = default);

/// <summary>
/// Manages multiple co-hosted <see cref="App"/> instances (<c>main</c>, <c>editor</c>, <c>play</c>, ...),
/// stepping all Game Apps before any Editor App each tick, sharing one lazy GPU device and offscreen
/// <see cref="WindowTextures"/>, supporting hot-reload rebuilds with rollback on failure, and exposing
/// standard <c>host.*</c> JSON-RPC 2.0 methods.
/// </summary>
public sealed class NativeAppHost : IAsyncDisposable
{
    private const int StartWaitMs = 5000;
    private const int DefaultFrameMs = 16;

    private sealed class LaunchState(
        AppLaunchInputs resolved,
        OpenedProject? project,
        string? startScenePath,
        string? codeRoot,
        string? entryScriptPath,
        string gameLabel,
        ContentPackSet? packSet = null) : IDisposable
    {
        public AppLaunchInputs Resolved { get; } = resolved;
        public OpenedProject? Project { get; } = project;
        public string? StartScenePath { get; } = startScenePath;
        public string? CodeRoot { get; } = codeRoot;
        public string? EntryScriptPath { get; } = entryScriptPath;
        public string GameLabel { get; } = gameLabel;
        public ContentPackSet? PackSet { get; } = packSet;
        public int CurrentRevision;
        public void Dispose() => PackSet?.Dispose();
    }

    private sealed class Entry(
        string appId,
        App app,
        CreateAppRequest asked,
        bool isEditor,
        string gameLabel,
        int generation,
        LoadedCode code,
        LoadedGameRevision? loadedRevision,
        AppDriver driver,
        bool paused)
    {
        public string AppId { get; } = appId;
        public App App { get; } = app;
        public CreateAppRequest Asked { get; } = asked;
        public bool IsEditor { get; } = isEditor;
        public string Role => IsEditor ? "editor" : "game";
        public string GameLabel { get; } = gameLabel;
        public int Generation { get; } = generation;
        public LoadedCode Code { get; } = code;
        public LoadedGameRevision? LoadedRevision { get; } = loadedRevision;
        public AppDriver Driver { get; } = driver;
        public bool Paused = paused;
        public string? LastError;
    }

    private readonly NativeAppHostOptions _options;
    private readonly AppLaunchInputs _keptBase;
    private readonly CodeRevisionTracker _revisions = new();
    private readonly Lock _gate = new();
    // Held for a whole Tick: a driver stops, and Window Textures go, only between Ticks, never under a Frame or the Editor sampling them.
    private readonly Lock _tickGate = new();
    private readonly Dictionary<string, Entry> _table = new(StringComparer.Ordinal);
    private readonly HashSet<string> _starting = new(StringComparer.Ordinal);
    private readonly Dictionary<Task, CancellationTokenSource> _building = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Action<string>> _listeners = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, Action<double>> _pendingFrames = new(StringComparer.Ordinal);
    private readonly long _clockStart = Stopwatch.GetTimestamp();
    private readonly IReadOnlyList<HostMethodDefinition> _methods;
    private readonly CodeWatcher? _watcher;
    private readonly Timer? _defaultTimer;
    private readonly Action<double> _tick;
    // Reused by Tick; taken under _gate so an overlapping Tick allocates its own list.
    private List<(bool IsEditor, Action<double> Callback)>? _spareBatch = [];

    private LaunchState _current;
    private Func<Task<IGpuDevice>>? _gpuDeviceProvider;
    private Task<IGpuDevice>? _lentDevice;
    private bool _frameScheduled;
    private bool _closed;

    private NativeAppHost(NativeAppHostOptions options, AppLaunchInputs keptBase, LaunchState initial)
    {
        _options = options;
        _keptBase = keptBase;
        _current = initial;
        WindowTextures = new WindowTextures();
        _methods = BuildHostMethods();
        _tick = Tick;

        if (options.RequestFrame is null)
            _defaultTimer = new Timer(_ => Tick(NowMs()), null, Timeout.Infinite, Timeout.Infinite);

        if (options.WatchCode)
        {
            _watcher = new CodeWatcher(
                _revisions,
                () =>
                {
                    lock (_gate) return _table.Values.Where(static e => !e.IsEditor).Select(static e => e.Code).ToArray();
                },
                NotifyApps);
        }
    }

    public OpenedProject? Project
    {
        get { lock (_gate) return _current.Project; }
    }

    public WindowTextures WindowTextures { get; }

    public Func<Task<IGpuDevice>> GpuDevice => GetSharedGpuDeviceAsync;

    /// <summary>Creates a <see cref="NativeAppHost"/>, starting <c>main</c> (if a Game/Project is given) and <c>editor</c> (if configured).</summary>
    public static async Task<NativeAppHost> CreateAsync(
        NativeAppHostOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var opts = options ?? new NativeAppHostOptions();
        var keptBase = opts.Launch with { GamePath = null, GamePlugin = null, GameFactory = null, ScenePath = null, SceneDocument = null, Mounts = null, Files = null, Baked = null };
        var initial = await ResolveLaunchAsync(opts.Launch, cancellationToken).ConfigureAwait(false);
        var host = new NativeAppHost(opts, keptBase, initial);
        try
        {
            if (HasGame(initial.Resolved))
            {
                await host.CreateAsync(new CreateAppRequest
                {
                    AppId = "main",
                    Mode = initial.Resolved.Mode,
                    ScenePath = initial.StartScenePath,
                    SceneDocument = initial.Resolved.SceneDocument,
                    Paused = opts.Paused,
                    ExecutorMode = initial.Resolved.ExecutorMode,
                }, cancellationToken).ConfigureAwait(false);
            }

            if (opts.Editor is not null)
            {
                var editorPlugin = opts.Editor(host);
                await host.CreateEditorAsync(editorPlugin, cancellationToken).ConfigureAwait(false);
            }

            return host;
        }
        catch
        {
            await host.CloseAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Returns a snapshot of every hosted App's status metadata.</summary>
    public IReadOnlyList<HostAppInfo> Apps()
    {
        lock (_gate)
        {
            return _table.Values.Select(ToInfo).ToArray();
        }
    }

    /// <summary>Returns the live <see cref="App"/> instance for <paramref name="appId"/>, or <see langword="null"/>.</summary>
    public App? TryGetApp(string appId)
    {
        lock (_gate) return _table.TryGetValue(appId, out var e) ? e.App : null;
    }

    /// <summary>Asks a running App for a frame, e.g. because input arrived for it; paused and unknown Apps ignore it.</summary>
    public void RequestFrame(string appId)
    {
        AppDriver? driver;
        lock (_gate) driver = _table.TryGetValue(appId, out var e) && !e.Driver.Paused ? e.Driver : null;
        driver?.Request();
    }

    /// <summary>Triggers one deterministic code-watch poll cycle immediately.</summary>
    public void PollCodeChanges() => _watcher?.PollOnce();

    /// <summary>
    /// Advances all scheduled App Drivers for timestamp <paramref name="nowMs"/>:
    /// runs every Game App (<c>role != "editor"</c>) first, then every Editor App (<c>role == "editor"</c>).
    /// </summary>
    public void Tick(double nowMs)
    {
        List<(bool IsEditor, Action<double> Callback)> batch;
        lock (_gate)
        {
            _frameScheduled = false;
            if (_closed || _pendingFrames.Count == 0)
                return;

            batch = _spareBatch ?? [];
            _spareBatch = null;
            foreach (var (appId, cb) in _pendingFrames)
            {
                var isEditor = _table.TryGetValue(appId, out var entry) && entry.IsEditor;
                batch.Add((isEditor, cb));
            }
            _pendingFrames.Clear();
        }

        try
        {
            using var stepping = _tickGate.EnterScope();
            // Game Apps first, Editor App(s) last so Editor samples freshly rendered WindowTextures.
            foreach (var (isEditor, cb) in batch)
            {
                if (!isEditor) cb(nowMs);
            }
            // A Game App frame just asked the Editor App for one, which belongs to this tick, after the Game Apps it shows.
            lock (_gate)
            {
                if (EditorDriverLocked() is not null && _pendingFrames.Remove("editor", out var asked))
                    batch.Add((true, asked));
            }
            foreach (var (isEditor, cb) in batch)
            {
                if (isEditor) cb(nowMs);
            }
        }
        finally
        {
            batch.Clear();
            Volatile.Write(ref _spareBatch, batch);
        }
    }

    /// <summary>Builds, starts, and registers a new Game App.</summary>
    public Task<HostAppInfo> CreateAsync(CreateAppRequest request, CancellationToken cancellationToken = default) =>
        TrackBuildAsync(ct => CreateCoreAsync(request, ct), cancellationToken);

    /// <summary>Rebuilds an existing Game App from current source files while preserving Scene, extra windows, and paused state.</summary>
    public Task<HostAppInfo> RebuildAsync(
        string appId,
        ExecutorMode? executor = null,
        bool keepWorld = true,
        CancellationToken cancellationToken = default) =>
        TrackBuildAsync(ct => RebuildCoreAsync(appId, executor, keepWorld, ct), cancellationToken);

    /// <summary>Disposes and removes <paramref name="appId"/> from the host table.</summary>
    public async Task DisposeAppAsync(string appId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        Entry entry;
        lock (_gate)
        {
            if (!_table.TryGetValue(appId, out var found))
                throw UnknownApp(appId);
            entry = found;
            _table.Remove(appId);
            _pendingFrames.Remove(appId);
        }

        lock (_tickGate) entry.Driver.Stop();
        try
        {
            await entry.App.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            // After the App's own Steps (Tick or app.step) have ended, so none renders into a released texture.
            lock (_tickGate) WindowTextures.Release(appId);
            UnloadIfUnused(entry.LoadedRevision);
            TableChanged();
        }
    }

    /// <summary>Validates and opens the Project at <paramref name="dir"/>; rolls back to the previous Project if compilation or startup fails.</summary>
    public async Task OpenProjectAsync(string dir, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(dir);
        var full = Path.GetFullPath(dir);
        string? before;
        lock (_gate) before = _current.Project?.Root;
        try
        {
            await OpenCoreAsync(full, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            string? nowRoot;
            lock (_gate) nowRoot = _current.Project?.Root;
            if (!string.Equals(nowRoot, before, StringComparison.Ordinal))
            {
                try
                {
                    await OpenCoreAsync(before, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    try { await OpenCoreAsync(null, CancellationToken.None).ConfigureAwait(false); }
                    catch { /* Best-effort rollback on failed open. */ }
                }
            }
            throw;
        }
    }

    /// <summary>Closes the current Project and disposes all Game Apps while keeping any Editor App alive.</summary>
    public Task CloseProjectAsync(CancellationToken cancellationToken = default) =>
        OpenCoreAsync(null, cancellationToken);

    /// <summary>
    /// Returns a dynamic <see cref="ProtocolSend"/> bound to <paramref name="appId"/> that follows rebuilds,
    /// falls back to host-only handling (<c>host.*</c> and <c>rpc.discover</c>) when absent, and pushes
    /// <c>host.apps_changed</c> plus <c>rpc.subscribe</c> notifications when <see cref="AppConnectOptions.Notify"/> is set.
    /// </summary>
    public ProtocolSend Connect(string appId, AppConnectOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        var opts = options ?? new AppConnectOptions();
        var readOnly = _options.ReadOnly || opts.ReadOnly;

        if (opts.Notify is not null && !opts.CancellationToken.IsCancellationRequested)
        {
            Action<string> listener = n => opts.Notify(n);
            lock (_gate) _listeners.Add(listener);
            if (opts.CancellationToken.CanBeCanceled)
            {
                opts.CancellationToken.Register(() =>
                {
                    lock (_gate) _listeners.Remove(listener);
                });
            }
        }

        return new DynamicHostAppTransport(this, appId, readOnly, opts.Notify, opts.CancellationToken).SendRawAsync;
    }

    private sealed class DynamicHostAppTransport(
        NativeAppHost host,
        string appId,
        bool readOnly,
        Action<string>? notify,
        CancellationToken serverCt) : IVersionedRpcTransport
    {
        private sealed record AppRoute(ProtocolSend Raw, ProtocolClient RawClient, IVersionedRpcTransport Direct);

        private readonly ProtocolSend _hostOnly = HostMethods.ServeHost(host._methods, app: null, readOnly: readOnly, serverCt);
        private readonly ConditionalWeakTable<App, AppRoute> _routes = new();
        private readonly Lock _versionGate = new();
        private ProtocolClient? _hostOnlyClient;
        private App? _lastApp;
        private long _lastAppVersion;
        private long _monotonic = 1;

        public long ChangeVersion
        {
            get
            {
                var app = host.TryGetApp(appId);
                var appVer = app is null ? 0L : GetRoute(app).Direct.ChangeVersion;
                lock (_versionGate)
                {
                    if (!ReferenceEquals(app, _lastApp) || appVer != _lastAppVersion)
                    {
                        _lastApp = app;
                        _lastAppVersion = appVer;
                        _monotonic++;
                    }
                    return _monotonic;
                }
            }
        }

        public Task<JsonNode?> CallNodeAsync(string method, JsonNode? parameters = null, CancellationToken cancellationToken = default)
        {
            var app = host.TryGetApp(appId);
            if (app is null)
            {
                _hostOnlyClient ??= new ProtocolClient(_hostOnly);
                return _hostOnlyClient.CallNodeAsync(method, parameters, cancellationToken);
            }
            var route = GetRoute(app);
            return method != "rpc.discover" && !method.StartsWith("host.", StringComparison.Ordinal)
                ? route.Direct.CallNodeAsync(method, parameters, cancellationToken)
                : route.RawClient.CallNodeAsync(method, parameters, cancellationToken);
        }

        public Task<string?> SendRawAsync(string message, CancellationToken cancellationToken = default)
        {
            var app = host.TryGetApp(appId);
            return app is null
                ? _hostOnly(message, cancellationToken)
                : GetRoute(app).Raw(message, cancellationToken);
        }

        private AppRoute GetRoute(App app) =>
            _routes.GetValue(app, a =>
            {
                var serveOpts = new InspectionServeOptions(readOnly, notify, serverCt);
                var server = a.Inspection ?? new InspectionServer(a);
                var handler = server.CreateHandler(serveOpts);
                var direct = server.CreateDirectTransport(serveOpts);
                var raw = HostMethods.ServeHost(host._methods, handler, readOnly, serverCt);
                return new AppRoute(raw, new ProtocolClient(raw), direct);
            });
    }

    /// <summary>Stops code watching, disposes all Apps in parallel, runs <c>BeforeDeviceDestroy</c>, and destroys the Shared Device.</summary>
    public async Task CloseAsync()
    {
        string[] appIds;
        Task<IGpuDevice>? lent;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _listeners.Clear();
            _pendingFrames.Clear();
            appIds = [.. _table.Keys];
            lent = _lentDevice;
            _lentDevice = null;
        }

        _watcher?.Dispose();
        _defaultTimer?.Dispose();

        await Task.WhenAll(appIds.Select(async id =>
        {
            try { await DisposeAppAsync(id).ConfigureAwait(false); }
            catch { /* Continue tearing down remaining Apps. */ }
        })).ConfigureAwait(false);

        await EndBuildsAsync().ConfigureAwait(false);
        _current.Dispose();

        _options.BeforeDeviceDestroy?.Invoke();

        await NativeProjectLaunch.DestroyLentDeviceAsync(lent).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private Task<IGpuDevice> GetSharedGpuDeviceAsync()
    {
        lock (_gate)
        {
            if (_gpuDeviceProvider is null)
            {
                var gpu = _current.Resolved.Gpu ?? NativeGpuFactory.Create(_current.Resolved.GpuAdapter);
                _gpuDeviceProvider = SharedGpuDevice.Create(gpu);
            }
            var task = _gpuDeviceProvider();
            _lentDevice = task;
            return task;
        }
    }

    private void ScheduleAppFrame(string appId, Action<double> callback)
    {
        var shouldSchedule = false;
        AppDriver? editor;
        lock (_gate)
        {
            if (_closed) return;
            _pendingFrames[appId] = callback;
            if (!_frameScheduled)
            {
                _frameScheduled = true;
                shouldSchedule = true;
            }
            editor = appId == "editor" ? null : EditorDriverLocked();
        }

        if (shouldSchedule)
        {
            if (_options.RequestFrame is not null)
                _options.RequestFrame(_tick);
            else
                _defaultTimer?.Change(DefaultFrameMs, Timeout.Infinite);
        }
        // The Editor App shows the other Apps' Window Textures and follows their state, so their frames are its frames.
        editor?.Request();
    }

    private AppDriver? EditorDriverLocked() =>
        _table.TryGetValue("editor", out var e) && e.IsEditor ? e.Driver : null;

    private async Task<HostAppInfo> CreateCoreAsync(CreateAppRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.AppId);

        if ((request.ScenePath is not null || request.SceneDocument is not null) && request.SceneFrom is not null)
            throw IcicleError.InvalidParams("sceneFrom", "must be left out when scene is given");

        LaunchState launch;
        App? cloneSource = null;
        lock (_gate)
        {
            if (_closed)
                throw new IcicleError(IcicleErrorCodes.Disconnected, "The App Host is closed.");
            if (_table.ContainsKey(request.AppId) || !_starting.Add(request.AppId))
                throw IcicleError.Conflict("appId", $"App \"{request.AppId}\" already exists");
            launch = _current;
            if (!HasGame(launch.Resolved))
            {
                _starting.Remove(request.AppId);
                throw NoProjectError();
            }
            if (request.SceneFrom is not null)
            {
                if (!_table.TryGetValue(request.SceneFrom, out var srcEntry))
                {
                    _starting.Remove(request.AppId);
                    throw UnknownApp(request.SceneFrom, "sceneFrom");
                }
                cloneSource = srcEntry.App;
            }
        }

        try
        {
            var revision = launch.CurrentRevision > 0 ? launch.CurrentRevision : _revisions.NextRevision();
            if (launch.CurrentRevision == 0) launch.CurrentRevision = revision;

            var entry = await BuildAndStartAppAsync(
                launch,
                request,
                isEditor: false,
                explicitPlugin: null,
                generation: 1,
                revision: revision,
                adoptAsync: async app =>
                {
                    if (cloneSource is not null)
                    {
                        var saved = SceneCodec.SaveScene(cloneSource.World);
                        SceneCodec.LoadScene(app.World, saved.Scene, SceneLoadMode.Replace);
                    }
                    else if (request.SceneDocument is not null)
                    {
                        SceneCodec.LoadScene(app.World, request.SceneDocument, SceneLoadMode.Replace);
                    }
                    else if (request.ScenePath is not null)
                    {
                        var sceneDoc = await NativeProjectLaunch.ReadSceneAsync(
                            app, launch.Resolved.Baked == true, launch.Project, launch.Resolved.Root, request.ScenePath, request.ScenePath, ct).ConfigureAwait(false);
                        SceneCodec.LoadScene(app.World, sceneDoc, SceneLoadMode.Replace);
                    }
                },
                checkBeforeCommit: () =>
                {
                    lock (_gate)
                    {
                        if (_closed || !ReferenceEquals(_current, launch))
                            throw new IcicleError(IcicleErrorCodes.Disconnected, "The Project changed before the App finished starting.");
                    }
                },
                ct).ConfigureAwait(false);

            TableChanged();
            return ToInfo(entry);
        }
        catch
        {
            WindowTextures.Release(request.AppId);
            throw;
        }
        finally
        {
            lock (_gate) _starting.Remove(request.AppId);
        }
    }

    private async Task CreateEditorAsync(IPlugin editorPlugin, CancellationToken ct)
    {
        LaunchState launch;
        lock (_gate)
        {
            launch = _current;
            _starting.Add("editor");
        }
        try
        {
            var request = new CreateAppRequest
            {
                AppId = "editor",
                Mode = AppMode.Play,
                Paused = false,
                ExecutorMode = ExecutorMode.Single,
            };
            await BuildAndStartAppAsync(
                launch,
                request,
                isEditor: true,
                explicitPlugin: editorPlugin,
                generation: 1,
                revision: 0,
                adoptAsync: null,
                checkBeforeCommit: () =>
                {
                    lock (_gate)
                    {
                        if (_closed)
                            throw new IcicleError(IcicleErrorCodes.Disconnected, "The App Host is closed.");
                    }
                },
                ct).ConfigureAwait(false);
            TableChanged();
        }
        finally
        {
            lock (_gate) _starting.Remove("editor");
        }
    }

    private async Task<HostAppInfo> RebuildCoreAsync(
        string appId,
        ExecutorMode? executor,
        bool keepWorld,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        LaunchState launch;
        Entry old;
        lock (_gate)
        {
            if (!_table.TryGetValue(appId, out var found))
                throw UnknownApp(appId);
            old = found;
            launch = _current;
        }

        if (old.IsEditor)
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                "The Editor App is not built from the Game.",
                hint: "Rebuild a Game App, such as main.");
        }

        var revision = _revisions.NextRevision();
        void CheckSame()
        {
            lock (_gate)
            {
                if (!_table.TryGetValue(appId, out var now) || !ReferenceEquals(now, old))
                    throw new IcicleError(IcicleErrorCodes.MethodFailed, $"The App \"{appId}\" changed during rebuild.");
            }
        }

        Entry next;
        try
        {
            var extraWindows = await ReadExtraWindowsAsync(old.App, ct).ConfigureAwait(false);
            CheckSame();

            var asked = old.Asked with
            {
                ExecutorMode = executor ?? old.Asked.ExecutorMode,
                Paused = old.Paused,
            };

            next = await BuildAndStartAppAsync(
                launch,
                asked,
                isEditor: false,
                explicitPlugin: null,
                generation: old.Generation + 1,
                revision: revision,
                adoptAsync: async newApp =>
                {
                    if (extraWindows.Count > 0 && newApp.Inspection is not null)
                    {
                        var client = new ProtocolClient(newApp.Inspection.CreateHandler());
                        foreach (var win in extraWindows)
                            await client.CallAsync("render.add_window", win, ct).ConfigureAwait(false);
                    }
                    CheckSame();
                    if (keepWorld)
                    {
                        var saved = SceneCodec.SaveScene(old.App.World);
                        SceneCodec.LoadScene(newApp.World, saved.Scene, SceneLoadMode.Replace);
                    }
                },
                checkBeforeCommit: CheckSame,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CheckSame();
            old.LastError = ex.Message;
            old.Code.AddRevision(revision);
            NotifyApps();
            throw new IcicleError(
                IcicleErrorCodes.MethodFailed,
                $"Rebuilding \"{appId}\" failed, so it keeps running its earlier build: {old.LastError}",
                innerException: ex);
        }

        launch.CurrentRevision = revision;
        lock (_tickGate) old.Driver.Stop();
        try
        {
            await old.App.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            next.App.Log.Write(LogLevel.Error, "host", $"The earlier build failed to dispose: {ex.Message}");
        }
        finally
        {
            UnloadIfUnused(old.LoadedRevision);
        }

        TableChanged();
        return ToInfo(next);
    }

    private async Task<Entry> BuildAndStartAppAsync(
        LaunchState launch,
        CreateAppRequest request,
        bool isEditor,
        IPlugin? explicitPlugin,
        int generation,
        int revision,
        Func<App, Task>? adoptAsync,
        Action checkBeforeCommit,
        CancellationToken ct)
    {
        LoadedGameRevision? loadedRev = null;
        App? app = null;
        AppDriver? driver = null;
        var committed = false;
        try
        {
            IPlugin plugin;
            if (explicitPlugin is not null)
            {
                plugin = explicitPlugin;
            }
            else if (launch.Resolved.GameFactory is not null)
            {
                plugin = launch.Resolved.GameFactory(revision);
            }
            else if (launch.Resolved.GamePlugin is not null)
            {
                plugin = launch.Resolved.GamePlugin;
            }
            else if (launch.CodeRoot is not null)
            {
                loadedRev = GameLoader.LoadFromSource(launch.CodeRoot, launch.EntryScriptPath, revision, _revisions);
                plugin = loadedRev.Plugin;
            }
            else
            {
                throw NoProjectError();
            }

            var mode = isEditor ? AppMode.Play : (request.Mode ?? launch.Resolved.Mode);
            var executorMode = isEditor ? ExecutorMode.Single : (request.ExecutorMode ?? launch.Resolved.ExecutorMode);
            var assignIds = !_options.ReadOnly && !isEditor && launch.Resolved.Baked != true && mode == AppMode.Edit;
            var lent = _options.Lend?.Invoke(request.AppId);

            var nativeHost = new NativeHost(new NativeHostOptions
            {
                Name = lent?.Name ?? "native",
                Root = launch.Resolved.Root,
                Files = isEditor
                    ? null
                    : NativeProjectLaunch.ResolveHostFiles(
                        launch.Resolved.Baked == true,
                        launch.PackSet,
                        launch.Resolved.Mounts,
                        launch.Resolved.Without,
                        launch.Resolved.Files),
                AssignIds = assignIds,
                Input = lent?.Input,
                Audio = lent?.Audio,
                Storage = (launch.Project?.Manifest.StorageId ?? launch.Resolved.StorageId) is { } storageId
                    && lent?.ProjectStorage is { } projectStorage ? projectStorage(storageId) : lent?.Storage,
                FontFallback = lent?.FontFallback,
                Upscaler = lent?.Upscaler,
                GpuDevice = GetSharedGpuDeviceAsync,
                PresentationTargets = lent?.PresentationTargets ?? WindowTextures.PresentationTargets(request.AppId),
            });

            var plugins = new List<PluginRef>
            {
                InspectionPlugin.Instance,
                StoragePlugin.Instance,
            };
            if (!isEditor && NativeProjectLaunch.TryCreateAssetPlugin(
                    launch.Resolved.Baked == true,
                    launch.PackSet,
                    launch.Resolved.Mounts,
                    launch.Resolved.Without,
                    ownsPackSet: false,
                    out _) is { } assetPlugin)
            {
                plugins.Add(assetPlugin);
            }
            plugins.Add(PluginRef.From(plugin));
            if (!isEditor && launch.Resolved.ExtraPlugins is { Count: > 0 } extras)
                plugins.AddRange(extras);

            if (!isEditor && launch.Resolved.Threads is <= 0)
                throw new IcicleError(IcicleErrorCodes.InvalidInput, "--threads must be at least 1.");

            var configure = HeadlessRunner.MergeAppConfigure(
                isEditor ? null : launch.Resolved.Configure,
                launch.Resolved.Seed);
            IHost appHostInstance = launch.Resolved.WrapHost?.Invoke(nativeHost) ?? nativeHost;

            app = App.Create(new AppOptions(
                plugins,
                Host: appHostInstance,
                ExecutorMode: executorMode,
                Workers: isEditor ? null : launch.Resolved.Threads,
                Without: isEditor ? null : launch.Resolved.Without,
                Configure: configure,
                Mode: mode));

            loadedRev?.LogWarnings(app);
            await app.StartAsync(ct).ConfigureAwait(false);
            if (adoptAsync is not null)
                await adoptAsync(app).ConfigureAwait(false);

            var startPaused = request.Paused ?? false;
            var code = new LoadedCode(revision > 0 ? revision : null);
            Entry? entry = null;
            Action<double>? deferredFrame = null;
            var driverCommitted = false;

            driver = AppDriver.Start(
                app,
                cb =>
                {
                    lock (_gate)
                    {
                        if (!driverCommitted)
                        {
                            deferredFrame = cb;
                            return;
                        }
                    }
                    ScheduleAppFrame(request.AppId, cb);
                },
                new DriveOptions(
                    Paused: startPaused,
                    FixedDt: _options.FixedDt,
                    OnDemand: isEditor || mode == AppMode.Edit,
                    OnPausedChange: (isPaused, reason) =>
                    {
                        if (entry is null) return;
                        entry.Paused = isPaused;
                        if (reason is not null) entry.LastError = reason;
                        NotifyApps();
                    }));

            entry = new Entry(
                request.AppId,
                app,
                request,
                isEditor,
                isEditor ? plugin.Name : launch.GameLabel,
                generation,
                code,
                loadedRev,
                driver,
                startPaused);

            Action<double>? pendingToSchedule;
            lock (_gate)
            {
                checkBeforeCommit();
                _table[request.AppId] = entry;
                driverCommitted = true;
                committed = true;
                pendingToSchedule = deferredFrame;
                deferredFrame = null;
            }
            if (pendingToSchedule is not null)
                ScheduleAppFrame(request.AppId, pendingToSchedule);

            return entry;
        }
        finally
        {
            if (!committed)
            {
                driver?.Stop();
                if (app is not null)
                {
                    try { await app.DisposeAsync().ConfigureAwait(false); }
                    catch { /* Best-effort cleanup of aborted build. */ }
                }
                loadedRev?.Unload();
            }
        }
    }

    private async Task OpenCoreAsync(string? dir, CancellationToken ct)
    {
        var nextInputs = dir is null ? _keptBase : _keptBase with { GamePath = dir };
        var next = await ResolveLaunchAsync(nextInputs, ct).ConfigureAwait(false);
        if (dir is not null && next.Project is null)
        {
            next.Dispose();
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"\"{dir}\" is not a directory.",
                hint: ProjectManifestCodec.NoProjectManifestHint);
        }

        LaunchState previous;
        lock (_gate)
        {
            previous = _current;
            _current = next;
        }
        try
        {
            await EndBuildsAsync().ConfigureAwait(false);

            string[] gameApps;
            lock (_gate)
            {
                gameApps = _table.Values.Where(static e => !e.IsEditor).Select(static e => e.AppId).ToArray();
            }
            foreach (var id in gameApps)
                await DisposeAppAsync(id, ct).ConfigureAwait(false);
        }
        finally
        {
            previous.Dispose();
        }

        if (dir is not null)
        {
            await CreateAsync(new CreateAppRequest
            {
                AppId = "main",
                Mode = next.Resolved.Mode,
                ScenePath = next.StartScenePath,
                Paused = _options.Paused,
                ExecutorMode = next.Resolved.ExecutorMode,
            }, ct).ConfigureAwait(false);
        }

        TableChanged();
    }

    private async Task<T> TrackBuildAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken callerCt)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
        Task<T> task;
        lock (_gate)
        {
            // Off this thread: a build that finishes synchronously would otherwise notify listeners while _gate is held.
            task = Task.Run(() => run(cts.Token));
            _building[task] = cts;
        }
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _building.Remove(task);
            cts.Dispose();
        }
    }

    private async Task EndBuildsAsync()
    {
        KeyValuePair<Task, CancellationTokenSource>[] pending;
        lock (_gate) pending = [.. _building];
        if (pending.Length == 0) return;

        var all = Task.WhenAll(pending.Select(static kv => kv.Key));
        var completed = await Task.WhenAny(all, Task.Delay(StartWaitMs)).ConfigureAwait(false);
        if (!ReferenceEquals(completed, all))
        {
            foreach (var (_, cts) in pending)
            {
                try { cts.Cancel(); }
                catch { /* Already disposed. */ }
            }
            try { await all.ConfigureAwait(false); }
            catch { /* Ignore canceled build exceptions. */ }
        }
    }

    private void UnloadIfUnused(LoadedGameRevision? rev)
    {
        if (rev is null) return;
        lock (_gate)
        {
            if (_table.Values.Any(e => ReferenceEquals(e.LoadedRevision, rev)))
                return;
        }
        rev.Unload();
    }

    private void TableChanged()
    {
        NotifyApps();
        _options.OnAppsChanged?.Invoke();
    }

    private void NotifyApps()
    {
        Action<string>[] snapshot;
        string payload;
        AppDriver? editor;
        lock (_gate) editor = EditorDriverLocked();
        editor?.Request();
        lock (_gate)
        {
            if (_listeners.Count == 0) return;
            snapshot = [.. _listeners];
            payload = HostMethods.AppsChangedNotification(_table.Values.Select(ToInfo));
        }
        foreach (var listener in snapshot)
        {
            try { listener(payload); }
            catch { /* Subscriber failures must not break host state transitions. */ }
        }
    }

    private IReadOnlyList<HostMethodDefinition> BuildHostMethods()
    {
        var sys = _options.SystemFiles;
        var nw = _options.NativeWindow;

        OpenedProject RequireProject()
        {
            lock (_gate)
            {
                if (_current.Project is not null) return _current.Project;
                if (!HasGame(_current.Resolved)) throw NoProjectError();
                throw new IcicleError(
                    IcicleErrorCodes.BadState,
                    "The App was served from a Game, not a Project.",
                    hint: $"Serve a Project directory, one with {ProjectManifestCodec.FileName}, to have a Project.");
            }
        }

        async Task<JsonObject> ProjectInfoJsonAsync(OpenedProject known)
        {
            var current = known.Baked
                ? known
                : await GameLoader.OpenProjectAsync(known.Root, baked: false).ConfigureAwait(false) ?? known;
            var info = await current.GetInfoAsync().ConfigureAwait(false);
            var obj = new JsonObject
            {
                ["root"] = current.Root,
                ["manifest"] = info.Manifest.ToJson(),
                ["baked"] = current.Baked,
            };
            if (info.GamePath is not null) obj["game"] = info.GamePath;
            if (info.StartScenePath is not null) obj["startScene"] = info.StartScenePath;
            return obj;
        }

        return HostMethods.Create(new HostHandlers
        {
            Apps = _ =>
            {
                var arr = new JsonArray();
                foreach (var info in Apps()) arr.Add((JsonNode?)info.ToJson());
                return ValueTask.FromResult<JsonNode?>(arr);
            },
            Project = async _ => await ProjectInfoJsonAsync(RequireProject()).ConfigureAwait(false),
            OpenProject = async p =>
            {
                var dir = p["path"]!.GetValue<string>();
                await OpenProjectAsync(dir, CancellationToken.None).ConfigureAwait(false);
                return await ProjectInfoJsonAsync(RequireProject()).ConfigureAwait(false);
            },
            CloseProject = async _ =>
            {
                await CloseProjectAsync().ConfigureAwait(false);
                return null;
            },
            CreateApp = async p =>
            {
                var appId = p["appId"]!.GetValue<string>();
                var modeStr = p["mode"]!.GetValue<string>();
                var mode = modeStr == "edit" ? AppMode.Edit : AppMode.Play;
                var scene = JsonNodeRead.TryGetString(p["scene"], out var s) ? s : null;
                var sceneFrom = JsonNodeRead.TryGetString(p["sceneFrom"], out var sf) ? sf : null;
                bool? paused = JsonNodeRead.TryGetBool(p["paused"], out var pb) ? pb : null;
                ExecutorMode? exec = null;
                if (JsonNodeRead.TryGetString(p["executor"], out var es))
                {
                    exec = es switch
                    {
                        "single" => ExecutorMode.Single,
                        "parallel" => ExecutorMode.Parallel,
                        _ => ExecutorMode.Auto,
                    };
                }

                if (scene is not null)
                {
                    LaunchState launch;
                    lock (_gate) launch = _current;
                    if (!NativeProjectLaunch.SceneExists(launch.Resolved.Baked == true, launch.PackSet, launch.Project, launch.Resolved.Root, scene))
                        throw IcicleError.UnknownName("Scene", scene, [], "scene");
                }

                var created = await CreateAsync(new CreateAppRequest
                {
                    AppId = appId,
                    Mode = mode,
                    ScenePath = scene,
                    SceneFrom = sceneFrom,
                    Paused = paused,
                    ExecutorMode = exec,
                }).ConfigureAwait(false);
                return created.ToJson();
            },
            DisposeApp = async p =>
            {
                await DisposeAppAsync(p["appId"]!.GetValue<string>()).ConfigureAwait(false);
                return null;
            },
            RebuildApp = async p =>
            {
                var appId = p["appId"]!.GetValue<string>();
                var keepWorld = !JsonNodeRead.TryGetBool(p["keepWorld"], out var kw) || kw;
                var rebuilt = await RebuildAsync(appId, keepWorld: keepWorld).ConfigureAwait(false);
                return rebuilt.ToJson();
            },
            Window = nw?.Window,
            WindowControl = nw?.WindowControl,
            SetInputFocus = nw?.SetInputFocus,
            ImportFiles = async p =>
            {
                var proj = RequireProject();
                var pathsArr = (JsonArray)p["paths"]!;
                var paths = pathsArr.Select(static n => n!.GetValue<string>()).ToArray();
                var folder = JsonNodeRead.TryGetString(p["destination"], out var dest)
                    ? dest
                    : (JsonNodeRead.TryGetString(p["folder"], out var fld) ? fld : proj.Manifest.AssetsDir);

                var main = TryGetApp("main");
                IReadOnlyList<string>? endings = null;
                if (main is not null)
                {
                    var list = new List<string>(main.Assets.AuthoredEndings);
                    foreach (var imp in main.Assets.Importers) list.AddRange(imp.Extensions);
                    endings = list;
                }

                var result = await FileImporter.ImportAsync(
                    proj.Root,
                    AssetMounts.ProjectDirs(proj.Manifest),
                    paths,
                    folder,
                    endings).ConfigureAwait(false);

                if (main is not null && result.Imported.Count > 0)
                {
                    var importedPaths = result.Imported.Select(static x => x.Path).ToArray();
                    await AssetAssigner.AssignIdsAsync(
                        main.Assets,
                        new AssignIdsOptions(Paths: importedPaths, Random: true)).ConfigureAwait(false);
                }

                return result.ToJson();
            },
            Reveal = sys is null
                ? null
                : async p =>
                {
                    var rel = p["path"]!.GetValue<string>();
                    var isThemes = JsonNodeRead.TryGetString(p["root"], out var r) && r == "themes";
                    var baseDir = isThemes
                        ? (_options.UserThemesDir ?? UserConfigPaths.UserThemesDir(UserConfigPaths.UserConfigDir()))
                        : RequireProject().Root;
                    if (isThemes) Directory.CreateDirectory(baseDir);

                    var full = Path.GetFullPath(Path.Combine(baseDir, rel));
                    var inside = Path.GetRelativePath(baseDir, full);
                    var isInvalid = Path.IsPathRooted(rel) || inside == ".." ||
                        inside.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                        inside.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
                    var isDir = !isInvalid && Directory.Exists(full);
                    var isFile = !isInvalid && !isDir && File.Exists(full);
                    if (!isDir && !isFile)
                    {
                        var what = $"file or directory in the {(isThemes ? "user's Theme folder" : "Project")}";
                        throw IcicleError.UnknownName(what, rel, [], "path", "path is relative to root, '' for the root itself.");
                    }
                    await sys.RevealAsync(full, isDir).ConfigureAwait(false);
                    return null;
                },
            OpenCode = sys is null
                ? null
                : async p =>
                {
                    var proj = RequireProject();
                    var rel = p["path"]!.GetValue<string>();
                    if (!AssetPath.TryNormalize(rel, out var norm))
                        throw IcicleError.UnknownName("Script or Shader", rel, [], "path");
                    var inDirs = AssetMounts.ProjectDirs(proj.Manifest).Any(d => norm.StartsWith($"{d}/", StringComparison.Ordinal));
                    var isCodeExt = CodeAssetKinds.ScriptExtensions.Any(e => AssetId.EndsIn(norm, e)) ||
                        CodeAssetKinds.ShaderExtensions.Any(e => AssetId.EndsIn(norm, e));
                    var full = Path.Combine(proj.Root, norm);
                    if (!inDirs || !isCodeExt || !File.Exists(full))
                        throw IcicleError.UnknownName("Script or Shader", rel, [], "path");
                    await sys.OpenCodeAsync(full, proj.Root).ConfigureAwait(false);
                    return null;
                },
            PickFiles = sys is null
                ? null
                : async p =>
                {
                    var folder = JsonNodeRead.TryGetBool(p["folder"], out var f) && f;
                    var multiple = JsonNodeRead.TryGetBool(p["multiple"], out var m) && m;
                    var picked = await sys.PickFilesAsync(folder, multiple).ConfigureAwait(false);
                    return new JsonObject { ["paths"] = JsonUtil.StringArray(picked) };
                },
        });
    }

    private static async Task<LaunchState> ResolveLaunchAsync(AppLaunchInputs inputs, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(inputs.GamePath))
        {
            var opened = await NativeProjectLaunch.OpenAsync(
                inputs.GamePath,
                useBaked: inputs.Baked ?? inputs.AssetsDir is null,
                requireBaked: inputs.Baked == true,
                inputs.AssetsDir,
                inputs.Mounts,
                inputs.ScenePath,
                needGamePath: inputs.GamePlugin is null && inputs.GameFactory is null,
                ct).ConfigureAwait(false);
            if (opened is not null)
            {
                var project = opened.Project;
                var entryFull = opened.GameRel is null ? null : Path.Combine(project.Root, opened.GameRel);
                var codeRoot = Path.Combine(project.Root, project.Manifest.CodeDir);
                var resolved = inputs with
                {
                    Mounts = opened.Mounts,
                    Baked = project.Baked,
                    Root = inputs.Root ?? project.Root,
                    ScenePath = opened.StartScenePath,
                };
                return new LaunchState(
                    resolved,
                    project,
                    opened.StartScenePath,
                    codeRoot,
                    entryFull,
                    inputs.GamePlugin?.Name ?? opened.GameRel ?? project.Manifest.Game,
                    opened.PackSet);
            }

            var fullFile = Path.GetFullPath(inputs.GamePath);
            var label = Path.GetFileName(fullFile);
            var root = inputs.Root ?? Path.GetDirectoryName(fullFile);
            return new LaunchState(
                inputs with { Root = root },
                project: null,
                startScenePath: inputs.ScenePath is null ? null : Path.GetFullPath(inputs.ScenePath, root ?? "."),
                codeRoot: fullFile,
                entryScriptPath: fullFile,
                gameLabel: label);
        }

        var directLabel = inputs.GamePlugin?.Name ?? "game";
        var directScene = inputs.ScenePath is null
            ? null
            : (inputs.Baked == true ? inputs.ScenePath : Path.GetFullPath(inputs.ScenePath, inputs.Root ?? "."));
        return new LaunchState(inputs, null, directScene, null, null, directLabel);
    }

    private static async Task<List<JsonObject>> ReadExtraWindowsAsync(App app, CancellationToken ct)
    {
        var extra = new List<JsonObject>();
        if (app.Inspection is null) return extra;
        var client = new ProtocolClient(app.Inspection.CreateHandler(new InspectionServeOptions(ReadOnly: true)));
        try
        {
            var res = await client.CallAsync("render.windows", null, ct).ConfigureAwait(false);
            var list = res as JsonArray ?? (res as JsonObject)?["windows"] as JsonArray;
            if (list is null) return extra;
            foreach (var item in list)
            {
                if (item is JsonObject wo &&
                    JsonNodeRead.TryGetString(wo["id"] ?? wo["window"], out var wid) &&
                    !string.Equals(wid, "main", StringComparison.Ordinal))
                {
                    extra.Add((JsonObject)wo.DeepClone());
                }
            }
        }
        catch (IcicleError err) when (err.Code == IcicleErrorCodes.MethodNotFound)
        {
            // App has no render plugin.
        }
        return extra;
    }

    private static bool HasGame(AppLaunchInputs inputs) =>
        !string.IsNullOrEmpty(inputs.GamePath) || inputs.GamePlugin is not null || inputs.GameFactory is not null;

    private static HostAppInfo ToInfo(Entry e) =>
        new(
            e.AppId,
            e.App.Mode == AppMode.Edit ? "edit" : "play",
            e.Role,
            e.GameLabel,
            e.App.ExecutorKind,
            e.Generation,
            e.App.Instance,
            e.Paused ? "paused" : "running",
            e.LastError,
            e.IsEditor ? null : e.Code.Changes);

    private IcicleError UnknownApp(string appId, string path = "appId")
    {
        string[] known;
        lock (_gate) known = [.. _table.Keys];
        return IcicleError.UnknownName("App", appId, known, path);
    }

    private static IcicleError NoProjectError() =>
        new(IcicleErrorCodes.BadState, "No Project is currently open.", hint: "Call host.open_project with a Project directory.");

    private double NowMs() => Stopwatch.GetElapsedTime(_clockStart).TotalMilliseconds;
}
