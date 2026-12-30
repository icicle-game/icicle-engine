using System.Text.Json.Nodes;

namespace Icicle.Core;

public static partial class ProjectManifestCodec
{
    /// <summary>
    /// The manifest <paramref name="text"/> with <paramref name="plugins"/> as its <c>[plugins]</c>. Lines that say something else
    /// stay as they are, and so do the comments in a table that stays.
    /// </summary>
    public static string WithPlugins(string text, JsonObject plugins)
    {
        ArgumentNullException.ThrowIfNull(plugins);
        var manifest = FromToml(text);
        var before = manifest.Plugins ?? new JsonObject();

        var parts = PartsOf(text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n'));
        for (var i = parts.Count - 1; i >= 0; i--)
        {
            if (parts[i].Plugin is not { } id) continue;
            if (plugins[id] is not JsonObject options) parts.RemoveAt(i);
            else if (before[id] is JsonObject was && !JsonNode.DeepEquals(was, options)) parts[i] = (id, WithOptions(id, parts[i].Lines, was, options));
        }
        var last = parts.FindLastIndex(static part => part.Plugin is not null);
        parts.InsertRange(last < 0 ? parts.Count : last + 1, plugins.Where(table => !before.ContainsKey(table.Key))
            .Select(static table => ((string?)table.Key, TableOf(table.Key, (JsonObject)table.Value!))));

        // A line between two tables, whichever of them are new.
        var lines = new List<string>();
        foreach (var part in parts)
        {
            if (lines.Count > 0 && lines[^1].Length > 0) lines.Add("");
            lines.AddRange(part.Lines);
        }
        var after = string.Join('\n', lines).TrimEnd('\n') + "\n";

        var expected = (manifest with { Plugins = plugins.Count > 0 ? plugins : null }).ToJson();
        JsonObject? actual;
        try { actual = FromToml(after).ToJson(); }
        catch (IcicleError) { actual = null; }
        if (!JsonNode.DeepEquals(actual, expected))
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                $"{FileName} writes its [plugins] in a form that cannot be changed in place.",
                hint: "Give each Plugin a table of its own, like [plugins.\"icicle.nav\"].");
        }
        return text.Contains("\r\n", StringComparison.Ordinal) ? after.Replace("\n", "\r\n", StringComparison.Ordinal) : after;
    }

    /// <summary>The lines before the first header and those of each table, with the comment right above it; the tables inside that of a Plugin go with it.</summary>
    private static List<(string? Plugin, List<string> Lines)> PartsOf(string[] lines)
    {
        var parts = new List<(string? Plugin, List<string> Lines)> { (null, []) };
        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith('[') && TryParse(line) is { } header)
            {
                var plugin = (header["plugins"] as JsonObject)?.FirstOrDefault().Key;
                var above = parts[^1].Lines;
                if (plugin is null || plugin != parts[^1].Plugin)
                {
                    var comment = above.Count;
                    while (comment > 0 && above[comment - 1].TrimStart().StartsWith('#')) comment--;
                    parts.Add((plugin, above[comment..]));
                    above.RemoveRange(comment, above.Count - comment);
                }
            }
            parts[^1].Lines.Add(line);
        }
        return parts;
    }

    private static List<string> WithOptions(string id, List<string> lines, JsonObject was, JsonObject options)
    {
        var header = lines.FindIndex(static line => line.TrimStart().StartsWith('['));
        var result = lines[..(header + 1)];
        var end = result.Count;
        foreach (var line in lines[(header + 1)..])
        {
            var value = TryParse(line);
            // One value over several lines, or a table inside.
            if (value is null || line.TrimStart().StartsWith('[')) return [.. lines[..header], .. TableOf(id, options)];
            if (value.Count == 0)
            {
                result.Add(line);
                continue;
            }
            var key = value.First().Key;
            if (!options.ContainsKey(key)) continue;
            result.Add(JsonNode.DeepEquals(was[key], options[key]) ? line : ValueOf(key, options[key]) + CommentOf(line, value));
            end = result.Count;
        }
        result.InsertRange(end, options.Where(option => !was.ContainsKey(option.Key)).Select(static option => ValueOf(option.Key, option.Value)));
        return result;

        static string ValueOf(string key, JsonNode? value) => TomlEmitter.Emit(new JsonObject { [key] = value?.DeepClone() }).TrimEnd('\n');
    }

    private static string CommentOf(string line, JsonObject value)
    {
        for (var at = line.IndexOf('#'); at >= 0; at = line.IndexOf('#', at + 1))
            if (JsonNode.DeepEquals(TryParse(line[..at]), value)) return line[line[..at].TrimEnd().Length..];
        return "";
    }

    private static List<string> TableOf(string id, JsonObject options) =>
        [.. TomlEmitter.Emit(new JsonObject { ["plugins"] = new JsonObject { [id] = options.DeepClone() } }).TrimEnd('\n').Split('\n')];

    private static JsonObject? TryParse(string line)
    {
        try { return TomlParser.Parse(line); }
        catch (TomlSyntaxError) { return null; }
    }
}
