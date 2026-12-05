using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor;
using Icicle.Gpu;
using Icicle.Host.Desktop;
using Icicle.Host.Native;
using Icicle.IO;
using Icicle.Render.Extract;
using Icicle.UI;
using Icicle.UI.Tokens;
using EditorOpenedProject = Icicle.Editor.OpenedProject;

namespace Icicle.Cli;

/// <summary>
/// Default <see cref="IEditorCommandRunner"/> wired into <see cref="CliApp"/> for
/// <c>icicle editor</c> (native GLFW window or headless <c>--serve</c>) and <c>icicle editor-shot</c>,
/// bridging cross-app offscreen <see cref="UiRuntime.WindowTextures"/> across hosted Apps.
/// </summary>
public sealed class DefaultEditorCommandRunner : IEditorCommandRunner
{
    private const int DefaultServeWidth = 1600;
    private const int DefaultServeHeight = 900;

    private readonly CliAppOptions _options;

    /// <summary>Shared default runner using standard CLI options.</summary>
    public static DefaultEditorCommandRunner Instance { get; } = new();

    public DefaultEditorCommandRunner(CliAppOptions? options = null)
    {
        _options = options ?? new CliAppOptions();
    }

    internal static IEditorCommandRunner ForOptions(CliAppOptions opts)
    {
        if (opts.EditorRunner is not null)
            return opts.EditorRunner;
        if (opts.TemplateRoots is null &&
            opts.OfferedTemplates is null &&
            opts.ConfigDir is null &&
            opts.RepoRoot is null &&
            opts.NativeBuildDir is null &&
            opts.ProcessRunner is null &&
            opts.HttpClient is null &&
            opts.DesktopAddon is null &&
            opts.Gpu is null &&
            opts.RuntimePlugins is null &&
            opts.OfflineAssetPlugins is null &&
            opts.WrapHost is null)
        {
            return Instance;
        }
        return new DefaultEditorCommandRunner(opts);
    }

    public async Task<int> RunEditorAsync(
        EditorLaunch launch,
        CliIo io,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(io);

        var target = ResolveTarget(launch.App.GamePath);
        var configDir = string.IsNullOrEmpty(_options.ConfigDir)
            ? UserConfigPaths.UserConfigDir()
            : _options.ConfigDir;
        var roots = _options.TemplateRoots ?? CliProjectSession.DefaultTemplateRoots(_options.RepoRoot);
        var templates = target.UseSession
            ? CliProjectSession.StartTemplates(roots, _options.OfferedTemplates)
            : Array.Empty<string>();
        var allowReveal = launch.Window is not null;
        var systemFiles = SystemFiles.Create();

        Density? density = launch.Studio.Density switch
        {
            "compact" => Density.Compact,
            "default" => Density.Default,
            _ => null,
        };
        var startScene = launch.App.ScenePath is { } scene && target.Files is { } f
            ? Path.GetFullPath(scene, f.Path)
            : null;

        IPlugin BuildEditorPlugin(NativeAppHost host) => CreateBridgedEditorPlugin(
            host,
            new EditorPluginOptions(
                Connect: WrapConnect(host),
                Preferences: CliProjectSession.CreatePreferenceStore(configDir, allowWatch: true),
                Theme: launch.Studio.Theme,
                Density: density,
                UiScale: launch.Studio.UiScale,
                Locale: launch.Studio.Locale,
                SystemLanguages: UserConfigPaths.SystemLanguages(),
                Layout: target.Files?.Layout,
                Project: target.Files?.Path,
                Scene: startScene,
                Recovery: target.Files?.Recovery,
                Hierarchy: target.Files?.Hierarchy,
                Projects: target.UseSession
                    ? new CliProjectSession(host, roots, templates, allowReveal: allowReveal, systemFiles: systemFiles, cliOptions: _options)
                    : null,
                NotAProject: target.NotAProject,
                VfxGraph: target.Files?.VfxGraph,
                Assets: target.Files?.Assets,
                ThumbnailTexture: reference => ResolveThumbnailTexture(host, PanelCatalog.EditedApp, reference)));

        var initialW = launch.Window?.Width ?? DefaultServeWidth;
        var initialH = launch.Window?.Height ?? DefaultServeHeight;
        var baseWrap = _options.WrapHost ?? NativeRenderHostAdapter.Wrap;
        var appLaunch = launch.App with
        {
            GamePath = target.GamePath,
            ExtraPlugins = _options.RuntimePlugins ?? CliEnginePlugins.Default,
            WrapHost = CreateSizingHostWrapper(baseWrap, initialW, initialH),
            Gpu = _options.Gpu,
        };

        if (launch.Window is null)
        {
            HttpServing? httpServer = null;
            var frameQueue = Channel.CreateBounded<Action<double>>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            });
            await using var appHost = await NativeAppHost.CreateAsync(new NativeAppHostOptions
            {
                Launch = appLaunch,
                Editor = BuildEditorPlugin,
                ReadOnly = launch.ReadOnly,
                Paused = true,
                RequestFrame = cb => frameQueue.Writer.TryWrite(cb),
                SystemFiles = systemFiles,
                UserThemesDir = UserConfigPaths.UserThemesDir(configDir),
                OnAppsChanged = () => httpServer?.AppsChanged(),
            }, cancellationToken).ConfigureAwait(false);

            try
            {
                // Step main once, then drain the single channel-queued initial Editor frame before exposing RPCs.
                if (appHost.Apps().Any(static a => string.Equals(a.AppId, PanelCatalog.EditedApp, StringComparison.Ordinal)))
                {
                    var mainClient = new ProtocolClient(appHost.Connect(PanelCatalog.EditedApp));
                    await mainClient.CallAsync("app.step", new JsonObject(), cancellationToken).ConfigureAwait(false);
                }
                if (frameQueue.Reader.TryRead(out var initialFrame))
                    initialFrame(0.0);

                if (launch.Http is not null)
                {
                    httpServer = await InspectionTransport.ServeHttpAsync(appHost, launch.Http, cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await WriteServingInfoAsync(io.Stderr, "Serving at", httpServer.Url).ConfigureAwait(false);
                        if (appHost.Project is null && !string.IsNullOrEmpty(httpServer.AuthToken))
                            await io.Stderr.WriteLineAsync($"ICICLE_RPC_TOKEN={httpServer.AuthToken}").ConfigureAwait(false);
                        await WaitForCancellationOrCloseAsync(httpServer.Closed, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        var closing = httpServer;
                        httpServer = null;
                        if (closing is not null)
                            await closing.CloseAsync().ConfigureAwait(false);
                    }
                    return 0;
                }

                await InspectionTransport.ServeStdioLinesAsync(
                    appHost,
                    io.EffectiveStdin,
                    io.Stdout,
                    launch.ReadOnly,
                    cancellationToken).ConfigureAwait(false);
                return 0;
            }
            finally
            {
                frameQueue.Writer.TryComplete();
            }
        }

        var win = launch.Window;
        var desktopResult = await DesktopDriver.RunAsync(new RunDesktopAppOptions
        {
            MaxFrames = win.MaxFrames,
            UpscaleQuality = win.UpscaleQuality,
            UpscaleSharpness = win.UpscaleSharpness,
            Http = launch.Http,
            OnListening = url => _ = WriteServingInfoAsync(io.Stderr, "Desktop inspection at", url),
            Host = new DesktopAppHostOptions
            {
                App = appLaunch,
                Editor = BuildEditorPlugin,
                FixedDt = win.FixedDt,
                Upscaler = win.Upscaler ?? "auto",
                SystemFiles = systemFiles,
                Addon = _options.DesktopAddon,
                Window = new DesktopWindowOptions
                {
                    Title = win.Title ?? "Icicle GPU Editor",
                    Width = win.Width ?? 1280,
                    Height = win.Height ?? 720,
                    Headless = win.Headless,
                    Decorated = false,
                },
            },
        }, cancellationToken).ConfigureAwait(false);

        await io.Stdout.WriteLineAsync(JsonUtil.ToCompactJson(CliApp.DesktopResultToJson(desktopResult))).ConfigureAwait(false);
        return 0;
    }

    public Task<int> RunEditorShotAsync(
        EditorShotLaunch launch,
        CliIo io,
        CancellationToken cancellationToken = default) =>
        EditorShot.RunAsync(launch, io, _options, cancellationToken);

    /// <summary>
    /// Wraps <see cref="EditorPlugin.Create"/> so <see cref="UiRuntime.WindowTextures"/> resolves live
    /// offscreen window textures from any App hosted inside <paramref name="host"/> (e.g. <c>main</c>, <c>play</c>).
    /// </summary>
    internal static PluginDefinition CreateBridgedEditorPlugin(NativeAppHost host, EditorPluginOptions options)
    {
        var editorPlugin = EditorPlugin.Create(options);
        return new PluginDefinition(
            "icicle.cli.editor.bridge",
            requires: [RenderPlugins.Default, editorPlugin],
            startSync: (ctx, _) =>
            {
                var uiRuntime = ctx.World.GetObjectResource<UiRuntime>(UiRuntime.Resource);
                if (uiRuntime is not null)
                    uiRuntime.WindowTextures = (appId, windowId) => ResolveWindowOrThumbnailTexture(host, appId, windowId);
            });
    }

    private static IGpuTexture? ResolveThumbnailTexture(NativeAppHost host, string appId, string reference) =>
        host.WindowTextures.Get(appId, Thumbnailers.SharedTextureKey(reference))
        ?? (host.TryGetApp(appId) is { } app ? Thumbnailers.GetSharedTexture(app, reference) : null);

    private static IGpuTexture? ResolveWindowOrThumbnailTexture(NativeAppHost host, string appId, string windowId) =>
        host.WindowTextures.Get(appId, windowId)
        ?? (windowId.StartsWith(Thumbnailers.SharedTexturePrefix, StringComparison.Ordinal) &&
            host.TryGetApp(appId) is { } app
                ? Thumbnailers.GetSharedTexture(app, windowId[Thumbnailers.SharedTexturePrefix.Length..])
                : null);

    /// <summary>
    /// Creates an in-process <see cref="IVersionedRpcTransport"/>-backed <see cref="ProtocolSend"/> bound to
    /// <paramref name="host"/> that dispatches App RPCs directly without JSON string serialization round-trips
    /// and resizes offscreen <see cref="WindowTextureTarget"/> instances on window size/create calls.
    /// </summary>
    internal static Func<string, ProtocolSend> WrapConnect(NativeAppHost host) =>
        appId => new DirectHostAppTransport(host, appId).SendRawAsync;

    private sealed class DirectHostAppTransport(NativeAppHost host, string appId) : IVersionedRpcTransport
    {
        private readonly ProtocolSend _fallback = host.Connect(appId);
        private readonly ConditionalWeakTable<App, IVersionedRpcTransport> _appTransports = new();
        private readonly Lock _versionGate = new();
        private ProtocolClient? _fallbackClient;
        private App? _lastApp;
        private long _lastAppVersion;
        private long _monotonic = 1;

        public long ChangeVersion
        {
            get
            {
                var app = host.TryGetApp(appId);
                var appVer = app is null ? 0L : GetTransport(app).ChangeVersion;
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
            if (parameters is JsonObject po)
                SyncWindowSize(host, appId, method, po);

            if (method != "rpc.discover" && !method.StartsWith("host.", StringComparison.Ordinal))
            {
                var app = host.TryGetApp(appId);
                if (app is not null)
                    return GetTransport(app).CallNodeAsync(method, parameters, cancellationToken);
            }

            _fallbackClient ??= new ProtocolClient(_fallback);
            return _fallbackClient.CallNodeAsync(method, parameters, cancellationToken);
        }

        public Task<string?> SendRawAsync(string message, CancellationToken cancellationToken = default)
        {
            SyncWindowSizeFromRaw(host, appId, message);
            return _fallback(message, cancellationToken);
        }

        private IVersionedRpcTransport GetTransport(App app) =>
            _appTransports.GetValue(app, static a => (a.Inspection ?? new InspectionServer(a)).CreateDirectTransport());
    }

    /// <summary>
    /// Ensures every headless <see cref="OnDemandTargets"/> <c>main</c> presentation target starts with a
    /// non-zero pixel size before <c>RenderPlugin</c> initializes.
    /// </summary>
    internal static Func<NativeHost, IHost> CreateSizingHostWrapper(
        Func<NativeHost, IHost> inner,
        int width,
        int height)
    {
        var w = (uint)Math.Max(1, width);
        var h = (uint)Math.Max(1, height);
        return nativeHost =>
        {
            if (nativeHost.PresentationTargets is OnDemandTargets targets)
            {
                var mainTarget = targets.GetOrCreate("main");
                if (mainTarget.Width == 0u || mainTarget.Height == 0u)
                    mainTarget.Resize(w, h, scaleFactor: 1f);
            }
            return inner(nativeHost);
        };
    }

    private static void SyncWindowSize(NativeAppHost host, string appId, string method, JsonObject p)
    {
        if (method == "render.set_window_size")
        {
            var win = p["window"] is JsonValue wv && wv.TryGetValue<string>(out var ws) && ws.Length > 0 ? ws : "main";
            if (TryGetPositiveUint(p["width"], out var w) && TryGetPositiveUint(p["height"], out var h))
                host.WindowTextures.PresentationTargets(appId).GetOrCreate(win).Resize(w, h, scaleFactor: 1f);
        }
        else if (method == "render.create_window")
        {
            if (p["id"] is JsonValue idv && idv.TryGetValue<string>(out var id) && id.Length > 0 &&
                TryGetPositiveUint(p["width"], out var w) && TryGetPositiveUint(p["height"], out var h))
            {
                host.WindowTextures.PresentationTargets(appId).GetOrCreate(id).Resize(w, h, scaleFactor: 1f);
            }
        }
    }

    private static void SyncWindowSizeFromRaw(NativeAppHost host, string appId, string rawMessage)
    {
        if (!rawMessage.Contains("render.set_window_size", StringComparison.Ordinal) &&
            !rawMessage.Contains("render.create_window", StringComparison.Ordinal))
        {
            return;
        }
        try
        {
            if (JsonNode.Parse(rawMessage) is not JsonObject req) return;
            if (req["method"] is not JsonValue mv || !mv.TryGetValue<string>(out var method)) return;
            if (req["params"] is JsonObject p)
                SyncWindowSize(host, appId, method, p);
        }
        catch (System.Text.Json.JsonException)
        {
            // Invalid JSON-RPC messages are validated by the target App's InspectionServer.
        }
    }

    private static bool TryGetPositiveUint(JsonNode? node, out uint value)
    {
        if (node is JsonValue jv && jv.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= 1.0)
        {
            value = (uint)Math.Clamp(Math.Round(d), 1.0, 16384.0);
            return true;
        }
        value = 0u;
        return false;
    }

    private sealed record ResolvedEditorTarget(
        string? GamePath,
        EditorOpenedProject? Files,
        string? NotAProject,
        bool UseSession);

    private static ResolvedEditorTarget ResolveTarget(string? given)
    {
        if (given is not null && !Directory.Exists(given))
            return new ResolvedEditorTarget(given, Files: null, NotAProject: null, UseSession: false);

        if (given is null || !File.Exists(Path.Combine(given, ProjectManifestCodec.FileName)))
        {
            return new ResolvedEditorTarget(
                GamePath: null,
                Files: null,
                NotAProject: given is null ? null : Path.GetFullPath(given),
                UseSession: true);
        }

        var root = CliProjectSession.ResolveRealPath(given);
        return new ResolvedEditorTarget(root, CliProjectSession.ProjectFiles(root), NotAProject: null, UseSession: true);
    }

    private static async Task WriteServingInfoAsync(TextWriter stderr, string message, string url)
    {
        var record = new JsonObject
        {
            ["level"] = "info",
            ["source"] = "cli",
            ["msg"] = $"{message} {url}",
            ["url"] = url,
        };
        await stderr.WriteLineAsync(JsonUtil.ToCompactJson(record)).ConfigureAwait(false);
        await stderr.FlushAsync().ConfigureAwait(false);
    }

    private static async Task WaitForCancellationOrCloseAsync(Task closed, CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
        {
            await closed.ConfigureAwait(false);
            return;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(static s => ((TaskCompletionSource)s!).TrySetResult(), tcs);
        await Task.WhenAny(closed, tcs.Task).ConfigureAwait(false);
    }
}
