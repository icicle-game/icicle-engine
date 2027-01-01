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
/// <param name="Value">The number of the Asset while the game runs, another one in the next run; 0 for none.</param>
public readonly record struct AssetHandle(uint Value)
{
    /// <summary>No Asset.</summary>
    public static AssetHandle None => new(0u);
    /// <summary>Whether it names no Asset.</summary>
    public bool IsNone => Value == 0u;
    public static implicit operator uint(AssetHandle handle) => handle.Value;
    public static implicit operator AssetHandle(uint value) => new(value);
    public override string ToString() => Value == 0u ? "AssetHandle(None)" : $"AssetHandle({Value})";
}

/// <summary>How far an Asset is.</summary>
public enum AssetState
{
    /// <summary>It is still being read.</summary>
    Loading,
    /// <summary>It can be used.</summary>
    Ready,
    /// <summary>It could not be loaded: <see cref="AssetInfo.Error"/> says why.</summary>
    Failed,
    /// <summary>It is no longer in memory.</summary>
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
        Func<object, IRegistry, JsonObject>? inline = null,
        Func<JsonNode?, IRegistry, byte[]>? author = null,
        Func<object, IEnumerable<string>>? dependencies = null,
        bool isSyncDecode = false,
        Func<object, JsonObject, object>? patch = null)
    {
        Id = id;
        DecodeAsync = decodeAsync;
        Extensions = extensions is null ? [] : [.. extensions];
        IsCode = isCode;
        Look = look;
        BakedVersion = bakedVersion;
        Describe = describe;
        Inline = inline;
        Author = author;
        Dependencies = dependencies;
        IsSyncDecode = isSyncDecode;
        Patch = patch;
    }

    public string Id { get; }
    public Func<byte[], AssetContext, ValueTask<object>> DecodeAsync { get; }
    public IReadOnlyList<string> Extensions { get; }
    public bool IsCode { get; }
    public AssetLook? Look { get; }
    public int BakedVersion { get; }
    public Func<object, JsonNode?>? Describe { get; }
    public Func<object, IRegistry, JsonObject>? Inline { get; }
    public Func<JsonNode?, IRegistry, byte[]>? Author { get; }
    public Func<object, IEnumerable<string>>? Dependencies { get; }
    /// <summary>New data from old and the part that changed, for Assets too large to preview whole while a brush goes over them.</summary>
    public Func<object, JsonObject, object>? Patch { get; }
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
        Func<T, IRegistry, JsonObject>? inline = null,
        Func<JsonNode?, IRegistry, byte[]>? author = null,
        Func<T, IEnumerable<string>>? dependencies = null,
        Func<T, JsonObject, T>? patch = null) where T : notnull =>
        new(
            id,
            (bytes, ctx) => ValueTask.FromResult<object>(decode(bytes, ctx)),
            extensions,
            isCode,
            look,
            bakedVersion,
            describe is null ? null : o => describe((T)o),
            inline is null ? null : (o, reg) => inline((T)o, reg),
            author,
            dependencies is null ? null : o => dependencies((T)o),
            isSyncDecode: true,
            patch: patch is null ? null : (o, json) => patch((T)o, json));

    public static AssetKindDefinition DefineAsync<T>(
        string id,
        Func<byte[], AssetContext, ValueTask<T>> decodeAsync,
        IReadOnlyList<string>? extensions = null,
        bool isCode = false,
        AssetLook? look = null,
        int bakedVersion = 0,
        Func<T, JsonNode?>? describe = null,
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
    /// <summary>Whether it holds the packed Assets of a published game, not the source files of a Project.</summary>
    bool IsBaked => false;
    bool CanWrite => false;
    bool CanMove => false;
    bool CanRemove => false;

    Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default);
    Task WriteAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Asset source \"{Id}\" is read-only.");
    /// <summary>
    /// Writes a new file; <see langword="false"/>, with nothing written, when the path is taken. One operation: of two
    /// creates of one path at most one succeeds.
    /// </summary>
    Task<bool> CreateAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"Asset source \"{Id}\" cannot create files.");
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

    public Task<bool> CreateAsync(string relativePath, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_files.TryAdd(relativePath, bytes.ToArray()));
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

    private sealed class Unsub(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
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
        Settings = new JsonFields(settings, error: static (key, why) => new InvalidOperationException($"Import Setting \"{key}\" {why}."));
        MaterialMappers = materialMappers;
        _read = read;
        _warn = warn;
        _emitChunk = emitChunk;
    }

    public string Path { get; }

    /// <summary>The Import Settings, which passed the Importer's settings schema, with the Importer's defaults for those left out.</summary>
    public JsonFields Settings { get; }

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
        // The schema says nothing about a key without a declared type.
        if (JsonUtil.ValidatePureJson(settings) is { } nonFinite)
            throw new InvalidOperationException($"Import Settings of \"{path}\" are invalid: {nonFinite}.");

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

/// <summary>How an Asset was imported: the <c>id@version</c> of its Importer and, once an import finished, what it read and made.</summary>
public sealed record AssetImport(
    string Importer,
    JsonObject? Settings,
    IReadOnlyList<string> Reads,
    IReadOnlyList<string> SubAssets,
    bool Cached);

/// <summary>What an Importer makes of a source file now, or why it fails.</summary>
public sealed record FileImport(ImporterDefinition Importer, JsonObject? Settings, ImportResult? Result, string? Error);

/// <summary>
/// Status snapshot of one tracked Asset handle. <c>Path</c> is where its file is, or was last, with its <c>#</c> name;
/// empty when no file is known, and starting with <c>#</c> for an anonymous Asset. While <c>Pending</c>, the latest
/// request has yet to take effect and <c>State</c> is the earlier result.
/// </summary>
/// <param name="Handle">The number of the Asset while the game runs.</param>
/// <param name="Ref">What it is asked for by: its kind and its Asset Id, or its path without one.</param>
/// <param name="State">How far it is.</param>
/// <param name="Error">Why the last load failed; null when it did not.</param>
/// <param name="Import">How this machine has imported it; null for an Asset that is its own file. In a game of several players nothing that changes the World goes by it.</param>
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
    bool Pending,
    AssetImport? Import = null,
    string? Id = null,
    JsonNode? Details = null);

/// <summary>
/// The request of <c>Generation</c> took effect: the Asset loaded, failed for <c>Error</c>, reloaded or was released; or the
/// Asset was renamed from <c>PreviousRef</c>, as its file moved or got its first Asset Id.
/// </summary>
/// <param name="FromCode">Whether code gave the data, with <see cref="AssetStore.Create"/>, and not a file.</param>
public sealed record AssetChange(
    uint Handle,
    string Ref,
    int Generation,
    string Event,
    string? Error = null,
    string? PreviousRef = null,
    bool FromCode = false);

/// <summary>
/// The loads and reloads under way: those reading their bytes, by an import or not, and those decoding them. A batch
/// starts with the first while none runs and ends with the last; <c>Done</c> counts the finished ones of the running
/// batch, <c>Failed</c> names the failed ones of the running or else the last one.
/// </summary>
public sealed record AssetJobs(int Importing, int Baking, int Done, IReadOnlyList<(string Path, string Error)> Failed);

public sealed record InlineAsset(string Ref, object Data, IReadOnlyList<string> Loads);

public enum AssetEventKind
{
    /// <summary>It is ready for use.</summary>
    Loaded,
    /// <summary>It could not be loaded or reloaded; the log says why.</summary>
    Failed,
    /// <summary>It was ready before and has other content.</summary>
    Reloaded,
    /// <summary>Its content is gone from memory.</summary>
    Released,
}

/// <summary>
/// Sent when an Asset has loaded, reloaded, failed or been released. In a game of several players, a System that all of them have hears
/// only of what has happened for all.
/// </summary>
[IcicleMessage("icicle.AssetEvent")]
public partial struct AssetEvent
{
    /// <summary>Handle of the Asset, the number that an Asset field of a Component holds.</summary>
    public uint Asset;
    /// <summary>What happened to it.</summary>
    public AssetEventKind Event;
}

/// <summary>Core Asset Event message written at the start of each Step by <c>icicle.applyAssetLoads</c>.</summary>
public static class CoreMessages
{
    public static MessageDefinition<AssetEvent> AssetEvent => global::Icicle.Core.AssetEvent.Definition;
}

/// <summary>
/// Central asynchronous Asset Store attached to every <see cref="App"/>.
/// Loads decode asynchronously in the background and commit atomically in request order at the
/// start of the next Step via <c>icicle.applyAssetLoads</c>.
/// </summary>
public sealed partial class AssetStore : IDisposable, IResource<AssetStore>
{
    static ResourceDefinition<AssetStore> IResource<AssetStore>.Definition => CoreResources.Assets;

    /// <summary>
    /// The System of <see cref="CoreSchedules.First"/> that makes loaded Assets ready: a System that runs after it can use them
    /// in the same Step.
    /// </summary>
    public const string ApplySystemId = "icicle.applyAssetLoads";
    public const int ChangesKept = 2000;

    private readonly SemaphoreSlim _rewriting = new(1, 1);

    /// <summary>
    /// Runs an operation that reads files to write them again while no other does, so that the next one reads what it
    /// wrote. One inside another would wait for itself.
    /// </summary>
    internal async Task<T> RewritingAsync<T>(Func<Task<T>> operation)
    {
        await _rewriting.WaitAsync().ConfigureAwait(false);
        try { return await operation().ConfigureAwait(false); }
        finally { _rewriting.Release(); }
    }

    /// <summary>The Host's files, where the Project Manifest is.</summary>
    internal IHostFiles? HostFiles => _hostFiles;

    public static ResourceDefinition<AssetStore> Resource { get; } =
        ResourceDefinition.DefineObject<AssetStore>("icicle.Assets", state: false, threadSafe: true, local: false);

    public static SystemDefinition ApplyLoadsSystem { get; } = SystemDefinition.Define(
        ApplySystemId,
        on: CoreSchedules.First,
        edit: EditPolicy.Run,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["events"] = SystemParam.WriteMessages(CoreMessages.AssetEvent),
            ["log"] = SystemParam.Log(),
        },
        run: static ctx => Of(ctx.World)?.ApplyPending(ctx.MessagesWriter("events"), ctx.Logger, ctx.World.GetObjectResource<StepNumber>(StepNumber.Resource)!.Plan));

    [GeneratedRegex(@"^\.(?!(?:import|uid|icicle)$)[a-z][a-z0-9]*$")]
    private static partial Regex AuthoredEndingRegex();

    private enum PendingKind { Load, Release }

    private sealed class PendingCommit(
        PendingKind kind,
        AssetSlot slot,
        int generation,
        long request,
        object? data = null,
        string? error = null,
        List<string>? warnings = null,
        List<uint>? deps = null,
        bool previewed = false,
        bool fromCode = false)
    {
        public PendingKind Kind { get; } = kind;
        public AssetSlot Slot { get; } = slot;
        public int Generation { get; } = generation;
        public long Request { get; set; } = request;
        public object? Data { get; } = data;
        public string? Error { get; } = error;
        public List<string> Warnings { get; } = warnings ?? [];
        public List<uint> Deps { get; } = deps ?? [];
        public bool Previewed { get; } = previewed;
        public bool FromCode { get; } = fromCode;
        public bool IsOfThisMachine => Slot.IsOfThisMachine;

        /// <summary>What becomes of an Asset with it. After a failure the earlier data is kept for the next patch of it, with all that either asked for.</summary>
        public Outcome After(Outcome before) => Kind == PendingKind.Release ? new(AssetState.Released)
            : Error is not null ? before with { State = AssetState.Failed, Error = Error, Warnings = Warnings, DependsOn = [.. before.DependsOn.Union(Deps)], Previewed = false }
            : new(AssetState.Ready) { Data = Data, Warnings = Warnings, DependsOn = [.. Deps.Distinct()], Previewed = Previewed, FromCode = FromCode };
    }

    /// <summary>What has become of an Asset. It does not change, so that who reads without the lock has the data that goes with the state.</summary>
    private sealed record Outcome(AssetState State)
    {
        public object? Data { get; init; }
        public string? Error { get; init; }
        public List<string> Warnings { get; init; } = [];
        public List<uint> DependsOn { get; init; } = [];
        public bool Previewed { get; init; }
        public bool FromCode { get; init; }
    }

    private sealed class AssetSlot(uint handle, string kind, string path)
    {
        private string _path = path;
        private string _ref = $"{kind}:{path}";
        private Outcome _here = new(AssetState.Loading);
        private Outcome? _forAll;
        private int _generation = 1;
        private int _generationForAll;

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
        /// <summary>What has become of it on this machine.</summary>
        public Outcome Here
        {
            get => Volatile.Read(ref _here);
            set => Volatile.Write(ref _here, value);
        }
        public int Generation
        {
            get => Volatile.Read(ref _generation);
            set => Volatile.Write(ref _generation, value);
        }
        /// <summary>Like <see cref="Generation"/>, without what Systems of this machine alone have asked for.</summary>
        public int GenerationForAll
        {
            get => Volatile.Read(ref _generationForAll);
            set => Volatile.Write(ref _generationForAll, value);
        }
        public int AppliedGeneration { get; set; }
        /// <summary>Position of this Asset's latest load among all requests to the store.</summary>
        public long Request { get; set; }
        /// <summary>Whether what was asked last, to load or to release it, was asked by a System that no other player has, so that it may be done in any Step.</summary>
        public bool IsOfThisMachine { get; set; }
        /// <summary>
        /// What has become of it for every player; null while no System that all of them have has asked for it. This machine may be further,
        /// and its own Systems may have put something else in its place here.
        /// </summary>
        public Outcome? ForAll
        {
            get => Volatile.Read(ref _forAll);
            set => Volatile.Write(ref _forAll, value);
        }
        /// <summary>What the System on this thread sees: one that every player has sees only what is so for all.</summary>
        public Outcome? Seen => Retakes.IsOfThisMachine == false ? ForAll : Here;
        /// <inheritdoc cref="Seen"/>
        public int GenerationSeen => Retakes.IsOfThisMachine == false ? GenerationForAll : Generation;
        /// <summary>Whether the System on this thread may release it or keep it: one of this machine alone only what the others do not have.</summary>
        public bool IsInReach => Retakes.IsOfThisMachine != true || (IsOfThisMachine && ForAll?.State != AssetState.Ready);
        /// <summary>Whether something is to become of it for every player.</summary>
        public bool IsUnderWayForAll => !IsOfThisMachine && (Generation != AppliedGeneration || ForAll?.State == AssetState.Loading);
        /// <summary>What a System of this machine alone has asked to put in its place while something was under way for all: it begins after that.</summary>
        public Action<AssetSlot>? Later { get; set; }
        /// <summary>Its latest import; null for an Asset that is its own file.</summary>
        public AssetImport? Import { get; set; }
        public bool PendingRelease { get; set; }

        public void Ask(long request)
        {
            Request = request;
            IsOfThisMachine = Retakes.IsOfThisMachine == true;
            if (IsOfThisMachine) return;
            GenerationForAll++;
            if (ForAll?.State != AssetState.Ready) ForAll = (ForAll ?? new(AssetState.Loading)) with { State = AssetState.Loading, Error = null };
        }
        /// <summary>What is so again when a release is taken back.</summary>
        public (int Generation, int GenerationForAll, bool IsOfThisMachine) BeforeRelease { get; set; }

        /// <summary>The generation whose load counts. A release may still be revoked before the next Step restores or discards that load.</summary>
        public int LoadGeneration => PendingRelease ? BeforeRelease.Generation : Generation;

        public PendingCommit? QueuedCommit { get; set; }
    }

    private sealed class LoadJobs
    {
        private readonly Lock _gate = new();
        private int _importing, _baking, _done;
        private List<(string Path, string Error)> _failed = [];

        public AssetJobs Read()
        {
            lock (_gate) return new AssetJobs(_importing, _baking, _done, [.. _failed]);
        }

        public Job Start()
        {
            lock (_gate)
            {
                if (_importing + _baking == 0) _failed = [];
                _importing++;
            }
            return new Job(this);
        }

        public sealed class Job(LoadJobs jobs) : IDisposable
        {
            private bool _decodes;

            public void Decode()
            {
                lock (jobs._gate)
                {
                    _decodes = true;
                    jobs._importing--;
                    jobs._baking++;
                }
            }

            public void Fail(string path, string error)
            {
                lock (jobs._gate) jobs._failed.Add((path, error));
            }

            public void Dispose()
            {
                lock (jobs._gate)
                {
                    if (_decodes) jobs._baking--;
                    else jobs._importing--;
                    jobs._done = jobs._importing + jobs._baking == 0 ? 0 : jobs._done + 1;
                }
            }
        }
    }

    private readonly Lock _gate = new();
    private readonly IRegistry _registry;
    private readonly IHostFiles? _hostFiles;
    private readonly Action<string> _warn;
    private readonly Action? _workQueued;
    private readonly bool _assignIds;
    private readonly Dictionary<string, AssetKindDefinition> _kinds = new(StringComparer.Ordinal);
    private readonly List<AssetKindDefinition> _kindList = [];
    private readonly List<ImporterDefinition> _importers = [];
    private readonly List<MaterialMapperDefinition> _materialMappers = [];
    private readonly List<IAssetSource> _sources = []; // sorted longest prefix first
    private readonly List<string> _authoredEndings = [];
    private readonly Dictionary<IAssetSource, IDisposable> _watches = [];
    // What the App itself left at a path, the hash of the bytes or null for no file, until the watch tells of it.
    private readonly Dictionary<string, string?> _own = new(StringComparer.Ordinal);
    private readonly HashSet<string> _said = new(StringComparer.Ordinal);
    private readonly Lock _scan = new();
    private string? _savedSeen;

    private readonly Dictionary<uint, AssetSlot> _byHandle = [];
    private readonly Dictionary<string, AssetSlot> _byRef = new(StringComparer.Ordinal);
    private AssetSlot?[] _slots = new AssetSlot?[64];
    private readonly List<PendingCommit> _commitQueue = [];
    private readonly HashSet<Task> _inflight = [];
    private readonly Dictionary<string, Task<(ImportResult Result, bool Cached)>> _fileImports = new(StringComparer.Ordinal);
    private uint _nextHandle = 1;
    private long _requests;
    private readonly LoadJobs _jobs = new();
    private bool _disposed;

    /// <param name="workQueued">Called from any thread when a finished load, an Asset made in memory or a watched file change waits for the next Step.</param>
    /// <param name="assignIds">Whether this is an editing session, where every file that takes an Asset Id and has none gets one.</param>
    public AssetStore(IRegistry registry, IHostFiles? hostFiles = null, Action<string>? warn = null, Action? workQueued = null, bool assignIds = false)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
        _hostFiles = hostFiles;
        _warn = warn ?? (static _ => { });
        _workQueued = workQueued;
        _assignIds = assignIds;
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
            var watch = src.Watch(paths =>
            {
                var told = ToldAsync([.. paths.Select(p => src.Prefix + p)]);
                lock (_gate) TrackInflightLocked(told);
            });
            if (watch is not null) _watches.Add(src, watch);
        }
    }

    public IRegistry Registry => _registry;
    public AssetIndex Index { get; }
    public RingFeed<AssetChange> Changes { get; }
    public RingFeed<string> FileChanges { get; }
    public IReadOnlyList<string> AuthoredEndings => _authoredEndings;

    /// <summary>Whether a file is TOML: an authored Asset, one beside a source file, or a <c>.toml</c> file.</summary>
    public bool IsToml(string path) => AssetId.MayHoldAssetId(path, _authoredEndings) || AssetId.EndsIn(path, ".toml");

    public IReadOnlyList<AssetKindDefinition> Kinds => _kindList;
    public IReadOnlyList<ImporterDefinition> Importers => _importers;
    public IReadOnlyList<IAssetSource> Sources => _sources;
    /// <summary>How much this machine is reading now.</summary>
    public AssetJobs Jobs => _jobs.Read();

    public static AssetStore? Of(World world) =>
        world.FindObjectResource<AssetStore>(Resource);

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
                _savedSeen = Encoding.UTF8.GetString(seenBytes);
                Index.Recall(_savedSeen);
            }
            catch
            {
                // Missing cache is normal on first run.
            }
        }
        RefreshIds();
        if (_assignIds) await GiveIdsAsync().ConfigureAwait(false);
    }

    // Gives the files of an editing session the ids they lack, telling once of each it could not settle.
    private async Task GiveIdsAsync()
    {
        var given = await AssetAssigner.AssignIdsAsync(this).ConfigureAwait(false);
        foreach (var (path, id, copyOf, _) in given.Assigned)
            if (copyOf is not null) _warn($"\"{path}\" is a copy of \"{copyOf}\", so it got an Asset Id of its own, \"{id}\".");
        foreach (var (path, problem) in given.Problems) WarnOnce($"\"{path}\" {problem}.");
    }

    private void WarnOnce(string message)
    {
        lock (_gate)
        {
            if (!_said.Add(message)) return;
        }
        _warn(message);
    }

    // A watch tells of files that were added, changed or removed: what the App did not leave there itself is read again.
    private async Task ToldAsync(IReadOnlyList<string> paths)
    {
        lock (_gate)
        {
            if (_disposed) return;
        }
        try
        {
            var changed = new List<string>(paths.Count);
            foreach (var path in paths)
                if (!await IsEchoAsync(path).ConfigureAwait(false)) changed.Add(path);
            if (changed.Count == 0) return;
            RefreshIds();
            FilesChanged(changed);
            if (_assignIds) await GiveIdsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _warn($"The changed files {string.Join(", ", paths.Select(static p => $"\"{p}\""))} could not be taken up: {ex.Message}");
        }
    }

    // Whether a file is still as the App itself left it. Each record is used once.
    private async Task<bool> IsEchoAsync(string path)
    {
        string? left;
        lock (_gate)
        {
            if (!_own.TryGetValue(path, out left)) return false;
        }
        string? now;
        try { now = ImportPipeline.Sha256Hex(await ReadFileAsync(path).ConfigureAwait(false)); }
        catch (NotFoundError) { now = null; }
        lock (_gate)
        {
            // One a newer write made stays for its own echo.
            if (_own.TryGetValue(path, out var latest) && latest == left) _own.Remove(path);
        }
        return now == left;
    }

    // Runs a change of the App's own that leaves these bytes, or no file, at each path.
    private async Task OwnAsync(IReadOnlyList<(string Path, byte[]? Bytes)> leaves, Func<Task> change)
    {
        var records = new List<(string Path, string? Left, bool Had, string? Before)>();
        lock (_gate)
        {
            foreach (var (path, bytes) in leaves)
            {
                if (FindSource(path) is not { } found || !_watches.ContainsKey(found.Source)) continue;
                var left = bytes is null ? null : ImportPipeline.Sha256Hex(bytes);
                records.Add((path, left, _own.TryGetValue(path, out var before), before));
                _own[path] = left;
            }
        }
        try
        {
            await change().ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
            {
                // What an earlier change left there is still to be told of; what a later one leaves is its own.
                foreach (var (path, left, had, before) in records)
                {
                    if (!_own.TryGetValue(path, out var now) || now != left) continue;
                    if (had) _own[path] = before;
                    else _own.Remove(path);
                }
            }
            throw;
        }
    }

    /// <summary>Re-scans all mounted Asset Sources (respecting longest-prefix masking) into <see cref="Index"/>.</summary>
    public void RefreshIds()
    {
        // A scan that began before a write must not replace what the one after it found.
        using var scan = _scan.EnterScope();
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
        foreach (var (existingPath, _) in Index.Held())
        {
            if (!collected.ContainsKey(existingPath)) changes.Add((existingPath, null));
        }
        foreach (var (path, id) in collected) changes.Add((path, id));
        lock (_gate)
        {
            Index.Set(changes);
            // A file can acquire its first Asset Id after a path-based request.
            foreach (var slot in _byHandle.Values)
            {
                if (slot.Path.StartsWith('#')) continue;
                var (file, sub) = AssetReference.SplitName(slot.Path);
                if (AssetId.IsValid(file) || Index.IdOf(file) is not { } id) continue;
                RepathLocked(slot, id + sub);
            }
        }
    }

    /// <summary>
    /// Makes <paramref name="slot"/> answer to <paramref name="path"/>. An earlier request for that path that failed, before
    /// the file was there, is answered by this slot too. Any other request stays the one found by the path; then the slot
    /// keeps its own path, or when that is <paramref name="gone"/> loads from the new one as well.
    /// </summary>
    private void RepathLocked(AssetSlot slot, string path, bool gone = false)
    {
        var taken = false;
        if (_byRef.TryGetValue($"{slot.Kind}:{path}", out var prior) && prior != slot)
        {
            taken = prior.Here.Data is not null || prior.PendingRelease ||
                (prior.Here.State != AssetState.Failed &&
                 (prior.QueuedCommit?.Error is null || prior.QueuedCommit.Generation != prior.Generation));
            if (taken && !gone) return;
            if (!taken)
            {
                prior.Generation++;
                _byHandle.Remove(prior.Handle);
                Volatile.Write(ref _slots[prior.Handle], slot);
            }
        }
        var was = slot.Ref;
        if (_byRef.GetValueOrDefault(was) == slot) _byRef.Remove(was);
        slot.Path = path;
        if (!taken) _byRef[slot.Ref] = slot;
        Changes.Push(new AssetChange(slot.Handle, slot.Ref, slot.Generation, "renamed", PreviousRef: was));
    }

    /// <summary>Keeps where each Asset Id was seen for the next start. Only a cache, so a Project that cannot be written gives a warning.</summary>
    internal async Task SaveSeenCacheAsync()
    {
        if (_hostFiles is null) return;
        var text = Index.SeenText();
        if (text == _savedSeen) return;
        try
        {
            await _hostFiles.WriteAsync(AssetIndex.SeenFile, Encoding.UTF8.GetBytes(text)).ConfigureAwait(false);
            _savedSeen = text;
        }
        catch (Exception ex)
        {
            WarnOnce($"\"{AssetIndex.SeenFile}\" could not be written: {ex.Message}");
        }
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

    /// <summary>Where the Asset at this path is read from, and its path there; null when nothing holds such paths.</summary>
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

    /// <summary>
    /// Requests an Asset to be loaded (idempotent; revokes pending release if re-requested before next Step). What the game of several
    /// players releases is gone for all: a System that only this machine has asks for it again after that.
    /// </summary>
    public uint Load(string reference)
    {
        var canonical = CanonicalRef(reference);
        var (kind, path) = AssetReference.Parse(canonical);

        lock (_gate)
        {
            if (FindSlotLocked(canonical, kind, path) is { } existing)
            {
                AskAgainLocked(existing);
                return existing.Handle;
            }

            var slot = RegisterSlotLocked(kind, path);
            StartLoadLocked(slot);
            return slot.Handle;
        }
    }

    private void AskAgainLocked(AssetSlot slot)
    {
        if (slot.PendingRelease) ReacquireChainLocked(slot);
        if (Retakes.IsOfThisMachine != true) ShareLocked(slot);
        else if (slot is { PendingRelease: false, Here.State: AssetState.Failed or AssetState.Released }) StartLoadLocked(BeginUpdateLocked(slot));
    }

    /// <summary>
    /// Notes that what every player has asks for it. If it is there for this machine alone, it comes once more with all that it depends on, in the
    /// Step in which the others get it.
    /// </summary>
    private void ShareLocked(AssetSlot slot)
    {
        if (slot.ForAll?.State is AssetState.Loading or AssetState.Ready) return;
        var queued = slot.QueuedCommit;
        // The others have what is in the file, and not what a System of this machine has put in its place. What is inline has its name from what it holds.
        var isOwn = (queued is null ? slot.Here.FromCode || slot.Here.Previewed : queued.FromCode || queued.Previewed) && !slot.Path.StartsWith("#inline/", StringComparison.Ordinal);
        if (isOwn || (queued is null && slot.Here.State is AssetState.Failed or AssetState.Released))
        {
            StartLoadLocked(BeginUpdateLocked(slot));
            return;
        }
        Retakes.RefuseGuess();
        slot.Ask(++_requests);
        if (queued is not null) queued.Request = slot.Request;
        // Otherwise it is being read.
        else if (slot.AppliedGeneration == slot.Generation)
        {
            slot.QueuedCommit = new PendingCommit(PendingKind.Load, slot, slot.Generation, slot.Request, data: slot.Here.Data, warnings: slot.Here.Warnings,
                deps: slot.Here.DependsOn);
            _commitQueue.Add(slot.QueuedCommit);
        }
        ShareDepsLocked(slot);
    }

    // Who reads the file asks for what it needs. This machine may have read it long before all asked for it.
    private void ShareDepsLocked(AssetSlot slot) => Retakes.On(false, () =>
    {
        foreach (var dep in slot.QueuedCommit?.Deps ?? [])
            if (TryGetSlotLockFree(dep) is { } child) AskAgainLocked(child);
        return true;
    });

    private AssetSlot RegisterSlotLocked(string kind, string path)
    {
        Retakes.RefuseGuess();
        var handle = _nextHandle++;
        var slot = new AssetSlot(handle, kind, path);
        slot.Ask(++_requests);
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

    private AssetSlot? FindSlotLocked(string canonical, string kind, string path)
    {
        if (_byRef.TryGetValue(canonical, out var existing)) return existing;
        if (path.StartsWith('#')) return null;
        var (file, sub) = AssetReference.SplitName(path);
        var alternate = AssetId.IsValid(file) ? Index.PathOf(file) : Index.IdOf(file);
        return alternate is null ? null : _byRef.GetValueOrDefault($"{kind}:{alternate}{sub}");
    }

    // A cascade schedules releases for the dependencies too. Reclaim them before any can commit.
    private void ReacquireChainLocked(AssetSlot root)
    {
        var pending = new Stack<AssetSlot>();
        pending.Push(root);
        while (pending.TryPop(out var slot))
        {
            if (!slot.PendingRelease || !slot.IsInReach) continue;
            Retakes.RefuseGuess();
            RevokeReleaseLocked(slot);
            foreach (var dep in NeedsLocked(slot))
                if (TryGetSlotLockFree(dep) is { PendingRelease: true } child) pending.Push(child);
            if ((slot.Seen ?? slot.Here).State == AssetState.Failed) StartLoadLocked(BeginUpdateLocked(slot));
        }
    }

    private void RevokeReleaseLocked(AssetSlot slot)
    {
        if (!slot.PendingRelease) return;
        slot.PendingRelease = false;
        (slot.Generation, slot.GenerationForAll, slot.IsOfThisMachine) = slot.BeforeRelease;
        _commitQueue.RemoveAll(c => c.Kind == PendingKind.Release && ReferenceEquals(c.Slot, slot));
        StartLaterLocked(slot);
    }

    /// <summary>
    /// Has <paramref name="start"/> put something in the place of an Asset. What is under way for every player comes first: without it this
    /// machine would have another game than they.
    /// </summary>
    private uint UpdateLocked(string canonical, string kind, string path, Action<AssetSlot> start)
    {
        var slot = FindSlotLocked(canonical, kind, path);
        if (slot is null) slot = RegisterSlotLocked(kind, path);
        else if (Retakes.IsOfThisMachine == true && slot.IsUnderWayForAll)
        {
            slot.Later = start;
            return slot.Handle;
        }
        else BeginUpdateLocked(slot);
        start(slot);
        return slot.Handle;
    }

    private void StartLaterLocked(AssetSlot slot)
    {
        if (slot.Later is not { } later || slot.IsUnderWayForAll) return;
        slot.Later = null;
        Retakes.On(true, () =>
        {
            later(BeginUpdateLocked(slot));
            return true;
        });
    }

    private AssetSlot BeginUpdateLocked(AssetSlot slot)
    {
        Retakes.RefuseGuess();
        if (slot.Here.State is AssetState.Released or AssetState.Failed) slot.Here = slot.Here with { State = AssetState.Loading, Error = null };
        slot.PendingRelease = false;
        slot.Generation++;
        slot.Ask(++_requests);
        return slot;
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
            if (_byRef.TryGetValue(inline.Ref, out var existing) && existing.Here.State != AssetState.Released)
            {
                if (existing.PendingRelease && existing.IsInReach)
                {
                    Retakes.RefuseGuess();
                    RevokeReleaseLocked(existing);
                }
                if (Retakes.IsOfThisMachine != true) ShareLocked(existing);
                return existing.Handle;
            }
        }
        return Create(inline.Ref, inline.Data, depHandles);
    }

    /// <summary>Creates an anonymous or direct in-memory Asset that takes effect at the start of the next Step.</summary>
    public uint Create(string reference, object data, IEnumerable<uint>? dependencies = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        var canonical = CanonicalRef(reference);
        var (kindId, path) = AssetReference.Parse(canonical);
        var kind = FindKind(kindId);
        var deps = dependencies is null ? new List<uint>() : [.. dependencies.Where(static h => h != 0u)];

        uint handle;
        lock (_gate)
        {
            handle = UpdateLocked(canonical, kindId, path, slot =>
            {
                slot.QueuedCommit = new PendingCommit(PendingKind.Load, slot, slot.Generation, slot.Request, data: data, deps: deps, fromCode: true);
                _commitQueue.Add(slot.QueuedCommit);
            });
        }
        Wake();
        return handle;
    }

    /// <summary>
    /// Replaces an Asset's in-memory data on the next Step (emitting <c>reloaded</c> if already loaded). In a game of several players, what a
    /// System that only this machine has puts there is seen on this machine alone, and not by the Systems that the others have too.
    /// </summary>
    public uint Replace(string reference, object data, IEnumerable<uint>? dependencies = null) =>
        Create(reference, data, dependencies);

    /// <summary>Reloads a file-backed Asset from its source, clearing any active memory preview.</summary>
    public uint Reload(string reference)
    {
        var canonical = CanonicalRef(reference);
        var (kind, path) = AssetReference.Parse(canonical);
        if (path.StartsWith('#'))
            throw new InvalidOperationException($"Anonymous Asset \"{canonical}\" has no source file to reload.");

        lock (_gate) return UpdateLocked(canonical, kind, path, slot => StartLoadLocked(slot, reload: true));
    }

    /// <summary>
    /// Gives an authored Asset the data <paramref name="json"/> decodes to in place of its file's, until its next
    /// <see cref="Reload"/>; the file stays as it is. JSON that does not decode is refused and changes nothing.
    /// </summary>
    public async Task<uint> PreviewJsonAsync(string reference, JsonNode? json)
    {
        var canonical = CanonicalRef(reference);
        var (kind, file) = Authored(canonical);
        Decoded decoded;
        try
        {
            decoded = await DecodeAsync(kind, file, kind.Author!(json, _registry), [], []).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw IcicleError.InvalidParams("json", $"is invalid: {ex.Message}");
        }
        lock (_gate)
            return UpdateLocked(canonical, kind.Id, AssetReference.Parse(canonical).Path, slot => EnqueueLoad(decoded.CommitTo(slot, slot.Generation, previewed: true)));
    }

    /// <summary>Like <see cref="PreviewJsonAsync"/> with only what changed since the data that the Asset has, or gets at the next Step.</summary>
    public uint PreviewPatch(string reference, JsonObject patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var canonical = CanonicalRef(reference);
        var (kind, _) = Authored(canonical);
        if (kind.Patch is null) throw IcicleError.InvalidParams("patch", $"is nothing that a \"{kind.Id}\" Asset takes: send all of it as json");
        var path = AssetReference.Parse(canonical).Path;
        lock (_gate)
        {
            var known = FindSlotLocked(canonical, kind.Id, path);
            if ((known?.QueuedCommit is { } queued && queued.Generation == known.Generation ? queued.Data : known?.Here.Data) is not { } now)
                throw IcicleError.InvalidParams("ref", "names an Asset that is not loaded");
            object next;
            try { next = kind.Patch(now, patch); }
            catch (Exception ex) { throw IcicleError.InvalidParams("patch", $"is invalid: {ex.Message}"); }
            return UpdateLocked(canonical, kind.Id, path, slot =>
            {
                var deps = (kind.Dependencies?.Invoke(next) ?? []).Select(Load).Distinct().ToList();
                EnqueueLoad(new Decoded(next, deps, []).CommitTo(slot, slot.Generation, previewed: true));
            });
        }
    }

    private (AssetKindDefinition Kind, string File) Authored(string canonical)
    {
        var (kindId, path) = AssetReference.Parse(canonical);
        var file = AssetId.IsValid(path) ? Index.PathOf(path) : path;
        return file is null || file.Contains('#') || FindKindForFile(file) is not { Author: not null } kind || kind.Id != kindId
            ? throw IcicleError.InvalidParams("ref", "names no authored Asset: a file its Asset Kind claims and writes")
            : (kind, file);
    }

    /// <summary>
    /// Queues a deferred release taking effect at the start of the next Step (retaining handle for reuse). False when there is nothing to
    /// release: in a game of several players, a System that only this machine has releases nothing that the others have too. What an Asset needs
    /// that comes in that Step stays.
    /// </summary>
    public bool Release(string reference)
    {
        var canonical = CanonicalRef(reference);
        var (kind, path) = AssetReference.Parse(canonical);
        lock (_gate)
        {
            var slot = FindSlotLocked(canonical, kind, path);
            var isOfThisMachine = Retakes.IsOfThisMachine == true;
            if (slot is null || !slot.IsInReach || slot.Seen is null or { State: AssetState.Released } || (slot.PendingRelease && slot.IsOfThisMachine == isOfThisMachine))
                return false;
            Retakes.RefuseGuess();
            // This machine may be about to release it for itself.
            RevokeReleaseLocked(slot);
            slot.BeforeRelease = (slot.Generation, slot.GenerationForAll, slot.IsOfThisMachine);
            slot.IsOfThisMachine = isOfThisMachine;
            slot.Generation++;
            if (!isOfThisMachine) slot.GenerationForAll++;
            slot.PendingRelease = true;
            _commitQueue.Add(new PendingCommit(PendingKind.Release, slot, slot.Generation, ++_requests));
            return true;
        }
    }

    /// <summary>
    /// True while any asynchronous load/import/decode is in flight or any completed load/release awaits <see cref="ApplyPending"/>. It is of
    /// this machine, as <see cref="Jobs"/> is: in a game of several players nothing that changes the World goes by it.
    /// </summary>
    public bool HasPendingWork
    {
        get
        {
            lock (_gate)
                return _inflight.Count > 0 || _commitQueue.Count > 0;
        }
    }

    /// <summary>Whether something that was asked for is not read yet, so that the next Step would do without it.</summary>
    internal bool IsLoading
    {
        get { lock (_gate) return _inflight.Count > 0; }
    }

    /// <summary>Whether something waits for the start of a Step to be there, or gone, for every player.</summary>
    internal bool HasArrived
    {
        get { lock (_gate) return _commitQueue.Exists(static commit => !commit.IsOfThisMachine); }
    }

    /// <summary>Tells the Systems of this machine alone what happened to an Asset that only it has; null in a game for one.</summary>
    internal MessageWriter? OwnEvents { get; set; }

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

    /// <summary>The Assets that have been read and wait for a Step to come in, without those that <paramref name="comes"/> says will.</summary>
    internal IReadOnlyList<string> LeftOutBy(Predicate<uint> comes)
    {
        lock (_gate)
            return [.. _commitQueue.Where(c => c.Kind == PendingKind.Load && c.Generation == c.Slot.Generation && !comes(c.Slot.Handle)).Select(static c => c.Slot.Ref)];
    }

    /// <summary>
    /// Applies all completed loads and queued releases, emitting <c>icicle.AssetEvent</c>, and logs those that failed: in the order in which
    /// they were asked for, and what comes for every player of a game of several in the order of their names.
    /// </summary>
    public int ApplyPending(MessageWriter? eventWriter = null, SystemLogger? log = null) => ApplyPending(eventWriter, log, default);

    private int ApplyPending(MessageWriter? eventWriter, SystemLogger? log, StepPlan step)
    {
        List<PendingCommit> ready;
        lock (_gate)
        {
            if (_commitQueue.Count == 0) return 0;
            // An Asset does not go back: one for all waits for a Step that is certain, and one of this machine for one in which its Systems run.
            var (forAll, ofThisMachine) = (!step.Take.HasFlag(Take.Guess), !step.Take.HasFlag(Take.Again) || step.Take.HasFlag(Take.Rest));
            bool IsAdmitted(PendingCommit commit) => step.Assets?.Contains(commit.Slot.Handle) ?? (commit.IsOfThisMachine ? ofThisMachine : forAll);
            if (_commitQueue.Exists(static c => c.Kind == PendingKind.Release))
            {
                KeepNeededLocked(IsAdmitted, isOfThisMachine: false);
                KeepNeededLocked(IsAdmitted, isOfThisMachine: true);
            }
            // Decoding may finish earlier now than in the Step that is repeated.
            if (step.Assets is { } handles)
            {
                ready = new(handles.Count);
                _commitQueue.RemoveAll(static c => c.Generation != c.Slot.Generation);
                foreach (var handle in handles)
                {
                    int index = _commitQueue.FindIndex(c => c.Slot.Handle == handle);
                    if (index < 0) continue;
                    ready.Add(_commitQueue[index]);
                    _commitQueue.RemoveAt(index);
                }
            }
            else
            {
                // The queue fills as decodes finish, which depends on the machine. Whoever admits Assets
                // to a full budget must see the same order on every run.
                // What an Asset needs is asked for when it has been read, which comes sooner on a machine that had it before.
                ready = [.. _commitQueue.Where(IsAdmitted).OrderBy(c => OwnEvents is null || c.IsOfThisMachine ? null : c.Slot.Ref, StringComparer.Ordinal).ThenBy(static c => c.Request)];
                _commitQueue.RemoveAll(IsAdmitted);
            }
        }

        var applied = 0;
        foreach (var item in ready)
        {
            string? eventName = null;
            bool isForAll;
            lock (_gate)
            {
                var slot = item.Slot;
                if (item.Generation != slot.Generation) continue;
                isForAll = !item.IsOfThisMachine;
                slot.AppliedGeneration = item.Generation;
                slot.QueuedCommit = null;
                if (item.Kind == PendingKind.Release) slot.PendingRelease = false;
                // Every machine has to say the same of what comes for all, also one that had something else there.
                var before = isForAll ? slot.ForAll ?? slot.Here : slot.Here;
                slot.Here = item.After(slot.Here);
                if (isForAll) slot.ForAll = item.Error is null ? slot.Here : item.After(before) with { Data = null };
                eventName = slot.Here.State switch
                {
                    AssetState.Released => "released",
                    AssetState.Failed => "failed",
                    _ => before.State == AssetState.Ready ? "reloaded" : "loaded",
                };
                Changes.Push(new AssetChange(slot.Handle, slot.Ref, item.Generation, eventName, slot.Here.Error, FromCode: item.FromCode));
                applied++;
                StartLaterLocked(slot);
            }

            if (item.Error is not null && eventName is not null) log?.Error($"\"{item.Slot.Ref}\" could not be loaded: {item.Error}");
            if (eventName is not null) (isForAll ? eventWriter : OwnEvents ?? eventWriter)?.Write(("asset", item.Slot.Handle), ("event", eventName));
        }
        return applied;
    }

    /// <summary>
    /// Takes back each release of something that an Asset needs which comes now. Whether that was known before the release was asked for goes by
    /// how fast the machine reads.
    /// </summary>
    private void KeepNeededLocked(Predicate<PendingCommit> comes, bool isOfThisMachine) => Retakes.On(isOfThisMachine, () =>
    {
        var coming = _commitQueue.Where(c => c.Kind == PendingKind.Load && c.Generation == c.Slot.Generation && c.IsOfThisMachine == isOfThisMachine && comes(c));
        var needed = new Stack<uint>(coming.SelectMany(static c => c.Deps));
        var known = new HashSet<uint>();
        while (needed.TryPop(out var handle))
        {
            if (!known.Add(handle) || TryGetSlotLockFree(handle) is not { } slot) continue;
            if (slot.IsInReach) RevokeReleaseLocked(slot);
            foreach (var need in NeedsLocked(slot)) needed.Push(need);
        }
        return true;
    });

    /// <summary>The Asset of this path or Asset Id; null when nobody asked for it, or only a System that the other players do not have.</summary>
    public uint? Lookup(string reference)
    {
        var canonical = CanonicalRef(reference);
        var (kind, path) = AssetReference.Parse(canonical);
        lock (_gate)
        {
            return FindSlotLocked(canonical, kind, path) is { Seen: not null } slot ? slot.Handle : null;
        }
    }

    /// <summary>The loaded Asset, or null while it loads, after it failed, and when it is of another type.</summary>
    public T? GetData<T>(uint handle) where T : class =>
        GetData(handle) as T;

    /// <summary>The loaded Asset whatever its type, or null while it loads and after it failed.</summary>
    public object? GetData(uint handle) =>
        TryGetSlotLockFree(handle)?.Seen is { State: AssetState.Ready } seen ? seen.Data : null;

    /// <summary>
    /// Returns the current generation of <paramref name="handle"/> in O(1) without locking or allocating. A System that every player of a game
    /// of several has sees how often the game has asked for the Asset, which is the same on every machine.
    /// </summary>
    public bool TryGetGeneration(AssetHandle handle, out int generation)
    {
        if (TryGetSlotLockFree(handle.Value) is { Seen: not null } slot)
        {
            generation = slot.GenerationSeen;
            return true;
        }
        generation = 0;
        return false;
    }

    /// <summary>Returns the current <see cref="AssetState"/> of <paramref name="handle"/>, or <see langword="null"/> if unknown.</summary>
    public AssetState? GetState(AssetHandle handle) =>
        TryGetSlotLockFree(handle.Value)?.Seen?.State;

    /// <summary>What the Asset is called in Scenes: its kind and its Asset Id, or its path without one; null for a handle that was never given out.</summary>
    public string? GetRef(uint handle) =>
        TryGetSlotLockFree(handle)?.Ref;

    internal string? GetKind(uint handle) =>
        TryGetSlotLockFree(handle)?.Kind;

    /// <summary>
    /// How far the Asset is and what went wrong; null for 0, for a handle that was never given out, and while only a System that the other
    /// players do not have has asked for it.
    /// </summary>
    public AssetInfo? GetInfo(uint handle)
    {
        if (handle == 0u) return null;
        lock (_gate)
        {
            return TryGetSlotLockFree(handle) is { Seen: not null } slot ? MakeInfoLocked(slot) : null;
        }
    }

    /// <summary>How far the Asset of this path or Asset Id is and what went wrong; null when nobody asked for it, or only a System that the other players do not have.</summary>
    public AssetInfo? GetInfo(string reference) =>
        Lookup(reference) is uint h ? GetInfo(h) : null;

    public IReadOnlyList<AssetInfo> GetEntries(string? kindFilter = null)
    {
        lock (_gate)
        {
            return _byHandle.Values
                .Where(s => s.Seen is not null && (kindFilter is null || string.Equals(s.Kind, kindFilter, StringComparison.Ordinal)))
                .OrderBy(static s => s.Ref, StringComparer.Ordinal)
                .Select(MakeInfoLocked)
                .ToArray();
        }
    }

    /// <summary>The Assets that this one loads itself, such as the meshes of a Scene; empty while that is not known.</summary>
    public IReadOnlyList<uint> DependsOn(uint handle)
    {
        lock (_gate)
        {
            if (TryGetSlotLockFree(handle) is not { } slot) return [];
            // When a file has been read is not the same on every machine.
            return Retakes.IsOfThisMachine == false ? [.. slot.ForAll?.DependsOn ?? []] : NeedsLocked(slot);
        }
    }

    /// <summary>What an Asset depends on, also by what it gets next.</summary>
    private static IReadOnlyList<uint> NeedsLocked(AssetSlot slot)
    {
        var needs = (slot.Seen ?? slot.Here).DependsOn;
        var isSeen = Retakes.IsOfThisMachine != false || !slot.IsOfThisMachine;
        return slot.QueuedCommit is { } queued && queued.Generation == slot.Generation && isSeen ? [.. needs.Union(queued.Deps)] : [.. needs];
    }

    /// <summary>
    /// Resolves a non-zero Asset handle to the canonical string hashed by <see cref="WorldHasher"/>
    /// (inline compact JSON for anonymous inlineable assets, otherwise canonical ref string).
    /// </summary>
    internal string ResolveCanonicalForHash(uint handle)
    {
        if (handle == 0u) return string.Empty;
        lock (_gate)
        {
            if (TryGetSlotLockFree(handle) is not { } slot)
                return string.Empty;
            // Every machine has to give the same, also one that had it before the others.
            if (slot.Path.StartsWith('#') && (slot.ForAll ?? slot.Here) is { State: AssetState.Ready, Data: { } data } && FindKind(slot.Kind) is { Inline: { } inline })
                return JsonUtil.ToCompactJson(inline(data, _registry));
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
                RepathLocked(slot, toPath + sub, gone: true);
            }
        }
    }

    public async Task<byte[]> ReadFileAsync(string path, CancellationToken cancellationToken = default)
    {
        var norm = AssetPath.Normalize(path);
        var found = FindSource(norm) ?? throw new NotFoundError($"No Asset Source covers \"{norm}\".");
        return await found.Source.ReadAsync(found.RelativePath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a source file whole and reloads the requested Assets it feeds, which it returns. The file keeps its Asset
    /// Id whatever <paramref name="bytes"/> say. With <paramref name="create"/> it fails with a Conflict, leaving the
    /// file, when the path is taken; the new file gets an Asset Id of its own.
    /// </summary>
    public async Task<IReadOnlyList<AssetInfo>> WriteFileAsync(string path, byte[] bytes, bool create = false, CancellationToken cancellationToken = default)
    {
        var norm = AssetPath.Normalize(path);
        if (AssetId.MayHoldAssetId(norm, _authoredEndings))
            bytes = await WithIdAsync(norm, bytes, create, cancellationToken).ConfigureAwait(false);
        await WriteSourceAsync(norm, bytes, create, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<AssetInfo> reloaded;
        try
        {
            RefreshIds();
            // The id of any other file is in the one beside it, which the App may have to make.
            if ((create || _assignIds) && IdHolderOf(norm) is { } holder && holder != norm && Index.HeldBy(norm) is null)
            {
                var beside = Encoding.UTF8.GetBytes(await ReadTextOrEmptyAsync(holder, CancellationToken.None).ConfigureAwait(false));
                await WriteSourceAsync(holder, await WithIdAsync(holder, beside, create, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                RefreshIds();
            }
        }
        finally
        {
            // The file is written, whatever became of the one beside it.
            reloaded = FilesChanged([norm]);
        }
        return reloaded;
    }

    internal async Task WriteSourceAsync(string path, byte[] bytes, bool create = false, CancellationToken cancellationToken = default)
    {
        var found = FindSource(path) ?? throw new NotFoundError($"No Asset Source covers \"{path}\".");
        if (!found.Source.CanWrite)
            throw new InvalidOperationException($"Asset Source \"{found.Source.Id}\" is read-only.");
        await OwnAsync([(path, bytes)], async () =>
        {
            if (!create)
                await found.Source.WriteAsync(found.RelativePath, bytes, cancellationToken).ConfigureAwait(false);
            else if (!await found.Source.CreateAsync(found.RelativePath, bytes, cancellationToken).ConfigureAwait(false))
                throw IcicleError.Conflict(path, "already exists");
        }).ConfigureAwait(false);
    }

    internal async Task<string> ReadTextOrEmptyAsync(string path, CancellationToken cancellationToken = default)
    {
        try { return Encoding.UTF8.GetString(await ReadFileAsync(path, cancellationToken).ConfigureAwait(false)); }
        catch (NotFoundError) { return string.Empty; }
    }

    // The id line for the file at `path`: the one it has, else the one given or lost there if no other file has it, else a new one.
    private async Task<byte[]> WithIdAsync(string path, byte[] bytes, bool create, CancellationToken cancellationToken)
    {
        var text = Encoding.UTF8.GetString(bytes);
        switch (AssetAssigner.CheckIdProblem(text))
        {
            case { Why: "conflict" }: return bytes;
            case { Why: "id" } bad: throw IcicleError.InvalidParams("", $"would write \"{path}\" as a file that {bad.Problem}");
        }
        var owner = AssetId.IdFileOf(path);
        var given = AssetId.AssetIdOf(text);
        var id = create ? null : AssetId.AssetIdOf(await ReadTextOrEmptyAsync(path, cancellationToken).ConfigureAwait(false));
        if (id is null && given is not null && Index.HoldersOf(given).All(p => p == owner)) id = given;
        if (id is null && !create) id = Index.LostAt(owner);
        if (id is null && (create || _assignIds) && IdHolderOf(owner) == path) id = AssetId.CreateRandom(Index.Knows);
        return id == given ? bytes : Encoding.UTF8.GetBytes(id is null ? AssetId.WithoutAssetId(text) : AssetId.WithAssetId(text, id));
    }

    /// <summary>
    /// Tells the App that it wrote, moved or removed <paramref name="paths"/>: every requested Asset made from one of
    /// them loads again and is returned. Called once per operation, after all of its files are in place.
    /// </summary>
    internal IReadOnlyList<AssetInfo> FilesChanged(IReadOnlyCollection<string> paths)
    {
        var reloaded = new List<AssetInfo>();
        lock (_gate)
        {
            foreach (var path in paths) FileChanges.Push(path);
            // An import under way may have read the old bytes.
            _fileImports.Clear();
            foreach (var slot in _byHandle.Values.ToArray())
            {
                if (slot.Path.StartsWith('#') || slot.PendingRelease || slot.Here.State == AssetState.Released) continue;
                var (file, _) = AssetReference.SplitName(PathOf(slot.Path));
                if (file.Length == 0) continue;
                if (!paths.Contains(file) && !paths.Contains(file + AssetSuffixes.Import) && slot.Import?.Reads.Any(paths.Contains) != true) continue;
                StartLoadLocked(BeginUpdateLocked(slot));
                reloaded.Add(MakeInfoLocked(slot));
            }
        }
        Wake();
        return reloaded;
    }

    /// <summary>Renames a file within its Asset Source, no more: ids, references and requested Assets are for <see cref="AssetAuthoring.MoveAsync"/>.</summary>
    internal async Task MoveSourceAsync(string from, string to)
    {
        var (source, relativeFrom) = FindSource(from) ?? throw new NotFoundError($"No Asset Source covers \"{from}\".");
        var leaves = new List<(string, byte[]?)> { (from, null) };
        if (_watches.ContainsKey(source))
        {
            // The echo is known by the bytes. A file that cannot be read whole moves too, and then counts as changed from outside.
            try { leaves.Add((to, await source.ReadAsync(relativeFrom).ConfigureAwait(false))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        await OwnAsync(leaves, () => source.MoveAsync(relativeFrom, to[source.Prefix.Length..])).ConfigureAwait(false);
    }

    internal async Task RemoveSourceAsync(string path, CancellationToken cancellationToken = default)
    {
        var found = FindSource(path) ?? throw new NotFoundError($"No Asset Source covers \"{path}\".");
        await OwnAsync([(path, null)], () => found.Source.RemoveAsync(found.RelativePath, cancellationToken)).ConfigureAwait(false);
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

    // Where an Asset's file is, or was last when it is gone and no other took its place, with its "#" name; empty when no file is known.
    private string PathOf(string slotPath)
    {
        if (slotPath.StartsWith('#')) return slotPath;
        var (target, name) = AssetReference.SplitName(slotPath);
        if (!AssetId.IsValid(target)) return slotPath;
        var file = Index.PathOf(target) ?? Index.LastPathOf(target);
        return file is null || (Index.HeldBy(file) ?? target) != target ? string.Empty : file + name;
    }

    private AssetInfo MakeInfoLocked(AssetSlot slot)
    {
        var (file, _) = AssetReference.SplitName(slot.Path);
        string? id = null;
        if (!slot.Path.StartsWith('#'))
        {
            id = AssetId.IsValid(file) ? file : Index.IdOf(file);
        }
        var seen = slot.Seen ?? slot.Here;
        JsonNode? details = null;
        if (seen is { State: AssetState.Ready, Data: { } data } && _kinds.TryGetValue(slot.Kind, out var kind) && kind.Describe is not null)
        {
            details = kind.Describe(data);
        }
        return new AssetInfo(
            slot.Handle,
            slot.Ref,
            slot.Kind,
            PathOf(slot.Path),
            seen.State,
            slot.GenerationSeen,
            seen.Error,
            [.. seen.Warnings],
            seen.Previewed,
            Retakes.IsOfThisMachine == false ? slot.IsUnderWayForAll : slot.Generation != slot.AppliedGeneration,
            slot.Import,
            id,
            details);
    }

    private void StartLoadLocked(AssetSlot slot, bool reload = false)
    {
        var gen = slot.Generation;
        var task = LoadSlotAsync(slot, gen, reload);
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

    // Called before LoadSlotAsync's first await, while StartLoadLocked still owns _gate.
    // Each sub-asset decodes and commits separately. Explicit reloads start a fresh import.
    private Task<(ImportResult Result, bool Cached)> ImportFileLocked(string path, ImporterDefinition importer, bool reload)
    {
        if (reload) _fileImports.Remove(path);
        if (_fileImports.TryGetValue(path, out var current) && !current.IsCompleted)
            return current;

        var task = ImportCache.ImportCachedAsync(path, importer, p => ReadFileAsync(p), _materialMappers,
            k => FindKind(k)?.BakedVersion ?? 0, _hostFiles, _warn);
        if (task.IsCompleted) return task;
        _fileImports[path] = task;
        _ = task.ContinueWith(completed =>
        {
            lock (_gate)
            {
                if (_fileImports.GetValueOrDefault(path) == completed) _fileImports.Remove(path);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    /// <summary>What the Importer that claims a source file makes of it now; null when none claims it.</summary>
    public async Task<FileImport?> ImportFileAsync(string path)
    {
        if (FindSource(path) is not { Source.IsBaked: false } || FindImporterForFile(path) is not { } importer) return null;
        JsonObject? settings = null;
        try { settings = await ImportPipeline.ReadImportSettingsAsync(importer, path, p => ReadFileAsync(p)).ConfigureAwait(false); }
        catch (Exception) { /* The import fails with it too and says why. */ }
        try
        {
            Task<(ImportResult Result, bool Cached)> import;
            lock (_gate) import = ImportFileLocked(path, importer, reload: false);
            return new FileImport(importer, settings, (await import.ConfigureAwait(false)).Result, null);
        }
        catch (Exception ex)
        {
            return new FileImport(importer, settings, null, ex.Message);
        }
    }

    private async Task LoadSlotAsync(AssetSlot slot, int generation, bool reload)
    {
        using var job = _jobs.Start();
        var (warnings, deps) = (new List<string>(), new List<uint>());
        PendingCommit commit;
        try
        {
            var kind = FindKind(slot.Kind) ?? throw new InvalidOperationException($"Unknown Asset Kind \"{slot.Kind}\".");
            var (path, bytes) = await ReadSlotAsync(slot, generation, reload, warnings).ConfigureAwait(false);
            job.Decode();
            commit = (await DecodeAsync(kind, path, bytes, warnings, deps, slot).ConfigureAwait(false)).CommitTo(slot, generation);
        }
        catch (Exception ex)
        {
            job.Fail(PathOf(slot.Path), ex.Message);
            commit = new PendingCommit(PendingKind.Load, slot, generation, slot.Request, error: ex.Message, warnings: warnings, deps: deps);
        }
        // Outside the try: a throwing wake hook must not rewrite the queued load result.
        EnqueueLoad(commit);
    }

    // The bytes of an Asset, by its import when an Importer makes it, and the Asset Path they decode at.
    private async Task<(string Path, byte[] Bytes)> ReadSlotAsync(AssetSlot slot, int generation, bool reload, List<string> warnings)
    {
        if (slot.Path.StartsWith('#'))
            throw new InvalidOperationException($"Anonymous Asset \"{slot.Ref}\" was not created before loading.");
        var (target, name) = AssetReference.SplitName(slot.Path);
        var file = ResolveFilePath(target);
        var found = FindSource(file) ?? throw new NotFoundError($"No Asset Source covers \"{file}\".");
        if (found.Source.IsBaked)
            return (file + name, await found.Source.ReadAsync(found.RelativePath + name).ConfigureAwait(false));
        if (FindImporterForFile(file) is not { } importer || !importer.Produces.Contains(slot.Kind, StringComparer.Ordinal))
            return (file + name, await found.Source.ReadAsync(found.RelativePath).ConfigureAwait(false));

        var id = $"{importer.Id}@{importer.Version}";
        lock (_gate) slot.Import ??= new AssetImport(id, null, [], [], Cached: false);
        var (imported, cached) = await ImportFileLocked(file, importer, reload).ConfigureAwait(false);
        lock (_gate)
        {
            // A later request may have finished before this one.
            if (slot.LoadGeneration == generation)
                slot.Import = new AssetImport(id, imported.Settings, imported.Reads, [.. imported.Assets.Keys.Where(static n => n.Length > 0)], cached);
        }
        warnings.AddRange(imported.Warnings);
        var sub = name.Length > 0 ? name[1..] : string.Empty;
        return imported.Assets.TryGetValue(sub, out var bytes)
            ? (file + name, bytes)
            : throw new NotFoundError($"Importer \"{importer.Id}\" produced no {(sub.Length == 0 ? "primary Asset" : $"sub-asset \"#{sub}\"")} for \"{file}\".");
    }

    private sealed record Decoded(object Data, List<uint> Deps, List<string> Warnings)
    {
        public PendingCommit CommitTo(AssetSlot slot, int generation, bool previewed = false) =>
            new(PendingKind.Load, slot, generation, slot.Request, data: Data, warnings: Warnings, deps: Deps, previewed: previewed);
    }

    private async Task<Decoded> DecodeAsync(AssetKindDefinition kind, string path, byte[] bytes, List<string> warnings, List<uint> deps, AssetSlot? slot = null)
    {
        // What it depends on is asked for by whoever asks for it.
        uint Ask(Func<uint> load) => slot is null ? load() : Retakes.On(slot.IsOfThisMachine, load);
        uint Depend(Func<uint> load)
        {
            var handle = Ask(load);
            deps.Add(handle);
            return handle;
        }
        var ctx = new AssetContext(path, _registry, reference => Depend(() => Load(reference)), warnings.Add,
            (inlineKind, inlineJson) => Depend(() => LoadInline(inlineKind, inlineJson)));
        var data = await kind.DecodeAsync(bytes, ctx).ConfigureAwait(false);
        foreach (var reference in kind.Dependencies?.Invoke(data) ?? [])
        {
            var handle = Ask(() => Load(reference));
            if (!deps.Contains(handle)) deps.Add(handle);
        }
        return new Decoded(data, deps, warnings);
    }

    // The hook runs inside load tasks and watcher callbacks, where a throw would go unobserved.
    private void Wake()
    {
        try { _workQueued?.Invoke(); }
        catch (Exception ex) { _warn($"The asset wake hook failed: {ex.Message}"); }
    }

    private void EnqueueLoad(PendingCommit commit)
    {
        lock (_gate)
        {
            var slot = commit.Slot;
            if (_disposed || slot.LoadGeneration != commit.Generation) return;
            slot.QueuedCommit = commit;
            _commitQueue.Add(commit);
            if (!slot.IsOfThisMachine) ShareDepsLocked(slot);
        }
        Wake();
    }

    public void Dispose()
    {
        IDisposable[]? subs;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            subs = _watches.Count > 0 ? [.. _watches.Values] : null;
            _commitQueue.Clear();
        }
        if (subs is not null)
        {
            foreach (var sub in subs) sub.Dispose();
        }
    }
}
