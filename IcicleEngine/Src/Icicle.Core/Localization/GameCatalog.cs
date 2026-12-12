using System.Text;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>A game's immutable text resources, independent of the Editor's language.</summary>
public sealed class GameCatalog
{
    public static AssetKindDefinition Kind { get; } = AuthoredAsset.Define<GameCatalog>(
        "icicle.locale", AssetSuffixes.Locale, new("Game Text", "text", "script"), Parse, static catalog => catalog.ToJson());

    internal sealed record Form(string Other, string? One);
    internal sealed record Translation(string Tag, string Font, bool OneOther, Dictionary<string, Form> Text);
    private readonly Dictionary<string, Translation> _languages;
    public string Fallback { get; }
    public IEnumerable<string> Languages => _languages.Keys;
    private GameCatalog(string fallback, Dictionary<string, Translation> languages) =>
        (Fallback, _languages) = (fallback, languages);

    internal Translation Resolve(string tag)
    {
        while (true)
        {
            if (_languages.TryGetValue(tag, out var found)) return found;
            int dash = tag.LastIndexOf('-');
            if (dash < 0) return _languages[Fallback];
            tag = tag[..dash];
        }
    }

    public static GameCatalog Parse(JsonObject doc)
    {
        if ((string?)doc["format"] != "icicle.locale@1" || (string?)doc["fallback"] is not { } fallback ||
            doc["languages"] is not JsonObject tables) throw new FormatException("Invalid Game Catalog.");
        Dictionary<string, Translation> languages = new(StringComparer.OrdinalIgnoreCase);
        var variables = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (tag, node) in tables)
        {
            if (tag.Split('-').Any(s => s.Length == 0 || !s.All(char.IsAsciiLetterOrDigit)) ||
                tag.Equals(GameLocale.Pseudo, StringComparison.OrdinalIgnoreCase) || languages.ContainsKey(tag) ||
                node?["text"] is not JsonObject items || node["font"] is not { } family ||
                string.IsNullOrWhiteSpace((string?)family))
                throw new FormatException($"Invalid language table '{tag}'.");
            bool oneOther = ((string?)node["plural"]) switch
            {
                "one-other" => true,
                "other" => false,
                _ => throw new FormatException($"Unknown plural rule for '{tag}'."),
            };
            var text = new Dictionary<string, Form>(StringComparer.Ordinal);
            foreach (var (key, entry) in items)
            {
                var path = $"languages.{tag}.text.{key}";
                var form = entry switch
                {
                    JsonValue value when value.TryGetValue<string>(out var simple) => new Form(simple, null),
                    JsonObject obj when oneOther && obj.Count == 2 && (string?)obj["other"] is { } other &&
                        (string?)obj["one"] is { } one => new Form(other, one),
                    _ => throw new FormatException($"Expected text or plural forms at '{path}'."),
                };
                Check(form.Other);
                if (form.One is { } singular) Check(singular);
                text.Add(key, form);

                void Check(string pattern)
                {
                    HashSet<string> names = new(StringComparer.Ordinal);
                    Format(path, pattern, false, null, names);
                    if (variables.TryGetValue(key, out var previous) && !names.SetEquals(previous))
                        throw new FormatException($"Mismatched placeholders at '{path}'.");
                    variables[key] = names;
                }
            }
            languages.Add(tag, new(tag, (string)family!, oneOther, text));
        }
        if (!languages.TryGetValue(fallback, out var main)) throw new FormatException($"Missing fallback language '{fallback}'.");
        return new GameCatalog(main.Tag, languages);
    }

    internal static string Format(string key, string pattern, bool pseudo,
        IReadOnlyDictionary<string, string>? args, HashSet<string>? collect = null)
    {
        if (!pseudo && !pattern.AsSpan().ContainsAny('{', '}')) return pattern;
        var result = new StringBuilder();
        if (pseudo) result.Append('[');
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c is not ('{' or '}'))
            {
                result.Append(c);
                if (pseudo && "aeiouAEIOU".Contains(c)) result.Append(c);
                continue;
            }
            if (i + 1 < pattern.Length && pattern[i + 1] == c)
            {
                result.Append(c);
                i++;
                continue;
            }
            int end = pattern.IndexOf('}', i + 1);
            if (c == '}' || end <= i + 1) throw new FormatException($"Unmatched brace at '{key}'.");
            var name = pattern[(i + 1)..end];
            if (name.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '_')))
                throw new FormatException($"Invalid variable at '{key}'.");
            if (collect is not null) collect.Add(name);
            else if (args is not null && args.TryGetValue(name, out var value)) result.Append(value);
            else throw new FormatException($"Missing '{name}' for '{key}'.");
            i = end;
        }
        if (pseudo) result.Append(']');
        return result.ToString();
    }

    public JsonObject ToJson()
    {
        var tables = new JsonObject();
        foreach (var lang in _languages.Values)
        {
            var items = new JsonObject();
            foreach (var (key, entry) in lang.Text)
                items[key] = entry.One is null ? JsonValue.Create(entry.Other)
                    : new JsonObject { ["one"] = entry.One, ["other"] = entry.Other };
            tables[lang.Tag] = new JsonObject
            {
                ["font"] = lang.Font, ["plural"] = lang.OneOther ? "one-other" : "other", ["text"] = items,
            };
        }
        return new JsonObject { ["format"] = "icicle.locale@1", ["fallback"] = Fallback, ["languages"] = tables };
    }
}
