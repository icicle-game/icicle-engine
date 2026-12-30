using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Gpu;

namespace Icicle.Host.Native;

/// <summary>One CLI flag declaration used for both parsing and <c>--help</c> formatting.</summary>
public sealed record FlagSpec(
    string Name,
    string Help,
    string? Value = null,
    bool IsBoolean = false,
    bool Multiple = false,
    string? AliasOf = null);

/// <summary>Result of parsing command-line tokens against a list of <see cref="FlagSpec"/> declarations.</summary>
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

    public bool HasAny(params string[] names)
    {
        foreach (var n in names)
        {
            if (Strings.ContainsKey(n) || Lists.ContainsKey(n) || Booleans.Contains(n))
                return true;
        }
        return false;
    }
}

/// <summary>Lightweight shared flag parser and usage formatter reused by <c>icicle</c> commands including <c>icicle mcp</c>.</summary>
public static partial class CliFlagParser
{
    public static IcicleError UsageError(string message) =>
        new(IcicleErrorCodes.InvalidInput, message);

    public static bool HasHelpFlag(IReadOnlyList<string> args, bool allowShort = true)
    {
        foreach (var arg in args)
        {
            if (arg == "--") return false;
            if (arg == "--help" || (allowShort && arg == "-h")) return true;
        }
        return false;
    }

    public static string FormatUsage(IReadOnlyList<FlagSpec> flags)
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

    public static string OrList(IReadOnlyList<string> choices)
    {
        if (choices.Count == 0) return string.Empty;
        if (choices.Count == 1) return choices[0];
        return $"{string.Join(", ", choices.Take(choices.Count - 1))} or {choices[^1]}";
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

    public static ExecutorMode? ParseExecutorMode(string? text, int? threads)
    {
        if (text is null)
            return WorkerThreads.ModeFor(threads);
        return text switch
        {
            "auto" => ExecutorMode.Auto,
            "single" => ExecutorMode.Single,
            "parallel" => ExecutorMode.Parallel,
            _ => throw UsageError($"--executor must be one of auto, single, parallel, not \"{text}\"."),
        };
    }

    public static GpuAdapterPreference? ParseAdapter(string? text) =>
        OneOf("adapter", text, ["software", "hardware"]) switch
        {
            "software" => GpuAdapterPreference.Software,
            "hardware" => GpuAdapterPreference.Hardware,
            _ => null,
        };

    public static AppMode? ParseMode(string? text) =>
        OneOf("mode", text, ["edit", "play"]) switch
        {
            "edit" => AppMode.Edit,
            "play" => AppMode.Play,
            _ => null,
        };

    public static uint? ParseSeed(string? text)
    {
        if (text is null) return null;
        var raw = WholeNumber("seed", text)!.Value;
        if (raw > uint.MaxValue)
            throw UsageError($"--seed must be a whole number, not \"{text}\".");
        return (uint)raw;
    }

    public static int? ParseThreads(string? text)
    {
        var threads = WholeInt32("threads", text);
        if (threads is { } count && WorkerThreads.Refusal(count) is { } why)
            throw UsageError($"--threads {why}.");
        return threads;
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex WholeNumberRegex();

    [GeneratedRegex(@"^(\d*\.?\d+)(?:/(\d*\.?\d+))?$")]
    private static partial Regex FractionRegex();
}

/// <summary>The window options of a native window launch.</summary>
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

/// <summary>The launch flags <c>icicle desktop</c> shares with a published desktop Game.</summary>
public static class LaunchFlags
{
    public static FlagSpec Scene { get; } =
        new("scene", "A Scene file from the Project root, or from the Game module's folder; the start Scene by default", "<file>");

    public static FlagSpec Executor { get; } = new("executor", "auto, single or parallel", "auto|single|parallel");

    public static FlagSpec Threads { get; } = new("threads", $"Task Pool Workers, 1 to {WorkerThreads.Max}; more than 1 picks the Parallel Executor", "<n>");

    public static FlagSpec Adapter { get; } = new("adapter", "The GPU; hardware by default in a native window, else software", "software|hardware");

    /// <summary>What the App of a Game is built from.</summary>
    public static IReadOnlyList<FlagSpec> App { get; } =
    [
        new("mode", "Runs Simulation Systems in play only", "edit|play"),
        new("without", "Leaves a Plugin out", "<plugin>", Multiple: true),
        new("config", "A Plugin's config", "<plugin>=<JSON object>", Multiple: true),
        new("configure", "Alias for --config", "<plugin>=<JSON object>", Multiple: true, AliasOf: "config"),
    ];

    /// <summary>Everything a command that starts an App takes; <see cref="ParseStart"/> reads them.</summary>
    public static IReadOnlyList<FlagSpec> Start { get; } =
    [
        .. App,
        Scene,
        new("assets", "The directory of the assets, from the working directory; the Project's by default", "<dir>"),
        new("baked", "Requires pre-packaged content/*.icpak archives", IsBoolean: true),
        new("seed", "The random seed; by default that of the Project's icicle.app options, else 0", "<n>"),
        Executor,
        Threads,
        Adapter,
    ];

    public static IReadOnlyList<FlagSpec> Window { get; } =
    [
        new("headless", "Hides the native window", IsBoolean: true),
        new("upscaler", CliFlagParser.OrList(UpscaleMath.PreferenceNames), "<upscaler>"),
        new("quality", CliFlagParser.OrList(UpscaleMath.QualityNames), "<preset>"),
        new("sharpness", "The upscaler's sharpening", "<0..1>"),
        new("frames", "Closes after n frames", "<n>"),
        new("dt", "Seconds per frame; real time by default", "<seconds>"),
        new("width", "The window's width", "<pixels>"),
        new("height", "The window's height", "<pixels>"),
        new("title", "The window's title", "<text>"),
    ];

    /// <summary>Reads the <see cref="Start"/> flags, or as many of them as the command declares.</summary>
    public static AppLaunchInputs ParseStart(
        ParsedFlagBag bag,
        string? gamePath,
        AppMode defaultMode = AppMode.Play,
        GpuAdapterPreference defaultAdapter = GpuAdapterPreference.Software)
    {
        var threads = CliFlagParser.ParseThreads(bag.GetString("threads"));
        return new AppLaunchInputs
        {
            GamePath = gamePath,
            Mode = CliFlagParser.ParseMode(bag.GetString("mode")) ?? defaultMode,
            Without = bag.GetList("without"),
            Configure = CliFlagParser.ParseConfigs(bag.GetList("config")),
            ScenePath = bag.GetString("scene"),
            AssetsDir = bag.GetString("assets"),
            Baked = bag.GetBool("baked") ? true : null,
            Seed = CliFlagParser.ParseSeed(bag.GetString("seed")),
            ExecutorMode = CliFlagParser.ParseExecutorMode(bag.GetString("executor"), threads),
            Threads = threads,
            GpuAdapter = CliFlagParser.ParseAdapter(bag.GetString("adapter")) ?? defaultAdapter,
        };
    }

    public static WindowLaunch ParseWindow(ParsedFlagBag bag)
    {
        var upscaler = CliFlagParser.OneOf("upscaler", bag.GetString("upscaler"), UpscaleMath.PreferenceNames);
        var qualityText = CliFlagParser.OneOf("quality", bag.GetString("quality"), UpscaleMath.QualityNames);
        var sharpnessText = bag.GetString("sharpness");
        double? sharpness = sharpnessText is null ? null : CliFlagParser.NumberIn("sharpness", sharpnessText, 0.0, 1.0);

        return new WindowLaunch(
            Headless: bag.GetBool("headless"),
            Upscaler: upscaler,
            UpscaleQuality: qualityText is null ? null : UpscaleMath.ParseQuality(qualityText),
            UpscaleSharpness: sharpness,
            MaxFrames: CliFlagParser.WholeInt32("frames", bag.GetString("frames")),
            FixedDt: CliFlagParser.PositiveSeconds("dt", bag.GetString("dt")),
            Width: CliFlagParser.WholeInt32("width", bag.GetString("width")),
            Height: CliFlagParser.WholeInt32("height", bag.GetString("height")),
            Title: bag.GetString("title"));
    }
}
