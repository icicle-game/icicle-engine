using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>
/// Host-provided key-value persistence for save data and player settings. However a Game saves, here, with a <see cref="SaveStore{T}"/>
/// or through a <see cref="PlayerStorage"/>, all is done in the order it was asked for, loading too, so a load gives what was saved
/// before it. The game does not close before all is out, and what cannot be saved is an error in the log. In a game for several players
/// it is done once the Step is certain in which it was asked for, and never when that Step turns out otherwise; only a System that goes
/// by this machine alone saves at once. So a System never blocks on it.
/// </summary>
public abstract class HostStorage : IResource<HostStorage>
{
    static ResourceDefinition<HostStorage> IResource<HostStorage>.Definition => StoragePlugin.Resource;

    /// <summary>What was asked for, one after the other. A storage and its parts have one.</summary>
    private sealed class Line
    {
        public readonly Lock Gate = new();
        public readonly Queue<string> Failures = [];
        public Task Last = Task.CompletedTask;
        public Action<string>? Asked;
    }

    private readonly Line _line;

    protected HostStorage() => _line = new();

    /// <summary>A part of <paramref name="whole"/>, which is waited for and tells what failed for both.</summary>
    private protected HostStorage(HostStorage whole) => _line = whole._line;

    public abstract string Backend { get; }

    /// <summary>Called with the key as soon as something is to be saved. What it throws refuses it.</summary>
    internal Action<string> Asked { set => _line.Asked = value; }

    /// <summary>Saves without waiting, which is how a System saves.</summary>
    public void Write(string key, string value) => _ = SetAsync(key, value);

    /// <summary>Ends when everything asked for so far is done.</summary>
    public async Task WrittenAsync()
    {
        Task last;
        lock (_line.Gate) last = _line.Last;
        await last.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>What could not be saved and the log was not told yet, one at a time.</summary>
    internal bool TryTakeFailure([NotNullWhen(true)] out string? failure)
    {
        lock (_line.Gate) return _line.Failures.TryDequeue(out failure);
    }

    /// <summary>Does something when its turn comes.</summary>
    /// <param name="key">What is saved, null for what only reads.</param>
    /// <param name="done">What it is then, for the log when it fails.</param>
    internal Task<T> InTurnAsync<T>(string? key, Func<ValueTask<T>> act, string done = "saved") => Retakes.WhenCertain(() =>
    {
        lock (_line.Gate)
        {
            var turn = RunAsync(_line.Last, key, act, done);
            _line.Last = turn;
            return turn;
        }
    });

    private async Task<T> RunAsync<T>(Task before, string? key, Func<ValueTask<T>> act, string done)
    {
        try
        {
            try { if (key is not null) _line.Asked?.Invoke(key); }
            finally { await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
            return await act().ConfigureAwait(false);
        }
        catch (Exception error) when (key is not null)
        {
            lock (_line.Gate) _line.Failures.Enqueue($"\"{key}\" was not {done}: {error.Message}");
            throw;
        }
    }

    /// <summary>The value kept under <paramref name="key"/>, or null. A Game reads what it needs in the <c>start</c> of its Plugin.</summary>
    public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new(InTurnAsync(null, () => ReadAsync(key, cancellationToken)));
    }

    /// <summary>Saves, and ends when it is out.</summary>
    public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        return new(InTurnAsync(key, async () =>
        {
            await PutAsync(key, value, cancellationToken).ConfigureAwait(false);
            return true;
        }));
    }

    /// <summary>Saves if <paramref name="expected"/> is what is kept, and then keeps that under <paramref name="backupKey"/>. False when it is not.</summary>
    public ValueTask<bool> TryReplaceAsync(string key, string? expected, string value, string? backupKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        return new(InTurnAsync(key, () => ReplaceAsync(key, expected, value, backupKey, cancellationToken)));
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new(InTurnAsync(key, async () =>
        {
            await DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            return true;
        }, "removed"));
    }

    public ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        return new(InTurnAsync(null, () => ListAsync(prefix, cancellationToken)));
    }

    // What a store says of itself: how it reads and writes one value, now that its turn has come.

    /// <summary>The value under <paramref name="key"/>, or null.</summary>
    protected internal abstract ValueTask<string?> ReadAsync(string key, CancellationToken cancellationToken);

    protected internal abstract ValueTask PutAsync(string key, string value, CancellationToken cancellationToken);

    /// <summary>Puts a value in the place of the one that is expected. A store that others write to as well overrides this, so that none of them comes between.</summary>
    protected internal virtual async ValueTask<bool> ReplaceAsync(string key, string? expected, string value, string? backupKey, CancellationToken cancellationToken)
    {
        if (await ReadAsync(key, cancellationToken).ConfigureAwait(false) != expected) return false;
        if (backupKey is not null && expected is not null)
            await PutAsync(backupKey, expected, cancellationToken).ConfigureAwait(false);
        await PutAsync(key, value, cancellationToken).ConfigureAwait(false);
        return true;
    }

    protected internal abstract ValueTask DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>The keys that begin with <paramref name="prefix"/>, in ordinal order.</summary>
    protected internal abstract ValueTask<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken);
}

/// <summary>Deterministic in-memory <see cref="HostStorage"/> implementation.</summary>
public sealed class MemoryStorage : HostStorage
{
    private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);

    public override string Backend => "memory";

    protected internal override ValueTask<string?> ReadAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map) return ValueTask.FromResult(_map.GetValueOrDefault(key));
    }

    protected internal override ValueTask PutAsync(string key, string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map) _map[key] = value;
        return ValueTask.CompletedTask;
    }

    protected internal override ValueTask DeleteAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_map) _map.Remove(key);
        return ValueTask.CompletedTask;
    }

    protected internal override ValueTask<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken)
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
/// <param name="SavedAt">When it was saved: milliseconds since the start of 1970 in UTC, or the time of the clock that the store was given.</param>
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
        _now = now ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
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

    private ValueTask<SaveSlot<T>> WriteAsync(string slot, T data, bool reset, CancellationToken cancellationToken)
    {
        var key = _prefix + slot;
        var saved = new SaveSlot<T>(_version, _now(), data);
        // The game may change its data before the turn of this comes.
        var json = "";
        ExceptionDispatchInfo? wrong = null;
        try
        {
            json = JsonUtil.ToCompactJson(new JsonObject
            {
                ["version"] = _version,
                ["savedAt"] = saved.SavedAt,
                ["data"] = _serialize(data),
            });
            Decode(slot, json);
        }
        catch (Exception ex)
        {
            wrong = ExceptionDispatchInfo.Capture(ex);
        }
        return new(_storage.InTurnAsync(key, async () =>
        {
            wrong?.Throw();
            var previous = await _storage.ReadAsync(key, cancellationToken).ConfigureAwait(false);
            if (previous is not null && !reset) Decode(slot, previous);
            if (!await _storage.ReplaceAsync(key, previous, json, reset ? null : BackupKey(key), cancellationToken).ConfigureAwait(false))
                throw new SaveSlotException(slot, SaveFailure.Conflict, "changed during the save.");
            return saved;
        }));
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

    // No colon, so this can never be a namespace:slot primary key.
    private static string BackupKey(string key) => "icicle-previous/" + Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(key));

    /// <summary>Restore the last readable version, if present. An upgrade still requires a compatible reader.</summary>
    public ValueTask<SaveSlot<T>?> RestorePreviousAsync(string slot, CancellationToken cancellationToken = default)
    {
        var key = _prefix + slot;
        return new(_storage.InTurnAsync(key, async ValueTask<SaveSlot<T>?> () =>
        {
            var current = await _storage.ReadAsync(key, cancellationToken).ConfigureAwait(false);
            if (current is not null)
            {
                try { Decode(slot, current); }
                catch (SaveSlotException ex) when (ex.Failure == SaveFailure.Corrupt) { }
            }
            var previous = await _storage.ReadAsync(BackupKey(key), cancellationToken).ConfigureAwait(false);
            if (previous is null) return null;
            var restored = Decode(slot, previous);
            if (!await _storage.ReplaceAsync(key, current, previous, backupKey: null, cancellationToken).ConfigureAwait(false))
                throw new SaveSlotException(slot, SaveFailure.Conflict, "changed during recovery.");
            return restored;
        }, "restored"));
    }

    /// <summary>Removes the slot and what was kept of it for <see cref="RestorePreviousAsync"/>.</summary>
    public ValueTask RemoveAsync(string slot, CancellationToken cancellationToken = default)
    {
        var key = _prefix + slot;
        return new(_storage.InTurnAsync(key, async () =>
        {
            await _storage.DeleteAsync(BackupKey(key), cancellationToken).ConfigureAwait(false);
            await _storage.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            return true;
        }, "removed"));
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
        "icicle.storage.report", on: CoreSchedules.Last, edit: EditPolicy.Run, local: true,
        paramsMap: new() { ["storage"] = SystemParam.Res(Resource), ["log"] = SystemParam.Log(), ["step"] = SystemParam.Res(StepNumber.Resource) },
        run: static ctx =>
        {
            // The log takes nothing from such a Step.
            if (ctx.Resource<StepNumber>("step").Plan.Take == Take.Whole) return;
            while (ctx.Resource<HostStorage>("storage").TryTakeFailure(out var failure)) ctx.Logger.Error(failure);
        });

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
            if (ctx.World.GetObjectResource(Resource) is not { } storage) return;
            await storage.WrittenAsync().ConfigureAwait(false);
            while (storage.TryTakeFailure(out var failure)) ctx.Log.Write(LogLevel.Error, ReportSystem.Id, failure);
        });
}
