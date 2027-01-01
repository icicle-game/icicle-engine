using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Editor;
using Icicle.Editor.I18n;
using Icicle.Gpu;
using Icicle.Host.Native;
using Icicle.UI.Icons;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Cli;

public sealed record StudioLaunch(
    string? Theme = null,
    string? Density = null,
    string? Locale = null,
    double? UiScale = null);

/// <param name="Players">One for each who plays, which differ in their scripts alone.</param>
public sealed record ParsedRunCommand(
    IReadOnlyList<RunOptions> Players,
    string? LogFile,
    string? ReportFile);

public sealed record ParsedServeCommand(
    AppLaunchInputs App,
    HttpServeOptions? Http,
    bool ReadOnly);

public sealed record ParsedDesktopCommand(
    AppLaunchInputs App,
    WindowLaunch Window,
    HttpServeOptions? Http,
    bool ReadOnly,
    string? RecordPath = null);

public sealed record EditorLaunch(
    AppLaunchInputs App,
    HttpServeOptions? Http,
    bool ReadOnly,
    StudioLaunch Studio,
    WindowLaunch? Window);

public sealed record EditorShotLaunch(
    string? ProjectDir,
    bool Demo,
    string OutDir,
    IReadOnlyList<string> Themes,
    int Width,
    int Height,
    double UiScale,
    IReadOnlyList<double>? Scales,
    IReadOnlyList<string> Locales,
    IReadOnlyList<string> States,
    GpuAdapterPreference Adapter,
    bool HideStats);

/// <summary>Parses and documents CLI flags shared across all <c>icicle</c> commands.</summary>
public static partial class Launch
{
    public static IReadOnlyList<string> EditorShotStates { get; } =
    [
        "default", "selected", "hover", "tooltip", "focus", "palette", "console", "toast",
        "animate", "anim-graph", "vfx", "vfx-graph", "menu", "menu-scroll", "palette-assets", "palette-help",
        "layout-pick", "drag", "drag-row", "start", "fields", "timeline", "cutscene", "cutscene-shot", "material",
        "theme-editor", "play", "settings", "keymap", "settings-viewport", "project-settings", "project-rendering", "publish",
        "field-menu", "assets", "code", "prototype", "console-editor", "play-viewport", "play-past", "stats",
    ];

    /// <summary>The Project Templates <c>new</c> and the Start Screen offer, in display order, each with its icon.</summary>
    public static IReadOnlyList<OfferedProject> Templates { get; } =
    [
        new("empty", IconName.Scene),
        new("3d", IconName.Mesh),
        new("2d", IconName.Sprite),
        new("first-person", IconName.Camera),
        new("third-person", IconName.Avatar),
        new("platformer", IconName.Grid),
    ];

    /// <summary>The Examples they offer.</summary>
    public static IReadOnlyList<OfferedProject> Examples { get; } =
    [
        new("star-catch", IconName.Sprite, IsExample: true),
        new("tidal-station", IconName.Scene, IsExample: true),
        new("dawn-cloister", IconName.LightDirectional, IsExample: true),
        new("night-watch", IconName.Avatar, IsExample: true),
        new("lantern-trail", IconName.Game, IsExample: true),
        new("lake-lights", IconName.LightPoint, IsExample: true),
        new("cliff-gate", IconName.Model, IsExample: true),
        new("crowd", IconName.Skeleton, IsExample: true),
        new("physics-pile", IconName.RigidBody, IsExample: true),
        new("orrery", IconName.Orbit, IsExample: true),
        new("swarm", IconName.ForceField, IsExample: true),
        new("feature-gallery", IconName.ViewGrid, IsExample: true),
        new("benchmark", IconName.Profiler, IsExample: true),
    ];

    public static IReadOnlyList<FlagSpec> HttpFlags { get; } =
    [
        new("http", "Serves the Inspection Protocol on this machine; port 15710 by default, 0 picks a free one", "[[host:]port]"),
        new("read-only", "Refuses write and control methods over the protocol", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> StudioFlags { get; } =
    [
        new("theme", "The Editor's Theme, for this session", "<id>"),
        new("density", "The Editor's density, for this session", "default|compact"),
        new("locale", $"The Editor's language, for this session: {string.Join(", ", EditorLocales.All)}", "<tag>"),
        new("ui-scale", "The Editor's UI scale, for this session", "<0.75..2>"),
    ];

    public static IReadOnlyList<FlagSpec> RunFlags { get; } =
    [
        .. LaunchFlags.Start,
        new("frames", "Steps to run; the Run Script's last frame by default, or 1", "<n>"),
        new("dt", "Seconds per Step; 1/60 by default", "<seconds>"),
        new("script", "A Run Script, or the recording of a published game that failed; with --players one for each, in their order", "<file>", Multiple: true),
        new("players", "How many play the game together, each in an App of its own and without a delay; it fails at the first difference between their Worlds", "<n>"),
        new("shot", "Screenshots a frame", "<frame>[:name]", Multiple: true),
        new("out", "Where shots are written, relative to the Project; .icicle/out by default", "<dir>"),
        new("golden", "The Golden Images shots are compared with", "<dir>"),
        new("tolerance", "How far a shot may be from its Golden Image", "<threshold>,<ratio>"),
        new("expect-hash", "The World Hash the run must end with", "<hash>"),
        new("hash-every", "Records the World Hash of every n-th frame, for icicle diff", "<n>"),
        new("draw-every", "Draws only every n-th frame and those that an input or a call needs; the World comes out the same", "<n>"),
        new("sync-test", "Goes back n Steps after every Step, plays them again and fails when the World comes out different: it finds what a game keeps outside of it", "<n>"),
        new("save", "Where to write the end Scene", "<file>"),
        new("read-only", "Refuses write and control methods during the Run Script", IsBoolean: true),
        new("log", "Where to write the log; stderr by default", "<file>"),
        new("report", "Where to copy the Run Result to", "<file>"),
    ];

    public static IReadOnlyList<FlagSpec> ServeFlags { get; } =
    [
        .. LaunchFlags.Start,
        .. HttpFlags,
        new("stdio", "Serves over stdio, as without --http", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> DesktopFlags { get; } =
    [
        .. LaunchFlags.Start,
        .. LaunchFlags.Window,
        .. HttpFlags,
        new("record", "Records Play input, timing and World Hashes in a Run Script", "<file.run>"),
    ];

    public static IReadOnlyList<FlagSpec> HeadlessEditorFlags { get; } =
    [
        .. LaunchFlags.Start,
        .. HttpFlags,
        .. StudioFlags,
        new("serve", "Serves the Editor over HTTP without a window, so it takes no window flags", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> EditorFlags { get; } =
    [
        .. HeadlessEditorFlags,
        .. LaunchFlags.Window,
        new("no-http", "Disables the local HTTP inspection endpoint in windowed mode", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> EditorShotFlags { get; } =
    [
        new("demo", "Shoots the 3D Project Template", IsBoolean: true),
        new("out", "Where to write the screenshots", "<dir>"),
        new("theme", $"User Theme ids, or built-in ones, all of these by default: {string.Join(", ", UiThemes.BuiltinThemes.Select(static t => t.Id))}", "<id>[,<id>]|all"),
        new("size", "1600x900 by default", "<width>x<height>"),
        new("ui-scale", "The Editor's UI scale, 0.75 to 2; 1 by default", "<factor>"),
        new("scale", "Shoots <size> logical pixels at each UI scale to <out>/<theme>-<state>@<s>x.png", "<s>[,<s>]"),
        new("locale", $"en-US by default; one of {string.Join(", ", EditorLocales.All)}", "<tag>[,<tag>]|all"),
        new("state", $"default by default; one of {string.Join(", ", EditorShotStates)}", "<state>[,<state>]"),
        new("adapter", "software by default", "software|hardware"),
        new("hide-stats", "Hides the FPS/frame stats overlay", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> SchemaFlags { get; } =
    [
        .. LaunchFlags.App,
        new("out", "Writes the schema JSON to a file instead of stdout", "<file>"),
    ];

    public static IReadOnlyList<FlagSpec> BakeFlags { get; } =
    [
        new("out", "Where to bake into; <dir>/dist by default", "<dir>"),
        new("timestamp", "Positive 64-bit build timestamp (Int64); current UTC Unix ms by default", "<int64>"),
    ];

    public static IReadOnlyList<FlagSpec> PublishFlags { get; } =
    [
        new("target", "desktop (default) or web bundle, android or ios project", "<desktop|web|android|ios>"),
        new("profile", "aot (full AOT, default) or split (desktop only: R2R engine + game DLL in content/*.icpak)", "<aot|split>"),
        new("out", "Where to write the published bundle; <projectDir>/release by default", "<dir>"),
        new("name", "Name of the published bundle; the Project folder name by default", "<name>"),
        new("timestamp", "Positive 64-bit base content pack build timestamp (Int64); current UTC Unix ms by default", "<int64>"),
        new("rid", "Target runtime identifier for desktop bundles (e.g. linux-x64, win-x64, osx-arm64)", "<rid>"),
        new("no-bake", "Skip baking Assets before publishing (desktop aot only)", IsBoolean: true),
        new("wasm-threads", "Enable WebAssembly multithreading (WasmEnableThreads); web bundles only", IsBoolean: true),
        new("include-fonts", "Always link built-in embedded fonts even without detected UI/text usage", IsBoolean: true),
        new("dev-console", "Let players open the Dev Console with ` and change settings of the running game; links the built-in fonts", IsBoolean: true),
        new("no-splash", "Do not show the logo and the name of the engine while the game starts", IsBoolean: true),
        new("no-crash-recordings", "Keep no recording on the computer of the player when the game fails (desktop only)", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> PatchFlags { get; } =
    [
        new("base", "Base bundle directory (containing content/*.icpak), directory of *.icpak files, or single .icpak path (optional when using --asset/--assembly/--delete)", "<path>"),
        new("out", "Output directory (writes patch-<timestamp>.icpak) or explicit *.icpak file path", "<path>"),
        new("asset", "Asset file path or directory prefix to include selectively (repeatable; rejects .cs source files)", "<path|dir/>", Multiple: true),
        new("assembly", "Compiled customer assembly (*.dll) to include selectively at assembly granularity (repeatable)", "<Name.dll>", Multiple: true),
        new("delete", "Explicit deleted tombstone (asset path or *.dll assembly name; repeatable)", "<path|Name.dll>", Multiple: true),
        new("timestamp", "Positive 64-bit build timestamp (Int64; strictly greater than base highest when --base is set; current UTC Unix ms by default)", "<int64>"),
        new("name", "Bundle name override (defaults to base gameEntry assembly stem or Project folder name)", "<name>"),
        new("assets-only", "Diff and package Assets only without rebuilding customer assemblies", IsBoolean: true),
        new("include-fonts", "Always link built-in embedded fonts when building customer assemblies", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> PreviewFlags { get; } =
    [
        new("port", "Port to bind; 4173 by default (0 picks a free port)", "<port>"),
        new("host", "Host to bind; 127.0.0.1 by default", "<host>"),
    ];

    public static IReadOnlyList<FlagSpec> RelayFlags { get; } =
    [
        new("port", "Port to listen on; 7777 by default (0 picks a free port)", "<port>"),
        new("host", "Address of this computer to listen on; 127.0.0.1 by default, which only this computer reaches, and 0.0.0.0 is every network", "<address>"),
    ];

    public static IReadOnlyList<FlagSpec> IdsFlags { get; } =
    [
        new("list", "Print the Asset Id of each file instead", IsBoolean: true),
        new("check", "Write nothing: list what is left to settle, broken references and a missing storage ID too, and exit 1 if any is", IsBoolean: true),
        new("fix", "Give project.icicle a storage ID if it has none, and let the file with the shortest path keep an Asset Id several files came with", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> RpcFlags { get; } =
    [
        new("url", "The App's endpoint, or auto[/<appId>] for the Project's Endpoint File's; port 15710 by default", "<endpoint>"),
        new("project", "The Project --url auto reads; the working directory by default", "<dir>"),
        new("timeout", "How long to wait for the answer", "<ms>"),
        new("stdin", "Read params JSON from stdin instead of a positional argument", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> NewFlags { get; } =
    [
        new("template", $"The Project Template to start from: {CliFlagParser.OrList(Templates.Select(t => t.Slug).ToArray())}; 3d by default", "<name>"),
        new("example", $"The Example to copy instead: {CliFlagParser.OrList(Examples.Select(e => e.Slug).ToArray())}", "<name>"),
    ];

    public static IReadOnlyList<FlagSpec> ThemeFlags { get; } =
    [
        new("json", "Prints JSON", IsBoolean: true),
        new("extends", "Parent theme id for `theme init`", "<id>"),
        new("mode", "Base mode for `theme init` (dark or light)", "dark|light"),
        new("name", "Display name for `theme init`", "<text>"),
        new("out", "Output file path for `theme init`", "<file>"),
    ];

    public static IReadOnlyList<FlagSpec> BenchFlags { get; } =
    [
        .. LaunchFlags.Start,
        new("suite", "Micro-benchmark id, category prefix (e.g. ecs, physics, importer, ui, text), or all", "<name|all>", Multiple: true),
        new("stress", "Loads of the Benchmark Example, comma-separated, or all", "<name|all>", Multiple: true),
        new("tier", "Pressure tier: smoke, heavy or extreme; smoke by default", "smoke|heavy|extreme"),
        new("warmup", "Warmup iterations or frames before measurement", "<n>"),
        new("iterations", "Measured iterations for micro-benchmarks", "<n>"),
        new("frames", "Measured Steps for Project benchmarks", "<n>"),
        new("dt", "Seconds per Step for Project benchmarks; 1/60 by default", "<seconds>"),
        new("pass-timing", "Enables per-pass GPU timestamp queries when supported", IsBoolean: true),
        new("gpu-sync", "Waits for submitted GPU work after each measured Step", IsBoolean: true),
        new("list", "Lists the micro-benchmarks and the loads of the Benchmark Example as JSON", IsBoolean: true),
        new("out", "Writes the JSON benchmark report to a file", "<file>"),
        new("markdown", "Writes a Markdown summary report to a file", "<file>"),
        new("compare", "Compares results against a previously saved JSON benchmark report", "<baseline.json>"),
    ];

    /// <summary>Turns bare <c>--http</c> (not followed by <c>[host:]port</c>) into <c>--http=15710</c>.</summary>
    public static string[] WithHttpDefault(IReadOnlyList<string> args)
    {
        var result = new string[args.Count];
        var afterTerminator = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
                afterTerminator = true;
            if (!afterTerminator && arg == "--http")
            {
                var next = i + 1 < args.Count ? args[i + 1] : string.Empty;
                result[i] = HttpArgLookaheadRegex().IsMatch(next) ? arg : $"--http={InspectionTransport.DefaultHttpPort}";
            }
            else
            {
                result[i] = arg;
            }
        }
        return result;
    }

    public static string? ProjectDirOf(IReadOnlyList<string> positionals)
    {
        if (positionals.Count > 1)
            throw CliFlagParser.UsageError($"Unexpected arguments after the Project: {string.Join(' ', positionals.Skip(1))}.");
        return positionals.Count == 1 ? positionals[0] : null;
    }

    public static string GameOf(IReadOnlyList<string> positionals)
    {
        if (positionals.Count == 0)
            throw CliFlagParser.UsageError("Name the Game module or Project directory, as in `icicle run Game.cs`.");
        if (positionals.Count > 1)
            throw CliFlagParser.UsageError($"Unexpected arguments after the Game: {string.Join(' ', positionals.Skip(1))}.");
        return positionals[0];
    }

    public static double ParseUiScale(string flag, string text) => CliFlagParser.NumberIn(flag, text, 0.75, 2.0);

    public static HttpServeOptions? ParseHttp(ParsedFlagBag bag)
    {
        var text = bag.GetString("http");
        if (text is null) return null;
        var port = ParseHttpPort(text);
        return new HttpServeOptions(port, bag.GetBool("read-only"));
    }

    public static int ParseHttpPort(string text)
    {
        var m = HttpHostPortRegex().Match(text);
        if (!m.Success ||
            !int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port > 65535)
        {
            throw CliFlagParser.UsageError($"--http takes [host:]port, not \"{text}\".");
        }
        var host = m.Groups[1].Success ? m.Groups[1].Value : string.Empty;
        if (host.Length > 0 &&
            !string.Equals(host, "127.0.0.1", StringComparison.Ordinal) &&
            !string.Equals(host, "localhost", StringComparison.Ordinal))
        {
            throw CliFlagParser.UsageError($"--http serves only this machine, at 127.0.0.1, not \"{host}\".");
        }
        return port;
    }

    public static ShotRequest ParseShot(string text)
    {
        var m = ShotRegex().Match(text);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var frame))
            throw CliFlagParser.UsageError($"--shot takes <frame>[:name], not \"{text}\".");
        var name = m.Groups[2].Success ? m.Groups[2].Value : null;
        return new ShotRequest(frame, name);
    }

    public static ImageTolerance ParseTolerance(string text)
    {
        var parts = text.Split(',');
        if (parts.Length != 2 ||
            !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio) ||
            !(threshold >= 0.0 && double.IsFinite(threshold) && ratio >= 0.0 && double.IsFinite(ratio)))
        {
            throw CliFlagParser.UsageError($"--tolerance takes <threshold>,<ratio>, not \"{text}\".");
        }
        return new ImageTolerance(threshold, ratio);
    }

    public static ParsedRunCommand ParseRun(IReadOnlyList<string> args)
    {
        var bag = CliFlagParser.ParseArgs(args, RunFlags);
        var launch = LaunchFlags.ParseStart(bag, GameOf(bag.Positionals));
        var hashEvery = CliFlagParser.WholeInt32("hash-every", bag.GetString("hash-every"));
        if (hashEvery == 0)
            throw CliFlagParser.UsageError("--hash-every must be at least 1.");
        var drawEvery = CliFlagParser.WholeInt32("draw-every", bag.GetString("draw-every")) ?? 1;
        if (drawEvery == 0)
            throw CliFlagParser.UsageError("--draw-every must be at least 1.");
        var syncTest = CliFlagParser.WholeInt32("sync-test", bag.GetString("sync-test"));
        if (syncTest == 0)
            throw CliFlagParser.UsageError("--sync-test must be at least 1.");

        var scripts = bag.GetList("script") ?? [];
        var players = CliFlagParser.WholeInt32("players", bag.GetString("players")) ?? 1;
        if (players is < 1 or > 8) throw CliFlagParser.UsageError("--players must be from 1 to 8.");
        if (scripts.Count > players) throw CliFlagParser.UsageError(players == 1 ? "Give one --script, or --players with one for each." : $"There are {scripts.Count} scripts for {players} players.");
        if (players > 1 && new[] { "dt", "save", "hash-every" }.FirstOrDefault(flag => bag.GetString(flag) is not null) is { } alone)
            throw CliFlagParser.UsageError($"--{alone} is for a game of one player.");

        var shotTexts = bag.GetList("shot");
        var shots = shotTexts?.Select(ParseShot).ToArray();
        var tolText = bag.GetString("tolerance");
        var dt = CliFlagParser.PositiveSeconds("dt", bag.GetString("dt")) ?? (1.0 / 60.0);

        var options = new RunOptions
        {
            Launch = launch,
            Frames = CliFlagParser.WholeInt32("frames", bag.GetString("frames")),
            Dt = dt,
            ScriptPath = scripts.FirstOrDefault(),
            Shots = shots,
            OutDir = bag.GetString("out") ?? ".icicle/out",
            GoldenDir = bag.GetString("golden"),
            Tolerance = tolText is null ? null : ParseTolerance(tolText),
            ExpectHash = bag.GetString("expect-hash"),
            HashEvery = hashEvery,
            DrawEvery = drawEvery,
            SyncTest = syncTest,
            SavePath = bag.GetString("save"),
            ReadOnly = bag.GetBool("read-only"),
        };

        return new ParsedRunCommand([.. Enumerable.Range(0, players).Select(i => options with { ScriptPath = scripts.ElementAtOrDefault(i) })], bag.GetString("log"), bag.GetString("report"));
    }

    public static ParsedServeCommand ParseServe(IReadOnlyList<string> args)
    {
        var bag = CliFlagParser.ParseArgs(WithHttpDefault(args), ServeFlags);
        var stdio = bag.GetBool("stdio");
        var http = ParseHttp(bag);
        if (stdio && http is not null)
            throw CliFlagParser.UsageError("Pick one of --stdio and --http.");
        var app = LaunchFlags.ParseStart(bag, GameOf(bag.Positionals));
        return new ParsedServeCommand(app, http, bag.GetBool("read-only"));
    }

    public static ParsedDesktopCommand ParseDesktop(IReadOnlyList<string> args, bool allowPositionals = true)
    {
        var bag = CliFlagParser.ParseArgs(WithHttpDefault(args), DesktopFlags);
        string? game = null;
        if (!allowPositionals)
        {
            if (bag.Positionals.Count > 0)
                throw CliFlagParser.UsageError($"Unexpected arguments: {string.Join(' ', bag.Positionals)}.");
        }
        else
        {
            game = GameOf(bag.Positionals);
        }

        var app = LaunchFlags.ParseStart(bag, game, defaultAdapter: GpuAdapterPreference.Hardware);
        var window = LaunchFlags.ParseWindow(bag);
        var record = bag.GetString("record");
        if (record is not null && (!record.EndsWith(".run", StringComparison.OrdinalIgnoreCase) || app.Mode != AppMode.Play))
            throw CliFlagParser.UsageError("--record expects a .run path in play mode.");
        return new ParsedDesktopCommand(app, window, ParseHttp(bag), bag.GetBool("read-only"), record);
    }

    public static async Task<EditorLaunch> ParseEditorAsync(
        IReadOnlyList<string> args,
        string? configDir = null,
        CancellationToken cancellationToken = default)
    {
        var isServe = args.TakeWhile(static a => a != "--").Contains("--serve", StringComparer.Ordinal);
        var bag = CliFlagParser.ParseArgs(WithHttpDefault(args), isServe ? HeadlessEditorFlags : EditorFlags);
        var http = ParseHttp(bag);
        var readOnly = bag.GetBool("read-only");
        var window = isServe ? null : LaunchFlags.ParseWindow(bag);
        var noHttp = !isServe && bag.GetBool("no-http");
        if (noHttp && http is not null)
            throw CliFlagParser.UsageError("Pick one of --http and --no-http.");

        var defaultHttp = isServe
            ? new HttpServeOptions(InspectionTransport.DefaultHttpPort, readOnly)
            : (noHttp || (window?.Headless ?? false) ? null : new HttpServeOptions(0, readOnly));

        var launchInputs = LaunchFlags.ParseStart(
            bag,
            ProjectDirOf(bag.Positionals),
            AppMode.Edit,
            isServe ? GpuAdapterPreference.Software : GpuAdapterPreference.Hardware);

        var studio = await ParseStudioAsync(bag, configDir, cancellationToken).ConfigureAwait(false);
        return new EditorLaunch(launchInputs, http ?? defaultHttp, readOnly, studio, window);
    }

    public static async Task<EditorShotLaunch> ParseEditorShotAsync(
        IReadOnlyList<string> args,
        string? configDir = null,
        CancellationToken cancellationToken = default)
    {
        var bag = CliFlagParser.ParseArgs(args, EditorShotFlags);
        var demo = bag.GetBool("demo");
        var project = ProjectDirOf(bag.Positionals);
        if (demo && project is not null)
            throw CliFlagParser.UsageError("Give either a Project directory or --demo, not both.");
        if (!demo && project is null)
            throw CliFlagParser.UsageError("Name the Project directory, or pass --demo.");

        var outDir = bag.GetString("out");
        if (string.IsNullOrEmpty(outDir))
            throw CliFlagParser.UsageError("Name the output directory with --out <dir>.");

        var sizeText = bag.GetString("size", "1600x900")!;
        var sizeMatch = SizeRegex().Match(sizeText);
        if (!sizeMatch.Success ||
            !int.TryParse(sizeMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var width) ||
            !int.TryParse(sizeMatch.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var height) ||
            width <= 0 || height <= 0)
        {
            throw CliFlagParser.UsageError($"--size takes <width>x<height>, not \"{sizeText}\".");
        }

        var uiScaleText = bag.GetString("ui-scale");
        var scaleText = bag.GetString("scale");
        if (uiScaleText is not null && scaleText is not null)
            throw CliFlagParser.UsageError("Pick one of --ui-scale and --scale.");
        var uiScale = uiScaleText is null ? 1.0 : ParseUiScale("ui-scale", uiScaleText);
        double[]? scales = null;
        if (scaleText is not null)
            scales = scaleText.Split(',').Select(s => ParseUiScale("scale", s)).ToArray();

        var themeArg = bag.GetString("theme", "all")!;
        IReadOnlyList<string> themes;
        if (string.Equals(themeArg, "all", StringComparison.Ordinal))
        {
            themes = UiThemes.BuiltinThemes.Select(static t => t.Id).ToArray();
        }
        else
        {
            var known = await ThemeCommand.ThemeIdsAsync(themeArg, configDir, cancellationToken).ConfigureAwait(false);
            var list = themeArg.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (list.Length == 0)
                throw CliFlagParser.UsageError($"--theme must not be empty.");
            foreach (var id in list)
                CliFlagParser.OneOf("theme", id, known);
            themes = list;
        }

        var localeArg = bag.GetString("locale", EditorLocales.EnUs)!;
        IReadOnlyList<string> locales;
        if (string.Equals(localeArg, "all", StringComparison.Ordinal))
        {
            locales = EditorLocales.All;
        }
        else
        {
            var list = localeArg.Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (list.Length == 0)
                throw CliFlagParser.UsageError("--locale must not be empty.");
            foreach (var loc in list)
                CliFlagParser.OneOf("locale", loc, EditorLocales.All);
            locales = list;
        }

        var stateArg = bag.GetString("state", "default")!;
        var stateList = stateArg.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (stateList.Length == 0)
            throw CliFlagParser.UsageError("--state must not be empty.");
        foreach (var st in stateList)
            CliFlagParser.OneOf("state", st, EditorShotStates);

        var adapterText = CliFlagParser.OneOf("adapter", bag.GetString("adapter", "software"), ["software", "hardware"]);
        var adapter = adapterText == "hardware" ? GpuAdapterPreference.Hardware : GpuAdapterPreference.Software;

        return new EditorShotLaunch(
            ProjectDir: project,
            Demo: demo,
            OutDir: outDir,
            Themes: themes,
            Width: width,
            Height: height,
            UiScale: uiScale,
            Scales: scales,
            Locales: locales,
            States: stateList,
            Adapter: adapter,
            HideStats: bag.GetBool("hide-stats"));
    }

    private static async Task<StudioLaunch> ParseStudioAsync(
        ParsedFlagBag bag,
        string? configDir,
        CancellationToken ct)
    {
        var theme = bag.GetString("theme");
        if (theme is not null)
        {
            var ids = await ThemeCommand.ThemeIdsAsync(theme, configDir, ct).ConfigureAwait(false);
            CliFlagParser.OneOf("theme", theme, ids);
        }
        var density = CliFlagParser.OneOf("density", bag.GetString("density"), ["default", "compact"]);
        var locale = CliFlagParser.OneOf("locale", bag.GetString("locale"), EditorLocales.All);
        var uiScaleText = bag.GetString("ui-scale");
        double? uiScale = uiScaleText is null ? null : ParseUiScale("ui-scale", uiScaleText);
        return new StudioLaunch(theme, density, locale, uiScale);
    }

    [GeneratedRegex(@"^(\S*:)?\d+$")]
    private static partial Regex HttpArgLookaheadRegex();

    [GeneratedRegex(@"^(?:(.*):)?(\d+)$")]
    private static partial Regex HttpHostPortRegex();

    [GeneratedRegex(@"^(\d+)(?::(.+))?$")]
    private static partial Regex ShotRegex();

    [GeneratedRegex(@"^(\d+)x(\d+)$")]
    private static partial Regex SizeRegex();
}
