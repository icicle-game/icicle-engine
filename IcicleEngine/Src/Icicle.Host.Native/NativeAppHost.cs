using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render;
using Icicle.Render.Upscale;

namespace Icicle.Host.Native;

/// <summary>Per-App host fields lent by an embedding host such as Desktop.</summary>
public sealed record LentHostOptions
{
    public string? Name { get; init; }
    public IHostInput? Input { get; init; }
    public IHostAudio? Audio { get; init; }
    public HostStorage? Storage { get; init; }
    public Func<string, HostStorage>? ProjectStorage { get; init; }
    public Func<uint, Task<HostFontFile?>>? FontFallback { get; init; }
    public INativeUpscaler? Upscaler { get; init; }
    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets { get; init; }
    /// <summary>The graphics API the host reports; Vulkan when left out.</summary>
    public string? GpuBackend { get; init; }
}

/// <summary>Optional native window callbacks backing <c>host.window</c>, <c>host.window_control</c>, and <c>host.set_input_focus</c>.</summary>
public sealed class NativeWindowBridge
{
    public required Func<JsonFields, ValueTask<JsonNode?>> Window { get; init; }
    public required Func<JsonFields, ValueTask<JsonNode?>> WindowControl { get; init; }
    public required Func<JsonFields, ValueTask<JsonNode?>> SetInputFocus { get; init; }
}

/// <summary>Base inputs used to launch or reopen a Game or Project App.</summary>
/// <param name="Inspection">The plugin that lets tools read and drive each App (<see cref="InspectionPlugin"/>), or <see langword="null"/> for a Game nobody inspects.</param>
public sealed record AppLaunchInputs(PluginRef? Inspection)
{
    /// <summary>A launch whose Apps tools can inspect.</summary>
    public AppLaunchInputs() : this(InspectionPlugin.Instance) { }

    /// <summary>Project directory path, standalone <c>.cs</c> file path, or <see langword="null"/> when supplying <see cref="GamePlugin"/> or starting editor-only.</summary>
    public string? GamePath { get; init; }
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
    /// <summary>Options by Plugin name, over those of the Project Manifest (<see cref="Seed"/> overrides <c>icicle.app.seed</c>).</summary>
    public IReadOnlyDictionary<string, JsonObject>? Configure { get; init; }
    /// <summary>Executor mode; left out, Parallel for more than one <see cref="Threads"/>, else Single.</summary>
    public ExecutorMode? ExecutorMode { get; init; }
    /// <summary>Optional Task Pool worker count forwarded to <see cref="AppOptions.Workers"/>.</summary>
    public int? Threads { get; init; }
    /// <summary>Whether this launch takes its executor from the player's saved <see cref="EcsSettings"/>; forwarded to <see cref="AppOptions.EcsPreference"/> of each Game App.</summary>
    public bool EcsPreference { get; init; }
    /// <summary>Deterministic RNG seed for <c>icicle.app</c>; left out, the one its options give, else 0.</summary>
    public uint? Seed { get; init; }
    /// <summary>What each Game App begins with, its seed in place of <see cref="Seed"/>; left out, that seed and no data.</summary>
    public StartData? Start { get; init; }
    /// <summary>GPU adapter preference for shared device creation.</summary>
    public GpuAdapterPreference GpuAdapter { get; init; } = GpuAdapterPreference.Software;
    /// <summary>Optional custom <see cref="IGpu"/> override (e.g. fake GPU in tests).</summary>
    public IGpu? Gpu { get; init; }
    /// <summary>The engine Plugins each Game App can have; a Project's manifest says which of the Optional ones it does.</summary>
    public EnginePlugins Engine { get; init; } = EnginePlugins.None;
    /// <summary>Optional host wrapper (e.g. adapting <see cref="NativeHost"/> to render host capabilities).</summary>
    public Func<NativeHost, IHost>? WrapHost { get; init; }
}

public sealed record NativeAppHostOptions
{
    public required AppLaunchInputs Launch { get; init; }
    /// <summary>Optional Editor App plugin factory; creates <c>appId = "editor"</c> with <c>role = "editor"</c>.</summary>
    public Func<NativeAppHost, IPlugin>? Editor { get; init; }
    public bool ReadOnly { get; init; }
    public bool Paused { get; init; }
    public double? FixedDt { get; init; }
    public Action? OnAppsChanged { get; init; }
    /// <summary>Runs on every App the Host starts, by its App Id, before the App takes a frame or a client.</summary>
    public Func<string, App, Task>? OnStarting { get; init; }
    /// <summary>Runs on an App that takes the place of another because the game starts again, by its App Id, once its Scene is loaded and before its first Step.</summary>
    public Func<string, App, Task>? OnStartedAgain { get; init; }
    /// <summary>Custom frame scheduler receiving <see cref="NativeAppHost.Tick"/>; defaults to a 60 Hz timer.</summary>
    public Action<Action<double>>? RequestFrame { get; init; }
    public ISystemFiles? SystemFiles { get; init; }
    public string? UserThemesDir { get; init; }
    public Func<string, LentHostOptions>? Lend { get; init; }
    public Action? BeforeDeviceDestroy { get; init; }
    /// <summary>Gets the GPU device that the Apps share, before the first one starts.</summary>
    public Action<IGpuDevice>? OnDevice { get; init; }
    public NativeWindowBridge? NativeWindow { get; init; }
    /// <summary>Whether the Host takes up what other programs change in the Project: Game code counts as changed, Assets load again.</summary>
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
    /// <summary>Whether the App keeps its last Steps: see <see cref="App.KeepHistory"/>.</summary>
    public bool History { get; init; }
    public ExecutorMode? ExecutorMode { get; init; }
    internal StartData? Start { get; init; }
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
    internal const int DefaultFrameMs = 16;

    private sealed class LaunchState(OpenedLaunch opened) : IDisposable
    {
        public OpenedLaunch Opened { get; } = opened;
        public int CurrentRevision;
        public void Dispose() => Opened.Dispose();
    }

    private sealed class Entry(
        string appId,
        App app,
        CreateAppRequest asked,
        bool isEditor,
        string gameLabel,
        int generation,
        LoadedCode code,
        IPlugin game,
        LoadedGameRevision? loadedRevision,
        AppDriver driver,
        bool paused,
        Beginning? beginning)
    {
        public string AppId { get; } = appId;
        public App App { get; } = app;
        public CreateAppRequest Asked { get; } = asked;
        public bool IsEditor { get; } = isEditor;
        public string Role => IsEditor ? "editor" : "game";
        public string GameLabel { get; } = gameLabel;
        public int Generation { get; } = generation;
        public LoadedCode Code { get; } = code;
        public IPlugin Game { get; } = game;
        public LoadedGameRevision? LoadedRevision { get; } = loadedRevision;
        public AppDriver Driver { get; } = driver;
        public Beginning? Beginning { get; } = beginning;
        public bool Paused = paused;
        public string? LastError;
        /// <summary>Whether another App is being built to begin the game again in its place.</summary>
        public bool StartsAgain;
    }

    /// <summary>What an App had before its first Step, to give the same to another.</summary>
    private sealed record Beginning(LaunchState Launch, string[] ExtraWindows, JsonObject? Scene = null, string? ScenePath = null)
    {
        /// <summary>That of the App when it was created, for one whose code was changed since: it began with the World of then.</summary>
        public Beginning First { get => field ?? this; init; }

        public async Task LoadAsync(App app, CancellationToken ct)
        {
            if (ExtraWindows.Length > 0)
            {
                var client = new ProtocolClient(app.Inspection.CreateHandler());
                foreach (var id in ExtraWindows)
                    await client.CallAsync("render.add_window", new JsonObject { ["window"] = id }, ct).ConfigureAwait(false);
            }
            if (Scene is not null)
            {
                try { SceneCodec.LoadScene(app.World, Scene, SceneLoadMode.Replace); }
                catch (SceneError ex) { throw ex.InScene(null); }
            }
            else if (ScenePath is not null) await Launch.Opened.LoadSceneAsync(app, ScenePath, ScenePath, ct).ConfigureAwait(false);
        }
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
        get { lock (_gate) return _current.Opened.Project; }
    }

    public WindowTextures WindowTextures { get; }

    public Func<Task<IGpuDevice>> GpuDevice => GetSharedGpuDeviceAsync;

    /// <summary>The name and driver of the GPU in use, empty while no App has asked for one.</summary>
    public string GpuName
    {
        get { lock (_gate) return _lentDevice is { IsCompletedSuccessfully: true } device ? device.Result.AdapterInfo.Description : ""; }
    }

    /// <summary>Creates a <see cref="NativeAppHost"/>, starting <c>main</c> (if a Game/Project is given) and <c>editor</c> (if configured).</summary>
    public static async Task<NativeAppHost> CreateAsync(
        NativeAppHostOptions opts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opts);
        var keptBase = opts.Launch with { GamePath = null, GamePlugin = null, GameFactory = null, ScenePath = null, SceneDocument = null, Mounts = null, Files = null, Baked = null };
        var initial = new LaunchState(await OpenedLaunch.OpenAsync(opts.Launch, cancellationToken).ConfigureAwait(false));
        var host = new NativeAppHost(opts, keptBase, initial);
        try
        {
            if (opts.OnDevice is { } onDevice) onDevice(await host.GetSharedGpuDeviceAsync().ConfigureAwait(false));
            if (initial.Opened.HasGame)
            {
                await host.CreateAsync(new CreateAppRequest
                {
                    AppId = "main",
                    ScenePath = initial.Opened.StartScenePath,
                    SceneDocument = initial.Opened.SceneDocument,
                    Paused = opts.Paused,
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

    /// <summary>
    /// As <see cref="CreateAsync"/>, one App for each of <paramref name="appIds"/>, which play one game over a network that is only
    /// made out: <paramref name="game"/> says how good it is. When one of them does not start, none stays.
    /// </summary>
    public async Task<IReadOnlyList<HostAppInfo>> CreateTogetherAsync(IReadOnlyList<string> appIds, CreateAppRequest request, PlayTogether game, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(appIds);
        ArgumentNullException.ThrowIfNull(request);
        var starts = _keptBase.Engine.Together(game);
        // One Scene for all, whatever is done to that App meanwhile.
        if (request.SceneFrom is { } from) request = request with { SceneFrom = null, SceneDocument = SceneCodec.SaveScene(GameApp(from).Entry.App).Scene.ToJson() };
        var created = new List<HostAppInfo>();
        try
        {
            for (var i = 0; i < appIds.Count; i++)
            {
                created.Add(await CreateAsync(request with { AppId = appIds[i], Start = starts[i] }, cancellationToken).ConfigureAwait(false));
                if (TryGetApp(appIds[i])!.World.GetObjectResource<IStepSource>(CoreResources.StepSource) is null) throw EnginePlugins.ForOnePlayer();
            }
            return created;
        }
        catch
        {
            foreach (var app in created) await DisposeAppAsync(app.AppId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Rebuilds an existing Game App from current source files while preserving Scene, extra windows, and paused state.</summary>
    public Task<HostAppInfo> RebuildAsync(
        string appId,
        ExecutorMode? executor = null,
        bool keepWorld = true,
        CancellationToken cancellationToken = default) =>
        TrackBuildAsync(ct => RebuildCoreAsync(appId, executor, keepWorld, change: null, ct), cancellationToken);

    /// <summary>
    /// Gives the open Project the <c>[plugins]</c> <paramref name="plugins"/>: rebuilds <c>main</c> with them, then writes them to
    /// <c>project.icicle</c>, then puts the new build in the place of the old one. When any of it fails, the file and the App stay.
    /// </summary>
    /// <returns>The previous content.</returns>
    public async Task<JsonObject> SetPluginsAsync(JsonObject plugins, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        var (project, main) = OpenGame();
        if (project.Baked)
            throw new IcicleError(IcicleErrorCodes.BadState, "The Plugins of a packaged Game are those it was published with.", hint: "Open the Project itself.");
        var change = await ManifestChange.OfAsync(project.Root, _ => plugins, cancellationToken).ConfigureAwait(false);
        if (!JsonNode.DeepEquals(change.Previous, project.Manifest.Plugins ?? new JsonObject()))
            throw new IcicleError(IcicleErrorCodes.Conflict, $"{ProjectManifestCodec.FileName} has other [plugins] than the running App was built with.", hint: "Rebuild the App first.");
        (await ReadPluginsAsync(project, main).ConfigureAwait(false)).CheckNoneInUse(plugins);
        await TrackBuildAsync(ct => RebuildCoreAsync(main.AppId, executor: null, keepWorld: true, change, ct), cancellationToken).ConfigureAwait(false);
        return change.Previous;
    }

    private Task<ProjectPlugins> ReadPluginsAsync(OpenedProject project, Entry main) =>
        ProjectPlugins.ReadAsync(_keptBase.Engine, main.Game, project.Manifest, main.App);

    private (OpenedProject Project, Entry Main) OpenGame()
    {
        lock (_gate)
            return (RequireProjectLocked(), _table.TryGetValue("main", out var main) ? main : throw UnknownApp("main"));
    }

    private OpenedProject RequireProjectLocked()
    {
        if (_current.Opened.Project is { } project) return project;
        if (!_current.Opened.HasGame) throw NoProjectError();
        throw new IcicleError(
            IcicleErrorCodes.BadState,
            "The App was served from a Game, not a Project.",
            hint: $"Serve a Project directory, one with {ProjectManifestCodec.FileName}, to have a Project.");
    }

    /// <summary>
    /// Puts a new App in the place of <paramref name="appId"/> that begins with the Scene which that was created with, and with
    /// <paramref name="start"/>. The old one goes on until then, and stays when the new one does not start.
    /// </summary>
    public Task<HostAppInfo> StartAgainAsync(string appId, StartData start, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(start);
        return StartAgainAsync(appId, start, asks: null, cancellationToken);
    }

    /// <summary>
    /// Puts a new App, paused, in the place of <paramref name="appId"/> that has come to the past Step it shows by playing the game
    /// again from its start. The old one stays when that fails or is cancelled: see <see cref="StepHistory.ContinueAsync"/>.
    /// </summary>
    public Task<HostAppInfo> ContinueAsync(string appId, CancellationToken cancellationToken = default) =>
        TrackBuildAsync(ct => ContinueCoreAsync(appId, ct), cancellationToken);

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
    /// <param name="turnOn">Optional Plugins to turn on in its <c>project.icicle</c>, which is written once the Project has opened with them.</param>
    public async Task OpenProjectAsync(string dir, IReadOnlyList<string>? turnOn = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(dir);
        var full = Path.GetFullPath(dir);
        string? before;
        lock (_gate) before = _current.Opened.Project?.Root;
        try
        {
            var change = turnOn is null ? null : await ManifestChange.OfAsync(full, plugins =>
            {
                foreach (var id in turnOn) plugins.TryAdd(id, new JsonObject());
                return plugins;
            }, cancellationToken).ConfigureAwait(false);
            await OpenCoreAsync(full, change, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            string? nowRoot;
            lock (_gate) nowRoot = _current.Opened.Project?.Root;
            if (!string.Equals(nowRoot, before, StringComparison.Ordinal))
            {
                try
                {
                    await OpenCoreAsync(before, change: null, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    try { await OpenCoreAsync(null, change: null, CancellationToken.None).ConfigureAwait(false); }
                    catch { /* Best-effort rollback on failed open. */ }
                }
            }
            throw;
        }
    }

    /// <summary>Closes the current Project and disposes all Game Apps while keeping any Editor App alive.</summary>
    public Task CloseProjectAsync(CancellationToken cancellationToken = default) =>
        OpenCoreAsync(null, change: null, cancellationToken);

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
                var server = a.Inspection;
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

        await OpenedLaunch.DestroyLentDeviceAsync(lent).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private Task<IGpuDevice> GetSharedGpuDeviceAsync()
    {
        lock (_gate)
        {
            _gpuDeviceProvider ??= SharedGpuDevice.Create(_keptBase.Gpu ?? NativeGpuFactory.Create(_keptBase.GpuAdapter));
            var task = _gpuDeviceProvider();
            _lentDevice = task;
            return task;
        }
    }

    private void ScheduleAppFrame(string appId, App app, Action<double> callback)
    {
        var shouldSchedule = false;
        AppDriver? editor;
        lock (_gate)
        {
            // An App may still end a Step after another has taken its place, whose frame it must not take.
            if (_closed || !_table.TryGetValue(appId, out var entry) || entry.App != app) return;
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
            if (!launch.Opened.HasGame)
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
                explicitPlugin: null,
                generation: 1,
                revision: revision,
                begin: _ => new(launch, [], cloneSource is null ? request.SceneDocument : SceneCodec.SaveScene(cloneSource).Scene.ToJson(), request.ScenePath),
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
                explicitPlugin: editorPlugin,
                generation: 1,
                revision: 0,
                begin: null,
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
        ManifestChange? change,
        CancellationToken ct)
    {
        var (current, old) = GameApp(appId);
        var revision = _revisions.NextRevision();
        void CheckSame() => CheckStill(old);

        IDisposable? held = null;
        var written = false;
        LaunchState launch;
        Entry next;
        try
        {
            // What the Project Manifest says is part of the build.
            launch = current.Opened.Project is { Baked: false }
                ? new LaunchState(await current.Opened.ReopenAsync(change?.Manifest, ct).ConfigureAwait(false))
                : current;
            var extraWindows = ExtraWindows(old.App);
            CheckSame();

            var asked = old.Asked with
            {
                ExecutorMode = executor ?? old.Asked.ExecutorMode,
                Paused = old.Paused,
            };

            next = await BuildAndStartAppAsync(
                launch,
                asked,
                explicitPlugin: null,
                generation: old.Generation + 1,
                revision: revision,
                begin: newApp =>
                {
                    CheckSame();
                    // What the earlier build stepped after the snapshot would be lost.
                    if (keepWorld) held = old.Driver.Hold();
                    return new(launch, extraWindows, keepWorld ? SceneCodec.ForBuild(SceneCodec.SaveScene(old.App).Scene, newApp.Registry).ToJson() : null) { First = old.Beginning!.First };
                },
                checkBeforeCommit: CheckSame,
                ct,
                begun: change is null ? null : async () =>
                {
                    await change.WriteAsync(ct).ConfigureAwait(false);
                    written = true;
                    _revisions.Wrote(revision, change.Path);
                },
                built: () => SavedAsync(old.App, ct)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            held?.Dispose();
            if (written)
            {
                try { await change!.RevertAsync().ConfigureAwait(false); }
                catch (Exception kept)
                {
                    throw new IcicleError((ex as IcicleError)?.Code ?? IcicleErrorCodes.MethodFailed, $"{ex.Message} {ProjectManifestCodec.FileName} was not put back: {kept.Message}", innerException: ex);
                }
            }
            // The App still is what the file describes.
            if (change is not null) throw;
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
        lock (_gate)
        {
            if (ReferenceEquals(_current, current)) _current = launch;
        }
        await EndEarlierAsync(old, next).ConfigureAwait(false);
        TableChanged();
        return ToInfo(next);
    }

    private async Task<HostAppInfo> ContinueCoreAsync(string appId, CancellationToken ct)
    {
        var (_, old) = GameApp(appId);
        if (old.App.History is not { } history)
            throw new IcicleError(IcicleErrorCodes.BadState, $"The App \"{appId}\" keeps no Steps.", hint: "Create it with history.");
        if (old.Code.Changes > 0)
            throw new IcicleError(IcicleErrorCodes.BadState, "The code of the game has changed since it began, so it would not come to the same Step.");

        // That of its start: the Project may have been opened anew for another App since.
        var launch = old.Beginning!.Launch;
        var player = new PlayerSide(open: false);
        var windows = new OnDemandTargets();
        var next = await history.ContinueAsync(
            (playAgain, left) => BuildAndStartAppAsync(
                launch,
                old.Asked with { Paused = true },
                explicitPlugin: null,
                generation: old.Generation + 1,
                revision: launch.CurrentRevision,
                begin: _ => old.Beginning with { ExtraWindows = ExtraWindows(old.App) },
                checkBeforeCommit: () =>
                {
                    left.ThrowIfCancellationRequested();
                    CheckStill(old);
                },
                left,
                new(player, windows, playAgain)),
            ct).ConfigureAwait(false);

        await EndEarlierAsync(old, next).ConfigureAwait(false);
        lock (_tickGate) WindowTextures.Replace(appId, windows);
        TableChanged();
        // Those who route input have heard of the new App by now.
        lock (_tickGate) player.Open();
        return ToInfo(next);
    }

    /// <param name="asks">The App whose game asks for it; null for somebody outside.</param>
    private async Task<HostAppInfo> StartAgainAsync(string appId, StartData start, App? asks, CancellationToken cancellationToken)
    {
        Entry old;
        // Before another thread takes over, so that the first who asks gets it.
        lock (_gate)
        {
            (_, old) = GameApp(appId);
            // A game asks in every Step until it is over, and each time would build an App.
            if (old.StartsAgain || (asks is not null && asks != old.App))
                throw new IcicleError(IcicleErrorCodes.BadState, "This App has ended, or starts again already.");
            old.StartsAgain = true;
        }
        return await TrackBuildAsync(ct => StartAgainCoreAsync(old, start, ct), cancellationToken).ConfigureAwait(false);
    }

    private async Task<HostAppInfo> StartAgainCoreAsync(Entry old, StartData start, CancellationToken ct)
    {
        var launch = old.Beginning!.Launch;
        var revision = _revisions.NextRevision();
        App? started = null;
        Entry next;
        try
        {
            next = await BuildAndStartAppAsync(
                launch,
                old.Asked with { Paused = !old.App.AwaitsPicture && old.Paused, Start = start },
                explicitPlugin: null,
                generation: old.Generation + 1,
                revision: revision,
                begin: app =>
                {
                    started = app;
                    return old.Beginning.First with { Launch = launch, ExtraWindows = ExtraWindows(old.App) };
                },
                checkBeforeCommit: () => CheckStill(old),
                ct,
                begun: () => _options.OnStartedAgain?.Invoke(old.AppId, started!) ?? Task.CompletedTask,
                built: () => SavedAsync(old.App, ct)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nobody may wait for the answer: the game asks in the middle of a Step.
            old.App.Log.Write(LogLevel.Error, "host", $"The game did not start again: {ex.Message}");
            throw;
        }
        finally
        {
            lock (_gate) old.StartsAgain = false;
        }
        launch.CurrentRevision = revision;
        await EndEarlierAsync(old, next).ConfigureAwait(false);
        TableChanged();
        return ToInfo(next);
    }

    /// <summary>What <paramref name="app"/> saved last may still be on its way to the disk, and the next App reads it.</summary>
    private static Task SavedAsync(App app, CancellationToken ct) =>
        app.World.FindObjectResource<HostStorage>(StoragePlugin.Resource)?.WrittenAsync().WaitAsync(ct) ?? Task.CompletedTask;

    private (LaunchState Launch, Entry Entry) GameApp(string appId)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        lock (_gate)
        {
            if (!_table.TryGetValue(appId, out var entry)) throw UnknownApp(appId);
            if (entry.IsEditor)
            {
                throw new IcicleError(
                    IcicleErrorCodes.BadState,
                    "The Editor App is not built from the Game.",
                    hint: "Name a Game App, such as main.");
            }
            return (_current, entry);
        }
    }

    private void CheckStill(Entry entry)
    {
        lock (_gate)
        {
            if (!_table.TryGetValue(entry.AppId, out var now) || !ReferenceEquals(now, entry))
                throw new IcicleError(IcicleErrorCodes.MethodFailed, $"The App \"{entry.AppId}\" changed meanwhile.");
        }
    }

    /// <summary>Disposes the App whose place <paramref name="next"/> has taken.</summary>
    private async Task EndEarlierAsync(Entry old, Entry next)
    {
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
    }

    /// <summary>An App that plays again out of sight before it takes its place, with the player's things and Window Textures it gets for later.</summary>
    private sealed record OutOfSight(PlayerSide Player, OnDemandTargets Windows, Func<App, Task> PlayAgain);

    private async Task<Entry> BuildAndStartAppAsync(
        LaunchState launch,
        CreateAppRequest request,
        IPlugin? explicitPlugin,
        int generation,
        int revision,
        Func<App, Beginning>? begin,
        Action checkBeforeCommit,
        CancellationToken ct,
        OutOfSight? hidden = null,
        Func<Task>? begun = null,
        Func<Task>? built = null)
    {
        var isEditor = explicitPlugin is not null;
        LoadedGameRevision? loadedRev = null;
        App? app = null;
        IPlugin game;
        AppDriver? driver = null;
        var committed = false;
        try
        {
            var lent = _options.Lend?.Invoke(request.AppId) ?? new LentHostOptions();
            var player = hidden?.Player ?? new PlayerSide(open: true);
            Beginning? beginning = null;
            (app, game, loadedRev) = await launch.Opened.StartAppAsync(new AppStart
            {
                GpuDevice = GetSharedGpuDeviceAsync,
                Editor = explicitPlugin,
                Mode = request.Mode,
                ExecutorMode = request.ExecutorMode,
                Revision = revision,
                Revisions = _revisions,
                AssignIds = !_options.ReadOnly,
                WatchAssets = _options.WatchCode,
                Lent = player.Of(lent) with { PresentationTargets = lent.PresentationTargets ?? hidden?.Windows ?? WindowTextures.PresentationTargets(request.AppId) },
                Built = built,
                Start = request.Start,
                StartAgain = isEditor ? null : start =>
                {
                    ArgumentNullException.ThrowIfNull(start);
                    return StartAgainAsync(request.AppId, start, app, CancellationToken.None);
                },
                Adopt = async started =>
                {
                    if (_options.OnStarting is { } onStarting) await onStarting(request.AppId, started).ConfigureAwait(false);
                    beginning = begin?.Invoke(started);
                    if (beginning is not null) await beginning.LoadAsync(started, ct).ConfigureAwait(false);
                    if (begun is not null) await begun().ConfigureAwait(false);
                    if (request.History)
                    {
                        var history = started.KeepHistory();
                        player.Saved = key => history.Missed("save", key);
                    }
                    if (hidden is not null) await hidden.PlayAgain(started).ConfigureAwait(false);
                },
            }, ct).ConfigureAwait(false);
            // The App keeps what is captured above. These know the App before, which knows the one before it, and so on.
            (begin, begun, hidden) = (null, null, null);

            var startPaused = request.Paused ?? false;
            string? firstStepFailed = null;
            // While paused an App only draws again what it has, so an Edit App takes its first Step here. That Step has dt 0.
            if (startPaused && app.Mode == AppMode.Edit)
            {
                try
                {
                    lock (_tickGate) app.Step(0);
                }
                catch (Exception ex)
                {
                    // The Project opens all the same, as it does when a running App fails: where else would its author repair it.
                    firstStepFailed = $"The first Step failed: {ex.Message}";
                    app.Log.Write(LogLevel.Error, "host", firstStepFailed);
                }
            }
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
                    ScheduleAppFrame(request.AppId, app, cb);
                },
                new DriveOptions(
                    Paused: startPaused,
                    FixedDt: _options.FixedDt,
                    OnDemand: isEditor || app.Mode == AppMode.Edit,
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
                isEditor ? explicitPlugin!.Name : launch.Opened.GameLabel,
                generation,
                code,
                game,
                loadedRev,
                driver,
                startPaused,
                beginning)
            {
                LastError = firstStepFailed,
            };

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
            // Before its first Step: who routes input drops with the App before also what the new one asks for, a locked pointer say.
            _options.OnAppsChanged?.Invoke();
            if (pendingToSchedule is not null)
                ScheduleAppFrame(request.AppId, app, pendingToSchedule);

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

    private async Task OpenCoreAsync(string? dir, ManifestChange? change, CancellationToken ct)
    {
        var nextInputs = dir is null ? _keptBase : _keptBase with { GamePath = dir };
        var next = new LaunchState(await OpenedLaunch.OpenAsync(nextInputs, ct, change?.Manifest).ConfigureAwait(false));
        if (dir is not null && next.Opened.Project is null)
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
                ScenePath = next.Opened.StartScenePath,
                Paused = _options.Paused,
            }, ct).ConfigureAwait(false);
            if (change is not null)
            {
                await change.WriteAsync(ct).ConfigureAwait(false);
                _revisions.Wrote(next.CurrentRevision, change.Path);
            }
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
            lock (_gate) return RequireProjectLocked();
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
                await OpenProjectAsync(p.String("path")).ConfigureAwait(false);
                return await ProjectInfoJsonAsync(RequireProject()).ConfigureAwait(false);
            },
            CloseProject = async _ =>
            {
                await CloseProjectAsync().ConfigureAwait(false);
                return null;
            },
            CreateApp = async p =>
            {
                var scene = p.StringOrNull("scene");
                if (scene is not null)
                {
                    LaunchState launch;
                    lock (_gate) launch = _current;
                    if (!launch.Opened.SceneExists(scene))
                        throw IcicleError.UnknownName("Scene", scene, [], "scene");
                }

                var request = new CreateAppRequest
                {
                    AppId = p.String("appId"),
                    Mode = ModeOf(p),
                    ScenePath = scene,
                    SceneFrom = p.StringOrNull("sceneFrom"),
                    Paused = p.BoolOrNull("paused"),
                    History = p.Bool("history"),
                    ExecutorMode = ExecutorOf(p),
                };
                if (p.ObjectOrNull("together") is not { } together) return (await CreateAsync(request).ConfigureAwait(false)).ToJson();
                string[] all = [request.AppId, .. together.Strings("appIds")];
                var game = new PlayTogether(all.Length, _keptBase.Start ?? new StartData(_keptBase.Seed ?? 0), together.Number("delay"), together.Number("jitter"), together.Number("loss"));
                return (await CreateTogetherAsync(all, request, game).ConfigureAwait(false))[0].ToJson();
            },
            DisposeApp = async p =>
            {
                await DisposeAppAsync(p.String("appId")).ConfigureAwait(false);
                return null;
            },
            ContinueApp = async p => (await ContinueAsync(p.String("appId")).ConfigureAwait(false)).ToJson(),
            RebuildApp = async p =>
            {
                var rebuilt = await RebuildAsync(p.String("appId"), ExecutorOf(p), p.Bool("keepWorld")).ConfigureAwait(false);
                return rebuilt.ToJson();
            },
            Plugins = async _ =>
            {
                var (project, main) = OpenGame();
                return (await ReadPluginsAsync(project, main).ConfigureAwait(false)).ToJson();
            },
            SetPlugins = async p =>
            {
                try { return new JsonObject { ["previous"] = await SetPluginsAsync((JsonObject)p.Json("plugins")!).ConfigureAwait(false) }; }
                catch (AppBuildError error) { throw new IcicleError(IcicleErrorCodes.BadState, error.Message, innerException: error); }
            },
            Window = nw?.Window,
            WindowControl = nw?.WindowControl,
            SetInputFocus = nw?.SetInputFocus,
            ImportFiles = async p =>
            {
                var proj = RequireProject();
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
                    p.Strings("paths"),
                    p.String("folder"),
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
                    var rel = p.String("path");
                    var isThemes = p.String("root") == "themes";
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
                    var rel = p.String("path");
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
                    var picked = await sys.PickFilesAsync(p.Bool("folder"), p.Bool("multiple")).ConfigureAwait(false);
                    return new JsonObject { ["paths"] = JsonUtil.StringArray(picked) };
                },
        });
    }

    internal static AppMode ModeOf(JsonFields p) => p.String("mode") switch
    {
        "edit" => AppMode.Edit,
        "play" => AppMode.Play,
        _ => throw p.Invalid("mode", "must be edit or play"),
    };

    internal static ExecutorMode? ExecutorOf(JsonFields p) => p.StringOrNull("executor") switch
    {
        null => null,
        "auto" => ExecutorMode.Auto,
        "single" => ExecutorMode.Single,
        "parallel" => ExecutorMode.Parallel,
        _ => throw p.Invalid("executor", "must be auto, single or parallel"),
    };

    /// <summary>The Windows clients added to an App. Each keeps its size, which is its Window Texture's.</summary>
    private static string[] ExtraWindows(App app)
    {
        string[] ids = [];
        app.BetweenSteps(() => ids =
            [.. (app.World.FindObjectResource<RenderViews>(RenderViews.Resource)?.Windows.Keys ?? []).Where(static id => id != "main")]);
        return ids;
    }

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
