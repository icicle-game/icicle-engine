using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;

namespace Icicle.Editor;

/// <summary>Configuration for <see cref="AppSession"/>.</summary>
public sealed record AppSessionOptions(
    string Id,
    Func<string, ProtocolSend> Connect,
    ISelectionStore Selection,
    Func<double> Now,
    UndoStack? Files = null,
    Action<IReadOnlyList<string>, IReadOnlySet<string>?>? Changed = null,
    Action<EntityIndex?, EntityIndex>? Indexed = null);

/// <summary>
/// Manages the JSON-RPC connection, <see cref="WorldCache"/>, incremental <see cref="EntityIndex"/>,
/// <see cref="UndoStack"/>, render-state sync dedup, and replacement lifecycle for one hosted App id.
/// </summary>
public sealed class AppSession
{
    /// <summary>Milliseconds between cached <c>render.view_info</c> reads and frame stats polling.</summary>
    public const double StatsMs = 250.0;

    private readonly AppSessionOptions _options;
    private readonly List<Action> _replacedListeners = [];
    private readonly Dictionary<string, Task<JsonNode?>> _facts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (double At, Task<JsonNode?> Answer)> _views = new(StringComparer.Ordinal);

    private ProtocolClient? _client;
    private EntityIndexReader _entities;

    public string Id => _options.Id;
    public WorldCache Cache { get; }
    public UndoStack Undo { get; }
    public EntityIndex? LastIndex => _entities.Last;

    public AppSession(AppSessionOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        Cache = new WorldCache(CallAsync, options.Changed, HandleReplaced);
        _entities = CreateReader();
        Undo = new UndoStack(ApplyOpsAsync, options.Selection, options.Files);
    }

    /// <summary>Calls a JSON-RPC method on this App, converting <c>#&lt;n&gt;</c> entity selection refs to numeric ids.</summary>
    public Task<JsonNode?> CallAsync(string method, JsonObject? parameters = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        if (method == "render.set_upscaling")
            _views.Clear();

        if (method != "render.view_info")
            return SendAsync(method, parameters);

        var key = JsonUtil.ToCompactJson(parameters ?? new JsonObject());
        if (_views.TryGetValue(key, out var last) && _options.Now() - last.At < StatsMs)
            return last.Answer;

        var answer = SendAsync(method, parameters);
        var entry = (_options.Now(), answer);
        _views[key] = entry;
        _ = EvictOnFailureAsync(_views, key, answer);
        return answer;
    }

    public Task<EntityIndex> IndexAsync() => _entities.IndexAsync();

    /// <summary>Flushes any in-flight pull plus one fresh pull before returning the current <see cref="EntityIndex"/>.</summary>
    public async Task<EntityIndex> CurrentAsync()
    {
        await Cache.PullAsync();
        await Cache.PullAsync();
        return await _entities.IndexAsync();
    }

    /// <summary>Caches an immutable per-instance read until the App is replaced or the call fails.</summary>
    public Task<JsonNode?> OnceAsync(string method)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        if (_facts.TryGetValue(method, out var known))
            return known;
        var read = CallAsync(method);
        _facts[method] = read;
        _ = EvictFactOnFailureAsync(method, read);
        return read;
    }

    /// <summary>Sends a state-sync call only when <paramref name="parameters"/> changed since the last send for <paramref name="key"/>.</summary>
    public void Sync(string key, string method, JsonObject parameters)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(parameters);
        var text = JsonUtil.ToCompactJson(parameters);
        if (_sent.TryGetValue(key, out var prev) && string.Equals(prev, text, StringComparison.Ordinal))
            return;
        _sent[key] = text;
        _ = SwallowCallAsync(method, parameters);
    }

    public void Assume(string key, JsonObject parameters)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(parameters);
        _sent[key] = JsonUtil.ToCompactJson(parameters);
    }

    public bool IsSynced(string key) => _sent.ContainsKey(key);

    public void OnReplaced(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _replacedListeners.Add(listener);
    }

    /// <summary>Immediately clears undo, cache, facts, and sync state, notifying replacement listeners.</summary>
    public void Forget()
    {
        Undo.Clear();
        Cache.Forget();
        HandleReplaced();
    }

    private Task<JsonNode?> SendAsync(string method, JsonObject? parameters)
    {
        _client ??= new ProtocolClient(_options.Connect(_options.Id));
        var converted = parameters is null ? null : SelectionIds.WithEntityRefs(parameters) as JsonObject;
        return _client.CallAsync(method, converted);
    }

    private async Task<IReadOnlyList<JsonObject>> ApplyOpsAsync(IReadOnlyList<JsonObject> ops)
    {
        var arr = new JsonArray();
        foreach (var op in ops) arr.Add(op.DeepClone());
        var result = await CallAsync("world.apply", new JsonObject { ["ops"] = arr }) as JsonObject;
        var list = new List<JsonObject>();
        if (result?["inverse"] is JsonArray inv)
        {
            foreach (var item in inv)
            {
                if (item is JsonObject io) list.Add((JsonObject)io.DeepClone());
            }
        }
        return list;
    }

    private EntityIndexReader CreateReader()
    {
        EntityIndexReader? mine = null;
        mine = new EntityIndexReader(CallAsync, Cache, (from, to) =>
        {
            if (ReferenceEquals(mine, _entities))
                _options.Indexed?.Invoke(from, to);
        });
        return mine;
    }

    private void HandleReplaced()
    {
        _entities = CreateReader();
        _facts.Clear();
        _sent.Clear();
        _views.Clear();
        foreach (var fn in _replacedListeners) fn();
    }

    private async Task EvictFactOnFailureAsync(string method, Task<JsonNode?> task)
    {
        try { await task; }
        catch
        {
            if (_facts.TryGetValue(method, out var cur) && ReferenceEquals(cur, task))
                _facts.Remove(method);
        }
    }

    private static async Task EvictOnFailureAsync(
        Dictionary<string, (double At, Task<JsonNode?> Answer)> map,
        string key,
        Task<JsonNode?> task)
    {
        try { await task; }
        catch
        {
            if (map.TryGetValue(key, out var cur) && ReferenceEquals(cur.Answer, task))
                map.Remove(key);
        }
    }

    private async Task SwallowCallAsync(string method, JsonObject parameters)
    {
        try { await CallAsync(method, parameters); }
        catch { /* fire-and-forget render state sync */ }
    }
}
