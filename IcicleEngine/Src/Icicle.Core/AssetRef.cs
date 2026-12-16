using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Core;

/// <summary>Canonicalization and validation for relative Asset Paths (including <c>@ns/...</c> and <c>#subName</c>).</summary>
public static partial class AssetPath
{
    public static string Normalize(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var hash = path.IndexOf('#');
        var file = hash < 0 ? path : path[..hash];
        var name = hash < 0 ? string.Empty : path[hash..];

        ArgumentOutOfRangeException Bad(string why) => new(nameof(path), $"Asset Path \"{path}\" {why}.");

        if (path.Contains('\\')) throw Bad("must use forward slashes");
        if (path.Contains(':')) throw Bad("cannot contain \":\"");
        foreach (var ch in path)
        {
            if (ch == '"' || ch <= 0x1F || ch == 0x7F)
                throw Bad("cannot contain \"\\\"\" or control characters");
        }
        if (file.StartsWith('/')) throw Bad("must be relative");
        var rawSegments = file.Split('/');
        var segments = new List<string>(rawSegments.Length);
        foreach (var s in rawSegments)
        {
            if (s.Length == 0 || s == ".") continue;
            if (s == "..") throw Bad("cannot contain \"..\"");
            segments.Add(s);
        }
        if (segments.Count == 0) throw Bad("names no file");
        if (name == "#" || (name.Length > 1 && name.IndexOf('#', 1) > 0))
            throw Bad("needs one name after \"#\"");
        return string.Join('/', segments) + name;
    }

    public static bool TryNormalize(string path, out string canonical)
    {
        try
        {
            canonical = Normalize(path);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            canonical = string.Empty;
            return false;
        }
    }
}

/// <summary>Decomposed file-backed asset reference parts.</summary>
public sealed record AssetRefParts(string Kind, string Target, string Name);

/// <summary>Parsing, canonicalization, and in-place TOML rewriting of <c>&lt;AssetKind&gt;:&lt;AssetId|Path&gt;[#sub]</c> strings.</summary>
public static partial class AssetReference
{
    [GeneratedRegex(@"^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)+:")]
    private static partial Regex RefStartRegex();

    [GeneratedRegex(@"^#inline/[0-9a-f]{16}$")]
    private static partial Regex InlinePathRegex();

    /// <summary>Splits <c>"&lt;kind&gt;:&lt;id|path|#name&gt;"</c> and canonicalizes its path.</summary>
    public static (string Kind, string Path) Parse(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var colon = reference.IndexOf(':');
        if (colon < 1)
            throw new ArgumentOutOfRangeException(nameof(reference), $"\"{reference}\" is not \"<Asset Kind>:<Asset Id or Asset Path>\".");
        var kind = reference[..colon];
        var path = reference[(colon + 1)..];
        if (path.StartsWith('#'))
            return (kind, AssetPath.Normalize("_" + path)[1..]);
        return (kind, AssetPath.Normalize(path));
    }

    /// <summary>Splits <paramref name="path"/> into file part (empty for anonymous) and <c>#sub</c> part (or empty).</summary>
    public static (string File, string Name) SplitName(string path)
    {
        var hash = path.IndexOf('#');
        return hash < 0 ? (path, string.Empty) : (path[..hash], path[hash..]);
    }

    public static bool IsAnonymous(string reference)
    {
        var colon = reference.IndexOf(':');
        return colon > 0 && colon + 1 < reference.Length && reference[colon + 1] == '#';
    }

    public static bool IsInline(string reference)
    {
        var colon = reference.IndexOf(':');
        return colon > 0 && InlinePathRegex().IsMatch(reference[(colon + 1)..]);
    }

    public static AssetRefParts? TryParseParts(string text)
    {
        if (!RefStartRegex().IsMatch(text)) return null;
        try
        {
            var (kind, path) = Parse(text);
            if (path.StartsWith('#')) return null;
            var (target, name) = SplitName(path);
            return new AssetRefParts(kind, target, name);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static void CollectStrings(JsonNode? value, HashSet<string> found)
    {
        if (value is JsonValue v && Protocol.JsonSchemaValidator.TryGetString(v, out var s))
        {
            found.Add(s);
        }
        else if (value is JsonArray arr)
        {
            foreach (var item in arr) CollectStrings(item, found);
        }
        else if (value is JsonObject obj)
        {
            foreach (var (_, item) in obj) CollectStrings(item, found);
        }
    }

    public static JsonNode? MapStrings(JsonNode? value, Func<string, string> map)
    {
        if (value is null) return null;
        if (value is JsonValue v && Protocol.JsonSchemaValidator.TryGetString(v, out var s))
            return JsonValue.Create(map(s));
        if (value is JsonArray arr)
        {
            var next = new JsonArray();
            foreach (var item in arr) next.Add(MapStrings(item, map));
            return next;
        }
        if (value is JsonObject obj)
        {
            var next = new JsonObject();
            foreach (var (k, item) in obj) next[k] = MapStrings(item, map);
            return next;
        }
        return value.DeepClone();
    }

    public static JsonNode? WithCanonicalRefs(JsonNode? json, Func<string, string> canonical) =>
        MapStrings(json, s =>
        {
            if (TryParseParts(s) is null) return s;
            try { return canonical(s); }
            catch { return s; }
        });

    /// <summary>
    /// Rewrites matching quoted string tokens in-place inside TOML text so comments and formatting stay intact,
    /// verifying semantic equivalence by re-parsing the rewritten document. Returns <see langword="null"/> if unchanged.
    /// </summary>
    public static string? RewriteStrings(string tomlText, Func<string, string?> to)
    {
        var before = TomlParser.Parse(tomlText);
        var found = new HashSet<string>(StringComparer.Ordinal);
        CollectStrings(before, found);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in found)
        {
            var into = to(s);
            if (into is not null && !string.Equals(into, s, StringComparison.Ordinal))
                map[s] = into;
        }
        if (map.Count == 0) return null;

        var after = tomlText;
        foreach (var (from, into) in map)
        {
            after = after.Replace($"\"{from}\"", $"\"{into}\"", StringComparison.Ordinal);
            after = after.Replace($"'{from}'", $"'{into}'", StringComparison.Ordinal);
        }

        var expected = JsonUtil.ToCompactJson(MapStrings(before, s => map.GetValueOrDefault(s, s)));
        var actual = JsonUtil.ToCompactJson(TomlParser.Parse(after));
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new InvalidOperationException("replacing its references would change other values");
        return after;
    }
}

/// <summary>
/// Bidirectional Asset Id &lt;-&gt; Asset Path index with duplicate detection and last-seen cache persistence.
/// When multiple files hold the same id, only the prior seen owner is returned by <see cref="PathOf"/>.
/// Safe from any thread: each member sees the index before or after a <see cref="Set"/> or <see cref="Recall"/>, never halfway.
/// </summary>
public sealed class AssetIndex
{
    public const string SeenFile = ".icicle/cache/asset-ids.json";

    private static readonly JsonWriterOptions IndentedOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _seen = new(StringComparer.Ordinal);

    private string? OwnerOf(string id) =>
        _seen.TryGetValue(id, out var last) &&
        _byId.TryGetValue(id, out var paths) &&
        paths.Contains(last)
            ? last
            : null;

    public string? IdOf(string path)
    {
        lock (_gate)
        {
            return _byPath.TryGetValue(path, out var id) && string.Equals(OwnerOf(id), path, StringComparison.Ordinal)
                ? id
                : null;
        }
    }

    public string? PathOf(string id)
    {
        lock (_gate) return OwnerOf(id);
    }

    public string? HeldBy(string path)
    {
        lock (_gate) return _byPath.GetValueOrDefault(path);
    }

    public IReadOnlyList<string> HoldersOf(string id)
    {
        lock (_gate)
        {
            return _byId.TryGetValue(id, out var set)
                ? set.OrderBy(static p => p, StringComparer.Ordinal).ToArray()
                : [];
        }
    }

    public IReadOnlyList<string> Duplicates()
    {
        lock (_gate)
        {
            return _byId.Where(static kv => kv.Value.Count > 1)
                .Select(static kv => kv.Key)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public string? LastPathOf(string id)
    {
        lock (_gate) return _seen.GetValueOrDefault(id);
    }

    public string? LostAt(string path)
    {
        lock (_gate)
        {
            foreach (var (id, at) in _seen)
            {
                if (string.Equals(at, path, StringComparison.Ordinal) && !_byId.ContainsKey(id))
                    return id;
            }
            return null;
        }
    }

    public bool Knows(string id)
    {
        lock (_gate) return _seen.ContainsKey(id) || _byId.ContainsKey(id);
    }

    /// <summary>A snapshot of every (path, id) pair held.</summary>
    public IReadOnlyList<(string Path, string Id)> Held()
    {
        lock (_gate) return [.. _byPath.Select(static kv => (kv.Key, kv.Value))];
    }

    public void Set(IEnumerable<(string Path, string? Id)> changes)
    {
        lock (_gate)
        {
            var touched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (path, id) in changes)
            {
                _byPath.TryGetValue(path, out var was);
                if (string.Equals(was, id, StringComparison.Ordinal)) continue;
                if (was is not null)
                {
                    touched.Add(was);
                    _byPath.Remove(path);
                    if (_byId.TryGetValue(was, out var oldSet)) oldSet.Remove(path);
                }
                if (id is null) continue;
                touched.Add(id);
                _byPath[path] = id;
                if (!_byId.TryGetValue(id, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    _byId[id] = set;
                }
                set.Add(path);
            }

            foreach (var id in touched)
            {
                if (!_byId.TryGetValue(id, out var paths)) continue;
                if (paths.Count == 1)
                {
                    foreach (var sole in paths) _seen[id] = sole;
                }
                else if (paths.Count == 0)
                {
                    _byId.Remove(id);
                }
            }
        }
    }

    public string SeenText()
    {
        var obj = new JsonObject();
        lock (_gate)
        {
            foreach (var (id, path) in _seen.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                obj[id] = path;
            }
        }
        var buffer = new ArrayBufferWriter<byte>(128);
        using (var writer = new Utf8JsonWriter(buffer, IndentedOptions))
        {
            obj.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan) + "\n";
    }

    public void Recall(string text)
    {
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(text); }
        catch { return; }
        if (parsed is not JsonObject obj) return;
        lock (_gate)
        {
            foreach (var (id, val) in obj)
            {
                if (AssetId.IsValid(id) &&
                    Protocol.JsonSchemaValidator.TryGetString(val, out var path) &&
                    !_seen.ContainsKey(id))
                {
                    _seen[id] = path;
                }
            }
        }
    }
}
