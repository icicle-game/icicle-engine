using System.Text.Json;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>Host-provided key-value persistence for save data and player settings.</summary>
public abstract class HostStorage : IResource<HostStorage>
{
    static ResourceDefinition<HostStorage> IResource<HostStorage>.Definition => StoragePlugin.Resource;

    private readonly Lock _writing = new();
    private Task _written = Task.CompletedTask;
    private readonly Queue<string> _failures = [];

    public abstract string Backend { get; }

    /// <summary>
    /// Writes without waiting, which is how a System saves. Values go out in the order they were written, the game does not close
    /// before they are out, and one that cannot be written is an error in the log.
    /// </summary>
    public void Write(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        lock (_writing) _written = WriteAfterAsync(_written, key, value);
    }

    private async Task WriteAfterAsync(Task before, string key, string value)
    {
        await before.ConfigureAwait(false);
        try
        {
            await SetAsync(key, value).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            lock (_writing) _failures.Enqueue($"\"{key}\" was not saved: {error.Message}");
        }
    }

    /// <summary>Ends when everything written so far is out.</summary>
    internal Task WrittenAsync()
    {
        lock (_writing) return _written;
    }

    internal void Report(SystemLogger log)
    {
        lock (_writing)
        {
            while (_failures.TryDequeue(out var failure)) log.Error(failure);
        }
    }

    /// <summary>Replace only the expected contents. Custom stores with concurrent writers should override the single-writer fallback.</summary>
    public virtual async ValueTask<bool> TryReplaceAsync(string key, string? expected, string value, string? backupKey = null, CancellationToken cancellationToken = default)
    {
        if (await GetAsync(key, cancellationToken).ConfigureAwait(false) != expected) return false;
        if (backupKey is not null && expected is not null)
            await SetAsync(backupKey, expected, cancellationToken).ConfigureAwait(false);
        await SetAsync(key, value, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>The value kept under <paramref name="key"/>, or null. A Game reads what it needs in the <c>start</c> of its Plugin.</summary>
    public abstract ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default);
    public abstract ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default);
    public abstract ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default);
    public abstract ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default);
}

/// <summary>Deterministic in-memory <see cref="HostStorage"/> implementation.</summary>
public sealed class MemoryStorage : HostStorage
{
    private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);

    public override string Backend => "memory";

    public override ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map) return ValueTask.FromResult(_map.GetValueOrDefault(key));
    }

    public override ValueTask<bool> TryReplaceAsync(string key, string? expected, string value, string? backupKey = null, CancellationToken cancellationToken = default)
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

    public override ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map) _map[key] = value;
        return ValueTask.CompletedTask;
    }

    public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map) _map.Remove(key);
        return ValueTask.CompletedTask;
    }

    public override ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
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

/// <summary>What a <see cref="SaveStore{T}"/> holds in one slot.</summary>
/// <param name="Version">The version of the save format, which is that of the store: older data has been migrated.</param>
/// <param name="SavedAt">When it was saved, on the clock that the store was given; 0 without one.</param>
/// <param name="Data">What the game saved.</param>
public sealed record SaveSlot<T>(int Version, double SavedAt, T Data);

public enum SaveFailure { Corrupt, NewerVersion, MigrationFailed, Conflict }

public sealed class SaveSlotException(string slot, SaveFailure failure, string message, Exception? inner = null)
    : InvalidOperationException($"Save slot '{slot}' {message}", inner)
{
    public string Slot { get; } = slot;
    public SaveFailure Failure { get; } = failure;
}

/// <summary>Saves of the game by the name of a slot, with a version so that a later release still reads them.</summary>
public sealed class SaveStore<T>
{
    private readonly HostStorage _storage;
    private readonly string _prefix;
    private readonly int _version;
    private readonly Func<T, JsonNode?> _serialize;
    private readonly Func<JsonNode?, T> _deserialize;
    private readonly Func<int, JsonNode?, T>? _migrate;
    private readonly Func<double> _now;

    public SaveStore(
        HostStorage storage,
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

    /// <summary>
    /// Writes the slot and keeps what was there for <see cref="RestorePreviousAsync"/>; throws a <see cref="SaveSlotException"/>
    /// rather than overwrite a slot that cannot be read, comes from a newer release, or changed during the save.
    /// </summary>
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

    /// <summary>
    /// What is in the slot, or null when nothing is; throws a <see cref="SaveSlotException"/> when it cannot be read, comes from
    /// a newer release, or is older and there is no migration.
    /// </summary>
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
    public async ValueTask<bool> ImportAsync(HostStorage source, string slot, CancellationToken cancellationToken = default)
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
    public static ResourceDefinition<HostStorage> Resource { get; } =
        ResourceDefinition.DefineObject<HostStorage>("icicle.Storage", state: false);

    private static readonly SystemDefinition ReportSystem = SystemDefinition.Define(
        "icicle.storage.report", on: CoreSchedules.Last, edit: EditPolicy.Run, run: static (HostStorage storage, SystemLogger log) => storage.Report(log));

    /// <summary>The host's storage as it is: for a host that already keeps one store per Project.</summary>
    public static PluginDefinition Instance { get; } = Create(static storage => storage);

    /// <summary>The Project's keys in a host storage shared by every Project (<see cref="PlayerStorage.ForProject"/>).</summary>
    public static PluginDefinition ForProject(string storageId) => Create(storage => PlayerStorage.ForProject(storage, storageId));

    private static PluginDefinition Create(Func<HostStorage, HostStorage> scope) => new(
        "icicle.storage",
        register: [Resource, ReportSystem],
        startSync: (ctx, _) => ctx.World.InsertObjectResource(Resource, scope(ctx.Host.Storage ?? new MemoryStorage())),
        dispose: static async (ctx, _) =>
        {
            if (ctx.World.GetObjectResource(Resource) is { } storage) await storage.WrittenAsync().ConfigureAwait(false);
        });
}
