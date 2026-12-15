using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Editor.I18n;
using Icicle.Gpu;
using Icicle.Host.Native;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Cli;

public sealed record ParsedAppFlags(
    AppMode? Mode = null,
    IReadOnlyList<string>? Without = null,
    IReadOnlyDictionary<string, JsonObject>? Configure = null,
    string? ScenePath = null,
    string? AssetsDir = null,
    uint? Seed = null,
    ExecutorMode? ExecutorMode = null,
    int? Threads = null,
    GpuAdapterPreference? Adapter = null,
    bool Baked = false)
{
    public AppLaunchInputs ToLaunchInputs(string? gamePath, GpuAdapterPreference defaultAdapter = GpuAdapterPreference.Software) =>
        new()
        {
            GamePath = gamePath,
            ScenePath = ScenePath,
            AssetsDir = AssetsDir,
            Mode = Mode ?? AppMode.Play,
            Without = Without,
            Configure = Configure,
            ExecutorMode = ExecutorMode ?? (Threads is > 1 ? Core.ExecutorMode.Parallel : Core.ExecutorMode.Single),
            Threads = Threads,
            Seed = Seed ?? 0u,
            GpuAdapter = Adapter ?? defaultAdapter,
            Baked = Baked,
        };
}

public sealed record WindowLaunch(
    bool Headless = false,
    string? Upscaler = null,
    UpscaleQuality? UpscaleQuality = null,
    double? UpscaleSharpness = null,
    int? MaxFrames = null,
    double? FixedDt = null,
    int? Width = null,
    int? Height = null,
    string? Title = null);

public sealed record StudioLaunch(
    string? Theme = null,
    string? Density = null,
    string? Locale = null,
    double? UiScale = null);

public sealed record ParsedRunCommand(
    RunOptions Options,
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
    public static IReadOnlyList<string> UpscalePreferences { get; } =
    [
        "auto", "none", "tsr", "wgsl-fsr1", "wgsl-fsr",
        "dlss", "fsr3", "fsr4", "xess", "directsr", "metalfx",
    ];

    public static IReadOnlyList<string> UpscaleQualities { get; } =
    [
        "nativeAA", "ultraQuality", "quality", "balanced", "performance", "ultraPerformance",
    ];

    public static IReadOnlyList<string> EditorShotStates { get; } =
    [
        "default", "selected", "hover", "tooltip", "focus", "palette", "console", "toast",
        "animate", "anim-graph", "vfx", "vfx-graph", "menu", "menu-scroll", "palette-assets", "palette-help",
        "layout-pick", "drag", "drag-row", "start", "fields", "timeline", "material",
        "theme-editor", "play", "settings", "keymap", "settings-viewport", "field-menu",
        "assets", "code", "prototype", "console-editor", "play-viewport", "stats",
    ];

    /// <summary>The Project Templates <c>new</c> and the Start Screen offer, in display order, each with its icon.</summary>
    public static IReadOnlyList<Icicle.Editor.ProjectTemplate> ProjectTemplates { get; } =
    [
        new("3d", "mesh"),
        new("2d", "sprite"),
        new("virtual-geometry", "model"),
        new("realtime-gi", "light-directional"),
        new("particles", "vfx"),
        new("glass-and-shadows", "light-spot"),
        new("pbr-env-probes", "material"),
        new("showcase", "scene"),
        new("crowd", "avatar"),
        new("orrery", "orbit"),
        new("swarm", "force-field"),
        new("physics-pile", "rigid-body"),
        new("hello", "game"),
        new("ui-upscale", "viewport"),
        new("world-streaming", "scene"),
        new("character-rig", "skeleton"),
        new("lantern-trail", "scene"),
        new("cliff-gate", "scene"),
        new("tidal-station", "scene"),
        new("stress-ecs-geometry", "model"),
        new("stress-particles", "vfx"),
        new("stress-physics", "rigid-body"),
        new("stress-sprites", "sprite"),
        new("stress-gi-lighting", "light-directional"),
        new("stress-ui-animation", "avatar"),
    ];

    public static IReadOnlyList<FlagSpec> AppFlags { get; } =
    [
        new("mode", "Runs Simulation Systems in play only", "edit|play"),
        new("without", "Leaves a Plugin out", "<plugin>", Multiple: true),
        new("config", "A Plugin's config", "<plugin>=<JSON object>", Multiple: true),
        new("configure", "Alias for --config", "<plugin>=<JSON object>", Multiple: true, AliasOf: "config"),
    ];

    public static IReadOnlyList<FlagSpec> StartFlags { get; } =
    [
        .. AppFlags,
        new("scene", "A Scene file from the Project root, or the working directory for a Game module; the start Scene by default", "<file>"),
        new("assets", "The directory of the assets, from the working directory; the Project's by default", "<dir>"),
        new("baked", "Requires pre-packaged content/*.icpak archives", IsBoolean: true),
        new("seed", "The random seed; 0 by default", "<n>"),
        new("executor", "auto, single or parallel", "auto|single|parallel"),
        new("threads", "Task Pool Workers; more than 1 picks the Parallel Executor", "<n>"),
        new("adapter", "The GPU; hardware by default in a native window, else software", "software|hardware"),
    ];

    public static IReadOnlyList<FlagSpec> HttpFlags { get; } =
    [
        new("http", "Serves the Inspection Protocol on this machine; port 15710 by default, 0 picks a free one", "[[host:]port]"),
        new("read-only", "Refuses write and control methods over the protocol", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> WindowFlags { get; } =
    [
        new("headless", "Hides the native window", IsBoolean: true),
        new("upscaler", OrList(UpscalePreferences), "<upscaler>"),
        new("quality", OrList(UpscaleQualities), "<preset>"),
        new("sharpness", "The upscaler's sharpening", "<0..1>"),
        new("frames", "Closes after n frames", "<n>"),
        new("dt", "Seconds per frame; real time by default", "<seconds>"),
        new("width", "The window's width", "<pixels>"),
        new("height", "The window's height", "<pixels>"),
        new("title", "The window's title", "<text>"),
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
        .. StartFlags,
        new("frames", "Steps to run; the Run Script's last frame by default, or 1", "<n>"),
        new("dt", "Seconds per Step; 1/60 by default", "<seconds>"),
        new("script", "A Run Script", "<file>"),
        new("shot", "Screenshots a frame", "<frame>[:name]", Multiple: true),
        new("out", "Where shots are written; .icicle/out by default", "<dir>"),
        new("golden", "The Golden Images shots are compared with", "<dir>"),
        new("tolerance", "How far a shot may be from its Golden Image", "<threshold>,<ratio>"),
        new("expect-hash", "The World Hash the run must end with", "<hash>"),
        new("hash-every", "Records the World Hash of every n-th frame, for icicle diff", "<n>"),
        new("save", "Where to write the end Scene", "<file>"),
        new("read-only", "Refuses write and control methods during the Run Script", IsBoolean: true),
        new("log", "Where to write the log; stderr by default", "<file>"),
        new("report", "Where to copy the Run Result to", "<file>"),
    ];

    public static IReadOnlyList<FlagSpec> ServeFlags { get; } =
    [
        .. StartFlags,
        .. HttpFlags,
        new("stdio", "Serves over stdio, as without --http", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> DesktopFlags { get; } =
    [
        .. StartFlags,
        .. WindowFlags,
        .. HttpFlags,
        new("record", "Records Play input, timing and World Hashes in a Run Script", "<file.run>"),
    ];

    public static IReadOnlyList<FlagSpec> HeadlessEditorFlags { get; } =
    [
        .. StartFlags,
        .. HttpFlags,
        .. StudioFlags,
        new("serve", "Serves the Editor over HTTP without a window, so it takes no window flags", IsBoolean: true),
    ];

    public static IReadOnlyList<FlagSpec> EditorFlags { get; } =
    [
        .. HeadlessEditorFlags,
        .. WindowFlags,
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
        .. AppFlags,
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
        new("threads", "Enable WebAssembly multithreading (WasmEnableThreads) for web bundles", IsBoolean: true),
        new("include-fonts", "Always link built-in embedded fonts even without detected UI/text usage", IsBoolean: true),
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

    public static IReadOnlyList<FlagSpec> IdsFlags { get; } =
    [
        new("list", "Print the Asset Id of each file instead", IsBoolean: true),
        new("check", "Write nothing: list what is left to settle, broken references too, and exit 1 if any is", IsBoolean: true),
        new("fix", "Let the file with the shortest path keep an Asset Id several files came with", IsBoolean: true),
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
        new("template", $"{OrList(ProjectTemplates.Select(t => t.Slug).ToArray())}; 3d by default", "<name>"),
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
        .. StartFlags,
        new("suite", "Micro-benchmark id, category prefix (e.g. ecs, physics, importer, ui, text), or all", "<name|all>", Multiple: true),
        new("templates", "Stress Project Template slug (comma-separated) or all", "<slug|all>", Multiple: true),
        new("tier", "Pressure tier: smoke, heavy or extreme; smoke by default", "smoke|heavy|extreme"),
        new("warmup", "Warmup iterations or frames before measurement", "<n>"),
        new("iterations", "Measured iterations for micro-benchmarks", "<n>"),
        new("frames", "Measured Steps for Project benchmarks", "<n>"),
        new("dt", "Seconds per Step for Project benchmarks; 1/60 by default", "<seconds>"),
        new("pass-timing", "Enables per-pass GPU timestamp queries when supported", IsBoolean: true),
        new("gpu-sync", "Waits for submitted GPU work after each measured Step", IsBoolean: true),
        new("list", "Lists available micro-benchmarks and stress Project Templates as JSON", IsBoolean: true),
        new("out", "Writes the JSON benchmark report to a file", "<file>"),
        new("markdown", "Writes a Markdown summary report to a file", "<file>"),
        new("compare", "Compares results against a previously saved JSON benchmark report", "<baseline.json>"),
    ];

    public static IcicleError UsageError(string message) => CliFlagParser.UsageError(message);

    public static string OrList(IReadOnlyList<string> choices)
    {
        if (choices.Count == 0) return string.Empty;
        if (choices.Count == 1) return choices[0];
        return $"{string.Join(", ", choices.Take(choices.Count - 1))} or {choices[^1]}";
    }

    public static string FormatFlagsUsage(IReadOnlyList<FlagSpec> flags) => CliFlagParser.FormatUsage(flags);

    public static bool HasHelpFlag(IReadOnlyList<string> args) => CliFlagParser.HasHelpFlag(args);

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

    public static ParsedFlagBag ParseArgs(IReadOnlyList<string> args, IReadOnlyList<FlagSpec> specs) =>
        CliFlagParser.ParseArgs(args, specs);

    public static string? ProjectDirOf(IReadOnlyList<string> positionals)
    {
        if (positionals.Count > 1)
            throw UsageError($"Unexpected arguments after the Project: {string.Join(' ', positionals.Skip(1))}.");
        return positionals.Count == 1 ? positionals[0] : null;
    }

    public static string GameOf(IReadOnlyList<string> positionals)
    {
        if (positionals.Count == 0)
            throw UsageError("Name the Game module or Project directory, as in `icicle run Game.cs`.");
        if (positionals.Count > 1)
            throw UsageError($"Unexpected arguments after the Game: {string.Join(' ', positionals.Skip(1))}.");
        return positionals[0];
    }

    public static long? WholeNumber(string flag, string? text) => CliFlagParser.WholeNumber(flag, text);

    public static int? WholeInt32(string flag, string? text) => CliFlagParser.WholeInt32(flag, text);

    public static double? PositiveSeconds(string flag, string? text)
    {
        if (text is null) return null;
        var m = FractionRegex().Match(text);
        if (!m.Success)
            throw UsageError($"--{flag} must be a positive number or fraction, not \"{text}\".");
        var a = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var b = m.Groups[2].Success ? double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 1.0;
        var value = a / b;
        if (!(value > 0.0 && double.IsFinite(value)))
            throw UsageError($"--{flag} must be a positive number or fraction, not \"{text}\".");
        return value;
    }

    public static double NumberIn(string flag, string text, double min, double max)
    {
        if (string.IsNullOrWhiteSpace(text) ||
            !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !(value >= min && value <= max))
        {
            throw UsageError($"--{flag} must be a number in [{min.ToString(CultureInfo.InvariantCulture)}, {max.ToString(CultureInfo.InvariantCulture)}], not \"{text}\".");
        }
        return value;
    }

    public static string? OneOf(string flag, string? text, IReadOnlyList<string> choices) =>
        CliFlagParser.OneOf(flag, text, choices);

    public static double ParseUiScale(string flag, string text) => NumberIn(flag, text, 0.75, 2.0);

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
            throw UsageError($"--http takes [host:]port, not \"{text}\".");
        }
        var host = m.Groups[1].Success ? m.Groups[1].Value : string.Empty;
        if (host.Length > 0 &&
            !string.Equals(host, "127.0.0.1", StringComparison.Ordinal) &&
            !string.Equals(host, "localhost", StringComparison.Ordinal))
        {
            throw UsageError($"--http serves only this machine, at 127.0.0.1, not \"{host}\".");
        }
        return port;
    }

    public static ShotRequest ParseShot(string text)
    {
        var m = ShotRegex().Match(text);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var frame))
            throw UsageError($"--shot takes <frame>[:name], not \"{text}\".");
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
            throw UsageError($"--tolerance takes <threshold>,<ratio>, not \"{text}\".");
        }
        return new ImageTolerance(threshold, ratio);
    }

    public static Dictionary<string, JsonObject>? ParseConfigs(IReadOnlyList<string>? texts) =>
        CliFlagParser.ParseConfigs(texts);

    public static ParsedAppFlags ParseAppFlags(ParsedFlagBag bag)
    {
        var threads = CliFlagParser.ParseThreads(bag.GetString("threads"));
        return new ParsedAppFlags(
            Mode: CliFlagParser.ParseMode(bag.GetString("mode")),
            Without: bag.GetList("without"),
            Configure: ParseConfigs(bag.GetList("config")),
            ScenePath: bag.GetString("scene"),
            AssetsDir: bag.GetString("assets"),
            Seed: CliFlagParser.ParseSeed(bag.GetString("seed")),
            ExecutorMode: CliFlagParser.ParseExecutorMode(bag.GetString("executor"), threads),
            Threads: threads,
            Adapter: CliFlagParser.ParseAdapter(bag.GetString("adapter")),
            Baked: bag.GetBool("baked"));
    }

    public static WindowLaunch ParseWindowFlags(ParsedFlagBag bag)
    {
        var upscaler = OneOf("upscaler", bag.GetString("upscaler"), UpscalePreferences);
        var qualityText = OneOf("quality", bag.GetString("quality"), UpscaleQualities);
        UpscaleQuality? quality = qualityText switch
        {
            "nativeAA" => UpscaleQuality.NativeAA,
            "ultraQuality" => UpscaleQuality.UltraQuality,
            "quality" => UpscaleQuality.Quality,
            "balanced" => UpscaleQuality.Balanced,
            "performance" => UpscaleQuality.Performance,
            "ultraPerformance" => UpscaleQuality.UltraPerformance,
            _ => null,
        };
        var sharpnessText = bag.GetString("sharpness");
        double? sharpness = sharpnessText is null ? null : NumberIn("sharpness", sharpnessText, 0.0, 1.0);

        return new WindowLaunch(
            Headless: bag.GetBool("headless"),
            Upscaler: upscaler,
            UpscaleQuality: quality,
            UpscaleSharpness: sharpness,
            MaxFrames: WholeInt32("frames", bag.GetString("frames")),
            FixedDt: PositiveSeconds("dt", bag.GetString("dt")),
            Width: WholeInt32("width", bag.GetString("width")),
            Height: WholeInt32("height", bag.GetString("height")),
            Title: bag.GetString("title"));
    }

    public static ParsedRunCommand ParseRun(IReadOnlyList<string> args)
    {
        var bag = ParseArgs(args, RunFlags);
        var app = ParseAppFlags(bag);
        var game = GameOf(bag.Positionals);
        var hashEvery = WholeInt32("hash-every", bag.GetString("hash-every"));
        if (hashEvery == 0)
            throw UsageError("--hash-every must be at least 1.");

        var shotTexts = bag.GetList("shot");
        var shots = shotTexts?.Select(ParseShot).ToArray();
        var tolText = bag.GetString("tolerance");
        var dt = PositiveSeconds("dt", bag.GetString("dt")) ?? (1.0 / 60.0);

        var options = new RunOptions
        {
            GamePath = game,
            ScenePath = app.ScenePath,
            AssetsDir = app.AssetsDir,
            Mode = app.Mode ?? AppMode.Play,
            Without = app.Without,
            Configure = app.Configure,
            ExecutorMode = app.ExecutorMode ?? (app.Threads is > 1 ? ExecutorMode.Parallel : ExecutorMode.Single),
            Threads = app.Threads,
            Seed = app.Seed ?? 0u,
            GpuAdapter = app.Adapter ?? GpuAdapterPreference.Software,
            Baked = app.Baked ? true : null,
            Frames = WholeInt32("frames", bag.GetString("frames")),
            Dt = dt,
            ScriptPath = bag.GetString("script"),
            Shots = shots,
            OutDir = bag.GetString("out") ?? ".icicle/out",
            GoldenDir = bag.GetString("golden"),
            Tolerance = tolText is null ? null : ParseTolerance(tolText),
            ExpectHash = bag.GetString("expect-hash"),
            HashEvery = hashEvery,
            SavePath = bag.GetString("save"),
            ReadOnly = bag.GetBool("read-only"),
        };

        return new ParsedRunCommand(options, bag.GetString("log"), bag.GetString("report"));
    }

    public static ParsedServeCommand ParseServe(IReadOnlyList<string> args)
    {
        var bag = ParseArgs(WithHttpDefault(args), ServeFlags);
        var stdio = bag.GetBool("stdio");
        var http = ParseHttp(bag);
        if (stdio && http is not null)
            throw UsageError("Pick one of --stdio and --http.");
        var app = ParseAppFlags(bag).ToLaunchInputs(GameOf(bag.Positionals));
        return new ParsedServeCommand(app, http, bag.GetBool("read-only"));
    }

    public static ParsedDesktopCommand ParseDesktop(IReadOnlyList<string> args, bool allowPositionals = true)
    {
        var bag = ParseArgs(WithHttpDefault(args), DesktopFlags);
        string? game = null;
        if (!allowPositionals)
        {
            if (bag.Positionals.Count > 0)
                throw UsageError($"Unexpected arguments: {string.Join(' ', bag.Positionals)}.");
        }
        else
        {
            game = GameOf(bag.Positionals);
        }

        var app = ParseAppFlags(bag).ToLaunchInputs(game, defaultAdapter: GpuAdapterPreference.Hardware);
        var window = ParseWindowFlags(bag);
        var record = bag.GetString("record");
        if (record is not null && (!record.EndsWith(".run", StringComparison.OrdinalIgnoreCase) || app.Mode != AppMode.Play))
            throw UsageError("--record expects a .run path in play mode.");
        return new ParsedDesktopCommand(app, window, ParseHttp(bag), bag.GetBool("read-only"), record);
    }

    public static async Task<EditorLaunch> ParseEditorAsync(
        IReadOnlyList<string> args,
        string? configDir = null,
        CancellationToken cancellationToken = default)
    {
        var isServe = args.TakeWhile(static a => a != "--").Contains("--serve", StringComparer.Ordinal);
        var bag = ParseArgs(WithHttpDefault(args), isServe ? HeadlessEditorFlags : EditorFlags);
        var http = ParseHttp(bag);
        var readOnly = bag.GetBool("read-only");
        var window = isServe ? null : ParseWindowFlags(bag);
        var noHttp = !isServe && bag.GetBool("no-http");
        if (noHttp && http is not null)
            throw UsageError("Pick one of --http and --no-http.");

        var defaultHttp = isServe
            ? new HttpServeOptions(InspectionTransport.DefaultHttpPort, readOnly)
            : (noHttp || (window?.Headless ?? false) ? null : new HttpServeOptions(0, readOnly));

        var parsedApp = ParseAppFlags(bag);
        var defaultAdapter = isServe ? GpuAdapterPreference.Software : GpuAdapterPreference.Hardware;
        var launchInputs = (parsedApp with { Mode = parsedApp.Mode ?? AppMode.Edit })
            .ToLaunchInputs(ProjectDirOf(bag.Positionals), defaultAdapter);

        var studio = await ParseStudioAsync(bag, configDir, cancellationToken).ConfigureAwait(false);
        return new EditorLaunch(launchInputs, http ?? defaultHttp, readOnly, studio, window);
    }

    public static async Task<EditorShotLaunch> ParseEditorShotAsync(
        IReadOnlyList<string> args,
        string? configDir = null,
        CancellationToken cancellationToken = default)
    {
        var bag = ParseArgs(args, EditorShotFlags);
        var demo = bag.GetBool("demo");
        var project = ProjectDirOf(bag.Positionals);
        if (demo && project is not null)
            throw UsageError("Give either a Project directory or --demo, not both.");
        if (!demo && project is null)
            throw UsageError("Name the Project directory, or pass --demo.");

        var outDir = bag.GetString("out");
        if (string.IsNullOrEmpty(outDir))
            throw UsageError("Name the output directory with --out <dir>.");

        var sizeText = bag.GetString("size", "1600x900")!;
        var sizeMatch = SizeRegex().Match(sizeText);
        if (!sizeMatch.Success ||
            !int.TryParse(sizeMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var width) ||
            !int.TryParse(sizeMatch.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var height) ||
            width <= 0 || height <= 0)
        {
            throw UsageError($"--size takes <width>x<height>, not \"{sizeText}\".");
        }

        var uiScaleText = bag.GetString("ui-scale");
        var scaleText = bag.GetString("scale");
        if (uiScaleText is not null && scaleText is not null)
            throw UsageError("Pick one of --ui-scale and --scale.");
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
                throw UsageError($"--theme must not be empty.");
            foreach (var id in list)
                OneOf("theme", id, known);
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
                throw UsageError("--locale must not be empty.");
            foreach (var loc in list)
                OneOf("locale", loc, EditorLocales.All);
            locales = list;
        }

        var stateArg = bag.GetString("state", "default")!;
        var stateList = stateArg.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (stateList.Length == 0)
            throw UsageError("--state must not be empty.");
        foreach (var st in stateList)
            OneOf("state", st, EditorShotStates);

        var adapterText = OneOf("adapter", bag.GetString("adapter", "software"), ["software", "hardware"]);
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
            OneOf("theme", theme, ids);
        }
        var density = OneOf("density", bag.GetString("density"), ["default", "compact"]);
        var locale = OneOf("locale", bag.GetString("locale"), EditorLocales.All);
        var uiScaleText = bag.GetString("ui-scale");
        double? uiScale = uiScaleText is null ? null : ParseUiScale("ui-scale", uiScaleText);
        return new StudioLaunch(theme, density, locale, uiScale);
    }

    [GeneratedRegex(@"^(\d*\.?\d+)(?:/(\d*\.?\d+))?$")]
    private static partial Regex FractionRegex();

    [GeneratedRegex(@"^(\S*:)?\d+$")]
    private static partial Regex HttpArgLookaheadRegex();

    [GeneratedRegex(@"^(?:(.*):)?(\d+)$")]
    private static partial Regex HttpHostPortRegex();

    [GeneratedRegex(@"^(\d+)(?::(.+))?$")]
    private static partial Regex ShotRegex();

    [GeneratedRegex(@"^(\d+)x(\d+)$")]
    private static partial Regex SizeRegex();
}
