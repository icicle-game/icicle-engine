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

    private static readonly CliAppOptions DefaultOptions = new();
    private readonly CliAppOptions _options;

    /// <summary>Shared default runner using standard CLI options.</summary>
    public static DefaultEditorCommandRunner Instance { get; } = new();

    public DefaultEditorCommandRunner(CliAppOptions? options = null)
    {
        _options = options ?? DefaultOptions;
    }

    internal static IEditorCommandRunner ForOptions(CliAppOptions opts) =>
        opts.EditorRunner ?? (opts == DefaultOptions ? Instance : new DefaultEditorCommandRunner(opts));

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
                Connect: appId => host.Connect(appId),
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
                ThumbnailTexture: reference => ResolveThumbnailTexture(host, PanelCatalog.EditedApp, reference),
                CodeDir: host.Project?.Manifest.CodeDir,
                AnimGraph: target.Files?.AnimGraph));

        var initialW = launch.Window?.Width ?? DefaultServeWidth;
        var initialH = launch.Window?.Height ?? DefaultServeHeight;
        var appLaunch = launch.App with
        {
            GamePath = target.GamePath,
            ExtraPlugins = _options.RuntimePlugins ?? CliEnginePlugins.Default,
            WrapHost = CreateSizingHostWrapper(_options.WrapHost, initialW, initialH),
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
                // Step main once via its direct InspectionServer (even under --read-only), then drain the initial Editor frame before exposing RPCs.
                if (appHost.TryGetApp(PanelCatalog.EditedApp)?.Inspection is { } mainInspection)
                {
                    var mainClient = new ProtocolClient(mainInspection.CreateHandler());
                    await mainClient.CallAsync("app.step", new JsonObject(), cancellationToken).ConfigureAwait(false);
                }
                if (frameQueue.Reader.TryRead(out var initialFrame))
                    initialFrame(0.0);

                if (launch.Http is not null)
                {
                    httpServer = await InspectionTransport.ServeHttpAsync(appHost, launch.Http, cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await CliApp.WriteServingInfoAsync(io.Stderr, "Serving at", httpServer.Url).ConfigureAwait(false);
                        await CliApp.WaitForCancellationOrCloseAsync(httpServer.Closed, cancellationToken).ConfigureAwait(false);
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
            OnListening = url => _ = CliApp.WriteServingInfoAsync(io.Stderr, "Desktop inspection at", url),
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
    /// Ensures every headless <see cref="OnDemandTargets"/> <c>main</c> presentation target starts with a
    /// non-zero pixel size before <c>RenderPlugin</c> initializes.
    /// </summary>
    internal static Func<NativeHost, IHost> CreateSizingHostWrapper(
        Func<NativeHost, IHost>? inner,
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
            return inner?.Invoke(nativeHost) ?? nativeHost;
        };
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

        var root = Path.GetFullPath(given);
        return new ResolvedEditorTarget(root, CliProjectSession.ProjectFiles(root), NotAProject: null, UseSession: true);
    }
}
