using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;

namespace Icicle.Host.Native;

/// <summary>Owns a headless <see cref="Core.App"/>, its optional Roslyn revision, its <see cref="OpenedLaunch"/>, and the <see cref="IGpuDevice"/> it borrowed.</summary>
public sealed class HeadlessApp : IAsyncDisposable
{
    private readonly OpenedLaunch _launch;
    private readonly Func<Task<IGpuDevice>?> _takeLentDevice;
    private int _disposed;

    internal HeadlessApp(
        App app,
        LoadedGameRevision? revision,
        OpenedLaunch launch,
        Func<Task<IGpuDevice>?> takeLentDevice)
    {
        App = app;
        Revision = revision;
        Root = launch.Root;
        _launch = launch;
        _takeLentDevice = takeLentDevice;
    }

    public App App { get; }
    public LoadedGameRevision? Revision { get; }
    /// <summary>The launch Root; <see langword="null"/> for a Game Plugin launched without one.</summary>
    public string? Root { get; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Exception? appError = null;
        try
        {
            await App.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            appError = ex;
        }
        finally
        {
            Revision?.Unload();
            _launch.Dispose();
            await OpenedLaunch.DestroyLentDeviceAsync(_takeLentDevice()).ConfigureAwait(false);
        }

        if (appError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(appError).Throw();
    }
}

/// <summary>What an App Host adds to one App it starts from an <see cref="OpenedLaunch"/>.</summary>
internal sealed record AppStart
{
    /// <summary>The GPU device the App's Native Host lends to its Plugins.</summary>
    public required Func<Task<IGpuDevice>> GpuDevice { get; init; }

    /// <summary>Starts a bare Editor App from this Plugin instead of the Game: Play mode, Single executor, no assets, extra Plugins, Without, Configure or workers.</summary>
    public IPlugin? Editor { get; init; }

    public AppMode? Mode { get; init; }

    public ExecutorMode? ExecutorMode { get; init; }

    /// <summary>The code revision a Game built from source, or from <see cref="AppLaunchInputs.GameFactory"/>, gets.</summary>
    public int Revision { get; init; } = 1;

    public CodeRevisionTracker? Revisions { get; init; }

    /// <summary>Lets an Edit-mode Game App on loose assets assign Asset Ids.</summary>
    public bool AssignIds { get; init; }

    /// <summary>Whether a Game App on loose assets takes up what other programs change in them.</summary>
    public bool WatchAssets { get; init; }

    public LentHostOptions? Lent { get; init; }

    /// <summary>What the App begins with; left out, what the launch says.</summary>
    public StartData? Start { get; init; }

    /// <summary>Has the Host build the App afresh; left out, it runs once.</summary>
    public Func<StartData, Task>? StartAgain { get; init; }

    /// <summary>Runs once the App is built, before it starts and reads what the player has saved.</summary>
    public Func<Task>? Built { get; init; }

    /// <summary>Runs once the App has started; a failure aborts the start.</summary>
    public Func<App, Task>? Adopt { get; init; }

    /// <summary>Leaves the App built but not started, so no Plugin touches a GPU.</summary>
    public bool BuildOnly { get; init; }
}

/// <summary>
/// The Native launch module. Opens one <see cref="AppLaunchInputs"/> request (a Project on loose assets or its Content Packs,
/// a standalone <c>.cs</c> Game module, or a Game Plugin) and starts Apps from it with the standard Plugin roots
/// (Inspection, Storage, assets, Game, extras), the executor default, the request's Configure and Seed, and its host wrapper.
/// It owns the Project's Content Pack set.
/// </summary>
public sealed class OpenedLaunch : IDisposable
{
    private readonly AppLaunchInputs _request;
    private readonly ContentPackSet? _packSet;
    private readonly IReadOnlyList<AssetMount>? _mounts;
    private readonly GameSource? _source;

    private OpenedLaunch(
        AppLaunchInputs request,
        OpenedProject? project,
        ContentPackSet? packSet,
        string? root,
        bool baked,
        IReadOnlyList<AssetMount>? mounts,
        string? startScenePath,
        GameSource? source,
        string gameLabel)
    {
        _request = request;
        Project = project;
        _packSet = packSet;
        Root = root;
        Baked = baked;
        _mounts = mounts;
        StartScenePath = startScenePath;
        _source = source;
        GameLabel = gameLabel;
    }

    internal OpenedProject? Project { get; }
    internal string? Root { get; }
    internal bool Baked { get; }
    internal string? StartScenePath { get; }
    internal string GameLabel { get; }
    internal JsonObject? SceneDocument => _request.SceneDocument;
    internal EnginePlugins Engine => _request.Engine;

    internal bool HasGame =>
        !string.IsNullOrEmpty(_request.GamePath) || _request.GamePlugin is not null || _request.GameFactory is not null;

    private bool ContentExcluded =>
        _request.Without is { Count: > 0 } without && without.Contains(ContentDirectoryPlugin.PluginName, StringComparer.Ordinal);

    /// <summary>True when a Project's Content Packs, if it has any, are mounted in place of its loose assets.</summary>
    internal static bool TakesPacks(AppLaunchInputs request) => request.Baked ?? request.AssetsDir is null;

    /// <summary>The executor of an App that names none: the request's, else Parallel for more than one worker thread, else Single.</summary>
    internal static ExecutorMode ExecutorModeOf(AppLaunchInputs request) =>
        request.ExecutorMode ?? WorkerThreads.ModeFor(request.Threads) ?? ExecutorMode.Single;

    /// <summary>Opens <paramref name="request"/> and starts one App from it, with its start Scene and a GPU device of its own; the handle releases all of them.</summary>
    public static Task<HeadlessApp> StartAsync(AppLaunchInputs request, CancellationToken cancellationToken = default) =>
        StartAsync(request, lent: null, cancellationToken);

    internal static Task<HeadlessApp> StartAsync(AppLaunchInputs request, LentHostOptions? lent, CancellationToken cancellationToken) =>
        OpenAppAsync(request, buildOnly: false, lent, cancellationToken);

    /// <summary>Opens <paramref name="request"/> and builds the App <see cref="StartAsync"/> would start: the same Plugins and Registry, but no start, no Scene and no GPU.</summary>
    public static Task<HeadlessApp> BuildAsync(AppLaunchInputs request, CancellationToken cancellationToken = default) =>
        OpenAppAsync(request, buildOnly: true, lent: null, cancellationToken);

    private static async Task<HeadlessApp> OpenAppAsync(AppLaunchInputs request, bool buildOnly, LentHostOptions? lent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var gpuGate = new Lock();
        Func<Task<IGpuDevice>>? gpuProvider = null;
        Task<IGpuDevice>? lentDevice = null;

        Task<IGpuDevice>? TakeLentDevice()
        {
            lock (gpuGate)
            {
                var task = lentDevice;
                lentDevice = null;
                return task;
            }
        }

        Task<IGpuDevice> GetGpuDeviceAsync()
        {
            lock (gpuGate)
            {
                gpuProvider ??= SharedGpuDevice.Create(request.Gpu ?? NativeGpuFactory.Create(request.GpuAdapter));
                var task = gpuProvider();
                lentDevice = task;
                return task;
            }
        }

        OpenedLaunch? launch = null;
        try
        {
            launch = await OpenAsync(request, cancellationToken).ConfigureAwait(false);
            var opened = launch;
            var (app, _, revision) = await launch.StartAppAsync(new AppStart
            {
                GpuDevice = GetGpuDeviceAsync,
                BuildOnly = buildOnly,
                Lent = lent,
                Adopt = started => opened.LoadStartSceneAsync(started, request.ScenePath, cancellationToken),
            }, cancellationToken).ConfigureAwait(false);
            var handle = new HeadlessApp(app, revision, launch, TakeLentDevice);
            launch = null;
            return handle;
        }
        catch
        {
            try { launch?.Dispose(); }
            catch { /* Best-effort abort cleanup. */ }
            await DestroyLentDeviceAsync(TakeLentDevice()).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The launch of the same request with the Project Manifest as its file is now, or with <paramref name="manifest"/> in its place.</summary>
    internal Task<OpenedLaunch> ReopenAsync(ProjectManifest? manifest, CancellationToken ct) => OpenAsync(_request, ct, manifest);

    /// <summary>Resolves the Game source, Content Packs, mounts, root and start Scene of <paramref name="request"/>, and checks its worker count.</summary>
    /// <param name="manifest">What to go by instead of the Project Manifest in the Project's directory.</param>
    internal static async Task<OpenedLaunch> OpenAsync(AppLaunchInputs request, CancellationToken ct, ProjectManifest? manifest = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Threads is { } threads && WorkerThreads.Refusal(threads) is { } why)
            throw new IcicleError(IcicleErrorCodes.InvalidInput, $"--threads {why}.");

        if (string.IsNullOrEmpty(request.GamePath))
        {
            // A Game Plugin's Scene is an Asset Path when baked, else a file from the Root.
            var baked = request.Baked == true;
            var scene = request.ScenePath is null || baked
                ? request.ScenePath
                : SceneFile(request.Root, request.ScenePath);
            return new OpenedLaunch(
                request, null, null, request.Root, baked, request.Mounts, scene,
                source: null, request.GamePlugin?.Name ?? "game");
        }

        var opened = await GameLoader.OpenProjectWithPacksAsync(
            request.GamePath, baked: TakesPacks(request), ct).ConfigureAwait(false);
        if (opened is not { Project: var project, PackSet: var packSet })
        {
            var file = Path.GetFullPath(request.GamePath);
            var root = request.Root ?? Path.GetDirectoryName(file);
            return new OpenedLaunch(
                request, null, null, root, baked: false, request.Mounts,
                request.ScenePath is null ? null : SceneFile(root, request.ScenePath),
                GameSource.OfFile(file), Path.GetFileName(file));
        }

        if (manifest is not null) project = project.With(manifest);
        try
        {
            if (request.Baked == true && !project.Baked)
            {
                throw new IcicleError(
                    IcicleErrorCodes.InvalidInput,
                    $"Project \"{project.Root}\" has no packaged content (no *{ContentPack.FileExtension} files in {AssetManifest.ContentDirName}/).",
                    hint: "Run `icicle bake` first or omit --baked.");
            }

            var mounts = request.Mounts ?? (project.Baked
                ? AssetMounts.ContentMounts(project.Root, project.Manifest)
                : AssetMounts.ProjectMounts(project.Root, project.Manifest, request.AssetsDir is null ? null : Path.GetFullPath(request.AssetsDir)));
            var gameRel = request.GamePlugin is null && request.GameFactory is null
                ? await project.GetGamePathAsync().ConfigureAwait(false)
                : null;
            var startRel = request.ScenePath ?? await project.GetStartScenePathAsync().ConfigureAwait(false);
            var startScene = startRel is null
                ? null
                : (project.Baked ? startRel : GameLoader.SceneFileOf(project, startRel));

            return new OpenedLaunch(
                request,
                project,
                packSet,
                request.Root ?? project.Root,
                project.Baked,
                mounts,
                startScene,
                gameRel is null ? null : GameSource.Of(project, gameRel),
                request.GamePlugin?.Name ?? gameRel ?? project.Manifest.Game);
        }
        catch
        {
            packSet?.Dispose();
            throw;
        }
    }

    /// <summary>Builds and starts one App; an App that fails to start is disposed and its code revision unloaded.</summary>
    internal async Task<(App App, IPlugin Game, LoadedGameRevision? Revision)> StartAppAsync(AppStart start, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(start);
        LoadedGameRevision? revision = null;
        App? app = null;
        try
        {
            var game = start.Editor is null;
            IPlugin plugin;
            if (start.Editor is not null)
            {
                plugin = start.Editor;
            }
            else if (_request.GameFactory is not null)
            {
                plugin = _request.GameFactory(start.Revision);
            }
            else if (_request.GamePlugin is not null)
            {
                plugin = _request.GamePlugin;
            }
            else if (_source is not null)
            {
                if (Project is null && !File.Exists(_source.EntryScript))
                {
                    throw new IcicleError(
                        IcicleErrorCodes.InvalidInput,
                        $"Cannot load the Game \"{_request.GamePath}\": path does not exist.");
                }
                revision = GameLoader.LoadFromSource(_source, start.Revision, start.Revisions);
                plugin = revision.Plugin;
            }
            else
            {
                throw new IcicleError(IcicleErrorCodes.InvalidInput, "Name the Game plugin, source file, or Project directory to run.");
            }

            var mode = game ? start.Mode ?? _request.Mode : AppMode.Play;
            var lent = start.Lent;
            var host = new NativeHost(new NativeHostOptions
            {
                Name = lent?.Name ?? "native",
                Root = Root,
                Files = game ? HostFiles() : null,
                AssignIds = start.AssignIds && game && !Baked && mode == AppMode.Edit,
                Input = lent?.Input,
                Audio = lent?.Audio,
                Storage = Project is { } project && lent?.ProjectStorage is { } projectStorage
                    ? projectStorage(project.Manifest.StorageId)
                    : lent?.Storage,
                FontFallback = lent?.FontFallback,
                Upscaler = lent?.Upscaler,
                GpuDevice = start.GpuDevice,
                GpuBackend = lent?.GpuBackend ?? "vulkan",
                PresentationTargets = lent?.PresentationTargets,
                Launch = game ? this : null,
                StartAgain = start.StartAgain,
            });

            List<PluginRef> plugins = [StoragePlugin.Instance];
            if (_request.Inspection is { } inspection) plugins.Insert(0, inspection);
            if (game && AssetPlugin(start.WatchAssets) is { } assets)
                plugins.Add(assets);
            var chosen = game
                ? _request.Engine.Choose(plugin, Project?.Manifest, plugins)
                : new ChosenPlugins([.. plugins, PluginRef.From(plugin)], new Dictionary<string, JsonObject>());

            app = App.Create(new AppOptions(
                chosen.Plugins,
                Host: _request.WrapHost?.Invoke(host) ?? host,
                ExecutorMode: game ? start.ExecutorMode ?? ExecutorModeOf(_request) : ExecutorMode.Single,
                Workers: game ? _request.Threads : null,
                Without: game ? _request.Without : null,
                Configure: MergeConfigure(chosen.Options, game ? _request.Configure : null, _request.Seed),
                Mode: mode,
                EcsPreference: game && _request.EcsPreference,
                OffPluginsOf: chosen.OffPluginsOf,
                Echo: _request.Engine.Published ? EngineLog.ToConsole : null,
                Start: game ? start.Start ?? _request.Start : null));
            revision?.LogWarnings(app);
            if (start.BuildOnly)
                return (app, plugin, revision);
            if (start.Built is not null) await start.Built().ConfigureAwait(false);
            await app.StartAsync(ct).ConfigureAwait(false);
            if (start.Adopt is not null)
                await start.Adopt(app).ConfigureAwait(false);
            return (app, plugin, revision);
        }
        catch
        {
            if (app is not null)
            {
                try { await app.DisposeAsync().ConfigureAwait(false); }
                catch { /* Keep the start error; the rest is released below. */ }
            }
            try { revision?.Unload(); }
            catch { /* Best-effort abort cleanup. */ }
            throw;
        }
    }

    /// <summary>What <see cref="IHost.Build"/> says. Without packs it reads all files of the Game.</summary>
    internal string? GameBuild() =>
        _packSet?.Index.GameBuild ?? (string.IsNullOrEmpty(_request.GamePath) ? null : GameplayRecordingFile.BuildOf(_request));

    // A rooted path names the packed Scene by its place under the base root; with no base root it stays, and is no Asset Path.
    private static string PackedScenePath(string? baseRoot, string scenePath) =>
        baseRoot is not null && Path.IsPathRooted(scenePath) ? Path.GetRelativePath(baseRoot, scenePath).Replace('\\', '/') : scenePath;

    /// <summary>A Scene file from <paramref name="root"/>; with no root only a fully qualified path names one.</summary>
    private static string SceneFile(string? root, string scenePath)
    {
        if (root is not null)
            return Path.GetFullPath(scenePath, root);
        if (Path.IsPathFullyQualified(scenePath))
            return Path.GetFullPath(scenePath);
        throw new IcicleError(
            IcicleErrorCodes.InvalidInput,
            $"The Scene \"{scenePath}\" is relative, and the launch has no Root to resolve it from.",
            hint: "Launch a Project or a Game module, give the launch a Root, or pass a full Scene path.");
    }

    internal bool SceneExists(string scenePath)
    {
        var baseRoot = SceneBaseRoot;
        if (Baked && _packSet is not null)
        {
            return AssetPath.TryNormalize(PackedScenePath(baseRoot, scenePath), out var norm) && _packSet.Index.ContainsAsset(norm);
        }
        return File.Exists(SceneFile(baseRoot, scenePath));
    }

    /// <summary>Reads a Scene from the packs or the loose files and replaces <paramref name="app"/>'s World with it.</summary>
    internal async Task LoadSceneAsync(App app, string scenePath, string displayName, CancellationToken ct)
    {
        var baseRoot = SceneBaseRoot;
        JsonObject raw;
        if (Baked)
        {
            var norm = AssetPath.Normalize(PackedScenePath(baseRoot, scenePath));
            raw = await ProjectManifestCodec.ReadSceneRawAsync(
                norm,
                async () => Encoding.UTF8.GetString(await app.Assets.ReadFileAsync(norm, ct).ConfigureAwait(false))).ConfigureAwait(false);
        }
        else
        {
            var full = SceneFile(baseRoot, scenePath);
            raw = await ProjectManifestCodec.ReadSceneRawAsync(
                displayName,
                async () =>
                {
                    try { return await File.ReadAllTextAsync(full, Encoding.UTF8, ct).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        throw new NotFoundError($"No scene \"{displayName}\".", ex);
                    }
                }).ConfigureAwait(false);
        }
        try
        {
            SceneCodec.LoadScene(app.World, raw, SceneLoadMode.Replace);
        }
        catch (SceneError ex)
        {
            throw ex.InScene(baseRoot is null ? displayName : PackedScenePath(baseRoot, displayName));
        }
    }

    public void Dispose() => _packSet?.Dispose();

    internal static async Task DestroyLentDeviceAsync(Task<IGpuDevice>? lent)
    {
        if (lent is null)
            return;
        try
        {
            var dev = await lent.ConfigureAwait(false);
            dev.Dispose();
        }
        catch
        {
            // Ignore device loss or init failure on shutdown.
        }
    }

    private string? SceneBaseRoot => Project?.Root ?? Root;

    /// <summary>Loads the request's Scene document, else its start Scene, into a started App.</summary>
    internal Task LoadStartSceneAsync(App app, string? askedPath, CancellationToken ct)
    {
        if (_request.SceneDocument is not null)
        {
            SceneCodec.LoadScene(app.World, _request.SceneDocument, SceneLoadMode.Replace);
            return Task.CompletedTask;
        }
        return StartScenePath is null
            ? Task.CompletedTask
            : LoadSceneAsync(app, StartScenePath, askedPath ?? StartScenePath, ct);
    }

    private IHostFiles? HostFiles() =>
        _request.Files ?? (Baked && _packSet is not null && _mounts is { Count: > 0 } && !ContentExcluded
            ? _packSet.CreateHostFiles()
            : null);

    private PluginRef? AssetPlugin(bool watch)
    {
        if (_mounts is not { Count: > 0 })
            return null;
        if (!Baked)
            return AssetDirectoryPlugin.Create(_mounts, watch);
        if (ContentExcluded)
            return new PluginDefinition(ContentDirectoryPlugin.PluginName);
        return _packSet is not null
            ? ContentDirectoryPlugin.Create(_packSet, _mounts, ownsPackSet: false)
            : ContentDirectoryPlugin.Create(_mounts);
    }

    /// <summary>The options of the launch over those of the Project Manifest, key by key.</summary>
    private static Dictionary<string, JsonObject> MergeConfigure(IReadOnlyDictionary<string, JsonObject> manifest, IReadOnlyDictionary<string, JsonObject>? configure, uint? seed)
    {
        var merged = new Dictionary<string, JsonObject>(manifest, StringComparer.Ordinal);
        foreach (var (key, value) in configure ?? new Dictionary<string, JsonObject>())
            merged[key] = JsonUtil.ShallowMerge(merged.GetValueOrDefault(key), value);
        if (seed is { } asked)
            merged["icicle.app"] = JsonUtil.ShallowMerge(merged.GetValueOrDefault("icicle.app"), new JsonObject { ["seed"] = asked });
        return merged;
    }
}
