using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor;
using Icicle.Editor.I18n;
using Icicle.Editor.Themes;
using Icicle.Gpu;
using Icicle.Host.Native;
using Icicle.Particles;
using Icicle.Render;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Cli;

/// <summary>One screenshot emitted by <see cref="EditorShot.ShootAsync"/>.</summary>
public sealed record EditorShotResult(
    string Locale,
    string Theme,
    string State,
    double UiScale,
    string Path,
    IReadOnlyList<string> Selection,
    string Play)
{
    public JsonObject ToJson() => new()
    {
        ["locale"] = Locale,
        ["theme"] = Theme,
        ["state"] = State,
        ["uiScale"] = UiScale,
        ["path"] = Path,
        ["selection"] = JsonUtil.StringArray(Selection),
        ["play"] = Play,
    };
}

/// <summary>Options controlling <see cref="EditorShot.ShootAsync"/>.</summary>
public sealed record EditorShotOptions
{
    public required string ProjectDir { get; init; }
    public required string OutDir { get; init; }
    public required IReadOnlyList<string> Themes { get; init; }
    public required IReadOnlyList<string> States { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public double UiScale { get; init; } = 1.0;
    public IReadOnlyList<double>? Scales { get; init; }
    public IReadOnlyList<string>? Locales { get; init; }
    public GpuAdapterPreference Adapter { get; init; } = GpuAdapterPreference.Software;
    public required string Root { get; init; }
    public bool HideStats { get; init; }
    public IUserPreferenceStore? Preferences { get; init; }
    public CliAppOptions? CliOptions { get; init; }
}

/// <summary>
/// Headless screenshot driver for <c>icicle editor-shot</c>: runs <c>main</c> in Edit Mode and
/// the <c>editor</c> App on a shared <see cref="NativeAppHost"/>, transitions into each named state
/// strictly through JSON-RPC calls, switches themes via <c>view.theme</c>, and writes PNG files.
/// </summary>
public static class EditorShot
{
    private delegate Task StateAction(ProtocolClient editor, ProtocolClient main, ProtocolClient play, CancellationToken ct);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly FrozenDictionary<string, StateAction> StateHandlers = BuildStateHandlers();

    /// <summary>Returns <see langword="true"/> when <paramref name="state"/> is one of the 36 supported shot states.</summary>
    public static bool HasState(string state) => StateHandlers.ContainsKey(state);

    /// <summary>Executes <c>icicle editor-shot</c> and prints <c>{"ok":true,"shots":[...]}</c> to stdout.</summary>
    public static async Task<int> RunAsync(
        EditorShotLaunch launch,
        CliIo io,
        CliAppOptions? cliOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(io);
        ValidateStates(launch.States);

        var scratchRoot = Path.Combine(Path.GetTempPath(), $"icicle-editor-shot-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratchRoot);
        try
        {
            var projectDir = launch.Demo
                ? WriteSelfContainedDemoProject(Path.Combine(scratchRoot, "demo-project"))
                : Path.GetFullPath(launch.ProjectDir!);

            var configDir = string.IsNullOrEmpty(cliOptions?.ConfigDir)
                ? UserConfigPaths.UserConfigDir()
                : cliOptions.ConfigDir;
            var hasUserTheme = launch.Themes.Any(id => UiThemes.BuiltinTheme(id) is null);
            var preferences = hasUserTheme
                ? CliProjectSession.CreatePreferenceStore(configDir, allowWatch: false, ignoreSettings: true)
                : null;

            var shots = await ShootAsync(new EditorShotOptions
            {
                ProjectDir = projectDir,
                OutDir = launch.OutDir,
                Themes = launch.Themes,
                States = launch.States,
                Width = launch.Width,
                Height = launch.Height,
                UiScale = launch.UiScale,
                Scales = launch.Scales,
                Locales = launch.Locales,
                Adapter = launch.Adapter,
                Root = scratchRoot,
                HideStats = launch.HideStats,
                Preferences = preferences,
                CliOptions = cliOptions,
            }, cancellationToken).ConfigureAwait(false);

            var arr = new JsonArray();
            foreach (var s in shots) arr.Add((JsonNode)s.ToJson());
            var payload = new JsonObject
            {
                ["ok"] = true,
                ["shots"] = arr,
            };
            await io.Stdout.WriteLineAsync(JsonUtil.ToCompactJson(payload)).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            DeleteDirectoryBestEffort(scratchRoot);
        }
    }

    /// <summary>Shoots every requested locale × UI scale × state × theme combination into <see cref="EditorShotOptions.OutDir"/>.</summary>
    public static async Task<IReadOnlyList<EditorShotResult>> ShootAsync(
        EditorShotOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateStates(options.States);

        var outDir = Path.GetFullPath(options.OutDir);
        Directory.CreateDirectory(outDir);
        var projectRoot = Path.GetFullPath(options.ProjectDir);
        var scratchRoot = Path.GetFullPath(options.Root);
        Directory.CreateDirectory(scratchRoot);

        var cliOpts = options.CliOptions;
        var offeredRoot = CliProjectSession.OfferedRoot(cliOpts?.RepoRoot);
        var locales = options.Locales is { Count: > 0 } l ? l : [EditorLocales.EnUs];
        var runs = ExpandRuns(options);
        var results = new List<EditorShotResult>();

        foreach (var locale in locales)
        {
            var prefix = string.Equals(locale, EditorLocales.EnUs, StringComparison.Ordinal)
                ? string.Empty
                : $"{locale}-";

            foreach (var run in runs)
            {
                foreach (var stateName in options.States)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var focusApp = EditorPlugin.EditorApp;
                    var focusWin = "main";
                    var shotPrefs = string.Equals(stateName, "start", StringComparison.Ordinal)
                        ? CreateRecentPreferences(options.Preferences, projectRoot)
                        : options.Preferences;

                    var renderConfig = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
                    {
                        ["icicle.render"] = new JsonObject
                        {
                            ["width"] = run.Width,
                            ["height"] = run.Height,
                        },
                    };

                    await using var appHost = await NativeAppHost.CreateAsync(new NativeAppHostOptions
                    {
                        Launch = (cliOpts ?? new CliAppOptions()).Equip(new AppLaunchInputs
                        {
                            GamePath = projectRoot,
                            Mode = AppMode.Edit,
                            GpuAdapter = options.Adapter,
                            Root = scratchRoot,
                            Configure = renderConfig,
                        }) with
                        {
                            WrapHost = DefaultEditorCommandRunner.CreateSizingHostWrapper(cliOpts?.WrapHost, run.Width, run.Height),
                        },
                        Paused = true,
                        WatchCode = false,
                        RequestFrame = static _ => { },
                        Editor = host => DefaultEditorCommandRunner.CreateBridgedEditorPlugin(
                            host,
                            new EditorPluginOptions(
                                Connect: appId => host.Connect(appId),
                                Preferences: shotPrefs,
                                UiScale: run.UiScale,
                                Locale: locale,
                                Project: projectRoot,
                                Hierarchy: CliProjectSession.ReadOnlyHierarchyStore(projectRoot),
                                Projects: new CliProjectSession(host, offeredRoot, allowReveal: false, cliOptions: cliOpts),
                                CodeDir: host.Project?.Manifest.CodeDir)),
                        NativeWindow = new NativeWindowBridge
                        {
                            Window = _ => ValueTask.FromResult<JsonNode?>(new JsonObject
                            {
                                ["width"] = run.Width / run.UiScale,
                                ["height"] = run.Height / run.UiScale,
                                ["scaleFactor"] = run.UiScale,
                                ["maximized"] = false,
                                ["minimized"] = false,
                                ["fullscreen"] = false,
                                ["focused"] = true,
                                ["inputFocus"] = new JsonObject
                                {
                                    ["appId"] = focusApp,
                                    ["window"] = focusWin,
                                },
                            }),
                            WindowControl = _ => ValueTask.FromResult<JsonNode?>(new JsonObject()),
                            SetInputFocus = p =>
                            {
                                focusApp = p.StringOrNull("appId") ?? EditorPlugin.EditorApp;
                                focusWin = p.StringOrNull("window") ?? "main";
                                return ValueTask.FromResult<JsonNode?>(null);
                            },
                        },
                    }, cancellationToken).ConfigureAwait(false);

                    var main = new ProtocolClient(appHost.Connect(PanelCatalog.EditedApp));
                    var editor = new ProtocolClient(appHost.Connect(EditorPlugin.EditorApp));
                    var play = new ProtocolClient(appHost.Connect(PlaySession.PlayApp));

                    await editor.CallAsync("app.pause", new JsonObject(), cancellationToken).ConfigureAwait(false);

                    bool HasApp(string id) => appHost.Apps().Any(a => string.Equals(a.AppId, id, StringComparison.Ordinal));

                    async Task StepAsync(int frames)
                    {
                        for (var i = 0; i < frames; i++)
                        {
                            if (HasApp(PanelCatalog.EditedApp))
                                await main.CallAsync("app.step", new JsonObject(), cancellationToken).ConfigureAwait(false);
                            // A step would leave the past Step that a state shows.
                            if (appHost.TryGetApp(PlaySession.PlayApp) is { History.Shown: not null } past)
                                past.Redraw();
                            else if (HasApp(PlaySession.PlayApp))
                                await play.CallAsync("app.step", new JsonObject { ["dt"] = 0.0 }, cancellationToken).ConfigureAwait(false);
                            await editor.CallAsync("app.step", new JsonObject(), cancellationToken).ConfigureAwait(false);
                        }
                    }

                    async Task SettleAsync()
                    {
                        // Jobs reports active imports only. Wait for queued reads and cache hits
                        // as well, then let the main and play worlds commit the results.
                        var sw = Stopwatch.StartNew();
                        while (HasApp(PanelCatalog.EditedApp))
                        {
                            foreach (var id in new[] { PanelCatalog.EditedApp, PlaySession.PlayApp })
                                if (appHost.TryGetApp(id) is { } app)
                                    await app.Assets.SettledAsync(cancellationToken).ConfigureAwait(false);
                            var st = await editor.CallAsync("editor.state", new JsonObject(), cancellationToken).ConfigureAwait(false) as JsonObject;
                            if (appHost.Project is null || st?["scene"] is not null) break;
                            if (sw.ElapsedMilliseconds > 120_000)
                                throw new TimeoutException("Timed out waiting for editor-shot scene.");
                            await StepAsync(1).ConfigureAwait(false);
                            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                        }

                        await StepAsync(3).ConfigureAwait(false);
                        if (HasApp(PanelCatalog.EditedApp))
                            await main.CallAsync("render.ready", new JsonObject(), cancellationToken).ConfigureAwait(false);
                        if (HasApp(PlaySession.PlayApp))
                            await play.CallAsync("render.ready", new JsonObject(), cancellationToken).ConfigureAwait(false);
                        await editor.CallAsync("render.ready", new JsonObject(), cancellationToken).ConfigureAwait(false);
                        // Advance enough steps (~0.3s simulated) for async RPC reads and status polling to rebuild UI.
                        await StepAsync(18).ConfigureAwait(false);
                    }

                    await StepAsync(1).ConfigureAwait(false);
                    await SettleAsync().ConfigureAwait(false);

                    await StateHandlers[stateName](editor, main, play, cancellationToken).ConfigureAwait(false);
                    if (options.HideStats)
                    {
                        await RunCommandAsync(
                            editor,
                            "viewport.toggle-stats",
                            new JsonObject { ["visible"] = false },
                            cancellationToken).ConfigureAwait(false);
                    }

                    foreach (var theme in options.Themes)
                    {
                        await RunCommandAsync(
                            editor,
                            "view.theme",
                            new JsonObject { ["theme"] = theme, ["persist"] = false },
                            cancellationToken).ConfigureAwait(false);
                        await SettleAsync().ConfigureAwait(false);

                        var fileName = $"{prefix}{theme}-{stateName}{run.Suffix}.png";
                        var relShotPath = $"shots/{fileName}";
                        await editor.CallAsync(
                            "render.screenshot",
                            new JsonObject { ["path"] = relShotPath },
                            cancellationToken).ConfigureAwait(false);

                        var tempShotFull = Path.Combine(scratchRoot, "shots", fileName);
                        var destFull = Path.Combine(outDir, fileName);
                        File.Copy(tempShotFull, destFull, overwrite: true);

                        var st = (await editor.CallAsync("editor.state", new JsonObject(), cancellationToken).ConfigureAwait(false))!.AsObject();
                        var selection = new List<string>();
                        if (st["selection"] is JsonObject selObj && selObj["entities"] is JsonArray ents)
                        {
                            foreach (var e in ents)
                            {
                                if (JsonSchemaValidator.TryGetString(e, out var sid)) selection.Add(sid);
                            }
                        }
                        var playState = JsonSchemaValidator.TryGetString(st["play"], out var ps) ? ps : "stopped";
                        results.Add(new EditorShotResult(locale, theme, stateName, run.UiScale, destFull, selection, playState));
                    }
                }
            }
        }

        return results;
    }

    private sealed record ShotRun(double UiScale, string Suffix, int Width, int Height);

    private static IReadOnlyList<ShotRun> ExpandRuns(EditorShotOptions options)
    {
        if (options.Scales is { Count: > 0 } scales)
        {
            var list = new ShotRun[scales.Count];
            for (var i = 0; i < scales.Count; i++)
            {
                var s = scales[i];
                list[i] = new ShotRun(
                    s,
                    string.Create(CultureInfo.InvariantCulture, $"@{s}x"),
                    (int)Math.Round(options.Width * s),
                    (int)Math.Round(options.Height * s));
            }
            return list;
        }
        return [new ShotRun(options.UiScale, string.Empty, options.Width, options.Height)];
    }

    private static void ValidateStates(IReadOnlyList<string> states)
    {
        var unknown = states.Where(s => !StateHandlers.ContainsKey(s)).ToArray();
        if (unknown.Length > 0)
        {
            throw CliFlagParser.UsageError(
                $"Unknown editor state \"{string.Join("\", \"", unknown)}\"; use {string.Join(", ", Launch.EditorShotStates)}.");
        }
    }

    private static FrozenDictionary<string, StateAction> BuildStateHandlers()
    {
        var map = new Dictionary<string, StateAction>(StringComparer.Ordinal)
        {
            ["default"] = static (_, _, _, _) => Task.CompletedTask,
            ["selected"] = SelectLastEntityAsync,
            ["hover"] = async (editor, _, _, ct) =>
            {
                var (x, y) = await CenterOfAsync(editor, "image", null, ct).ConfigureAwait(false);
                await SendInputAsync(editor, [Pointer("move", x, y)], ct).ConfigureAwait(false);
            },
            ["tooltip"] = async (editor, _, _, ct) =>
            {
                var (x, y) = await CenterOfAsync(editor, "button", nodes =>
                {
                    var pic = nodes.FirstOrDefault(n => StrEq(n["role"], "image"))?["rect"] as JsonObject;
                    if (pic is null) return null;
                    var px = Dbl(pic["x"]);
                    var py = Dbl(pic["y"]);
                    var pw = Dbl(pic["width"]);
                    return nodes.LastOrDefault(n =>
                        StrEq(n["role"], "button") &&
                        !(JsonSchemaValidator.TryGetString(n["id"], out var id) && id.Contains("/top-left/", StringComparison.Ordinal)) &&
                        n["tooltip"] is JsonObject tip &&
                        tip["shortcut"] is not null &&
                        n["rect"] is JsonObject r &&
                        Dbl(r["x"]) > px &&
                        Dbl(r["x"]) < px + pw &&
                        Dbl(r["y"]) < py);
                }, ct).ConfigureAwait(false);
                await SendInputAsync(editor, [Pointer("move", x, y)], ct).ConfigureAwait(false);
                await HoverTooltipDelayAsync(editor, ct).ConfigureAwait(false);
            },
            ["focus"] = static (editor, _, _, ct) =>
                SendInputAsync(editor, [Key("F6")], ct),
            ["palette"] = async (editor, _, _, ct) =>
            {
                await SendInputAsync(editor, [Key("F6"), Key("k", "KeyK", (int)InputModifier.Control)], ct).ConfigureAwait(false);
                for (var i = 0; i < 3; i++)
                    await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                await SendInputAsync(editor, [new JsonObject { ["kind"] = "text", ["text"] = "view" }], ct).ConfigureAwait(false);
            },
            ["console"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "panel.focus.console", null, ct),
            ["stats"] = async (editor, _, _, ct) =>
            {
                foreach (var group in new[] { "unit", "systems", "gpu", "counters", "memory" })
                    await RunCommandAsync(editor, $"viewport.stat-{group}", new JsonObject { ["visible"] = true }, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "play.toggle", null, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "game.toggle-stats", new JsonObject { ["visible"] = true }, ct).ConfigureAwait(false);
                // Play runs in real time; wait two seconds so frame rates, Step and GPU timings fill their one-second windows.
                for (var i = 0; i < 120; i++)
                {
                    await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                    await Task.Delay(16, ct).ConfigureAwait(false);
                }
                // The shot steps every App by hand; the stats keep the last second they read.
                await RunCommandAsync(editor, "play.pause", null, ct).ConfigureAwait(false);
            },
            ["toast"] = async (editor, main, _, ct) =>
            {
                var created = (await RunCommandAsync(editor, "entity.create-empty", null, ct).ConfigureAwait(false))?.AsObject();
                var sceneId = created?["result"]?["sceneId"]?.GetValue<string>() ?? string.Empty;
                await main.CallAsync("world.apply", new JsonObject
                {
                    ["ops"] = new JsonArray(
                        (JsonNode)new JsonObject
                        {
                            ["op"] = "mutate",
                            ["entity"] = sceneId,
                            ["components"] = new JsonObject
                            {
                                ["icicle.Transform"] = new JsonObject
                                {
                                    ["scale"] = new JsonArray(2, 2, 2),
                                },
                            },
                        }),
                }, ct).ConfigureAwait(false);
                for (var i = 0; i < 2; i++)
                {
                    try { await RunCommandAsync(editor, "edit.undo", null, ct).ConfigureAwait(false); }
                    catch { /* Expected conflict toast. */ }
                }
            },
            ["animate"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "layout.apply", new JsonObject { ["id"] = "animate" }, ct),
            ["anim-graph"] = async (editor, main, _, ct) =>
            {
                await RunCommandAsync(editor, "layout.apply", new JsonObject { ["id"] = "animate" }, ct).ConfigureAwait(false);
                var paths = (await FilesOfAsync(main, ct).ConfigureAwait(false))
                    .Where(p => p.EndsWith(AssetSuffixes.AnimGraph, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (paths.Count == 0)
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, "The \"anim-graph\" state needs a Project with a .animgraph asset.");

                await RunCommandAsync(editor, "animgraph.open", new JsonObject { ["path"] = paths[0] }, ct).ConfigureAwait(false);
                static JsonObject? FindStateNode(IReadOnlyList<JsonObject> nodes) =>
                    nodes.FirstOrDefault(n => JsonSchemaValidator.TryGetString(n["id"], out var id) && id.Contains("/node:", StringComparison.Ordinal));
                for (var i = 0; i < 100; i++)
                {
                    await main.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                    await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                    var (_, flat) = await ReadUiTreeAsync(editor, ct).ConfigureAwait(false);
                    if (FindStateNode(flat) is not null) break;
                    await Task.Delay(10, ct).ConfigureAwait(false);
                }
                await editor.CallAsync("app.step", new JsonObject { ["frames"] = 3 }, ct).ConfigureAwait(false);
                var (x, y) = await CenterOfAsync(editor, "group", FindStateNode, ct).ConfigureAwait(false);
                await SendInputAsync(editor, [Pointer("down", x, y), Pointer("up", x, y)], ct).ConfigureAwait(false);
            },
            ["vfx"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "layout.apply", new JsonObject { ["id"] = "vfx" }, ct),
            ["vfx-graph"] = async (editor, main, _, ct) =>
            {
                await RunCommandAsync(editor, "layout.apply", new JsonObject { ["id"] = "vfx" }, ct).ConfigureAwait(false);
                var paths = (await FilesOfAsync(main, ct).ConfigureAwait(false))
                    .Where(p => p.EndsWith(VfxAsset.Suffix, StringComparison.Ordinal))
                    .ToList();
                if (paths.Count == 0)
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, "The \"vfx-graph\" state needs a Project with a .vfx asset.");

                var chosen = paths[0];
                foreach (var p in paths)
                {
                    var doc = await main.CallAsync("asset.read", new JsonObject { ["path"] = p }, ct).ConfigureAwait(false) as JsonObject;
                    if (doc?["json"] is { } j && j.ToJsonString().Contains("subEmitter", StringComparison.Ordinal))
                    {
                        chosen = p;
                        break;
                    }
                }
                await RunCommandAsync(editor, "vfx.open", new JsonObject { ["path"] = chosen }, ct).ConfigureAwait(false);
                static JsonObject? FindSpawn(IReadOnlyList<JsonObject> nodes) =>
                    nodes.FirstOrDefault(n => JsonSchemaValidator.TryGetString(n["id"], out var id) && id.EndsWith("/node:0:spawn", StringComparison.Ordinal));
                for (var i = 0; i < 100; i++)
                {
                    await main.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                    await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                    var (_, flat) = await ReadUiTreeAsync(editor, ct).ConfigureAwait(false);
                    if (FindSpawn(flat) is not null) break;
                    await Task.Delay(10, ct).ConfigureAwait(false);
                }
                await editor.CallAsync("app.step", new JsonObject { ["frames"] = 3 }, ct).ConfigureAwait(false);
                var (x, y) = await CenterOfAsync(editor, "group", FindSpawn, ct).ConfigureAwait(false);
                await SendInputAsync(editor, [Pointer("down", x, y), Pointer("up", x, y)], ct).ConfigureAwait(false);
            },
            ["menu"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "menu.open", new JsonObject { ["path"] = new JsonArray("view") }, ct),
            ["menu-scroll"] = async (editor, _, _, ct) =>
            {
                await RunCommandAsync(editor, "menu.open", new JsonObject { ["path"] = new JsonArray("window") }, ct).ConfigureAwait(false);
                await editor.CallAsync("app.step", new JsonObject { ["frames"] = 2 }, ct).ConfigureAwait(false);
                await SendInputAsync(editor, [Key("ArrowUp")], ct).ConfigureAwait(false);
                await editor.CallAsync("app.step", new JsonObject { ["frames"] = 2 }, ct).ConfigureAwait(false);
            },
            ["palette-assets"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "palette.open", new JsonObject { ["query"] = "#" }, ct),
            ["palette-help"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "palette.open", new JsonObject { ["query"] = "?" }, ct),
            ["layout-pick"] = async (editor, _, _, ct) =>
            {
                var (x, y) = await CenterOfAsync(editor, "button", nodes =>
                    nodes.FirstOrDefault(n => StrEq(n["role"], "button") && EndsWithId(n, "/header/right/layout")), ct).ConfigureAwait(false);
                await SendInputAsync(editor, [Pointer("down", x, y), Pointer("up", x, y)], ct).ConfigureAwait(false);
            },
            ["drag"] = async (editor, _, _, ct) =>
            {
                static JsonObject? TabOf(IReadOnlyList<JsonObject> nodes, string panel) =>
                    nodes.FirstOrDefault(n => StrEq(n["role"], "tab") && EndsWithId(n, $"/tab-{panel}"));
                var (x, y) = await CenterOfAsync(editor, "tab", nodes => TabOf(nodes, "console"), ct).ConfigureAwait(false);
                var scale = await ReadScaleAsync(editor, ct).ConfigureAwait(false);
                var (hx, hy) = await CenterOfAsync(editor, "group", nodes =>
                {
                    var hierId = TabOf(nodes, "hierarchy")?["id"]?.GetValue<string>();
                    return hierId is null
                        ? null
                        : nodes.FirstOrDefault(n =>
                            StrEq(n["role"], "group") &&
                            JsonSchemaValidator.TryGetString(n["id"], out var gid) &&
                            hierId.StartsWith($"{gid}/", StringComparison.Ordinal));
                }, ct).ConfigureAwait(false);
                await SendInputAsync(editor,
                [
                    Pointer("down", x, y),
                    Pointer("move", x + 10.0 * scale, y, buttons: 1),
                    Pointer("move", hx, hy + 340.0 * scale, buttons: 1),
                ], ct).ConfigureAwait(false);
                await editor.CallAsync("app.step", new JsonObject { ["frames"] = 12, ["dt"] = 1.0 / 60.0 }, ct).ConfigureAwait(false);
            },
            ["drag-row"] = async (editor, _, _, ct) =>
            {
                var (x, y) = await CenterOfAsync(editor, "treeitem", null, ct).ConfigureAwait(false);
                var (lx, ly) = await CenterOfAsync(editor, "treeitem", nodes => nodes.LastOrDefault(n => StrEq(n["role"], "treeitem")), ct).ConfigureAwait(false);
                var scale = await ReadScaleAsync(editor, ct).ConfigureAwait(false);
                await SendInputAsync(editor,
                [
                    Pointer("down", x, y),
                    Pointer("move", x, y + 6.0 * scale, buttons: 1),
                    Pointer("move", lx, ly - 9.0 * scale, buttons: 1),
                ], ct).ConfigureAwait(false);
                await editor.CallAsync("app.step", new JsonObject { ["frames"] = 3, ["dt"] = 1.0 / 60.0 }, ct).ConfigureAwait(false);
            },
            ["start"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "project.close", null, ct),
            ["fields"] = async (editor, _, _, ct) =>
            {
                await RunCommandAsync(editor, "panel.focus.field-gallery", null, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "dock.toggle-maximize", new JsonObject { ["panel"] = "field-gallery" }, ct).ConfigureAwait(false);
            },
            ["timeline"] = async (editor, main, _, ct) =>
            {
                var queried = await main.CallAsync("world.query", new JsonObject
                {
                    ["with"] = new JsonArray("icicle.AnimationPlayer"),
                    ["limit"] = 1,
                }, ct).ConfigureAwait(false) as JsonObject;
                var first = queried?["entities"] is JsonArray arr && arr.Count > 0 ? arr[0] as JsonObject : null;
                if (!JsonSchemaValidator.TryGetString(first?["sceneId"], out var id))
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, "The \"timeline\" state needs an Entity with an Animation Player and a Scene Id.");

                await RunCommandAsync(editor, "layout.apply", new JsonObject { ["id"] = "animate" }, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "panel.focus.timeline", null, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "selection.set", new JsonObject { ["entities"] = new JsonArray(id) }, ct).ConfigureAwait(false);
                static JsonObject? RulerOf(IReadOnlyList<JsonObject> nodes) =>
                    nodes.FirstOrDefault(n => StrEq(n["role"], "slider") && EndsWithId(n, "/timeline-ruler"));
                for (var i = 0; i < 500; i++)
                {
                    var (_, flat) = await ReadUiTreeAsync(editor, ct).ConfigureAwait(false);
                    if (RulerOf(flat) is not null) break;
                    await main.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                    await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                    await Task.Delay(20, ct).ConfigureAwait(false);
                }
                for (var i = 0; i < 3; i++)
                    await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);

                var (x, y) = await CenterOfAsync(editor, "slider", RulerOf, ct).ConfigureAwait(false);
                var (scale, nodes) = await ReadUiTreeAsync(editor, ct).ConfigureAwait(false);
                var rulerRect = RulerOf(nodes)?["rect"] as JsonObject;
                var atX = rulerRect is not null ? (Dbl(rulerRect["x"]) + Dbl(rulerRect["width"]) * 0.4) * scale : x;
                var events = new List<JsonObject> { Pointer("down", atX, y), Pointer("up", atX, y) };
                if (nodes.FirstOrDefault(n => StrEq(n["role"], "listitem"))?["rect"] is JsonObject track)
                {
                    var tx = (Dbl(track["x"]) + 40.0) * scale;
                    var ty = (Dbl(track["y"]) + Dbl(track["height"]) / 2.0) * scale;
                    events.Add(Pointer("down", tx, ty));
                    events.Add(Pointer("up", tx, ty));
                }
                await SendInputAsync(editor, events, ct).ConfigureAwait(false);
            },
            ["cutscene"] = static (editor, main, _, ct) => OpenCutsceneAsync(editor, main, ct),
            ["cutscene-shot"] = static async (editor, main, _, ct) =>
            {
                await OpenCutsceneAsync(editor, main, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "timeline.look-through", null, ct).ConfigureAwait(false);
                for (var i = 0; i < 10; i++)
                {
                    await main.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                    await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                }
            },
            ["material"] = async (editor, main, _, ct) =>
            {
                var paths = await FilesOfAsync(main, ct).ConfigureAwait(false);
                var path = paths.FirstOrDefault(p => p.EndsWith(RenderAssets.MaterialSuffix, StringComparison.Ordinal));
                if (path is null)
                    throw new IcicleError(IcicleErrorCodes.InvalidInput, $"The \"material\" state needs a {RenderAssets.MaterialSuffix} file.");
                await RunCommandAsync(editor, "assets.select", new JsonObject { ["paths"] = new JsonArray(path) }, ct).ConfigureAwait(false);
                for (var i = 0; i < 40; i++)
                {
                    await editor.CallAsync("app.step", new JsonObject { ["dt"] = 1.0 / 30.0 }, ct).ConfigureAwait(false);
                    await Task.Delay(25, ct).ConfigureAwait(false);
                }
                await main.CallAsync("render.ready", new JsonObject(), ct).ConfigureAwait(false);
            },
            ["theme-editor"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "view.edit-theme", null, ct),
            ["play"] = async (editor, _, play, ct) =>
            {
                await RunCommandAsync(editor, "play.toggle", null, ct).ConfigureAwait(false);
                await play.CallAsync("app.pause", new JsonObject(), ct).ConfigureAwait(false);
                for (var i = 0; i < 40; i++)
                {
                    await play.CallAsync("app.step", new JsonObject { ["dt"] = 0.0 }, ct).ConfigureAwait(false);
                    await Task.Delay(25, ct).ConfigureAwait(false);
                }
                await play.CallAsync("render.ready", new JsonObject(), ct).ConfigureAwait(false);
                await play.CallAsync("app.step", new JsonObject { ["frames"] = 745 }, ct).ConfigureAwait(false);
                await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                var (gx, gy) = await CenterOfAsync(editor, "image", nodes =>
                    nodes.FirstOrDefault(n => StrEq(n["role"], "image") && EndsWithId(n, "/game-picture")), ct).ConfigureAwait(false);
                await SendInputAsync(editor, [Pointer("down", gx, gy), Pointer("up", gx, gy)], ct).ConfigureAwait(false);
                await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                var (x, y) = await CenterOfAsync(editor, "button", nodes =>
                    nodes.FirstOrDefault(n => StrEq(n["role"], "button") && EndsWithId(n, "/play/play.toggle")), ct).ConfigureAwait(false);
                await SendInputAsync(editor, [Pointer("move", x, y)], ct).ConfigureAwait(false);
                await HoverTooltipDelayAsync(editor, ct).ConfigureAwait(false);
            },
            ["settings"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "settings.open", null, ct),
            ["keymap"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "keymap.open", null, ct),
            ["settings-viewport"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "settings.open", new JsonObject { ["page"] = "viewport" }, ct),
            ["project-settings"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "project.settings", null, ct),
            ["project-rendering"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "project.settings", new JsonObject { ["page"] = "icicle.render" }, ct),
            ["publish"] = static (editor, _, _, ct) =>
                RunCommandAsync(editor, "project.publish", null, ct, interactive: true),
            ["field-menu"] = async (editor, main, play, ct) =>
            {
                await SelectLastEntityAsync(editor, main, play, ct).ConfigureAwait(false);
                for (var i = 0; i < 20; i++)
                {
                    await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                    await Task.Delay(10, ct).ConfigureAwait(false);
                }
                var (x, y) = await CenterOfAsync(editor, "textbox", nodes =>
                    nodes.FirstOrDefault(n => StrEq(n["role"], "textbox") && JsonSchemaValidator.TryGetString(n["id"], out var id) && id.Contains("/inspector-body/", StringComparison.Ordinal)), ct).ConfigureAwait(false);
                var scale = await ReadScaleAsync(editor, ct).ConfigureAwait(false);
                // Onto the field's label, left of its first number box.
                var rx = x - 80.0 * scale;
                await SendInputAsync(editor, [Pointer("down", rx, y, button: 2), Pointer("up", rx, y, button: 2)], ct).ConfigureAwait(false);
            },
            ["assets"] = OpenFirstAssetFolderAsync,
            ["code"] = async (editor, main, _, ct) =>
            {
                var proj = await main.CallAsync("host.project", new JsonObject(), ct).ConfigureAwait(false);
                var code = JsonSchemaValidator.TryGetString(proj?["manifest"]?["code"], out var c) ? c : "src";
                await RunCommandAsync(editor, "assets.open", new JsonObject { ["path"] = code }, ct).ConfigureAwait(false);
                var paths = new JsonArray();
                if (JsonSchemaValidator.TryGetString(proj?["game"], out var game)) paths.Add((JsonNode?)JsonValue.Create(game));
                await RunCommandAsync(editor, "assets.select", new JsonObject { ["paths"] = paths }, ct).ConfigureAwait(false);
            },
            ["prototype"] = async (editor, main, play, ct) =>
            {
                await SelectLastEntityAsync(editor, main, play, ct).ConfigureAwait(false);
                await OpenFirstAssetFolderAsync(editor, main, play, ct).ConfigureAwait(false);
                var (scale, flat) = await ReadUiTreeAsync(editor, ct).ConfigureAwait(false);
                var pic = flat.FirstOrDefault(n => StrEq(n["role"], "image") && EndsWithId(n, "/viewport-picture-0"))?["rect"] as JsonObject
                    ?? throw new IcicleError(IcicleErrorCodes.NotFound, "No UI node of role \"image\" ending with \"/viewport-picture-0\" in the Editor.");
                await SendInputAsync(editor, [Pointer("move", (Dbl(pic["x"]) + 16.0) * scale, (Dbl(pic["y"]) + 4.0) * scale)], ct).ConfigureAwait(false);
                await editor.CallAsync("app.step", new JsonObject { ["frames"] = 24, ["dt"] = 1.0 / 60.0 }, ct).ConfigureAwait(false);
                var (x, y) = await CenterOfAsync(editor, "button", nodes =>
                    nodes.FirstOrDefault(n => StrEq(n["role"], "button") && EndsWithId(n, "/tool-move")), ct).ConfigureAwait(false);
                await SendInputAsync(editor, [Pointer("move", x, y)], ct).ConfigureAwait(false);
                await HoverTooltipDelayAsync(editor, ct).ConfigureAwait(false);
            },
            ["console-editor"] = async (editor, _, _, ct) =>
            {
                try
                {
                    await RunCommandAsync(editor, "scene.open", new JsonObject { ["path"] = "assets/scenes/missing.scene" }, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Expected error toast logged into editor console.
                }
                await RunCommandAsync(editor, "panel.focus.console", null, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "console.source", new JsonObject { ["source"] = "editor" }, ct).ConfigureAwait(false);
            },
            ["play-past"] = async (editor, main, play, ct) =>
            {
                await StateHandlers["play-viewport"](editor, main, play, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "panel.focus.game", null, ct).ConfigureAwait(false);
                await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
                var kept = (await play.CallAsync("play.history", new JsonObject(), ct).ConfigureAwait(false))!.AsObject();
                var (first, last) = (kept["first"]!.GetValue<uint>(), kept["last"]!.GetValue<uint>());
                await play.CallAsync("play.show_step", new JsonObject { ["step"] = first + (last - first) / 3 }, ct).ConfigureAwait(false);
            },
            ["play-viewport"] = async (editor, main, play, ct) =>
            {
                await SelectEntityAsync(editor, main, required: false, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "play.toggle", null, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "play.pause", null, ct).ConfigureAwait(false);
                for (var i = 0; i < 40; i++)
                {
                    await play.CallAsync("app.step", new JsonObject { ["dt"] = 0.0 }, ct).ConfigureAwait(false);
                    await Task.Delay(25, ct).ConfigureAwait(false);
                }
                await play.CallAsync("render.ready", new JsonObject(), ct).ConfigureAwait(false);
                await play.CallAsync("app.step", new JsonObject { ["frames"] = 745 }, ct).ConfigureAwait(false);
                await RunCommandAsync(editor, "panel.focus.viewport", null, ct).ConfigureAwait(false);
            },
        };
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static Task SelectLastEntityAsync(ProtocolClient editor, ProtocolClient main, ProtocolClient _, CancellationToken ct) =>
        SelectEntityAsync(editor, main, required: true, ct);

    private static async Task SelectEntityAsync(ProtocolClient editor, ProtocolClient main, bool required, CancellationToken ct)
    {
        var saved = await main.CallAsync("scene.save", new JsonObject(), ct).ConfigureAwait(false) as JsonObject;
        var entities = saved?["scene"]?["entities"] as JsonArray;
        string? picked = null;
        if (entities is not null)
        {
            for (var i = entities.Count - 1; i >= 0; i--)
            {
                if (entities[i] is JsonObject eo && JsonSchemaValidator.TryGetString(eo["id"], out var eid) && !eid.StartsWith('~'))
                {
                    picked = eid;
                    break;
                }
            }
        }
        if (picked is null)
        {
            if (!required) return;
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                "The \"selected\" state needs a start Scene with an Entity that has a Scene Id.");
        }
        await RunCommandAsync(editor, "selection.set", new JsonObject { ["entities"] = new JsonArray(picked) }, ct).ConfigureAwait(false);
    }

    /// <summary>Shows a second of the first Cutscene in the Scene, with its first shot selected.</summary>
    private static async Task OpenCutsceneAsync(ProtocolClient editor, ProtocolClient main, CancellationToken ct)
    {
        var queried = await main.CallAsync("world.query", new JsonObject { ["with"] = new JsonArray("icicle.Cutscene"), ["limit"] = 1 }, ct).ConfigureAwait(false);
        if (queried?["entities"] is not JsonArray { Count: > 0 } found || !JsonSchemaValidator.TryGetString(found[0]!["sceneId"], out var id))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "The \"cutscene\" states need an Entity with a Cutscene and a Scene Id.");
        await RunCommandAsync(editor, "selection.set", new JsonObject { ["entities"] = new JsonArray(id) }, ct).ConfigureAwait(false);
        await RunCommandAsync(editor, "panel.focus.timeline", null, ct).ConfigureAwait(false);
        static JsonObject? ShotOf(IReadOnlyList<JsonObject> nodes) => nodes.FirstOrDefault(static n => EndsWithId(n, "/shot-0"));
        for (var i = 0; i < 500 && ShotOf((await ReadUiTreeAsync(editor, ct).ConfigureAwait(false)).Flat) is null; i++)
        {
            await main.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
            await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
            await Task.Delay(20, ct).ConfigureAwait(false);
        }
        var (x, y) = await CenterOfAsync(editor, "shot", ShotOf, ct).ConfigureAwait(false);
        await SendInputAsync(editor, [Pointer("down", x, y), Pointer("up", x, y)], ct).ConfigureAwait(false);
        await RunCommandAsync(editor, "timeline.seek", new JsonObject { ["time"] = 1.0 }, ct).ConfigureAwait(false);
        for (var i = 0; i < 10; i++)
        {
            await main.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
            await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
        }
    }

    private static async Task OpenFirstAssetFolderAsync(ProtocolClient editor, ProtocolClient main, ProtocolClient _, CancellationToken ct)
    {
        var paths = await FilesOfAsync(main, ct).ConfigureAwait(false);
        var first = paths.FirstOrDefault(p => p.Split('/').Length > 2 && !p.StartsWith('@'));
        var folder = first is null ? string.Empty : string.Join('/', first.Split('/').Take(2));
        await RunCommandAsync(editor, "assets.open", new JsonObject { ["path"] = folder }, ct).ConfigureAwait(false);
        for (var i = 0; i < 80; i++)
        {
            await main.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
            await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private static async Task HoverTooltipDelayAsync(ProtocolClient editor, CancellationToken ct)
    {
        await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
        await editor.CallAsync("app.step", new JsonObject { ["dt"] = 0.5 }, ct).ConfigureAwait(false);
        await editor.CallAsync("app.step", new JsonObject { ["frames"] = 12, ["dt"] = 1.0 / 60.0 }, ct).ConfigureAwait(false);
    }

    // The shot steps the paused Editor by hand, and the Editor runs a command in its next Step.
    private static async Task<JsonNode?> RunCommandAsync(ProtocolClient editor, string id, JsonObject? args, CancellationToken ct, bool interactive = false)
    {
        const int MaxSteps = 1000;
        var p = new JsonObject { ["id"] = id, ["interactive"] = interactive };
        if (args is not null) p["args"] = args;
        var run = editor.CallAsync("editor.run_command", p, ct);
        for (var steps = 0; !run.IsCompleted; steps++)
        {
            if (steps == MaxSteps) throw new TimeoutException($"Editor command \"{id}\" did not finish within {MaxSteps} Steps.");
            await editor.CallAsync("app.step", new JsonObject(), ct).ConfigureAwait(false);
            await Task.WhenAny(run, Task.Delay(10, ct)).ConfigureAwait(false);
        }
        return await run.ConfigureAwait(false);
    }

    private static Task<JsonNode?> SendInputAsync(ProtocolClient editor, IReadOnlyList<JsonObject> events, CancellationToken ct)
    {
        var arr = new JsonArray();
        foreach (var e in events) arr.Add((JsonNode)e);
        return editor.CallAsync("editor.input", new JsonObject { ["events"] = arr }, ct);
    }

    private static JsonObject Pointer(string phase, double x, double y, int? button = null, int? buttons = null)
    {
        var obj = new JsonObject
        {
            ["kind"] = "pointer",
            ["phase"] = phase,
            ["x"] = x,
            ["y"] = y,
        };
        if (button.HasValue) obj["button"] = button.Value;
        if (buttons.HasValue) obj["buttons"] = buttons.Value;
        return obj;
    }

    private static JsonObject Key(string key, string? code = null, int? modifiers = null)
    {
        var obj = new JsonObject
        {
            ["kind"] = "key",
            ["phase"] = "down",
            ["key"] = key,
        };
        if (code is not null) obj["code"] = code;
        if (modifiers.HasValue) obj["modifiers"] = modifiers.Value;
        return obj;
    }

    private static async Task<IReadOnlyList<string>> FilesOfAsync(ProtocolClient main, CancellationToken ct)
    {
        var listed = await main.CallAsync("asset.list", new JsonObject(), ct).ConfigureAwait(false) as JsonObject;
        var list = new List<string>();
        if (listed?["files"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonObject fo && JsonSchemaValidator.TryGetString(fo["path"], out var path))
                    list.Add(path);
            }
        }
        return list;
    }

    private static async Task<double> ReadScaleAsync(ProtocolClient editor, CancellationToken ct)
    {
        var tree = (await editor.CallAsync("editor.ui_tree", new JsonObject { ["depth"] = 0 }, ct).ConfigureAwait(false))!.AsObject();
        return Dbl(tree["scale"], 1.0);
    }

    private static async Task<(double Scale, List<JsonObject> Flat)> ReadUiTreeAsync(ProtocolClient editor, CancellationToken ct)
    {
        var tree = (await editor.CallAsync("editor.ui_tree", new JsonObject(), ct).ConfigureAwait(false))!.AsObject();
        var scale = Dbl(tree["scale"], 1.0);
        var flat = new List<JsonObject>();
        if (tree["nodes"] is JsonArray roots)
            Flatten(roots, flat);
        return (scale, flat);
    }

    private static void Flatten(JsonArray list, List<JsonObject> output)
    {
        foreach (var item in list)
        {
            if (item is not JsonObject obj) continue;
            output.Add(obj);
            if (obj["children"] is JsonArray kids)
                Flatten(kids, output);
        }
    }

    private static async Task<(double X, double Y)> CenterOfAsync(
        ProtocolClient editor,
        string role,
        Func<IReadOnlyList<JsonObject>, JsonObject?>? pick,
        CancellationToken ct)
    {
        var (scale, flat) = await ReadUiTreeAsync(editor, ct).ConfigureAwait(false);
        var chosen = pick is not null
            ? pick(flat)
            : flat.FirstOrDefault(n => StrEq(n["role"], role));
        if (chosen?["rect"] is not JsonObject rect)
            throw new IcicleError(IcicleErrorCodes.NotFound, $"No UI node of role \"{role}\" in the Editor.");
        var cx = (Dbl(rect["x"]) + Dbl(rect["width"]) * 0.5) * scale;
        var cy = (Dbl(rect["y"]) + Dbl(rect["height"]) * 0.5) * scale;
        return (cx, cy);
    }

    private static double Dbl(JsonNode? node, double fallback = 0.0) =>
        JsonSchemaValidator.TryGetDouble(node, out var d) ? d : fallback;

    private static bool StrEq(JsonNode? node, string expected) =>
        JsonSchemaValidator.TryGetString(node, out var s) && string.Equals(s, expected, StringComparison.Ordinal);

    private static bool EndsWithId(JsonObject node, string suffix) =>
        JsonSchemaValidator.TryGetString(node["id"], out var id) && id.EndsWith(suffix, StringComparison.Ordinal);

    /// <summary>Creates a self-contained C# 3D demo project inside <paramref name="dir"/> without touching <c>Examples/</c> or <c>Templates/</c>.</summary>
    internal static string WriteSelfContainedDemoProject(string dir)
    {
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        Directory.CreateDirectory(Path.Combine(dir, "assets", "scenes"));
        Directory.CreateDirectory(Path.Combine(dir, "assets", "meshes"));
        Directory.CreateDirectory(Path.Combine(dir, "assets", "textures"));
        Directory.CreateDirectory(Path.Combine(dir, "assets", "animations"));

        File.WriteAllText(Path.Combine(dir, ProjectManifestCodec.FileName), """
            format = "icicle.project@2"
            game = "icicle.script:src/DemoGame.cs"
            startScene = "icicle.scene:assets/scenes/main.scene"
            assets = "assets"
            code = "src"
            
            [settings]
            storageId = "7d343c3e6af743e69a0affe3b04021fb"
            """, Utf8NoBom);

        File.WriteAllText(Path.Combine(dir, "src", "DemoGame.cs"), """
            using Icicle.Core;

            public static class DemoGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.editor_shot_demo");
            }
            """, Utf8NoBom);

        File.WriteAllBytes(Path.Combine(dir, "assets", "meshes", "cube.glb"), BuildUnitCubeGlb());
        File.WriteAllBytes(Path.Combine(dir, "assets", "textures", "checker.png"), BuildCheckerPng());
        File.WriteAllText(Path.Combine(dir, "assets", "animations", "idle.anim"), """
            duration = 1.0

            [targetPaths]
            "0" = "root"

            [[channels]]
            target = 0
            path = "translation"
            interpolation = "linear"
            times = [0.0, 1.0]
            values = [0.0, 0.0, 0.0, 0.0, 0.25, 0.0]
            """, Utf8NoBom);
        File.WriteAllText(Path.Combine(dir, "assets", "animations", "hero.animgraph"), """
            format = "icicle.animationGraph@1"
            defaultState = "idle"

            [[parameters]]
            name = "speed"
            type = "float"

            [[states]]
            name = "idle"
            clip = "icicle.animationClip:assets/animations/idle.anim"

            [[states]]
            name = "run"
            clip = "icicle.animationClip:assets/animations/idle.anim"
            speed = 1.5

            [[transitions]]
            from = "idle"
            to = "run"
            duration = 0.2
            [[transitions.conditions]]
            param = "speed"
            op = "gt"
            value = 0.2
            """, Utf8NoBom);

        File.WriteAllText(Path.Combine(dir, "assets", "scenes", "main.scene"), """
            format = "icicle.scene@1"

            [components]
            "icicle.Camera" = 1
            "icicle.DirectionalLight" = 1
            "icicle.MeshRenderer" = 1
            "icicle.Transform" = 1

            [[entities]]
            id = "camera"

            [entities.components."icicle.Camera"]
            path = "icicle.forwardPlus"
            clearColor = [0.10, 0.16, 0.25, 1.0]

            [entities.components."icicle.Transform"]
            translation = [0.0, 1.8, 4.2]
            rotation = [-0.18, 0.0, 0.0, 0.983667]

            [[entities]]
            id = "sun"

            [entities.components."icicle.DirectionalLight"]
            color = [1.0, 0.97, 0.92]
            intensity = 3.2

            [entities.components."icicle.Transform"]
            rotation = [-0.382683, 0.270598, 0.112, 0.876]

            [[entities]]
            id = "ground"

            [entities.components."icicle.MeshRenderer"]
            mesh = "icicle.mesh:assets/meshes/cube.glb#mesh/Cube"

            [entities.components."icicle.Transform"]
            translation = [0.0, -0.05, 0.0]
            scale = [6.0, 0.1, 6.0]

            [[entities]]
            id = "cube"

            [entities.components."icicle.MeshRenderer"]
            mesh = "icicle.mesh:assets/meshes/cube.glb#mesh/Cube"

            [entities.components."icicle.Transform"]
            translation = [0.0, 0.6, 0.0]
            rotation = [0.0, 0.34202, 0.0, 0.939693]
            """, Utf8NoBom);

        return dir;
    }

    private static byte[] BuildCheckerPng()
    {
        const int size = 16;
        var rgba = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var light = ((x / 4) + (y / 4)) % 2 == 0;
                var o = (y * size + x) * 4;
                rgba[o] = light ? (byte)110 : (byte)42;
                rgba[o + 1] = light ? (byte)165 : (byte)64;
                rgba[o + 2] = light ? (byte)215 : (byte)96;
                rgba[o + 3] = 255;
            }
        }
        return PngCodec.Encode(new RgbaImage(size, size, rgba));
    }

    /// <summary>Builds a minimal valid binary glTF 2.0 (GLB) containing a unit cube mesh named <c>Cube</c>.</summary>
    private static byte[] BuildUnitCubeGlb()
    {
        const float h = 0.5f;
        float[] positions =
        [
            // +Z
            -h, -h,  h,   h, -h,  h,   h,  h,  h,  -h,  h,  h,
            // -Z
             h, -h, -h,  -h, -h, -h,  -h,  h, -h,   h,  h, -h,
            // +X
             h, -h,  h,   h, -h, -h,   h,  h, -h,   h,  h,  h,
            // -X
            -h, -h, -h,  -h, -h,  h,  -h,  h,  h,  -h,  h, -h,
            // +Y
            -h,  h,  h,   h,  h,  h,   h,  h, -h,  -h,  h, -h,
            // -Y
            -h, -h, -h,   h, -h, -h,   h, -h,  h,  -h, -h,  h,
        ];
        float[] normals =
        [
            0, 0, 1,  0, 0, 1,  0, 0, 1,  0, 0, 1,
            0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1,
            1, 0, 0,  1, 0, 0,  1, 0, 0,  1, 0, 0,
            -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0,
            0, 1, 0,  0, 1, 0,  0, 1, 0,  0, 1, 0,
            0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0,
        ];
        ushort[] indices =
        [
            0, 1, 2, 0, 2, 3,
            4, 5, 6, 4, 6, 7,
            8, 9, 10, 8, 10, 11,
            12, 13, 14, 12, 14, 15,
            16, 17, 18, 16, 18, 19,
            20, 21, 22, 20, 22, 23,
        ];

        var posBytes = positions.Length * sizeof(float);
        var normBytes = normals.Length * sizeof(float);
        var idxBytes = indices.Length * sizeof(ushort);
        var binLen = posBytes + normBytes + idxBytes;
        var binPadded = (binLen + 3) & ~3;
        var bin = new byte[binPadded];

        for (var i = 0; i < positions.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(i * 4, 4), positions[i]);
        for (var i = 0; i < normals.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(posBytes + i * 4, 4), normals[i]);
        for (var i = 0; i < indices.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(posBytes + normBytes + i * 2, 2), indices[i]);

        var gltf = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["buffers"] = new JsonArray((JsonNode)new JsonObject { ["byteLength"] = binLen }),
            ["bufferViews"] = new JsonArray(
                (JsonNode)new JsonObject { ["buffer"] = 0, ["byteOffset"] = 0, ["byteLength"] = posBytes, ["target"] = 34962 },
                (JsonNode)new JsonObject { ["buffer"] = 0, ["byteOffset"] = posBytes, ["byteLength"] = normBytes, ["target"] = 34962 },
                (JsonNode)new JsonObject { ["buffer"] = 0, ["byteOffset"] = posBytes + normBytes, ["byteLength"] = idxBytes, ["target"] = 34963 }),
            ["accessors"] = new JsonArray(
                (JsonNode)new JsonObject
                {
                    ["bufferView"] = 0,
                    ["componentType"] = 5126,
                    ["count"] = 24,
                    ["type"] = "VEC3",
                    ["min"] = new JsonArray(-0.5, -0.5, -0.5),
                    ["max"] = new JsonArray(0.5, 0.5, 0.5),
                },
                (JsonNode)new JsonObject
                {
                    ["bufferView"] = 1,
                    ["componentType"] = 5126,
                    ["count"] = 24,
                    ["type"] = "VEC3",
                },
                (JsonNode)new JsonObject
                {
                    ["bufferView"] = 2,
                    ["componentType"] = 5123,
                    ["count"] = 36,
                    ["type"] = "SCALAR",
                }),
            ["materials"] = new JsonArray(
                (JsonNode)new JsonObject
                {
                    ["name"] = "Default",
                    ["pbrMetallicRoughness"] = new JsonObject
                    {
                        ["baseColorFactor"] = new JsonArray(0.32, 0.66, 0.92, 1.0),
                        ["metallicFactor"] = 0.15,
                        ["roughnessFactor"] = 0.45,
                    },
                }),
            ["meshes"] = new JsonArray(
                (JsonNode)new JsonObject
                {
                    ["name"] = "Cube",
                    ["primitives"] = new JsonArray(
                        (JsonNode)new JsonObject
                        {
                            ["attributes"] = new JsonObject { ["POSITION"] = 0, ["NORMAL"] = 1 },
                            ["indices"] = 2,
                            ["material"] = 0,
                        }),
                }),
            ["nodes"] = new JsonArray((JsonNode)new JsonObject { ["name"] = "Cube", ["mesh"] = 0 }),
            ["scenes"] = new JsonArray((JsonNode)new JsonObject { ["nodes"] = new JsonArray(0) }),
            ["scene"] = 0,
        };

        var jsonRaw = Utf8NoBom.GetBytes(JsonUtil.ToCompactJson(gltf));
        var jsonPadded = (jsonRaw.Length + 3) & ~3;
        var total = 12 + 8 + jsonPadded + 8 + binPadded;
        var glb = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), 0x46546C67u); // "glTF"
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)total);

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12, 4), (uint)jsonPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16, 4), 0x4E4F534Au); // "JSON"
        jsonRaw.CopyTo(glb.AsSpan(20));
        for (var i = jsonRaw.Length; i < jsonPadded; i++) glb[20 + i] = (byte)' ';

        var binOff = 20 + jsonPadded;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binOff, 4), (uint)binPadded);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binOff + 4, 4), 0x004E4942u); // "BIN\0"
        bin.CopyTo(glb.AsSpan(binOff + 8));
        return glb;
    }

    private static IUserPreferenceStore CreateRecentPreferences(IUserPreferenceStore? themes, string existingProject)
    {
        var now = DateTimeOffset.UtcNow;
        var parent = Path.GetDirectoryName(existingProject) ?? existingProject;
        var entries = new JsonArray(
            (JsonNode)new JsonObject { ["path"] = existingProject, ["opened"] = now.AddHours(-2).ToString("O") },
            (JsonNode)new JsonObject { ["path"] = Path.Combine(parent, "old-project"), ["opened"] = now.AddDays(-58).ToString("O") });
        return new InMemoryRecentStore(themes, new JsonObject { ["projects"] = entries });
    }

    private static void DeleteDirectoryBestEffort(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(25);
            }
        }
    }

    private sealed class InMemoryRecentStore(IUserPreferenceStore? themes, JsonObject recentDoc) : IUserPreferenceStore
    {
        private readonly Dictionary<Editor.PreferenceFile, JsonObject> _files = new()
        {
            [Editor.PreferenceFile.Recent] = recentDoc,
        };

        public Task<JsonObject> ReadSettingsAsync(Editor.PreferenceFile file = Editor.PreferenceFile.Settings) =>
            Task.FromResult(_files.TryGetValue(file, out var doc) ? (JsonObject)doc.DeepClone() : new JsonObject());

        public Task<bool> WriteSettingAsync(string table, string key, JsonNode? value, Editor.PreferenceFile file = Editor.PreferenceFile.Settings) =>
            Task.FromResult(true);

        public Task WriteSettingsAsync(JsonObject doc, Editor.PreferenceFile file)
        {
            _files[file] = (JsonObject)doc.DeepClone();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<UserThemeFile>> ListThemesAsync() =>
            themes is not null ? themes.ListThemesAsync() : Task.FromResult<IReadOnlyList<UserThemeFile>>([]);

        public Task<string> WriteThemeAsync(string id, string text) =>
            themes is not null ? themes.WriteThemeAsync(id, text) : Task.FromResult(id);

        public Task DeleteThemeAsync(string id) =>
            themes is not null ? themes.DeleteThemeAsync(id) : Task.CompletedTask;
    }
}
