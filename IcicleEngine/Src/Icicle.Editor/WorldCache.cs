using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Selection;

namespace Icicle.Editor;

/// <summary>Async JSON-RPC call delegate targeting one hosted App.</summary>
public delegate Task<JsonNode?> AppCall(string method, JsonObject? parameters = null);

/// <summary>
/// Incremental cache of one hosted App's hierarchy order, structural change log, and engine logs,
/// kept current from its <c>world.changes</c> cursor and reset cleanly on instance replacement.
/// </summary>
public sealed class WorldCache
{
    // shortcut: keeps the newest 10k to 20k records; page older ones in if a panel needs the whole log.
    public const int LogCapacity = 10_000;

    private readonly AppCall _call;
    private readonly Action<IReadOnlyList<string>, IReadOnlySet<string>?>? _onChange;
    private readonly Action? _onReplaced;
    private readonly Func<long?>? _changeVersion;

    private string? _instance;
    private string? _cursor;
    private ImmutableArray<ulong> _hierarchy = [];
    private JsonObject? _hierarchyRead;
    private bool _hasHierarchy;
    private long? _pulledVersion;
    private int _structure;
    private readonly List<LogRecord> _log = [];
    private long _logStart;
    private readonly AppPoll _pull;

    public WorldCache(
        AppCall call,
        Action<IReadOnlyList<string>, IReadOnlySet<string>?>? onChange = null,
        Action? onReplaced = null,
        Func<long?>? changeVersion = null)
    {
        _call = call ?? throw new ArgumentNullException(nameof(call));
        _onChange = onChange;
        _onReplaced = onReplaced;
        _changeVersion = changeVersion;
        _pull = new AppPoll("world.pull", 0.0, ReadAsync);
    }

    public string? Instance => _instance;
    public ImmutableArray<ulong> Hierarchy => _hierarchy;
    public bool HasHierarchy => _hasHierarchy;
    /// <summary>The last <c>world.hierarchy</c> reply that <see cref="Hierarchy"/> was read from.</summary>
    internal JsonObject? HierarchyRead => _hierarchyRead;
    internal Task? ActivePull => _pull.InFlight;
    public int Structure => _structure;
    public IReadOnlyList<LogRecord> Log => _log;
    public long LogStart => _logStart;

    /// <summary>Pulls deltas since the last cursor, or reads the full world when uninitialized; joins an active pull.</summary>
    public Task PullAsync() => PullAsync(force: false);

    /// <summary>Pulls deltas, bypassing version-stamp idle gating when <paramref name="force"/> is <see langword="true"/>.</summary>
    public Task PullAsync(bool force)
    {
        if (_pull.InFlight is { } pulling) return pulling;
        var version = _changeVersion?.Invoke();
        if (!force && _cursor is not null && version.HasValue && _pulledVersion == version.Value)
            return Task.CompletedTask;
        return _pull.PullAsync();
    }

    /// <summary>Clears cached state and invalidates any in-flight pull.</summary>
    public void Forget()
    {
        _pull.Forget();
        _instance = null;
        _cursor = null;
        _hierarchy = [];
        _hierarchyRead = null;
        _hasHierarchy = false;
        _pulledVersion = null;
        _structure++;
        _log.Clear();
        _logStart = 0;
    }

    // Reads the full world when uninitialized, else the deltas since the cursor; returns what applies them.
    private Task<Action> ReadAsync()
    {
        var versionBefore = _changeVersion?.Invoke();
        return _cursor is null ? ReadAllAsync(versionBefore) : FollowAsync(_cursor, versionBefore);
    }

    private async Task<Action> ReadAllAsync(long? versionBefore)
    {
        var infoTask = _call("app.info", null);
        var changesTask = _call("world.changes", new JsonObject());
        var orderTask = _call("world.hierarchy", null);
        var logTask = _call("log.read", new JsonObject());
        await Task.WhenAll(infoTask, changesTask, orderTask, logTask);

        var info = infoTask.Result as JsonObject;
        var changes = changesTask.Result as JsonObject;
        var order = orderTask.Result as JsonObject;
        var logRead = logTask.Result as JsonObject;
        return () =>
        {
            var nextInstance = ReadString(info?["instance"]);
            var replaced = _instance is not null && !string.Equals(nextInstance, _instance, StringComparison.Ordinal);
            _instance = nextInstance;
            _cursor = ReadString(changes?["cursor"]);
            _hierarchy = ReadHierarchyOrder(order);
            _hierarchyRead = order;
            _hasHierarchy = true;
            _pulledVersion = versionBefore;
            _structure++;
            _log.Clear();
            _logStart = 0;
            AppendLogs(logRead);
            if (replaced) _onReplaced?.Invoke();
            _onChange?.Invoke([], null);
        };
    }

    private async Task<Action> FollowAsync(string since, long? versionBefore)
    {
        var infoTask = _call("app.info", null);
        var changesTask = SafeChangesAsync(since);
        var logTask = _call("log.read", new JsonObject { ["since"] = _logStart + _log.Count });
        await Task.WhenAll(infoTask, changesTask, logTask);

        var info = infoTask.Result as JsonObject;
        var changes = changesTask.Result;
        var nextInstance = ReadString(info?["instance"]);
        if (!string.Equals(nextInstance, _instance, StringComparison.Ordinal) || changes is null)
            return await ReadAllAsync(_changeVersion?.Invoke());

        var structural = changes["structural"] as JsonArray ?? [];
        var changed = changes["changed"] as JsonArray ?? [];

        var gone = new HashSet<string>(StringComparer.Ordinal);
        var components = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in structural)
        {
            if (item is not JsonObject so) continue;
            var kind = ReadString(so["kind"]);
            var entity = ReadEntity(so["entity"]);
            var sceneId = ReadString(so["sceneId"]);
            var id = SelectionIds.ForEntity(entity, sceneId);
            if (kind == "despawn") gone.Add(id);
            else if (kind == "spawn") gone.Remove(id);
            CollectStrings(so["components"], components);
        }

        var moved = false;
        foreach (var item in changed)
        {
            if (item is not JsonObject co) continue;
            if (co["components"] is JsonArray ca)
            {
                foreach (var cNode in ca)
                {
                    if (!JsonNodeHelpers.TryGetString(cNode, out var name)) continue;
                    components.Add(name);
                    if (name is "icicle.SceneId" or "icicle.ChildOf" or "icicle.SceneOverrides")
                        moved = true;
                }
            }
        }

        var reordered = structural.Count > 0 || moved;
        var orderObj = reordered ? await _call("world.hierarchy", null) as JsonObject : null;
        return () =>
        {
            _cursor = ReadString(changes["cursor"]);
            if (reordered)
            {
                _hierarchy = ReadHierarchyOrder(orderObj);
                _hierarchyRead = orderObj;
                _hasHierarchy = true;
                _structure++;
            }

            _pulledVersion = versionBefore;
            var logged = AppendLogs(logTask.Result as JsonObject);
            if (structural.Count > 0 || changed.Count > 0 || logged)
                _onChange?.Invoke([.. gone], components);
        };
    }

    private async Task<JsonObject?> SafeChangesAsync(string since)
    {
        try
        {
            return await _call("world.changes", new JsonObject { ["since"] = since }) as JsonObject;
        }
        catch (IcicleError ex) when (ex is { Code: IcicleErrorCodes.InvalidParams, Path: "since" })
        {
            // What came after the cursor is gone, or the App shows another Step: read all of it again.
            return null;
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("world.changes", ex);
            return null;
        }
    }

    private bool AppendLogs(JsonObject? read)
    {
        if (read is null || read["records"] is not JsonArray arr) return false;
        var end = JsonNodeHelpers.TryGetInt64(read["cursor"], out var c) ? c : _logStart + _log.Count + arr.Count;
        if (_log.Count == 0) _logStart = Math.Max(0, end - arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject ro) continue;
            var frame = JsonNodeHelpers.TryGetInt64(ro["frame"], out var f) ? (uint)Math.Max(0, f) : 0u;
            var level = ReadString(ro["level"]) switch
            {
                "info" => LogLevel.Info,
                "warn" => LogLevel.Warn,
                "error" => LogLevel.Error,
                _ => LogLevel.Debug,
            };
            var source = ReadString(ro["source"]) ?? string.Empty;
            var msg = ReadString(ro["msg"]) ?? ReadString(ro["message"]) ?? string.Empty;
            _log.Add(new LogRecord(frame, level, source, msg, ro["data"]?.DeepClone()));
        }
        if (_log.Count >= 2 * LogCapacity)
        {
            _log.RemoveRange(0, LogCapacity);
            _logStart += LogCapacity;
        }
        return arr.Count > 0;
    }

    internal static ImmutableArray<ulong> ReadHierarchyOrder(JsonObject? obj)
    {
        if (obj is null) return [];
        if (obj["entities"] is not JsonArray entArr || entArr.Count == 0) return [];
        var builder = ImmutableArray.CreateBuilder<ulong>(entArr.Count);
        foreach (var item in entArr)
        {
            if (item is JsonObject eo && eo["entity"] is { } idNode)
                builder.Add(ReadEntity(idNode));
        }
        return builder.ToImmutable();
    }

    internal static ulong ReadEntity(JsonNode? node) =>
        ValueCodec.TryDecodeEntityId(node, out var entity)
            ? entity.Raw
            : throw new InvalidDataException("Expected an Entity handle in the App response.");

    private static string? ReadString(JsonNode? node) =>
        JsonNodeHelpers.TryGetString(node, out var s) ? s : null;

    private static void CollectStrings(JsonNode? node, HashSet<string> target)
    {
        if (node is not JsonArray arr) return;
        foreach (var item in arr)
        {
            if (JsonNodeHelpers.TryGetString(item, out var s)) target.Add(s);
        }
    }
}
