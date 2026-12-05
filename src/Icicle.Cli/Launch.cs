using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Editor.I18n;
using Icicle.Gpu;
using Icicle.Host.Native;
using UiThemes = Icicle.UI.Tokens.Themes;

namespace Icicle.Cli;

/// <summary>One CLI flag declaration used for both parsing and <c>--help</c> formatting.</summary>
public sealed record FlagSpec(
    string Name,
    string Help,
    string? Value = null,
    bool IsBoolean = false,
    bool Multiple = false,
    string? AliasOf = null);

public sealed record ParsedFlagBag(
    IReadOnlyDictionary<string, string> Strings,
    IReadOnlyDictionary<string, List<string>> Lists,
    IReadOnlySet<string> Booleans,
    IReadOnlyList<string> Positionals)
{
    public string? GetString(string name, string? fallback = null) =>
        Strings.TryGetValue(name, out var v) ? v : fallback;

    public IReadOnlyList<string>? GetList(string name) =>
        Lists.TryGetValue(name, out var v) ? v : null;

    public bool GetBool(string name) => Booleans.Contains(name);
}

public sealed record ParsedAppFlags(
    AppMode? Mode = null,
    IReadOnlyList<string>? Without = null,
    IReadOnlyDictionary<string, JsonObject>? Configure = null,
    string? ScenePath = null,
    string? AssetsDir = null,
    uint? Seed = null,
    ExecutorMode? ExecutorMode = null,
    string? CustomExecutor = null,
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
            ExecutorMode = ExecutorMode ?? (CustomExecutor is null && Threads is > 1 ? Core.ExecutorMode.Parallel : Core.ExecutorMode.Single),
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
    bool ReadOnly);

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
        "animate", "vfx", "vfx-graph", "menu", "menu-scroll", "palette-assets", "palette-help",
        "layout-pick", "drag", "drag-row", "start", "fields", "timeline", "material",
        "theme-editor", "play", "settings", "keymap", "settings-viewport", "field-menu",
        "assets", "code", "prototype", "console-editor", "play-viewport",
    ];

    public static IReadOnlyList<string> ProjectTemplates { get; } =
    [
        "3d", "2d", "virtual-geometry", "realtime-gi", "particles",
        "showcase", "crowd", "orrery", "swarm", "physics-pile",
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
        new("baked", "Requires pre-baked assets from baked/manifest.json", IsBoolean: true),
        new("seed", "The random seed; 0 by default", "<n>"),
        new("executor", "auto, single, parallel or <module>#<export>, the module from the working directory", "<executor>"),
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
    ];

    public static IReadOnlyList<FlagSpec> PublishFlags { get; } =
    [
        new("target", "desktop or web; desktop by default", "<desktop|web>"),
        new("out", "Where to write the published bundle; <projectDir>/release by default", "<dir>"),
        new("name", "Name of the published bundle; the Project folder name by default", "<name>"),
        new("no-bake", "Skip baking Assets before publishing", IsBoolean: true),
        new("no-aot", "Publish desktop as self-contained JIT instead of NativeAOT", IsBoolean: true),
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
        new("template", $"{OrList(ProjectTemplates)}; 3d by default", "<name>"),
    ];

    public static IReadOnlyList<FlagSpec> ThemeFlags { get; } =
    [
        new("json", "Prints JSON", IsBoolean: true),
        new("extends", "Parent theme id for `theme init`", "<id>"),
        new("mode", "Base mode for `theme init` (dark or light)", "dark|light"),
        new("name", "Display name for `theme init`", "<text>"),
        new("out", "Output file path for `theme init`", "<file>"),
    ];

    public static IcicleError UsageError(string message) =>
        new(IcicleErrorCodes.InvalidInput, message);

    public static string OrList(IReadOnlyList<string> choices)
    {
        if (choices.Count == 0) return string.Empty;
        if (choices.Count == 1) return choices[0];
        return $"{string.Join(", ", choices.Take(choices.Count - 1))} or {choices[^1]}";
    }

    public static string FormatFlagsUsage(IReadOnlyList<FlagSpec> flags)
    {
        var visible = flags.Where(static f => f.AliasOf is null).ToArray();
        if (visible.Length == 0) return string.Empty;

        var rows = visible.Select(static f => (
            Label: $"--{f.Name}{(f.Value is null ? string.Empty : $" {f.Value}")}{(f.Multiple ? " ..." : string.Empty)}",
            f.Help)).ToArray();
        var width = rows.Max(static r => r.Label.Length) + 2;
        var sb = new StringBuilder();
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append("  ");
            sb.Append(rows[i].Label.PadRight(width));
            sb.Append(rows[i].Help);
        }
        return sb.ToString();
    }

    public static bool HasHelpFlag(IReadOnlyList<string> args)
    {
        foreach (var arg in args)
        {
            if (arg == "--") return false;
            if (arg is "--help" or "-h") return true;
        }
        return false;
    }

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

    public static ParsedFlagBag ParseArgs(IReadOnlyList<string> args, IReadOnlyList<FlagSpec> specs)
    {
        var byName = new Dictionary<string, FlagSpec>(specs.Count, StringComparer.Ordinal);
        foreach (var s in specs)
            byName[s.Name] = s;

        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        var lists = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var booleans = new HashSet<string>(StringComparer.Ordinal);
        var positionals = new List<string>();
        var afterTerminator = false;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (afterTerminator || !arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (!afterTerminator && arg.Length > 1 && arg[0] == '-')
                    throw UsageError($"Unknown option '{arg}'.");
                positionals.Add(arg);
                continue;
            }

            if (arg == "--")
            {
                afterTerminator = true;
                continue;
            }

            var eq = arg.IndexOf('=', StringComparison.Ordinal);
            var rawName = eq >= 0 ? arg[2..eq] : arg[2..];
            var inline = eq >= 0 ? arg[(eq + 1)..] : null;

            if (!byName.TryGetValue(rawName, out var spec))
                throw UsageError($"Unknown option '--{rawName}'.");

            var key = spec.AliasOf ?? spec.Name;
            if (spec.IsBoolean)
            {
                if (inline is not null)
                    throw UsageError($"Option '--{rawName}' does not take a value.");
                booleans.Add(key);
                continue;
            }

            string value;
            if (inline is not null)
            {
                value = inline;
            }
            else if (i + 1 < args.Count)
            {
                value = args[++i];
            }
            else
            {
                throw UsageError($"Option '--{rawName}' argument missing.");
            }

            if (spec.Multiple)
            {
                if (!lists.TryGetValue(key, out var list))
                {
                    list = [];
                    lists[key] = list;
                }
                list.Add(value);
            }
            else
            {
                strings[key] = value;
            }
        }

        return new ParsedFlagBag(strings, lists, booleans, positionals);
    }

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

    public static long? WholeNumber(string flag, string? text)
    {
        if (text is null) return null;
        if (!WholeNumberRegex().IsMatch(text) ||
            !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            throw UsageError($"--{flag} must be a whole number, not \"{text}\".");
        }
        return value;
    }

    public static int? WholeInt32(string flag, string? text)
    {
        var val = WholeNumber(flag, text);
        if (!val.HasValue) return null;
        if (val.Value > int.MaxValue)
            throw UsageError($"--{flag} must be a whole number, not \"{text}\".");
        return (int)val.Value;
    }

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

    public static string? OneOf(string flag, string? text, IReadOnlyList<string> choices)
    {
        if (text is null || choices.Contains(text, StringComparer.Ordinal))
            return text;
        throw UsageError($"--{flag} must be one of {string.Join(", ", choices)}, not \"{text}\".");
    }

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

    public static Dictionary<string, JsonObject>? ParseConfigs(IReadOnlyList<string>? texts)
    {
        if (texts is null) return null;
        var map = new Dictionary<string, JsonObject>(texts.Count, StringComparer.Ordinal);
        foreach (var text in texts)
        {
            var at = text.IndexOf('=', StringComparison.Ordinal);
            JsonObject? config = null;
            if (at > 0)
            {
                try { config = JsonNode.Parse(text[(at + 1)..]) as JsonObject; }
                catch (JsonException) { config = null; }
            }
            if (config is null)
                throw UsageError($"--config takes <plugin>=<JSON object>, not \"{text}\".");
            map[text[..at]] = config;
        }
        return map;
    }

    public static ParsedAppFlags ParseAppFlags(ParsedFlagBag bag)
    {
        var modeText = OneOf("mode", bag.GetString("mode"), ["edit", "play"]);
        AppMode? mode = modeText switch
        {
            "edit" => AppMode.Edit,
            "play" => AppMode.Play,
            _ => null,
        };

        var without = bag.GetList("without");
        var configure = ParseConfigs(bag.GetList("config"));

        uint? seed = null;
        var seedText = bag.GetString("seed");
        if (seedText is not null)
        {
            var raw = WholeNumber("seed", seedText)!.Value;
            if (raw > uint.MaxValue)
                throw UsageError($"--seed must be a whole number, not \"{seedText}\".");
            seed = (uint)raw;
        }

        int? threads = WholeInt32("threads", bag.GetString("threads"));
        if (threads == 0)
            throw UsageError("--threads must be at least 1.");

        ExecutorMode? exec = null;
        string? customExec = null;
        var execText = bag.GetString("executor");
        if (execText is not null)
        {
            switch (execText)
            {
                case "auto": exec = ExecutorMode.Auto; break;
                case "single": exec = ExecutorMode.Single; break;
                case "parallel": exec = ExecutorMode.Parallel; break;
                default:
                    if (!CustomExecutorRegex().IsMatch(execText))
                        throw UsageError($"--executor must be auto, single, parallel or <module>#<export>, not \"{execText}\".");
                    customExec = execText;
                    break;
            }
        }
        else if (threads is > 1)
        {
            exec = ExecutorMode.Parallel;
        }

        var adapterText = OneOf("adapter", bag.GetString("adapter"), ["software", "hardware"]);
        GpuAdapterPreference? adapter = adapterText switch
        {
            "software" => GpuAdapterPreference.Software,
            "hardware" => GpuAdapterPreference.Hardware,
            _ => null,
        };

        return new ParsedAppFlags(
            Mode: mode,
            Without: without,
            Configure: configure,
            ScenePath: bag.GetString("scene"),
            AssetsDir: bag.GetString("assets"),
            Seed: seed,
            ExecutorMode: exec,
            CustomExecutor: customExec,
            Threads: threads,
            Adapter: adapter,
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
        return new ParsedDesktopCommand(app, window, ParseHttp(bag), bag.GetBool("read-only"));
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

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex WholeNumberRegex();

    [GeneratedRegex(@"^(\d*\.?\d+)(?:/(\d*\.?\d+))?$")]
    private static partial Regex FractionRegex();

    [GeneratedRegex(@"^(\S*:)?\d+$")]
    private static partial Regex HttpArgLookaheadRegex();

    [GeneratedRegex(@"^(?:(.*):)?(\d+)$")]
    private static partial Regex HttpHostPortRegex();

    [GeneratedRegex(@"^(\d+)(?::(.+))?$")]
    private static partial Regex ShotRegex();

    [GeneratedRegex(@"^(.+)#([^#]+)$")]
    private static partial Regex CustomExecutorRegex();

    [GeneratedRegex(@"^(\d+)x(\d+)$")]
    private static partial Regex SizeRegex();
}
