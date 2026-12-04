using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor;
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
                Assets: target.Files?.Assets));

        var initialW = launch.Window?.Width ?? DefaultServeWidth;
        var initialH = launch.Window?.Height ?? DefaultServeHeight;
        var baseWrap = _options.WrapHost ?? CliRenderHost.Wrap;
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
            await using var appHost = await NativeAppHost.CreateAsync(new NativeAppHostOptions
            {
                Launch = appLaunch,
                Editor = BuildEditorPlugin,
                ReadOnly = launch.ReadOnly,
                Paused = true,
                RequestFrame = static _ => { },
                SystemFiles = systemFiles,
                UserThemesDir = UserConfigPaths.UserThemesDir(configDir),
                OnAppsChanged = () => httpServer?.AppsChanged(),
            }, cancellationToken).ConfigureAwait(false);

            // Pause the headless Editor driver after an initial frame so HTTP RPCs never collide with a background timer step.
            var editorClient = new ProtocolClient(appHost.Connect(EditorPlugin.EditorApp));
            await editorClient.CallAsync("app.pause", new JsonObject(), cancellationToken).ConfigureAwait(false);
            if (appHost.Apps().Any(static a => string.Equals(a.AppId, PanelCatalog.EditedApp, StringComparison.Ordinal)))
            {
                var mainClient = new ProtocolClient(appHost.Connect(PanelCatalog.EditedApp));
                await mainClient.CallAsync("app.step", new JsonObject(), cancellationToken).ConfigureAwait(false);
            }
            await editorClient.CallAsync("app.step", new JsonObject(), cancellationToken).ConfigureAwait(false);

            if (launch.Http is not null)
            {
                httpServer = await InspectionTransport.ServeHttpAsync(appHost, launch.Http, cancellationToken).ConfigureAwait(false);
                try
                {
                    await WriteServingInfoAsync(io.Stderr, "Serving at", httpServer.Url).ConfigureAwait(false);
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
                    uiRuntime.WindowTextures = (appId, windowId) => host.WindowTextures.Get(appId, windowId);
            });
    }

    /// <summary>
    /// Wraps <see cref="NativeAppHost.Connect"/> so Editor-driven <c>render.set_window_size</c> and
    /// <c>render.create_window</c> calls also resize the target App's offscreen <see cref="WindowTextureTarget"/>.
    /// </summary>
    internal static Func<string, ProtocolSend> WrapConnect(NativeAppHost host) => appId =>
    {
        var inner = host.Connect(appId);
        return async (message, ct) =>
        {
            var tag = InspectRequestAndSyncWindowSize(host, appId, message);
            var response = await inner(message, ct).ConfigureAwait(false);
            return tag is not null && response is not null
                ? NormalizeHostResponse(tag, response)
                : response;
        };
    };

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

    private static string? InspectRequestAndSyncWindowSize(NativeAppHost host, string appId, string rawMessage)
    {
        var maybeNormalize = rawMessage.Contains("host.project", StringComparison.Ordinal) ||
                             rawMessage.Contains("world.hierarchy", StringComparison.Ordinal);
        var maybeResize = rawMessage.Contains("render.set_window_size", StringComparison.Ordinal) ||
                          rawMessage.Contains("render.create_window", StringComparison.Ordinal);
        if (!maybeNormalize && !maybeResize)
            return null;
        try
        {
            if (JsonNode.Parse(rawMessage) is not JsonObject req) return null;
            if (req["method"] is not JsonValue mv || !mv.TryGetValue<string>(out var method)) return null;
            if (method is "host.project" or "world.hierarchy")
                return method;
            if (req["params"] is not JsonObject p) return null;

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
        catch
        {
            // Invalid JSON-RPC messages are validated by the target App's InspectionServer.
        }
        return null;
    }

    private static string NormalizeHostResponse(string method, string rawResponse)
    {
        try
        {
            if (JsonNode.Parse(rawResponse) is not JsonObject resp || resp["result"] is not JsonObject result)
                return rawResponse;
            if (method == "host.project")
            {
                if (result["manifest"] is JsonObject manifest)
                {
                    if (!result.ContainsKey("assets") && manifest["assets"] is { } a)
                        result["assets"] = a.DeepClone();
                    if (!result.ContainsKey("code") && manifest["code"] is { } c)
                        result["code"] = c.DeepClone();
                }
                if (!result.ContainsKey("startScenePath") && result["startScene"] is { } sp)
                    result["startScenePath"] = sp.DeepClone();
                if (!result.ContainsKey("gamePath") && result["game"] is { } gp)
                    result["gamePath"] = gp.DeepClone();
            }
            else if (method == "world.hierarchy" && !result.ContainsKey("order") && result["entities"] is JsonArray ents)
            {
                var order = new JsonArray();
                foreach (var item in ents)
                {
                    if (item is JsonObject eo && eo["entity"] is { } idNode)
                        order.Add(idNode.DeepClone());
                }
                result["order"] = order;
            }
            return JsonUtil.ToCompactJson(resp);
        }
        catch
        {
            return rawResponse;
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
