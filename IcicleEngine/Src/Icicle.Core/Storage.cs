using System.Text.Json;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>Host-provided key-value persistence for save data and player settings.</summary>
public interface IHostStorage
{
    string Backend { get; }

    /// <summary>Replace only the expected contents. Custom stores with concurrent writers should override the single-writer fallback.</summary>
    async ValueTask<bool> TryReplaceAsync(string key, string? expected, string value, string? backupKey = null, CancellationToken cancellationToken = default)
    {
        if (await GetAsync(key, cancellationToken).ConfigureAwait(false) != expected) return false;
        if (backupKey is not null && expected is not null)
            await SetAsync(backupKey, expected, cancellationToken).ConfigureAwait(false);
        await SetAsync(key, value, cancellationToken).ConfigureAwait(false);
        return true;
    }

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

    public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map) return ValueTask.FromResult(_map.GetValueOrDefault(key));
    }

    public ValueTask<bool> TryReplaceAsync(string key, string? expected, string value, string? backupKey = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map)
        {
            if (_map.GetValueOrDefault(key) != expected) return ValueTask.FromResult(false);
            if (backupKey is not null && expected is not null) _map[backupKey] = expected;
            _map[key] = value;
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map) _map[key] = value;
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map) _map.Remove(key);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map)
        {
            var keys = _map.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).ToArray();
            return ValueTask.FromResult<IReadOnlyList<string>>(keys);
        }
    }
}

public sealed record SaveSlot<T>(int Version, double SavedAt, T Data);

public enum SaveFailure { Corrupt, NewerVersion, MigrationFailed, Conflict }

public sealed class SaveSlotException(string slot, SaveFailure failure, string message, Exception? inner = null)
    : InvalidOperationException($"Save slot '{slot}' {message}", inner)
{
    public string Slot { get; } = slot;
    public SaveFailure Failure { get; } = failure;
}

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

    public ValueTask<SaveSlot<T>> SaveAsync(string slot, T data, CancellationToken cancellationToken = default) =>
        WriteAsync(slot, data, reset: false, cancellationToken);

    /// <summary>Explicitly replace a slot, even if unreadable or created by a newer client.</summary>
    public ValueTask<SaveSlot<T>> ResetAsync(string slot, T data, CancellationToken cancellationToken = default) =>
        WriteAsync(slot, data, reset: true, cancellationToken);

    private async ValueTask<SaveSlot<T>> WriteAsync(string slot, T data, bool reset, CancellationToken cancellationToken)
    {
        var key = _prefix + slot;
        var previous = await _storage.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (previous is not null && !reset) Decode(slot, previous);
        var savedAt = _now();
        var envelope = new JsonObject
        {
            ["version"] = _version,
            ["savedAt"] = savedAt,
            ["data"] = _serialize(data),
        };
        var json = JsonUtil.ToCompactJson(envelope);
        Decode(slot, json);
        if (!await _storage.TryReplaceAsync(key, previous, json, reset ? null : BackupKey(key), cancellationToken).ConfigureAwait(false))
            throw new SaveSlotException(slot, SaveFailure.Conflict, "changed during the save.");
        return new SaveSlot<T>(_version, savedAt, data);
    }

    public async ValueTask<SaveSlot<T>?> LoadAsync(string slot, CancellationToken cancellationToken = default)
    {
        var raw = await _storage.GetAsync(_prefix + slot, cancellationToken).ConfigureAwait(false);
        return raw is null ? null : Decode(slot, raw);
    }

    private SaveSlot<T> Decode(string slot, string raw)
    {
        var failure = SaveFailure.Corrupt;
        try
        {
            var parsed = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject;
            if (parsed?["version"] is not JsonValue value || !value.TryGetValue<int>(out var version) || version < 1)
                throw new JsonException("Invalid save version.");
            if (version > _version)
                throw new SaveSlotException(slot, SaveFailure.NewerVersion, $"requires version {version}, this client supports {_version}.");
            var time = 0.0;
            if (parsed.TryGetPropertyValue("savedAt", out var timestamp)
                && (timestamp is not JsonValue number || !number.TryGetValue<double>(out time) || !double.IsFinite(time)))
                throw new JsonException("Invalid save timestamp.");
            if (!parsed.TryGetPropertyValue("data", out var data))
                throw new JsonException("Missing save data.");
            if (version == _version) return new(_version, time, _deserialize(data));
            failure = SaveFailure.MigrationFailed;
            if (_migrate is null)
                throw new SaveSlotException(slot, failure, $"cannot migrate version {version} to {_version} without a migration.");
            return new(_version, time, _migrate(version, data));
        }
        catch (Exception ex) when (ex is not (SaveSlotException or OperationCanceledException or OutOfMemoryException))
        {
            throw new SaveSlotException(slot, failure, failure == SaveFailure.Corrupt ? "is corrupt." : "could not be migrated.", ex);
        }
    }

    /// <summary>Copy a verified legacy slot only if the destination is still empty. The source remains intact.</summary>
    public async ValueTask<bool> ImportAsync(IHostStorage source, string slot, CancellationToken cancellationToken = default)
    {
        var key = _prefix + slot;
        if (await _storage.GetAsync(key, cancellationToken).ConfigureAwait(false) is not null) return false;
        var raw = await source.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (raw is null) return false;
        Decode(slot, raw);
        return await _storage.TryReplaceAsync(key, null, raw, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    // No colon, so this can never be a namespace:slot primary key.
    private static string BackupKey(string key) => "icicle-previous/" + Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(key));

    /// <summary>Restore the last readable version, if present. An upgrade still requires a compatible reader.</summary>
    public async ValueTask<SaveSlot<T>?> RestorePreviousAsync(string slot, CancellationToken cancellationToken = default)
    {
        var key = _prefix + slot;
        var current = await _storage.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (current is not null)
        {
            try { Decode(slot, current); }
            catch (SaveSlotException ex) when (ex.Failure == SaveFailure.Corrupt) { }
        }
        var previous = await _storage.GetAsync(BackupKey(key), cancellationToken).ConfigureAwait(false);
        if (previous is null) return null;
        var restored = Decode(slot, previous);
        if (!await _storage.TryReplaceAsync(key, current, previous, cancellationToken: cancellationToken).ConfigureAwait(false))
            throw new SaveSlotException(slot, SaveFailure.Conflict, "changed during recovery.");
        return restored;
    }

    public async ValueTask RemoveAsync(string slot, CancellationToken cancellationToken = default)
    {
        var key = _prefix + slot;
        await _storage.RemoveAsync(BackupKey(key), cancellationToken).ConfigureAwait(false);
        await _storage.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
    }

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

    /// <summary>The host's storage as it is: for a host that already keeps one store per Project.</summary>
    public static PluginDefinition Instance { get; } = Create(static storage => storage);

    /// <summary>The Project's keys in a host storage shared by every Project (<see cref="PlayerStorage.ForProject"/>).</summary>
    public static PluginDefinition ForProject(string storageId) => Create(storage => PlayerStorage.ForProject(storage, storageId));

    private static PluginDefinition Create(Func<IHostStorage, IHostStorage> scope) => new(
        "icicle.storage",
        register: [Resource],
        startSync: (ctx, _) => ctx.World.InsertObjectResource(Resource, scope(ctx.Host.Storage ?? new MemoryStorage())));
}
