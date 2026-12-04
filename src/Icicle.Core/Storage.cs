using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>Host-provided key-value persistence for save data and player settings.</summary>
public interface IHostStorage
{
    string Backend { get; }
    ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default);
    ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default);
    ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default);
}

/// <summary>Deterministic in-memory <see cref="IHostStorage"/> implementation.</summary>
public sealed class MemoryStorage : IHostStorage
{
    private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);

    public string Backend => "memory";

    public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_map.TryGetValue(key, out var val) ? val : null);

    public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        _map[key] = value;
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        _map.Remove(key);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        var keys = _map.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<string>>(keys);
    }
}

public sealed record SaveSlot<T>(int Version, double SavedAt, T Data);

/// <summary>AOT-safe versioned, namespaced JSON save slot wrapper over <see cref="IHostStorage"/>.</summary>
public sealed class SaveStore<T>
{
    private readonly IHostStorage _storage;
    private readonly string _prefix;
    private readonly int _version;
    private readonly Func<T, JsonNode?> _serialize;
    private readonly Func<JsonNode?, T> _deserialize;
    private readonly Func<int, JsonNode?, T>? _migrate;
    private readonly Func<double> _now;

    public SaveStore(
        IHostStorage storage,
        string @namespace,
        int version,
        Func<T, JsonNode?> serialize,
        Func<JsonNode?, T> deserialize,
        Func<int, JsonNode?, T>? migrate = null,
        Func<double>? now = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        _storage = storage;
        _prefix = $"{@namespace}:";
        _version = version;
        _serialize = serialize;
        _deserialize = deserialize;
        _migrate = migrate;
        _now = now ?? (static () => 0.0);
    }

    public async ValueTask<SaveSlot<T>> SaveAsync(string slot, T data, CancellationToken cancellationToken = default)
    {
        var savedAt = _now();
        var envelope = new JsonObject
        {
            ["version"] = _version,
            ["savedAt"] = savedAt,
            ["data"] = _serialize(data),
        };
        await _storage.SetAsync(_prefix + slot, JsonUtil.ToCompactJson(envelope), cancellationToken).ConfigureAwait(false);
        return new SaveSlot<T>(_version, savedAt, data);
    }

    public async ValueTask<SaveSlot<T>?> LoadAsync(string slot, CancellationToken cancellationToken = default)
    {
        var raw = await _storage.GetAsync(_prefix + slot, cancellationToken).ConfigureAwait(false);
        if (raw is null) return null;
        var parsed = JsonNode.Parse(raw) as JsonObject;
        if (parsed is null || !parsed.ContainsKey("data") || parsed["version"] is not JsonValue verVal || !verVal.TryGetValue<int>(out var ver))
        {
            throw new InvalidOperationException($"Save slot \"{slot}\" is malformed.");
        }
        var rawData = parsed["data"];
        T data;
        if (ver < _version)
        {
            if (_migrate is null)
            {
                throw new InvalidOperationException(
                    $"Save slot \"{slot}\" is version {ver}, expected {_version}, and no migrate delegate was provided.");
            }
            data = _migrate(ver, rawData);
            ver = _version;
        }
        else
        {
            data = _deserialize(rawData);
        }
        var savedAt = parsed["savedAt"] is JsonValue tsVal && tsVal.TryGetValue<double>(out var ts) ? ts : 0.0;
        return new SaveSlot<T>(ver, savedAt, data);
    }

    public ValueTask RemoveAsync(string slot, CancellationToken cancellationToken = default) =>
        _storage.RemoveAsync(_prefix + slot, cancellationToken);

    public async ValueTask<IReadOnlyList<string>> ListSlotsAsync(CancellationToken cancellationToken = default)
    {
        var keys = await _storage.KeysAsync(_prefix, cancellationToken).ConfigureAwait(false);
        var result = new string[keys.Count];
        for (var i = 0; i < keys.Count; i++) result[i] = keys[i][_prefix.Length..];
        return result;
    }
}

/// <summary>Registers <c>icicle.Storage</c> backed by <see cref="IHost.Storage"/> or <see cref="MemoryStorage"/>.</summary>
public static class StoragePlugin
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<IHostStorage>("icicle.Storage", state: false);

    public static PluginDefinition Instance { get; } = new(
        "icicle.storage",
        register: [Resource],
        startSync: (ctx, _) => ctx.World.InsertObjectResource(Resource, ctx.Host.Storage ?? new MemoryStorage()));
}
