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
            return threads is > 1 ? ExecutorMode.Parallel : null;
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
        if (threads == 0)
            throw UsageError("--threads must be at least 1.");
        return threads;
    }

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex WholeNumberRegex();
}
