using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>Runtime handle for an Asset within one App (0 represents no asset).</summary>
public readonly record struct AssetHandle(uint Value)
{
    public static AssetHandle None => new(0u);
    public bool IsNone => Value == 0u;
    public static implicit operator uint(AssetHandle handle) => handle.Value;
    public static implicit operator AssetHandle(uint value) => new(value);
    public override string ToString() => Value == 0u ? "AssetHandle(None)" : $"AssetHandle({Value})";
}

public enum AssetState
{
    Loading,
    Ready,
    Failed,
    Released,
}

public static class AssetStateExtensions
{
    public static string ToWireName(this AssetState state) => state switch
    {
        AssetState.Loading => "loading",
        AssetState.Ready => "ready",
        AssetState.Failed => "failed",
        AssetState.Released => "released",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };
}

/// <summary>Visual presentation metadata for an Asset Kind or Importer in tools.</summary>
public sealed record AssetLook(string Label, string Icon, string Hue);

/// <summary>Context supplied to an <see cref="AssetKindDefinition"/> decoder.</summary>
public sealed class AssetContext
{
    private readonly Func<string, uint> _load;
    private readonly Func<string, JsonObject, uint>? _loadInline;
    private readonly Action<string> _warn;

    public AssetContext(
        string path,
        IRegistry registry,
        Func<string, uint> load,
        Action<string> warn,
        Func<string, JsonObject, uint>? loadInline = null)
    {
        Path = path;
        Registry = registry;
        _load = load;
        _warn = warn;
        _loadInline = loadInline;
    }

    public string Path { get; }
    public IRegistry Registry { get; }

    public uint Load(string reference) => _load(reference);

    public uint LoadInline(string kind, JsonObject json) =>
        _loadInline is not null
            ? _loadInline(kind, json)
            : throw new NotSupportedException($"Inline loading is not supported in this decode context for \"{kind}\".");

    public void Warn(string message) => _warn(message);
}

/// <summary>Definition of an Asset Kind registered under <c>icicle.assetKind</c>.</summary>
public sealed class AssetKindDefinition : IDefinedEntry
{
    public static RegistryKind<AssetKindDefinition> Kind { get; } = new(
        "icicle.assetKind",
        [Verb.Add, Verb.Replace, Verb.Disable]);

    public AssetKindDefinition(
        string id,
        Func<byte[], AssetContext, ValueTask<object>> decodeAsync,
        IReadOnlyList<string>? extensions = null,
        bool isCode = false,
        AssetLook? look = null,
        int bakedVersion = 0,
        Func<object, JsonNode?>? describe = null,
        Func<object, byte[]>? encode = null,
        Func<object, IRegistry, JsonObject>? inline = null,
        Func<JsonNode?, IRegistry, byte[]>? author = null,
        Func<object, IEnumerable<string>>? dependencies = null,
        bool isSyncDecode = false)
    {
        Id = id;
        DecodeAsync = decodeAsync;
        Extensions = extensions is null ? [] : [.. extensions];
        IsCode = isCode;
        Look = look;
        BakedVersion = bakedVersion;
        Describe = describe;
        Encode = encode;
        Inline = inline;
        Author = author;
        Dependencies = dependencies;
        IsSyncDecode = isSyncDecode;
    }

    public string Id { get; }
    public Func<byte[], AssetContext, ValueTask<object>> DecodeAsync { get; }
    public IReadOnlyList<string> Extensions { get; }
    public bool IsCode { get; }
    public AssetLook? Look { get; }
    public int BakedVersion { get; }
    public Func<object, JsonNode?>? Describe { get; }
    public Func<object, byte[]>? Encode { get; }
    public Func<object, IRegistry, JsonObject>? Inline { get; }
    public Func<JsonNode?, IRegistry, byte[]>? Author { get; }
    public Func<object, IEnumerable<string>>? Dependencies { get; }
    internal bool IsSyncDecode { get; }

    IRegistryKind IDefinedEntry.Kind => Kind;
    public void Apply(IAppBuilder app) => app.Add(Kind, this);

    public static AssetKindDefinition DefineSync<T>(
        string id,
        Func<byte[], AssetContext, T> decode,
        IReadOnlyList<string>? extensions = null,
        bool isCode = false,
        AssetLook? look = null,
        int bakedVersion = 0,
        Func<T, JsonNode?>? describe = null,
        Func<T, byte[]>? encode = null,
        Func<T, IRegistry, JsonObject>? inline = null,
        Func<JsonNode?, IRegistry, byte[]>? author = null,
        Func<T, IEnumerable<string>>? dependencies = null) where T : notnull =>
        new(
            id,
            (bytes, ctx) => ValueTask.FromResult<object>(decode(bytes, ctx)),
            extensions,
            isCode,
            look,
            bakedVersion,
            describe is null ? null : o => describe((T)o),
            encode is null ? null : o => encode((T)o),
            inline is null ? null : (o, reg) => inline((T)o, reg),
            author,
            dependencies is null ? null : o => dependencies((T)o),
            isSyncDecode: true);

    public static AssetKindDefinition DefineAsync<T>(
        string id,
        Func<byte[], AssetContext, ValueTask<T>> decodeAsync,
        IReadOnlyList<string>? extensions = null,
        bool isCode = false,
        AssetLook? look = null,
        int bakedVersion = 0,
        Func<T, JsonNode?>? describe = null,
        Func<T, byte[]>? encode = null,
        Func<T, IRegistry, JsonObject>? inline = null,
        Func<JsonNode?, IRegistry, byte[]>? author = null,
        Func<T, IEnumerable<string>>? dependencies = null) where T : notnull =>
        new(
            id,
            async (bytes, ctx) => await decodeAsync(bytes, ctx).ConfigureAwait(false),
            extensions,
            isCode,
            look,
            bakedVersion,
            describe is null ? null : o => describe((T)o),
            encode is null ? null : o => encode((T)o),
            inline is null ? null : (o, reg) => inline((T)o, reg),
            author,
            dependencies is null ? null : o => dependencies((T)o),
            isSyncDecode: false);
}

/// <summary>Source of asset source files or baked bytes mounted under a prefix.</summary>
public interface IAssetSource : IDefinedEntry
{
    new static RegistryKind<IAssetSource> Kind { get; } = new(
        "icicle.assetSource",
        [Verb.Add, Verb.Replace, Verb.Disable],
        check: s => s.Prefix.Length == 0 || s.Prefix.EndsWith('/')
            ? null
            : $"its prefix \"{s.Prefix}\" must end with \"/\"");

    string Prefix { get; }
    bool IsBaked => false;
    bool CanWrite => false;
    bool CanMove => false;
    bool CanRemove => false;

    Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default);
    Task WriteAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Asset source \"{Id}\" is read-only.");
    Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);
    IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings) => [];
    IDisposable? Watch(Action<IReadOnlyList<string>> onChange) => null;
    Task MoveAsync(string from, string to, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Asset source \"{Id}\" does not support move.");
    Task RemoveAsync(string relativePath, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Asset source \"{Id}\" does not support remove.");
    Task<byte[]?> ReadChunkAsync(string relativePath, CancellationToken cancellationToken = default) =>
        Task.FromResult<byte[]?>(null);

    IRegistryKind IDefinedEntry.Kind => Kind;
    void IRegistrable.Apply(IAppBuilder app) => app.Add(Kind, this);
}

/// <summary>In-memory writable <see cref="IAssetSource"/> suitable for tests, tools, and embedded fixtures.</summary>
public sealed class MemoryAssetSource : IAssetSource
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _chunks = new(StringComparer.Ordinal);
    private readonly List<Action<IReadOnlyList<string>>> _watchers = [];

    public MemoryAssetSource(
        string id,
        IReadOnlyDictionary<string, byte[]>? files = null,
        string prefix = "",
        bool isBaked = false)
    {
        Id = id;
        Prefix = prefix;
        IsBaked = isBaked;
        if (files is not null)
        {
            foreach (var (k, v) in files) _files[k] = (byte[])v.Clone();
        }
    }

    public static MemoryAssetSource FromText(
        string id,
        IReadOnlyDictionary<string, string> files,
        string prefix = "",
        bool isBaked = false)
    {
        var map = new Dictionary<string, byte[]>(files.Count, StringComparer.Ordinal);
        foreach (var (k, v) in files) map[k] = Encoding.UTF8.GetBytes(v);
        return new MemoryAssetSource(id, map, prefix, isBaked);
    }

    public string Id { get; }
    public string Prefix { get; }
    public bool IsBaked { get; }
    public bool CanWrite => !IsBaked;
    public bool CanMove => !IsBaked;
    public bool CanRemove => !IsBaked;

    public void SetText(string relativePath, string text) => SetBytes(relativePath, Encoding.UTF8.GetBytes(text));

    public void SetBytes(string relativePath, byte[] bytes)
    {
        lock (_gate) _files[relativePath] = (byte[])bytes.Clone();
    }

    public void SetChunk(string relativePath, byte[] bytes)
    {
        lock (_gate) _chunks[relativePath] = (byte[])bytes.Clone();
    }

    public bool TryGetText(string relativePath, out string text)
    {
        lock (_gate)
        {
            if (_files.TryGetValue(relativePath, out var bytes))
            {
                text = Encoding.UTF8.GetString(bytes);
                return true;
            }
        }
        text = string.Empty;
        return false;
    }

    public bool ContainsFile(string relativePath)
    {
        lock (_gate) return _files.ContainsKey(relativePath);
    }

    public void NotifyChanged(params string[] relativePaths)
    {
        Action<IReadOnlyList<string>>[] snapshot;
        lock (_gate) snapshot = [.. _watchers];
        foreach (var cb in snapshot) cb(relativePaths);
    }

    public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_files.TryGetValue(relativePath, out var bytes))
                return Task.FromResult((byte[])bytes.Clone());
        }
        return Task.FromException<byte[]>(new NotFoundError($"No file \"{relativePath}\"."));
    }

    public Task WriteAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        lock (_gate) _files[relativePath] = bytes.ToArray();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<string>>([.. _files.Keys.OrderBy(static k => k, StringComparer.Ordinal)]);
    }

    public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings)
    {
        KeyValuePair<string, byte[]>[] snapshot;
        lock (_gate) snapshot = [.. _files];
        return AssetId.AssetIdsIn(
            snapshot.Select(static kv => (kv.Key, kv.Value)),
            authoredEndings,
            static bytes => Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, AssetId.HeadBytes)));
    }

    public IDisposable Watch(Action<IReadOnlyList<string>> onChange)
    {
        lock (_gate) _watchers.Add(onChange);
        return new Unsub(() => { lock (_gate) _watchers.Remove(onChange); });
    }

    public Task MoveAsync(string from, string to, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(from, out var data))
                return Task.FromException(new NotFoundError($"No file \"{from}\"."));
            if (_files.ContainsKey(to))
                return Task.FromException(new IOException($"\"{to}\" already exists."));
            _files.Remove(from);
            _files[to] = data;
        }
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_files.Remove(relativePath))
                return Task.FromException(new NotFoundError($"No file \"{relativePath}\"."));
        }
        return Task.CompletedTask;
    }

    public Task<byte[]?> ReadChunkAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_chunks.TryGetValue(relativePath, out var data) ? (byte[])data.Clone() : null);
        }
    }

    private sealed class Unsub(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}

/// <summary>Metadata for a pure-IL customer assembly packaged alongside assets in <c>content/</c>.</summary>
public sealed record ContentAssemblyEntry(string File, string Sha256, long Bytes);

/// <summary>Entry point inside a split-mode customer assembly implementing <see cref="IPlugin"/>.</summary>
public sealed record ContentGameEntry(string Assembly, string Type, string Member);

/// <summary>Parsed <c>content/manifest.json</c> (<c>format = "icicle.assetManifest@1"</c>).</summary>
public sealed partial record AssetManifest(
    string Format,
    IReadOnlyDictionary<string, string> Assets,
    IReadOnlyDictionary<string, string> Ids,
    string? Game = null,
    IReadOnlyDictionary<string, string>? Chunks = null,
    IReadOnlyDictionary<string, ContentAssemblyEntry>? Assemblies = null,
    ContentGameEntry? GameEntry = null,
    IReadOnlyList<string>? Deleted = null,
    IReadOnlyDictionary<string, string>? AssetHashes = null)
{
    public const string CurrentFormat = "icicle.assetManifest@1";
    public const string ContentDirName = "content";
    public const string ManifestRelativePath = "content/manifest.json";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\.dll$", RegexOptions.CultureInvariant)]
    private static partial Regex AssemblyFileRegex();

    public static bool IsSafeAssemblyName(string? name) =>
        !string.IsNullOrEmpty(name) &&
        !name.Contains("..", StringComparison.Ordinal) &&
        AssemblyFileRegex().IsMatch(name);

    public static bool IsValidSha256Hex(string? value)
    {
        if (value is null || value.Length != 64) return false;
        for (var i = 0; i < 64; i++)
        {
            var c = value[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return false;
        }
        return true;
    }

    public static AssetManifest Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var root = JsonNode.Parse(text) as JsonObject
            ?? throw new FormatException("The Asset Manifest is not \"icicle.assetManifest@1\".");
        if (!JsonSchemaValidator.TryGetString(root["format"], out var format) ||
            format != CurrentFormat ||
            root["assets"] is not JsonObject assetsObj ||
            root["ids"] is not JsonObject idsObj)
        {
            throw new FormatException("The Asset Manifest is not \"icicle.assetManifest@1\".");
        }

        var assets = ReadPathMap(assetsObj, validateValues: true);
        var ids = ReadPathMap(idsObj, validateValues: false);
        string? game = null;
        if (root["game"] is { } gameNode)
        {
            if (!JsonSchemaValidator.TryGetString(gameNode, out var g) || !IsSafeManifestPath(g, allowSubAsset: false))
                throw new FormatException("Invalid \"game\" field in Asset Manifest.");
            game = g;
        }
        var chunks = ReadOptionalObject(root, "chunks", static o => ReadPathMap(o, validateValues: true));
        var assemblies = ReadOptionalObject(root, "assemblies", ReadAssemblies);
        var gameEntry = ReadOptionalObject(root, "gameEntry", ReadGameEntry);
        string[]? deleted = null;
        if (root["deleted"] is { } delNode)
        {
            if (delNode is not JsonArray delArr)
                throw new FormatException("Invalid \"deleted\" field in Asset Manifest (expected array).");
            deleted = ReadDeleted(delArr);
        }
        var assetHashes = ReadOptionalObject(root, "assetHashes", ReadAssetHashes);
        return new AssetManifest(format, assets, ids, game, chunks, assemblies, gameEntry, deleted, assetHashes);
    }

    private static T? ReadOptionalObject<T>(JsonObject root, string field, Func<JsonObject, T> parse) where T : class
    {
        if (root[field] is not { } node)
            return null;
        if (node is not JsonObject obj)
            throw new FormatException($"Invalid \"{field}\" field in Asset Manifest (expected object).");
        return parse(obj);
    }

    /// <summary>Merges a patch manifest over a base manifest, applying <see cref="Deleted"/> tombstones.</summary>
    public static AssetManifest Merge(AssetManifest baseManifest, AssetManifest? patchManifest)
    {
        ArgumentNullException.ThrowIfNull(baseManifest);
        if (patchManifest is null) return baseManifest;

        var deleted = patchManifest.Deleted is { Count: > 0 }
            ? new HashSet<string>(patchManifest.Deleted, StringComparer.Ordinal)
            : null;

        bool IsDeleted(string key) => IsDeletedKey(deleted, key);

        var assets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in baseManifest.Assets)
            if (!IsDeleted(k)) assets[k] = v;
        foreach (var (k, v) in patchManifest.Assets)
            assets[k] = v;

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in baseManifest.Ids)
            if (!IsDeleted(k)) ids[k] = v;
        foreach (var (k, v) in patchManifest.Ids)
            ids[k] = v;

        Dictionary<string, string>? chunks = null;
        if (baseManifest.Chunks is not null || patchManifest.Chunks is not null)
        {
            chunks = new Dictionary<string, string>(StringComparer.Ordinal);
            if (baseManifest.Chunks is not null)
                foreach (var (k, v) in baseManifest.Chunks)
                    if (!IsDeleted(k)) chunks[k] = v;
            if (patchManifest.Chunks is not null)
                foreach (var (k, v) in patchManifest.Chunks)
                    chunks[k] = v;
        }

        Dictionary<string, ContentAssemblyEntry>? assemblies = null;
        if (baseManifest.Assemblies is not null || patchManifest.Assemblies is not null)
        {
            assemblies = new Dictionary<string, ContentAssemblyEntry>(StringComparer.Ordinal);
            if (baseManifest.Assemblies is not null)
                foreach (var (k, v) in baseManifest.Assemblies)
                    if (deleted is null || !deleted.Contains(k)) assemblies[k] = v;
            if (patchManifest.Assemblies is not null)
                foreach (var (k, v) in patchManifest.Assemblies)
                    assemblies[k] = v;
        }

        Dictionary<string, string>? assetHashes = null;
        if (baseManifest.AssetHashes is not null || patchManifest.AssetHashes is not null)
        {
            assetHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            if (baseManifest.AssetHashes is not null)
                foreach (var (k, v) in baseManifest.AssetHashes)
                    assetHashes[k] = v;
            if (patchManifest.AssetHashes is not null)
                foreach (var (k, v) in patchManifest.AssetHashes)
                    assetHashes[k] = v;
        }

        return new AssetManifest(
            CurrentFormat,
            assets,
            ids,
            patchManifest.Game ?? baseManifest.Game,
            chunks is { Count: > 0 } ? chunks : null,
            assemblies is { Count: > 0 } ? assemblies : null,
            patchManifest.GameEntry ?? baseManifest.GameEntry,
            Deleted: null,
            AssetHashes: assetHashes is { Count: > 0 } ? assetHashes : null);
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject { ["format"] = Format };
        if (Game is not null) obj["game"] = Game;
        var aObj = new JsonObject();
        foreach (var (k, v) in Assets.OrderBy(static kv => kv.Key, StringComparer.Ordinal)) aObj[k] = v;
        obj["assets"] = aObj;
        var iObj = new JsonObject();
        foreach (var (k, v) in Ids.OrderBy(static kv => kv.Key, StringComparer.Ordinal)) iObj[k] = v;
        obj["ids"] = iObj;
        if (Chunks is { Count: > 0 })
        {
            var cObj = new JsonObject();
            foreach (var (k, v) in Chunks.OrderBy(static kv => kv.Key, StringComparer.Ordinal)) cObj[k] = v;
            obj["chunks"] = cObj;
        }
        if (Assemblies is { Count: > 0 })
        {
            var mObj = new JsonObject();
            foreach (var (k, v) in Assemblies.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                mObj[k] = new JsonObject
                {
                    ["file"] = v.File,
                    ["sha256"] = v.Sha256.ToLowerInvariant(),
                    ["bytes"] = v.Bytes,
                };
            }
            obj["assemblies"] = mObj;
        }
        if (GameEntry is not null)
        {
            obj["gameEntry"] = new JsonObject
            {
                ["assembly"] = GameEntry.Assembly,
                ["type"] = GameEntry.Type,
                ["member"] = GameEntry.Member,
            };
        }
        if (Deleted is { Count: > 0 })
            obj["deleted"] = JsonUtil.StringArray(Deleted.OrderBy(static s => s, StringComparer.Ordinal));
        if (AssetHashes is { Count: > 0 })
        {
            var hObj = new JsonObject();
            foreach (var (k, v) in AssetHashes.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                hObj[k] = v.ToLowerInvariant();
            obj["assetHashes"] = hObj;
        }
        return obj;
    }

    public string ToJsonString() => JsonUtil.ToCompactJson(ToJson());

    private static Dictionary<string, ContentAssemblyEntry> ReadAssemblies(JsonObject obj)
    {
        var map = new Dictionary<string, ContentAssemblyEntry>(obj.Count, StringComparer.Ordinal);
        foreach (var (k, v) in obj)
        {
            if (!IsSafeAssemblyName(k))
                throw new FormatException($"Invalid assembly name \"{k}\" in Asset Manifest.");
            if (v is not JsonObject item ||
                !JsonSchemaValidator.TryGetString(item["file"], out var file) ||
                !IsSafeManifestPath(file, allowSubAsset: false) ||
                !JsonSchemaValidator.TryGetString(item["sha256"], out var sha) ||
                !IsValidSha256Hex(sha) ||
                item["bytes"] is not JsonValue bv ||
                !bv.TryGetValue<long>(out var bytes) ||
                bytes <= 0)
            {
                throw new FormatException($"Invalid assembly entry \"{k}\" in Asset Manifest.");
            }
            map[k] = new ContentAssemblyEntry(file, sha.ToLowerInvariant(), bytes);
        }
        return map;
    }

    internal static ContentGameEntry ReadGameEntry(JsonObject obj)
    {
        if (!JsonSchemaValidator.TryGetString(obj["assembly"], out var asm) ||
            !IsSafeAssemblyName(asm) ||
            !JsonSchemaValidator.TryGetString(obj["type"], out var typeName) ||
            string.IsNullOrWhiteSpace(typeName) ||
            typeName.Any(char.IsWhiteSpace) ||
            !JsonSchemaValidator.TryGetString(obj["member"], out var member) ||
            string.IsNullOrWhiteSpace(member) ||
            member.Any(char.IsWhiteSpace))
        {
            throw new FormatException("Invalid gameEntry in Asset Manifest.");
        }
        return new ContentGameEntry(asm, typeName, member);
    }

    internal static string[] ReadDeleted(JsonArray arr)
    {
        var list = new List<string>(arr.Count);
        foreach (var node in arr)
        {
            if (!JsonSchemaValidator.TryGetString(node, out var item) ||
                (!IsSafeAssemblyName(item) && !IsSafeManifestPath(item, allowSubAsset: true)))
            {
                throw new FormatException("Invalid deleted entry in Asset Manifest.");
            }
            list.Add(item);
        }
        return [.. list];
    }

    private static Dictionary<string, string> ReadAssetHashes(JsonObject obj)
    {
        var map = new Dictionary<string, string>(obj.Count, StringComparer.Ordinal);
        foreach (var (k, v) in obj)
        {
            if (!IsSafeManifestPath(k, allowSubAsset: false) ||
                !JsonSchemaValidator.TryGetString(v, out var sha) ||
                !IsValidSha256Hex(sha))
            {
                throw new FormatException($"Invalid assetHashes entry \"{k}\" in Asset Manifest.");
            }
            map[k] = sha.ToLowerInvariant();
        }
        return map;
    }

    private static Dictionary<string, string> ReadPathMap(JsonObject obj, bool validateValues)
    {
        var map = new Dictionary<string, string>(obj.Count, StringComparer.Ordinal);
        foreach (var (k, v) in obj)
        {
            if (!JsonSchemaValidator.TryGetString(v, out var s))
                continue;
            if (!IsSafeManifestPath(k, allowSubAsset: true))
                throw new FormatException($"Invalid asset path \"{k}\" in Asset Manifest.");
            if (validateValues && !IsSafeManifestPath(s, allowSubAsset: false))
                throw new FormatException($"Invalid content file path \"{s}\" in Asset Manifest.");
            map[k] = s;
        }
        return map;
    }

    internal static bool IsSafeManifestPath(string path, bool allowSubAsset) =>
        AssetPath.TryNormalize(path, out var canonical) &&
        (allowSubAsset || !canonical.Contains('#', StringComparison.Ordinal));
    public static bool IsDeletedKey(IReadOnlySet<string>? deleted, string key)
    {
        if (deleted is null) return false;
        if (deleted.Contains(key)) return true;
        var sep = key.IndexOf('#');
        return sep > 0 && deleted.Contains(key[..sep]);
    }
}

/// <summary>Single immutable layer of packaged content (<see cref="AssetManifest"/> + file reader).</summary>
public sealed class ContentAssetLayer
{
    private readonly HashSet<string>? _deleted;

    public ContentAssetLayer(AssetManifest manifest, Func<string, Task<byte[]>> readFile)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        ReadFile = readFile ?? throw new ArgumentNullException(nameof(readFile));
        if (manifest.Deleted is { Count: > 0 })
            _deleted = new HashSet<string>(manifest.Deleted, StringComparer.Ordinal);
    }

    public AssetManifest Manifest { get; }
    public Func<string, Task<byte[]>> ReadFile { get; }

    public bool IsDeleted(string key) => AssetManifest.IsDeletedKey(_deleted, key);
}

/// <summary>Read-only packaged <see cref="IAssetSource"/> reading a patch layer over a base layer with tombstone deletion and atomic swap.</summary>
public sealed class OverlayAssetSource : IAssetSource
{
    private readonly ContentAssetLayer _baseLayer;
    private readonly ContentAssetLayer? _patchLayer;

    public OverlayAssetSource(string id, string prefix, ContentAssetLayer baseLayer, ContentAssetLayer? patchLayer = null)
    {
        Id = id;
        Prefix = prefix;
        _baseLayer = baseLayer ?? throw new ArgumentNullException(nameof(baseLayer));
        _patchLayer = patchLayer;
    }

    public string Id { get; }
    public string Prefix { get; }
    public bool IsBaked => true;

    public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var key = Prefix + relativePath;
        if (_patchLayer is not null)
        {
            if (_patchLayer.Manifest.Assets.TryGetValue(key, out var patchedFile))
                return _patchLayer.ReadFile(patchedFile);
            if (_patchLayer.IsDeleted(key))
                return Task.FromException<byte[]>(new NotFoundError($"No packaged content for \"{key}\"."));
        }
        if (!_baseLayer.Manifest.Assets.TryGetValue(key, out var baseFile))
            return Task.FromException<byte[]>(new NotFoundError($"No packaged content for \"{key}\"."));
        return _baseLayer.ReadFile(baseFile);
    }

    public async Task<byte[]?> ReadChunkAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var key = Prefix + relativePath;
        if (_patchLayer is not null)
        {
            if (_patchLayer.Manifest.Chunks is { } pc && pc.TryGetValue(key, out var patchedChunk))
                return await _patchLayer.ReadFile(patchedChunk).ConfigureAwait(false);
            if (_patchLayer.IsDeleted(key))
                return null;
        }
        var chunks = _baseLayer.Manifest.Chunks;
        if (chunks is null) return null;
        return chunks.TryGetValue(key, out var hashed) ? await _baseLayer.ReadFile(hashed).ConfigureAwait(false) : null;
    }

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var key in _baseLayer.Manifest.Assets.Keys)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal) || key.Contains('#')) continue;
            if (_patchLayer is not null && _patchLayer.IsDeleted(key)) continue;
            set.Add(key[Prefix.Length..]);
        }
        if (_patchLayer is not null)
        {
            foreach (var key in _patchLayer.Manifest.Assets.Keys)
            {
                if (!key.StartsWith(Prefix, StringComparison.Ordinal) || key.Contains('#')) continue;
                set.Add(key[Prefix.Length..]);
            }
        }
        return Task.FromResult<IReadOnlyList<string>>(set.ToArray());
    }

    public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in _baseLayer.Manifest.Ids)
        {
            if (!k.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            if (_patchLayer is not null && _patchLayer.IsDeleted(k)) continue;
            map[k[Prefix.Length..]] = v;
        }
        if (_patchLayer is not null)
        {
            foreach (var (k, v) in _patchLayer.Manifest.Ids)
            {
                if (!k.StartsWith(Prefix, StringComparison.Ordinal)) continue;
                map[k[Prefix.Length..]] = v;
            }
        }
        foreach (var (path, id) in map)
            yield return (path, id);
    }
}

/// <summary>Read-only packaged <see cref="IAssetSource"/> reading content-hashed <c>&lt;hash&gt;.bin</c> files listed in <see cref="AssetManifest"/>.</summary>
public sealed class ContentAssetSource : IAssetSource
{
    private readonly Func<string, Task<byte[]>> _readFile;
    private readonly Func<AssetManifest> _manifest;

    public ContentAssetSource(
        string id,
        string prefix,
        Func<string, Task<byte[]>> readFile,
        Func<AssetManifest> manifest)
    {
        Id = id;
        Prefix = prefix;
        _readFile = readFile;
        _manifest = manifest;
    }

    public string Id { get; }
    public string Prefix { get; }
    public bool IsBaked => true;

    public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var key = Prefix + relativePath;
        if (!_manifest().Assets.TryGetValue(key, out var hashed))
            return Task.FromException<byte[]>(new NotFoundError($"No Baked Data for \"{key}\"."));
        return _readFile(hashed);
    }

    public async Task<byte[]?> ReadChunkAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var chunks = _manifest().Chunks;
        if (chunks is null) return null;
        var key = Prefix + relativePath;
        return chunks.TryGetValue(key, out var hashed) ? await _readFile(hashed).ConfigureAwait(false) : null;
    }

    public Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        var list = _manifest().Assets.Keys
            .Where(p => p.StartsWith(Prefix, StringComparison.Ordinal) && !p.Contains('#'))
            .Select(p => p[Prefix.Length..])
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();
        return Task.FromResult<IReadOnlyList<string>>(list);
    }

    public IEnumerable<(string Path, string Id)> GetIds(IReadOnlyList<string> authoredEndings) =>
        _manifest().Ids
            .Where(kv => kv.Key.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(kv => (kv.Key[Prefix.Length..], kv.Value));
}

/// <summary>Context passed into a <see cref="MaterialMapperDefinition"/> during import.</summary>
public sealed class MaterialMapContext(
    Func<JsonNode?, string, string?> texture,
    Action<string> warn)
{
    public string? Texture(JsonNode? source, string colorSpace) => texture(source, colorSpace);
    public void Warn(string message) => warn(message);
}

/// <summary>Translates a source format's material extension into engine Material JSON.</summary>
public sealed class MaterialMapperDefinition : IDefinedEntry
{
    public static RegistryKind<MaterialMapperDefinition> Kind { get; } = new(
        "icicle.materialMapper",
        [Verb.Add, Verb.Replace, Verb.Disable]);

    public MaterialMapperDefinition(
        string id,
        int version,
        string extension,
        Func<JsonObject, MaterialMapContext, JsonObject> map)
    {
        Id = id;
        Version = version;
        Extension = extension;
        Map = map;
    }

    public string Id { get; }
    public int Version { get; }
    public string Extension { get; }
    public Func<JsonObject, MaterialMapContext, JsonObject> Map { get; }

    IRegistryKind IDefinedEntry.Kind => Kind;
    public void Apply(IAppBuilder app) => app.Add(Kind, this);
}

/// <summary>Deterministic import context recording all files read in call order.</summary>
public sealed class ImportContext
{
    private readonly Func<string, Task<byte[]>> _read;
    private readonly Action<string> _warn;
    private readonly Action<string, byte[]> _emitChunk;

    internal ImportContext(
        string path,
        JsonObject settings,
        IReadOnlyList<MaterialMapperDefinition> materialMappers,
        Func<string, Task<byte[]>> read,
        Action<string> warn,
        Action<string, byte[]> emitChunk)
    {
        Path = path;
        Settings = settings;
        MaterialMappers = materialMappers;
        _read = read;
        _warn = warn;
        _emitChunk = emitChunk;
    }

    public string Path { get; }
    public JsonObject Settings { get; }
    public IReadOnlyList<MaterialMapperDefinition> MaterialMappers { get; }

    public Task<byte[]> ReadAsync(string path) => _read(path);
    public void Warn(string message) => _warn(message);
    public void EmitChunk(string id, byte[] bytes) => _emitChunk(id, bytes);
}

/// <summary>Output of running an <see cref="ImporterDefinition"/> on one source file.</summary>
public sealed record ImportResult(
    string Key,
    IReadOnlyList<string> Reads,
    JsonObject Settings,
    IReadOnlyDictionary<string, byte[]> Assets,
    IReadOnlyList<string> Warnings,
    IReadOnlyDictionary<string, byte[]>? Chunks = null,
    IReadOnlyList<string>? ChunkIds = null);

/// <summary>Deterministic source-file importer registered under <c>icicle.importer</c>.</summary>
public sealed class ImporterDefinition : IDefinedEntry
{
    public static RegistryKind<ImporterDefinition> Kind { get; } = new(
        "icicle.importer",
        [Verb.Add, Verb.Replace, Verb.Disable],
        checkReplace: static (old, next) =>
            string.Join(',', old.Produces) == string.Join(',', next.Produces)
                ? null
                : $"it must produce the same Asset Kinds ({string.Join(", ", old.Produces)})");

    public ImporterDefinition(
        string id,
        int version,
        IReadOnlyList<string> extensions,
        IReadOnlyList<string> produces,
        Func<ImportContext, Task<IReadOnlyDictionary<string, byte[]>>> importAsync,
        JsonObject? settingsSchema = null,
        JsonObject? defaults = null,
        AssetLook? look = null,
        Func<string, string>? kindOf = null,
        Func<string, string, JsonObject?>? remap = null)
    {
        Id = id;
        Version = version;
        Extensions = [.. extensions];
        Produces = [.. produces];
        ImportAsync = importAsync;
        SettingsSchema = settingsSchema ?? JsonSchemaValidator.OpenObjectSchema();
        Defaults = defaults is null ? new JsonObject() : (JsonObject)defaults.DeepClone();
        Look = look;
        KindOf = kindOf;
        Remap = remap;
    }

    public string Id { get; }
    public int Version { get; }
    public IReadOnlyList<string> Extensions { get; }
    public IReadOnlyList<string> Produces { get; }
    public Func<ImportContext, Task<IReadOnlyDictionary<string, byte[]>>> ImportAsync { get; }
    public JsonObject SettingsSchema { get; }
    public JsonObject Defaults { get; }
    public AssetLook? Look { get; }
    public Func<string, string>? KindOf { get; }
    public Func<string, string, JsonObject?>? Remap { get; }

    public string ResolveKind(string subAssetName) =>
        KindOf is not null ? KindOf(subAssetName) : (Produces.Count > 0 ? Produces[0] : string.Empty);

    IRegistryKind IDefinedEntry.Kind => Kind;
    public void Apply(IAppBuilder app) => app.Add(Kind, this);
}

/// <summary>SHA-256 Import Key derivation and deterministic source asset importing.</summary>
public static class ImportPipeline
{
    public static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Sha256Hex(string text) =>
        Sha256Hex(Encoding.UTF8.GetBytes(text));

    public static async Task<JsonObject> ReadImportSettingsAsync(
        ImporterDefinition importer,
        string path,
        Func<string, Task<byte[]>> read)
    {
        var sidecar = path + AssetSuffixes.Import;
        JsonObject? overrides = null;
        try
        {
            var bytes = await read(sidecar).ConfigureAwait(false);
            var text = Encoding.UTF8.GetString(bytes);
            overrides = TomlParser.Parse(AssetId.WithoutAssetId(text));
            overrides.Remove("importer");
            overrides.Remove("id");
        }
        catch (NotFoundError)
        {
            // Defaults only.
        }
        catch (TomlSyntaxError ex)
        {
            throw new InvalidOperationException($"\"{sidecar}\" is not TOML: {ex.Message}", ex);
        }
        return JsonUtil.ShallowMerge(importer.Defaults, overrides);
    }

    /// <summary>
    /// Computes the canonical <c>icicle.importKey@1</c> SHA-256 key covering importer id/version,
    /// settings, material mappers, baked layout versions of produced kinds, and read inputs in order.
    /// </summary>
    public static string ComputeImportKey(
        ImporterDefinition importer,
        JsonObject settings,
        IReadOnlyList<MaterialMapperDefinition> materialMappers,
        Func<string, int> bakedVersion,
        IReadOnlyList<(string Path, byte[] Bytes)> files)
    {
        var lines = new List<string>(3 + materialMappers.Count + importer.Produces.Count + files.Count)
        {
            "icicle.importKey@1",
            $"{importer.Id}@{importer.Version}",
            JsonUtil.ToCompactJson(settings),
        };
        foreach (var m in materialMappers) lines.Add($"{m.Id}@{m.Version}");
        foreach (var kind in importer.Produces) lines.Add($"{kind}@{bakedVersion(kind)}");
        foreach (var (path, bytes) in files) lines.Add($"{path} {Sha256Hex(bytes)}");
        return Sha256Hex(string.Join('\n', lines));
    }

    public static async Task<ImportResult> ImportAssetAsync(
        ImporterDefinition importer,
        string path,
        Func<string, Task<byte[]>> read,
        IReadOnlyList<MaterialMapperDefinition>? materialMappers = null,
        Func<string, int>? bakedVersion = null)
    {
        var mappers = materialMappers ?? [];
        var bv = bakedVersion ?? (static _ => 0);
        var settings = await ReadImportSettingsAsync(importer, path, read).ConfigureAwait(false);
        var mismatch = JsonSchemaValidator.Validate(settings, importer.SettingsSchema);
        if (mismatch is not null)
        {
            throw new InvalidOperationException(
                $"Import Settings of \"{path}\" are invalid: {mismatch.Path} {mismatch.Message}.");
        }

        var reads = new List<string>();
        var fileTasks = new List<Task<byte[]>>();
        var warnings = new List<string>();
        var chunks = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var gate = new Lock();

        var ctx = new ImportContext(
            path,
            settings,
            mappers,
            file =>
            {
                var task = read(file);
                lock (gate)
                {
                    reads.Add(file);
                    fileTasks.Add(task);
                }
                return task;
            },
            msg => { lock (gate) warnings.Add(msg); },
            (id, bytes) => { lock (gate) chunks[id] = bytes; });

        var assets = await importer.ImportAsync(ctx).ConfigureAwait(false);
        var readBytes = await Task.WhenAll(fileTasks).ConfigureAwait(false);
        var inputs = new (string Path, byte[] Bytes)[reads.Count];
        for (var i = 0; i < reads.Count; i++) inputs[i] = (reads[i], readBytes[i]);

        var key = ComputeImportKey(importer, settings, mappers, bv, inputs);
        var hasChunks = chunks.Count > 0;
        return new ImportResult(
            key,
            reads,
            settings,
            assets,
            warnings,
            hasChunks ? chunks : null,
            hasChunks ? [.. chunks.Keys] : null);
    }
}

/// <summary>On-disk import cache stored under <c>.icicle/cache/imports/</c>.</summary>
public static class ImportCache
{
    public const string Format = "icicle.importCache@1";

    public static string CachePrefix(string path) => ImportPipeline.Sha256Hex(path)[..32];

    public static string RecordPath(string path) => $".icicle/cache/imports/{CachePrefix(path)}.bin";

    public static string ChunkFilePath(string path, string chunkId) =>
        $".icicle/cache/imports/{CachePrefix(path)}.chunks/{EncodeChunkName(chunkId)}.bin";

    private static string EncodeChunkName(string chunkId)
    {
        var sb = new StringBuilder(chunkId.Length);
        foreach (var ch in chunkId)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')
                sb.Append(ch);
            else
                sb.Append(CultureInfo.InvariantCulture, $"%{(int)ch:x2}");
        }
        return sb.ToString();
    }

    public static async Task<byte[]?> ReadCachedChunkAsync(string path, string chunkId, IHostFiles files)
    {
        try { return await files.ReadAsync(ChunkFilePath(path, chunkId)).ConfigureAwait(false); }
        catch { return null; }
    }

    public static async Task<(ImportResult Result, bool Cached)> ImportCachedAsync(
        string path,
        ImporterDefinition importer,
        Func<string, Task<byte[]>> read,
        IReadOnlyList<MaterialMapperDefinition> materialMappers,
        Func<string, int> bakedVersion,
        IHostFiles? files,
        Action<string> warn)
    {
        if (files is not null)
        {
            var recordPath = RecordPath(path);
            try
            {
                var bytes = await files.ReadAsync(recordPath).ConfigureAwait(false);
                var hit = await TryReadRecordAsync(bytes, path, importer, read, materialMappers, bakedVersion).ConfigureAwait(false);
                if (hit is not null) return (hit, true);
            }
            catch
            {
                // Cache miss or corrupted record.
            }
        }

        var result = await ImportPipeline.ImportAssetAsync(importer, path, read, materialMappers, bakedVersion).ConfigureAwait(false);
        if (files is not null && result.Key.Length > 0)
        {
            await WriteRecordAndChunksAsync(path, importer, result, files, warn).ConfigureAwait(false);
        }
        return (result, false);
    }

    public static async Task<ImportResult> ReimportToCacheAsync(
        string path,
        ImporterDefinition importer,
        Func<string, Task<byte[]>> read,
        IReadOnlyList<MaterialMapperDefinition> materialMappers,
        Func<string, int> bakedVersion,
        IHostFiles? files,
        Action<string> warn)
    {
        var result = await ImportPipeline.ImportAssetAsync(importer, path, read, materialMappers, bakedVersion).ConfigureAwait(false);
        if (files is not null && result.Key.Length > 0)
        {
            await WriteRecordAndChunksAsync(path, importer, result, files, warn).ConfigureAwait(false);
        }
        return result;
    }

    private static async Task WriteRecordAndChunksAsync(
        string path,
        ImporterDefinition importer,
        ImportResult result,
        IHostFiles files,
        Action<string> warn)
    {
        try
        {
            await files.WriteAsync(RecordPath(path), SerializeRecord(path, importer, result)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            warn($"The Import Cache record of \"{path}\" could not be written: {ex.Message}");
        }

        if (result.Chunks is not null)
        {
            foreach (var (chunkId, bytes) in result.Chunks)
            {
                try
                {
                    await files.WriteAsync(ChunkFilePath(path, chunkId), bytes).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    warn($"The Import Cache chunk \"{chunkId}\" of \"{path}\" could not be written: {ex.Message}");
                }
            }
        }
    }

    internal static byte[] SerializeRecord(string path, ImporterDefinition importer, ImportResult result)
    {
        var baked = result.Assets.ToArray();
        var assetsArr = new JsonArray();
        var bodyLen = 0;
        foreach (var (name, bytes) in baked)
        {
            var pair = new JsonArray();
            pair.Add((JsonNode?)JsonValue.Create(name));
            pair.Add((JsonNode?)JsonValue.Create(bytes.Length));
            assetsArr.Add((JsonNode?)pair);
            bodyLen += bytes.Length;
        }

        var header = new JsonObject
        {
            ["format"] = Format,
            ["path"] = path,
            ["key"] = result.Key,
            ["importer"] = $"{importer.Id}@{importer.Version}",
            ["settings"] = result.Settings.DeepClone(),
            ["reads"] = JsonUtil.StringArray(result.Reads),
            ["assets"] = assetsArr,
            ["warnings"] = JsonUtil.StringArray(result.Warnings),
        };
        if (result.ChunkIds is { Count: > 0 })
            header["chunks"] = JsonUtil.StringArray(result.ChunkIds);

        var headBytes = Encoding.UTF8.GetBytes(JsonUtil.ToCompactJson(header) + "\n");
        var outBuf = new byte[headBytes.Length + bodyLen];
        Buffer.BlockCopy(headBytes, 0, outBuf, 0, headBytes.Length);
        var at = headBytes.Length;
        foreach (var (_, bytes) in baked)
        {
            Buffer.BlockCopy(bytes, 0, outBuf, at, bytes.Length);
            at += bytes.Length;
        }
        return outBuf;
    }

    private static async Task<ImportResult?> TryReadRecordAsync(
        byte[] bytes,
        string path,
        ImporterDefinition importer,
        Func<string, Task<byte[]>> read,
        IReadOnlyList<MaterialMapperDefinition> materialMappers,
        Func<string, int> bakedVersion)
    {
        var nl = Array.IndexOf(bytes, (byte)'\n');
        if (nl < 0) return null;
        var header = JsonNode.Parse(Encoding.UTF8.GetString(bytes, 0, nl)) as JsonObject;
        if (header is null ||
            !JsonSchemaValidator.TryGetString(header["format"], out var fmt) || fmt != Format ||
            !JsonSchemaValidator.TryGetString(header["path"], out var recPath) || recPath != path ||
            !JsonSchemaValidator.TryGetString(header["key"], out var recKey) ||
            header["assets"] is not JsonArray assetsArr ||
            header["reads"] is not JsonArray readsArr)
        {
            return null;
        }

        var assets = new Dictionary<string, byte[]>(assetsArr.Count, StringComparer.Ordinal);
        var at = nl + 1;
        foreach (var item in assetsArr)
        {
            if (item is not JsonArray pair || pair.Count != 2 ||
                !JsonSchemaValidator.TryGetString(pair[0], out var name) ||
                !JsonSchemaValidator.TryGetInt64(pair[1], out var size) ||
                size < 0 || at + size > bytes.Length)
            {
                return null;
            }
            var slice = new byte[size];
            Buffer.BlockCopy(bytes, at, slice, 0, (int)size);
            assets[name] = slice;
            at += (int)size;
        }
        if (at != bytes.Length) return null;

        var reads = new List<string>(readsArr.Count);
        foreach (var r in readsArr)
        {
            if (!JsonSchemaValidator.TryGetString(r, out var rs)) return null;
            reads.Add(rs);
        }

        var settings = await ImportPipeline.ReadImportSettingsAsync(importer, path, read).ConfigureAwait(false);
        var files = new (string Path, byte[] Bytes)[reads.Count];
        for (var i = 0; i < reads.Count; i++)
            files[i] = (reads[i], await read(reads[i]).ConfigureAwait(false));

        var currentKey = ImportPipeline.ComputeImportKey(importer, settings, materialMappers, bakedVersion, files);
        if (!string.Equals(currentKey, recKey, StringComparison.Ordinal)) return null;

        var warnings = new List<string>();
        if (header["warnings"] is JsonArray warnArr)
        {
            foreach (var w in warnArr)
            {
                if (JsonSchemaValidator.TryGetString(w, out var ws)) warnings.Add(ws);
            }
        }
        List<string>? chunkIds = null;
        if (header["chunks"] is JsonArray chArr && chArr.Count > 0)
        {
            chunkIds = [];
            foreach (var c in chArr)
            {
                if (JsonSchemaValidator.TryGetString(c, out var cs)) chunkIds.Add(cs);
            }
        }
        return new ImportResult(recKey, reads, settings, assets, warnings, Chunks: null, ChunkIds: chunkIds);
    }
}

/// <summary>Built-in code Asset Kinds (<c>icicle.script</c> supporting <c>.cs</c> plus TS/JS compat, and <c>icicle.shader</c>).</summary>
public static partial class CodeAssetKinds
{
    public static IReadOnlyList<string> ScriptExtensions { get; } = [".cs", ".ts", ".tsx", ".mts", ".js", ".mjs"];
    public static IReadOnlyList<string> ShaderExtensions { get; } = [".wesl", ".wgsl"];

    [GeneratedRegex(@"\.d\.[cm]?ts$", RegexOptions.IgnoreCase)]
    private static partial Regex DeclarationFileRegex();

    public static bool IsDeclarationFile(string path) => DeclarationFileRegex().IsMatch(path);

    public static AssetKindDefinition Script { get; } = AssetKindDefinition.DefineSync(
        "icicle.script",
        static (bytes, _) => Encoding.UTF8.GetString(bytes),
        extensions: ScriptExtensions,
        isCode: true,
        look: new AssetLook("Script", "script", "script"));

    public static AssetKindDefinition Shader { get; } = AssetKindDefinition.DefineSync(
        "icicle.shader",
        static (bytes, _) => Encoding.UTF8.GetString(bytes),
        extensions: ShaderExtensions,
        isCode: true,
        look: new AssetLook("Shader", "shader", "script"));
}

/// <summary>Status snapshot of one tracked Asset handle.</summary>
public sealed record AssetInfo(
    uint Handle,
    string Ref,
    string Kind,
    string Path,
    AssetState State,
    int Generation,
    string? Error,
    IReadOnlyList<string> Warnings,
    bool Previewed,
    string? Id = null,
    JsonNode? Details = null);

public sealed record AssetChange(
    uint Handle,
    string Ref,
    string Event,
    string? PreviousRef = null);

public sealed record AssetJobs(int Importing, int Baking, int Done, int Failed);

public sealed record InlineAsset(string Ref, object Data, IReadOnlyList<string> Loads);

/// <summary>Core Asset Event message written at the start of each Step by <c>icicle.applyAssetLoads</c>.</summary>
public static class CoreMessages
{
    public static MessageDefinition AssetEvent { get; } = MessageDefinition.Define(
        "icicle.AssetEvent",
        ComponentSchema.Create(
            ("asset", FieldSchema.U32),
            ("event", FieldSchema.EnumOf("loaded", "failed", "reloaded", "released"))));
}

/// <summary>
/// Central asynchronous Asset Store attached to every <see cref="App"/>.
/// Loads decode asynchronously in the background and commit atomically in request order at the
/// start of the next Step via <c>icicle.applyAssetLoads</c>.
/// </summary>
public sealed partial class AssetStore : IDisposable
{
    public const string ApplySystemId = "icicle.applyAssetLoads";
    public const int ChangesKept = 2000;

    public static ObjectResourceDefinition<AssetStore> Resource { get; } =
        ResourceDefinition.DefineObject<AssetStore>("icicle.Assets", state: false, threadSafe: true);

    public static SystemDefinition ApplyLoadsSystem { get; } = SystemDefinition.Define(
        ApplySystemId,
        on: CoreSchedules.First,
        edit: EditPolicy.Run,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["events"] = SystemParam.WriteMessages(CoreMessages.AssetEvent),
        },
        run: static ctx =>
        {
            var store = Of(ctx.World);
            store?.ApplyPending(ctx.MessagesWriter("events"));
        });

    [GeneratedRegex(@"^\.(?!(?:import|uid|icicle)$)[a-z][a-z0-9]*$")]
    private static partial Regex AuthoredEndingRegex();

    private enum PendingKind { Load, Release }

    private sealed class PendingCommit(
        PendingKind kind,
        AssetSlot slot,
        int generation,
        object? data = null,
        string? error = null,
        List<string>? warnings = null,
        List<uint>? deps = null,
        bool previewed = false,
        byte[]? encoded = null)
    {
        public PendingKind Kind { get; } = kind;
        public AssetSlot Slot { get; } = slot;
        public int Generation { get; } = generation;
        public object? Data { get; } = data;
        public string? Error { get; } = error;
        public List<string> Warnings { get; } = warnings ?? [];
        public List<uint> Deps { get; } = deps ?? [];
        public bool Previewed { get; } = previewed;
        public byte[]? Encoded { get; } = encoded;
    }

    private sealed class AssetSlot(uint handle, string kind, string path)
    {
        private string _path = path;
        private string _ref = $"{kind}:{path}";
        private int _state = (int)AssetState.Loading;
        private int _generation = 1;
        private object? _data;

        public uint Handle { get; } = handle;
        public string Kind { get; } = kind;
        public string Path
        {
            get => _path;
            set
            {
                _path = value;
                Volatile.Write(ref _ref, $"{Kind}:{value}");
            }
        }
        public string Ref => Volatile.Read(ref _ref);
        public AssetState State
        {
            get => (AssetState)Volatile.Read(ref _state);
            set => Volatile.Write(ref _state, (int)value);
        }
        public int Generation
        {
            get => Volatile.Read(ref _generation);
            set => Volatile.Write(ref _generation, value);
        }
        public int AppliedGeneration { get; set; }
        public object? Data
        {
            get => Volatile.Read(ref _data);
            set => Volatile.Write(ref _data, value);
        }
        public byte[]? Encoded { get; set; }
        public string? Error { get; set; }
        public List<string> Warnings { get; set; } = [];
        public HashSet<uint> DependsOn { get; set; } = [];
        public bool Previewed { get; set; }
        public bool PendingRelease { get; set; }
        public int GenerationBeforeRelease { get; set; }
        public bool HasPendingLoad { get; set; }
        public PendingCommit? QueuedCommit { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly IRegistry _registry;
    private readonly IHostFiles? _hostFiles;
    private readonly Action<string> _warn;
    private readonly Dictionary<string, AssetKindDefinition> _kinds = new(StringComparer.Ordinal);
    private readonly List<AssetKindDefinition> _kindList = [];
    private readonly List<ImporterDefinition> _importers = [];
    private readonly List<MaterialMapperDefinition> _materialMappers = [];
    private readonly List<IAssetSource> _sources = []; // sorted longest prefix first
    private readonly List<string> _authoredEndings = [];
    private readonly List<IDisposable> _watchSubs = [];

    private readonly Dictionary<uint, AssetSlot> _byHandle = [];
    private readonly Dictionary<string, AssetSlot> _byRef = new(StringComparer.Ordinal);
    private AssetSlot?[] _slots = new AssetSlot?[64];
    private readonly List<PendingCommit> _commitQueue = [];
    private readonly HashSet<Task> _inflight = [];
    private readonly ConcurrentDictionary<uint, byte[]> _encodedPages = new();
    private uint _nextHandle = 1;
    private int _jobsImporting;
    private int _jobsDone;
    private int _jobsFailed;
    private bool _disposed;

    public AssetStore(IRegistry registry, IHostFiles? hostFiles = null, Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
        _hostFiles = hostFiles;
        _warn = warn ?? (static _ => { });
        Index = new AssetIndex();
        Changes = new RingFeed<AssetChange>(ChangesKept);
        FileChanges = new RingFeed<string>(ChangesKept);

        ValidateAndCollectExtensions(registry);

        foreach (var entry in registry.GetEntries(MaterialMapperDefinition.Kind))
        {
            if (entry.Enabled) _materialMappers.Add(entry.Value);
        }

        _sources.AddRange(
            registry.GetEntries(IAssetSource.Kind)
                .Where(static e => e.Enabled)
                .Select(static e => e.Value)
                .OrderByDescending(static s => s.Prefix.Length));

        foreach (var src in _sources)
        {
            var sub = src.Watch(paths =>
            {
                var full = paths.Select(p => src.Prefix + p).ToArray();
                lock (_gate)
                {
                    foreach (var fp in full) FileChanges.Push(fp);
                }
            });
            if (sub is not null) _watchSubs.Add(sub);
        }
    }

    public IRegistry Registry => _registry;
    public AssetIndex Index { get; }
    public RingFeed<AssetChange> Changes { get; }
    public RingFeed<string> FileChanges { get; }
    public IReadOnlyList<string> AuthoredEndings => _authoredEndings;
    public IReadOnlyList<AssetKindDefinition> Kinds => _kindList;
    public IReadOnlyList<ImporterDefinition> Importers => _importers;
    public IReadOnlyList<IAssetSource> Sources => _sources;
    public AssetJobs Jobs => new(
        Volatile.Read(ref _jobsImporting),
        0,
        Volatile.Read(ref _jobsDone),
        Volatile.Read(ref _jobsFailed));

    public static AssetStore? Of(World world) =>
        world.Registry.GetEntry(ResourceDefinition.Kind, Resource.Id) is not null
            ? world.GetObjectResource<AssetStore>(Resource)
            : null;

    private void ValidateAndCollectExtensions(IRegistry registry)
    {
        var kindEntries = registry.GetEntries(AssetKindDefinition.Kind).Where(static e => e.Enabled).ToArray();
        var importerEntries = registry.GetEntries(ImporterDefinition.Kind).Where(static e => e.Enabled).ToArray();
        var issues = new List<BuildIssue>();
        var claims = new Dictionary<string, (string What, string KindId, string EntryId, string Plugin)>(StringComparer.Ordinal);

        foreach (var e in kindEntries)
        {
            foreach (var ext in e.Value.Extensions)
            {
                if (!e.Value.IsCode && !AuthoredEndingRegex().IsMatch(ext))
                {
                    issues.Add(new BuildIssue(
                        "asset/ending-form",
                        $"Asset Kind \"{e.Id}\" (Plugin \"{e.Plugin}\") claims \"{ext}\", but its authored files end in one lowercase word, like \".level\", other than \".import\", \".uid\" and \".icicle\".",
                        e.Plugin,
                        e.Id,
                        AssetKindDefinition.Kind.Id,
                        [e.Plugin]));
                }
            }
        }

        void Claim(string what, string kindId, string entryId, string plugin, IReadOnlyList<string> extensions)
        {
            foreach (var ext in extensions)
            {
                var key = ext.ToLowerInvariant();
                if (!claims.TryGetValue(key, out var first))
                {
                    claims[key] = (what, kindId, entryId, plugin);
                    continue;
                }
                var names = first.What == what
                    ? $"{what}s \"{first.EntryId}\" (Plugin \"{first.Plugin}\") and \"{entryId}\""
                    : $"{first.What} \"{first.EntryId}\" (Plugin \"{first.Plugin}\") and {what} \"{entryId}\"";
                issues.Add(new BuildIssue(
                    "asset/extension-claimed",
                    $"{names} (Plugin \"{plugin}\") both claim \"{ext}\".",
                    first.Plugin,
                    entryId,
                    kindId,
                    [first.Plugin, plugin],
                    "Replace or disable one of them in a Plugin that requires the other."));
            }
        }

        foreach (var e in kindEntries)
            Claim("Asset Kind", AssetKindDefinition.Kind.Id, e.Id, e.Plugin, e.Value.Extensions);
        foreach (var e in importerEntries)
            Claim("Importer", ImporterDefinition.Kind.Id, e.Id, e.Plugin, e.Value.Extensions);

        if (issues.Count > 0) throw new AppBuildError(issues);

        foreach (var e in kindEntries)
        {
            _kinds[e.Id] = e.Value;
            _kindList.Add(e.Value);
            if (!e.Value.IsCode) _authoredEndings.AddRange(e.Value.Extensions);
        }
        foreach (var e in importerEntries) _importers.Add(e.Value);
    }

    /// <summary>Loads the last-seen cache (if present) and scans mounted Asset Sources into <see cref="Index"/>.</summary>
    public async Task StartIdsAsync(CancellationToken cancellationToken = default)
    {
        if (_hostFiles is not null)
        {
            try
            {
                var seenBytes = await _hostFiles.ReadAsync(AssetIndex.SeenFile, cancellationToken).ConfigureAwait(false);
                Index.Recall(Encoding.UTF8.GetString(seenBytes));
            }
            catch
            {
                // Missing cache is normal on first run.
            }
        }
        RefreshIds();
    }

    /// <summary>Re-scans all mounted Asset Sources (respecting longest-prefix masking) into <see cref="Index"/>.</summary>
    public void RefreshIds()
    {
        var collected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var src in _sources)
        {
            foreach (var (relPath, id) in src.GetIds(_authoredEndings))
            {
                var full = src.Prefix + relPath;
                if (FindSource(full) is { Source: var owner } && ReferenceEquals(owner, src))
                {
                    collected[full] = id;
                }
            }
        }

        var changes = new List<(string Path, string? Id)>();
        foreach (var (existingPath, _) in Index.Held().ToArray())
        {
            if (!collected.ContainsKey(existingPath)) changes.Add((existingPath, null));
        }
        foreach (var (path, id) in collected) changes.Add((path, id));
        Index.Set(changes);
    }

    public async Task SaveSeenCacheAsync(CancellationToken cancellationToken = default)
    {
        if (_hostFiles is null) return;
        var bytes = Encoding.UTF8.GetBytes(Index.SeenText());
        await _hostFiles.WriteAsync(AssetIndex.SeenFile, bytes, cancellationToken).ConfigureAwait(false);
    }

    public AssetKindDefinition? FindKind(string kindId) => _kinds.GetValueOrDefault(kindId);

    public AssetKindDefinition? FindKindForFile(string path)
    {
        if (AssetId.IsSidecar(path) || CodeAssetKinds.IsDeclarationFile(path)) return null;
        AssetKindDefinition? best = null;
        var bestLen = -1;
        foreach (var k in _kindList)
        {
            foreach (var ext in k.Extensions)
            {
                if (ext.Length > bestLen && AssetId.EndsIn(path, ext))
                {
                    best = k;
                    bestLen = ext.Length;
                }
            }
        }
        return best;
    }

    public ImporterDefinition? FindImporterForFile(string path)
    {
        if (AssetId.IsSidecar(path)) return null;
        ImporterDefinition? best = null;
        var bestLen = -1;
        foreach (var imp in _importers)
        {
            foreach (var ext in imp.Extensions)
            {
                if (ext.Length > bestLen && AssetId.EndsIn(path, ext))
                {
                    best = imp;
                    bestLen = ext.Length;
                }
            }
        }
        return best;
    }

    public string? IdHolderOf(string path) =>
        AssetId.IdHolderOf(path, FindKindForFile(path), FindImporterForFile(path) is not null);

    public (IAssetSource Source, string RelativePath)? FindSource(string fullPath)
    {
        foreach (var src in _sources)
        {
            if (fullPath.StartsWith(src.Prefix, StringComparison.Ordinal))
                return (src, fullPath[src.Prefix.Length..]);
        }
        return null;
    }

    /// <summary>Resolves <c>&lt;kind&gt;:&lt;id|path&gt;[#sub]</c> to its canonical form (preferring Asset Id when indexed).</summary>
    public string CanonicalRef(string reference)
    {
        var (kind, path) = AssetReference.Parse(reference);
        if (path.StartsWith('#')) return $"{kind}:{path}";
        var (file, sub) = AssetReference.SplitName(path);
        if (AssetId.IsValid(file)) return $"{kind}:{file}{sub}";
        var id = Index.IdOf(file);
        return id is not null ? $"{kind}:{id}{sub}" : $"{kind}:{file}{sub}";
    }

    /// <summary>Resolves a reference's file target (Asset Id or Asset Path) to a mounted Asset Path.</summary>
    public string ResolveFilePath(string target)
    {
        if (!AssetId.IsValid(target)) return AssetPath.Normalize(target);
        var resolved = Index.PathOf(target);
        if (resolved is not null) return resolved;
        var holders = Index.HoldersOf(target);
        if (holders.Count > 1)
            throw new InvalidOperationException($"Asset Id \"{target}\" is held by multiple files: {string.Join(", ", holders)}.");
        throw new NotFoundError($"No file has Asset Id \"{target}\".");
    }

    public uint Request(string reference) => Load(reference);

    /// <summary>Requests an Asset to be loaded (idempotent; revokes pending release if re-requested before next Step).</summary>
    public uint Load(string reference)
    {
        var canonical = CanonicalRef(reference);
        var (kind, path) = AssetReference.Parse(canonical);

        lock (_gate)
        {
            if (_byRef.TryGetValue(canonical, out var existing))
            {
                if (existing.PendingRelease)
                {
                    // Revoke deferred release and preserve current/pending state.
                    existing.PendingRelease = false;
                    existing.Generation = existing.GenerationBeforeRelease;
                    _commitQueue.RemoveAll(c => c.Kind == PendingKind.Release && ReferenceEquals(c.Slot, existing));
                    return existing.Handle;
                }
                if (existing.State is AssetState.Loading or AssetState.Ready)
                    return existing.Handle;
                // Re-load previously failed or released asset under the same handle.
                existing.State = AssetState.Loading;
                existing.Error = null;
                existing.Generation++;
                StartLoadLocked(existing);
                return existing.Handle;
            }

            // Also check if already loaded under the alternate path/id spelling.
            var alternate = FindSlotByAlternateKeyLocked(kind, path);
            if (alternate is not null)
            {
                if (alternate.PendingRelease)
                {
                    alternate.PendingRelease = false;
                    alternate.Generation = alternate.GenerationBeforeRelease;
                    _commitQueue.RemoveAll(c => c.Kind == PendingKind.Release && ReferenceEquals(c.Slot, alternate));
                }
                return alternate.Handle;
            }

            var slot = RegisterSlotLocked(kind, path);
            StartLoadLocked(slot);
            return slot.Handle;
        }
    }

    private AssetSlot RegisterSlotLocked(string kind, string path)
    {
        var handle = _nextHandle++;
        var slot = new AssetSlot(handle, kind, path);
        _byHandle[handle] = slot;
        _byRef[slot.Ref] = slot;
        var slots = _slots;
        if (handle >= (uint)slots.Length)
        {
            var newLen = slots.Length;
            while (handle >= (uint)newLen) newLen *= 2;
            var next = new AssetSlot?[newLen];
            Array.Copy(slots, next, slots.Length);
            next[handle] = slot;
            Volatile.Write(ref _slots, next);
        }
        else
        {
            Volatile.Write(ref slots[handle], slot);
        }
        return slot;
    }

    private AssetSlot? TryGetSlotLockFree(uint handle)
    {
        if (handle == 0u) return null;
        var slots = Volatile.Read(ref _slots);
        return handle < (uint)slots.Length ? Volatile.Read(ref slots[handle]) : null;
    }

    private AssetSlot? FindSlotByAlternateKeyLocked(string kind, string path)
    {
        if (path.StartsWith('#')) return null;
        var (file, sub) = AssetReference.SplitName(path);
        var altTarget = AssetId.IsValid(file) ? Index.PathOf(file) : Index.IdOf(file);
        if (altTarget is null) return null;
        return _byRef.GetValueOrDefault($"{kind}:{altTarget}{sub}");
    }

    /// <summary>Decodes a synchronous content-addressed inline asset without queueing a load.</summary>
    public InlineAsset DecodeInline(string kindId, JsonObject json)
    {
        var kind = FindKind(kindId);
        if (kind?.Inline is null)
            throw new InvalidOperationException($"cannot hold a \"{kindId}\" Asset inline");
        if (!kind.IsSyncDecode)
            throw new InvalidOperationException($"cannot hold a \"{kindId}\" Asset inline, as its decode is asynchronous");

        var loads = new List<string>();
        var canonicalJson = AssetReference.WithCanonicalRefs(json, CanonicalRef);
        var bytes = Encoding.UTF8.GetBytes(JsonUtil.ToCompactJson(canonicalJson));
        var ctx = new AssetContext(
            "#inline",
            _registry,
            r =>
            {
                loads.Add(CanonicalRef(r));
                return 0u;
            },
            static _ => { });
        var vt = kind.DecodeAsync(bytes, ctx);
        if (!vt.IsCompletedSuccessfully)
            throw new InvalidOperationException($"cannot hold a \"{kindId}\" Asset inline, as its decode is asynchronous");
        var data = vt.Result;
        var hash = Fnv1a.Hash64(JsonUtil.ToCompactJson(kind.Inline(data, _registry)));
        return new InlineAsset($"{kindId}:#inline/{hash}", data, loads);
    }

    /// <summary>Creates or deduplicates a content-addressed inline Asset (<c>&lt;kind&gt;:#inline/&lt;16hex&gt;</c>).</summary>
    public uint LoadInline(string kindId, JsonObject json)
    {
        var inline = DecodeInline(kindId, json);
        var depHandles = new List<uint>(inline.Loads.Count);
        foreach (var depRef in inline.Loads) depHandles.Add(Load(depRef));
        lock (_gate)
        {
            if (_byRef.TryGetValue(inline.Ref, out var existing) && existing.State != AssetState.Released)
            {
                if (existing.PendingRelease)
                {
                    existing.PendingRelease = false;
                    existing.Generation = existing.GenerationBeforeRelease;
                    _commitQueue.RemoveAll(c => c.Kind == PendingKind.Release && ReferenceEquals(c.Slot, existing));
                }
                return existing.Handle;
            }
        }
        return Create(inline.Ref, inline.Data, depHandles);
    }

    /// <summary>Creates an anonymous or direct in-memory Asset that takes effect at the start of the next Step.</summary>
    public uint Create(string reference, object data, IEnumerable<uint>? dependencies = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var (kindId, path) = AssetReference.Parse(reference);
        var canonical = $"{kindId}:{path}";
        var kind = FindKind(kindId);
        var encoded = kind?.Encode is not null ? kind.Encode(data) : null;
        var deps = dependencies is null ? new List<uint>() : [.. dependencies.Where(static h => h != 0u)];

        lock (_gate)
        {
            if (!_byRef.TryGetValue(canonical, out var slot))
            {
                slot = RegisterSlotLocked(kindId, path);
            }
            else
            {
                slot.PendingRelease = false;
                slot.Generation++;
            }
            var commit = new PendingCommit(PendingKind.Load, slot, slot.Generation, data: data, deps: deps, encoded: encoded);
            slot.HasPendingLoad = true;
            slot.QueuedCommit = commit;
            _commitQueue.Add(commit);
            return slot.Handle;
        }
    }

    /// <summary>Replaces an Asset's in-memory data on the next Step (emitting <c>reloaded</c> if already loaded).</summary>
    public uint Replace(string reference, object data, IEnumerable<uint>? dependencies = null) =>
        Create(reference, data, dependencies);

    /// <summary>Reloads a file-backed Asset from its source, clearing any active memory preview.</summary>
    public uint Reload(string reference)
    {
        var canonical = CanonicalRef(reference);
        var (kind, path) = AssetReference.Parse(canonical);
        if (path.StartsWith('#'))
            throw new InvalidOperationException($"Anonymous Asset \"{canonical}\" has no source file to reload.");

        lock (_gate)
        {
            if (!_byRef.TryGetValue(canonical, out var slot))
            {
                slot = RegisterSlotLocked(kind, path);
            }
            else
            {
                slot.PendingRelease = false;
                slot.Generation++;
            }
            StartLoadLocked(slot);
            return slot.Handle;
        }
    }

    /// <summary>Injects an authored JSON preview in memory without writing to disk (cleared by next <see cref="Reload"/>).</summary>
    public uint PreviewJson(string reference, JsonNode? json)
    {
        var canonical = CanonicalRef(reference);
        var (kindId, path) = AssetReference.Parse(canonical);
        if (path.Contains('#'))
            throw new InvalidOperationException($"Cannot preview sub-asset or anonymous Asset \"{canonical}\".");
        var kind = FindKind(kindId)
            ?? throw new InvalidOperationException($"Unknown Asset Kind \"{kindId}\".");
        if (kind.Author is null)
            throw new InvalidOperationException($"Asset Kind \"{kindId}\" does not support authoring previews.");

        var bytes = kind.Author(json, _registry);
        AssetSlot slot;
        int gen;
        lock (_gate)
        {
            if (!_byRef.TryGetValue(canonical, out slot!))
            {
                slot = RegisterSlotLocked(kindId, path);
            }
            else
            {
                slot.PendingRelease = false;
                slot.Generation++;
            }
            gen = slot.Generation;
            var task = DecodeBytesIntoSlotAsync(slot, gen, kind, path, bytes, [], previewed: true);
            TrackInflightLocked(task);
        }
        return slot.Handle;
    }

    /// <summary>Queues a deferred release taking effect at the start of the next Step (retaining handle for reuse).</summary>
    public bool Release(string reference)
    {
        var canonical = CanonicalRef(reference);
        var (kind, path) = AssetReference.Parse(canonical);
        lock (_gate)
        {
            var slot = _byRef.GetValueOrDefault(canonical) ?? FindSlotByAlternateKeyLocked(kind, path);
            if (slot is null || slot.State == AssetState.Released || slot.PendingRelease)
                return false;
            slot.GenerationBeforeRelease = slot.Generation;
            slot.Generation++;
            slot.PendingRelease = true;
            _commitQueue.Add(new PendingCommit(PendingKind.Release, slot, slot.Generation));
            return true;
        }
    }

    /// <summary>Waits until every in-flight load/import/decode (including transitive dependencies) has completed.</summary>
    public async Task SettledAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task[] batch;
            lock (_gate)
            {
                if (_inflight.Count == 0) return;
                batch = [.. _inflight];
            }
            await Task.WhenAll(batch).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Applies all completed loads and queued releases in request order, emitting <c>icicle.AssetEvent</c>.</summary>
    public int ApplyPending(MessageWriter? eventWriter = null)
    {
        List<PendingCommit> ready;
        lock (_gate)
        {
            if (_commitQueue.Count == 0) return 0;
            ready = [.. _commitQueue];
            _commitQueue.Clear();
        }

        var applied = 0;
        foreach (var item in ready)
        {
            string? eventName = null;
            lock (_gate)
            {
                var slot = item.Slot;
                if (item.Generation != slot.Generation) continue;
                slot.AppliedGeneration = item.Generation;
                if (item.Kind == PendingKind.Release)
                {
                    slot.PendingRelease = false;
                    slot.State = AssetState.Released;
                    slot.Data = null;
                    slot.Encoded = null;
                    slot.Error = null;
                    slot.Warnings = [];
                    slot.DependsOn.Clear();
                    slot.Previewed = false;
                    _encodedPages.TryRemove(slot.Handle, out _);
                    eventName = "released";
                }
                else
                {
                    slot.HasPendingLoad = false;
                    slot.QueuedCommit = null;
                    if (item.Error is not null)
                    {
                        slot.State = AssetState.Failed;
                        slot.Error = item.Error;
                        slot.Warnings = item.Warnings;
                        slot.Previewed = false;
                        eventName = "failed";
                    }
                    else
                    {
                        var wasReady = slot.State == AssetState.Ready;
                        slot.Data = item.Data;
                        slot.Encoded = item.Encoded;
                        slot.Error = null;
                        slot.Warnings = item.Warnings;
                        slot.DependsOn = [.. item.Deps];
                        slot.Previewed = item.Previewed;
                        if (item.Encoded is not null) _encodedPages[slot.Handle] = item.Encoded;
                        else _encodedPages.TryRemove(slot.Handle, out _);
                        // Publish Ready state after payload/encoded bytes so lock-free GetState readers never observe stale data.
                        slot.State = AssetState.Ready;
                        eventName = wasReady ? "reloaded" : "loaded";
                    }
                }
                Changes.Push(new AssetChange(slot.Handle, slot.Ref, eventName));
                applied++;
            }

            if (eventName is not null && eventWriter is not null)
            {
                eventWriter.Write(("asset", item.Slot.Handle), ("event", eventName));
            }
        }
        return applied;
    }

    public uint? Lookup(string reference)
    {
        var canonical = CanonicalRef(reference);
        var (kind, path) = AssetReference.Parse(canonical);
        lock (_gate)
        {
            var slot = _byRef.GetValueOrDefault(canonical) ?? FindSlotByAlternateKeyLocked(kind, path);
            return slot?.Handle;
        }
    }

    public T? GetData<T>(uint handle) where T : class =>
        TryGetSlotLockFree(handle) is { } slot && slot.State == AssetState.Ready
            ? slot.Data as T
            : null;

    public object? GetData(uint handle) =>
        TryGetSlotLockFree(handle) is { } slot && slot.State == AssetState.Ready
            ? slot.Data
            : null;

    /// <summary>Returns the current generation of <paramref name="handle"/> in O(1) without locking or allocating.</summary>
    public bool TryGetGeneration(AssetHandle handle, out int generation)
    {
        if (TryGetSlotLockFree(handle.Value) is { } slot)
        {
            generation = slot.Generation;
            return true;
        }
        generation = 0;
        return false;
    }

    /// <summary>Returns the current <see cref="AssetState"/> of <paramref name="handle"/>, or <see langword="null"/> if unknown.</summary>
    public AssetState? GetState(AssetHandle handle) =>
        TryGetSlotLockFree(handle.Value)?.State;

    internal string? GetRef(uint handle) =>
        TryGetSlotLockFree(handle)?.Ref;

    /// <summary>Thread-safe access to encoded asset payload written for kinds supplying <see cref="AssetKindDefinition.Encode"/>.</summary>
    public byte[]? GetEncodedBytes(uint handle) =>
        handle != 0u && _encodedPages.TryGetValue(handle, out var bytes) ? bytes : null;

    public AssetInfo? GetInfo(uint handle)
    {
        if (handle == 0u) return null;
        lock (_gate)
        {
            return _byHandle.TryGetValue(handle, out var slot) ? MakeInfoLocked(slot) : null;
        }
    }

    public AssetInfo? GetInfo(string reference) =>
        Lookup(reference) is uint h ? GetInfo(h) : null;

    public IReadOnlyList<AssetInfo> GetEntries(string? kindFilter = null)
    {
        lock (_gate)
        {
            return _byHandle.Values
                .Where(s => kindFilter is null || string.Equals(s.Kind, kindFilter, StringComparison.Ordinal))
                .OrderBy(static s => s.Ref, StringComparer.Ordinal)
                .Select(MakeInfoLocked)
                .ToArray();
        }
    }

    public IReadOnlyList<uint> DependsOn(uint handle)
    {
        lock (_gate)
        {
            return _byHandle.TryGetValue(handle, out var slot) ? [.. slot.DependsOn] : [];
        }
    }

    /// <summary>
    /// Resolves a non-zero Asset handle to the canonical string hashed by <see cref="WorldHasher"/>
    /// (inline compact JSON for anonymous inlineable assets, otherwise canonical ref string).
    /// </summary>
    public string ResolveCanonicalForHash(uint handle)
    {
        if (handle == 0u) return string.Empty;
        lock (_gate)
        {
            if (!_byHandle.TryGetValue(handle, out var slot))
                return string.Empty;
            if (slot.Path.StartsWith('#') && slot.State == AssetState.Ready && slot.Data is not null)
            {
                var kind = FindKind(slot.Kind);
                if (kind?.Inline is not null)
                    return JsonUtil.ToCompactJson(kind.Inline(slot.Data, _registry));
            }
            return slot.Ref;
        }
    }

    internal void RenameTrackedFile(string fromPath, string toPath)
    {
        lock (_gate)
        {
            foreach (var slot in _byHandle.Values)
            {
                if (slot.Path.StartsWith('#')) continue;
                var (file, sub) = AssetReference.SplitName(slot.Path);
                if (!string.Equals(file, fromPath, StringComparison.Ordinal)) continue;
                var oldRef = slot.Ref;
                _byRef.Remove(oldRef);
                slot.Path = toPath + sub;
                _byRef[slot.Ref] = slot;
                Changes.Push(new AssetChange(slot.Handle, slot.Ref, "renamed", oldRef));
            }
        }
    }

    public async Task<byte[]> ReadFileAsync(string path, CancellationToken cancellationToken = default)
    {
        var norm = AssetPath.Normalize(path);
        var found = FindSource(norm) ?? throw new NotFoundError($"No Asset Source covers \"{norm}\".");
        return await found.Source.ReadAsync(found.RelativePath, cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteFileAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
    {
        var norm = AssetPath.Normalize(path);
        var found = FindSource(norm) ?? throw new NotFoundError($"No Asset Source covers \"{norm}\".");
        if (!found.Source.CanWrite)
            throw new InvalidOperationException($"Asset Source \"{found.Source.Id}\" is read-only.");
        await found.Source.WriteAsync(found.RelativePath, bytes, cancellationToken).ConfigureAwait(false);
        RefreshIds();
    }

    public async Task MoveFileAsync(string from, string to, CancellationToken cancellationToken = default)
    {
        var normFrom = AssetPath.Normalize(from);
        var normTo = AssetPath.Normalize(to);
        var srcFrom = FindSource(normFrom) ?? throw new NotFoundError($"No Asset Source covers \"{normFrom}\".");
        var srcTo = FindSource(normTo) ?? throw new NotFoundError($"No Asset Source covers \"{normTo}\".");
        if (ReferenceEquals(srcFrom.Source, srcTo.Source) && srcFrom.Source.CanMove)
        {
            await srcFrom.Source.MoveAsync(srcFrom.RelativePath, srcTo.RelativePath, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var data = await srcFrom.Source.ReadAsync(srcFrom.RelativePath, cancellationToken).ConfigureAwait(false);
            await srcTo.Source.WriteAsync(srcTo.RelativePath, data, cancellationToken).ConfigureAwait(false);
            await srcFrom.Source.RemoveAsync(srcFrom.RelativePath, cancellationToken).ConfigureAwait(false);
        }
        RenameTrackedFile(normFrom, normTo);
        RefreshIds();
    }

    public async Task RemoveFileAsync(string path, CancellationToken cancellationToken = default)
    {
        var norm = AssetPath.Normalize(path);
        var found = FindSource(norm) ?? throw new NotFoundError($"No Asset Source covers \"{norm}\".");
        await found.Source.RemoveAsync(found.RelativePath, cancellationToken).ConfigureAwait(false);
        RefreshIds();
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync(CancellationToken cancellationToken = default)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var src in _sources)
        {
            var files = await src.ListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var rel in files)
            {
                var full = src.Prefix + rel;
                if (FindSource(full) is { Source: var owner } && ReferenceEquals(owner, src))
                    result.Add(full);
            }
        }
        return [.. result];
    }

    public async Task<byte[]?> ReadChunkAsync(string sourcePath, string chunkId, CancellationToken cancellationToken = default)
    {
        var (file, _) = AssetReference.SplitName(sourcePath);
        if (AssetId.IsValid(file))
            file = Index.PathOf(file) ?? file;
        var norm = AssetPath.Normalize(file);
        var found = FindSource(norm);
        if (found is { Source: { IsBaked: true } bakedSrc, RelativePath: var rel })
            return await bakedSrc.ReadChunkAsync($"{rel}#{chunkId}", cancellationToken).ConfigureAwait(false);
        if (_hostFiles is not null)
            return await ImportCache.ReadCachedChunkAsync(norm, chunkId, _hostFiles).ConfigureAwait(false);
        return null;
    }

    private AssetInfo MakeInfoLocked(AssetSlot slot)
    {
        var (file, _) = AssetReference.SplitName(slot.Path);
        string? id = null;
        if (!slot.Path.StartsWith('#'))
        {
            id = AssetId.IsValid(file) ? file : Index.IdOf(file);
        }
        JsonNode? details = null;
        if (slot.State == AssetState.Ready && slot.Data is not null && _kinds.TryGetValue(slot.Kind, out var kind) && kind.Describe is not null)
        {
            details = kind.Describe(slot.Data);
        }
        return new AssetInfo(
            slot.Handle,
            slot.Ref,
            slot.Kind,
            slot.Path,
            slot.State,
            slot.Generation,
            slot.Error,
            [.. slot.Warnings],
            slot.Previewed,
            id,
            details);
    }

    private void StartLoadLocked(AssetSlot slot)
    {
        var gen = slot.Generation;
        var task = LoadSlotAsync(slot, gen);
        TrackInflightLocked(task);
    }

    private void TrackInflightLocked(Task task)
    {
        if (task.IsCompleted) return;
        _inflight.Add(task);
        _ = task.ContinueWith(
            t => { lock (_gate) _inflight.Remove(t); },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task LoadSlotAsync(AssetSlot slot, int generation)
    {
        try
        {
            var kind = FindKind(slot.Kind);
            if (kind is null)
            {
                EnqueueFailure(slot, generation, $"Unknown Asset Kind \"{slot.Kind}\".", []);
                return;
            }
            if (slot.Path.StartsWith('#'))
            {
                EnqueueFailure(slot, generation, $"Anonymous Asset \"{slot.Ref}\" was not created before loading.", []);
                return;
            }

            var (target, subWithHash) = AssetReference.SplitName(slot.Path);
            var subName = subWithHash.Length > 0 ? subWithHash[1..] : string.Empty;
            var filePath = ResolveFilePath(target);
            var found = FindSource(filePath)
                ?? throw new NotFoundError($"No Asset Source covers \"{filePath}\".");

            byte[] bytes;
            var warnings = new List<string>();
            var importer = !found.Source.IsBaked ? FindImporterForFile(filePath) : null;
            if (importer is not null && importer.Produces.Contains(slot.Kind, StringComparer.Ordinal))
            {
                Interlocked.Increment(ref _jobsImporting);
                try
                {
                    var (imported, _) = await ImportCache.ImportCachedAsync(
                        filePath,
                        importer,
                        p => ReadFileAsync(p),
                        _materialMappers,
                        k => FindKind(k)?.BakedVersion ?? 0,
                        _hostFiles,
                        _warn).ConfigureAwait(false);
                    warnings.AddRange(imported.Warnings);
                    if (!imported.Assets.TryGetValue(subName, out var subBytes))
                    {
                        throw new NotFoundError(
                            subName.Length == 0
                                ? $"Importer \"{importer.Id}\" produced no primary Asset for \"{filePath}\"."
                                : $"Importer \"{importer.Id}\" produced no sub-asset \"#{subName}\" for \"{filePath}\".");
                    }
                    bytes = subBytes;
                    Interlocked.Increment(ref _jobsDone);
                }
                catch
                {
                    Interlocked.Increment(ref _jobsFailed);
                    throw;
                }
                finally
                {
                    Interlocked.Decrement(ref _jobsImporting);
                }
            }
            else
            {
                var readPath = found.Source.IsBaked ? found.RelativePath + subWithHash : found.RelativePath;
                bytes = await found.Source.ReadAsync(readPath).ConfigureAwait(false);
            }

            await DecodeBytesIntoSlotAsync(slot, generation, kind, filePath + subWithHash, bytes, warnings, previewed: false)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            EnqueueFailure(slot, generation, ex.Message, []);
        }
    }

    private async Task DecodeBytesIntoSlotAsync(
        AssetSlot slot,
        int generation,
        AssetKindDefinition kind,
        string resolvedPath,
        byte[] bytes,
        List<string> warnings,
        bool previewed)
    {
        var deps = new List<uint>();
        var ctx = new AssetContext(
            resolvedPath,
            _registry,
            depRef =>
            {
                var h = Load(depRef);
                deps.Add(h);
                return h;
            },
            msg => warnings.Add(msg),
            (inlineKind, inlineJson) =>
            {
                var h = LoadInline(inlineKind, inlineJson);
                deps.Add(h);
                return h;
            });

        try
        {
            var data = await kind.DecodeAsync(bytes, ctx).ConfigureAwait(false);
            if (kind.Dependencies is not null)
            {
                foreach (var depRef in kind.Dependencies(data))
                {
                    var h = Load(depRef);
                    if (!deps.Contains(h)) deps.Add(h);
                }
            }
            var encoded = kind.Encode is not null ? kind.Encode(data) : null;
            lock (_gate)
            {
                if (_disposed || slot.Generation != generation) return;
                var commit = new PendingCommit(PendingKind.Load, slot, generation, data: data, warnings: warnings, deps: deps, previewed: previewed, encoded: encoded);
                slot.HasPendingLoad = true;
                slot.QueuedCommit = commit;
                _commitQueue.Add(commit);
            }
        }
        catch (Exception ex)
        {
            EnqueueFailure(slot, generation, ex.Message, warnings);
        }
    }

    private void EnqueueFailure(AssetSlot slot, int generation, string error, List<string> warnings)
    {
        lock (_gate)
        {
            if (_disposed || slot.Generation != generation) return;
            var commit = new PendingCommit(PendingKind.Load, slot, generation, error: error, warnings: warnings);
            slot.HasPendingLoad = true;
            slot.QueuedCommit = commit;
            _commitQueue.Add(commit);
        }
    }

    public void Dispose()
    {
        IDisposable[]? subs;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            subs = _watchSubs.Count > 0 ? [.. _watchSubs] : null;
            _watchSubs.Clear();
            _commitQueue.Clear();
            _encodedPages.Clear();
        }
        if (subs is not null)
        {
            foreach (var sub in subs) sub.Dispose();
        }
    }
}
