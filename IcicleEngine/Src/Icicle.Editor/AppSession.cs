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
    Action<EntityIndex?, EntityIndex>? Indexed = null,
    Action<Action>? Post = null);

/// <summary>
/// Manages the JSON-RPC connection, <see cref="WorldCache"/>, incremental <see cref="EntityIndex"/>,
/// <see cref="UndoStack"/>, render-state sync dedup, and replacement lifecycle for one hosted App id.
/// </summary>
public sealed class AppSession
{
    /// <summary>Milliseconds between cached <c>render.view_info</c> reads and frame stats polling.</summary>
    public const double StatsMs = 250.0;

    private abstract class SyncSlot;

    private sealed class TypedSyncSlot<TState>(TState value) : SyncSlot
        where TState : struct, IEquatable<TState>
    {
        public TState Value = value;
    }

    private readonly AppSessionOptions _options;
    private readonly List<Action> _replacedListeners = [];
    private readonly Dictionary<string, Task<JsonNode?>> _facts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SyncSlot> _typedSent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (double At, Task<JsonNode?> Answer)> _views = new(StringComparer.Ordinal);

    private ProtocolClient? _client;
    private readonly HashSet<string> _passTimingHolders = new(StringComparer.Ordinal);
    private bool _passTimingOn;
    private EntityIndexReader _entities;

    public string Id => _options.Id;
    public WorldCache Cache { get; }
    public UndoStack Undo { get; }
    public EntityIndex? LastIndex => _entities.Last;
    public long? ChangeVersion => EnsureClient().ChangeVersion;

    public AppSession(AppSessionOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        Cache = new WorldCache(CallAsync, options.Changed, HandleReplaced, () => ChangeVersion);
        _entities = CreateReader();
        Undo = new UndoStack(ApplyOpsAsync, options.Selection, options.Files, options.Post);
    }

    /// <summary>Calls a JSON-RPC method on this App, converting <c>#&lt;n&gt;</c> entity selection refs to numeric ids.</summary>
    public Task<JsonNode?> CallAsync(string method, JsonObject? parameters = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        if (method is "render.set_upscaling" or "render.set_view_override")
            _views.Clear();

        if (method != "render.view_info")
            return SendAsync(method, parameters);

        var key = parameters is null || parameters.Count == 0 ? "{}" : JsonUtil.ToCompactJson(parameters);
        if (_views.TryGetValue(key, out var last) && _options.Now() - last.At < StatsMs)
            return last.Answer;

        var answer = SendAsync(method, parameters);
        var entry = (_options.Now(), answer);
        _views[key] = entry;
        EditorAsync.Track(EvictOnFailureAsync(_views, key, answer), "app.view_info.evict");
        return answer;
    }

    public Task<EntityIndex> IndexAsync() => _entities.IndexAsync();

    /// <summary>Flushes any in-flight pull plus one fresh pull before returning the current <see cref="EntityIndex"/>.</summary>
    public async Task<EntityIndex> CurrentAsync()
    {
        await Cache.PullAsync(force: true);
        await Cache.PullAsync(force: true);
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
        EditorAsync.Track(EvictFactOnFailureAsync(method, read), $"app.once.evict:{method}");
        return read;
    }

    /// <summary>Sends a state-sync call only when <paramref name="state"/> changed, avoiding <see cref="JsonObject"/> allocation on idle frames.</summary>
    public void Sync<TState>(string key, string method, in TState state, Func<TState, JsonObject> buildParams)
        where TState : struct, IEquatable<TState>
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(method);
        ArgumentNullException.ThrowIfNull(buildParams);
        if (_typedSent.TryGetValue(key, out var raw) && raw is TypedSyncSlot<TState> slot)
        {
            if (slot.Value.Equals(state))
                return;
            slot.Value = state;
        }
        else
        {
            _typedSent[key] = new TypedSyncSlot<TState>(state);
        }
        _sent.Remove(key);
        EditorAsync.Track(ForgetSentOnFailureAsync(key, state, CallAsync(method, buildParams(state))), $"sync:{method}");
    }

    /// <summary>Records <paramref name="state"/> as already sent for <paramref name="key"/> without allocating JSON.</summary>
    public void Assume<TState>(string key, in TState state)
        where TState : struct, IEquatable<TState>
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (_typedSent.TryGetValue(key, out var raw) && raw is TypedSyncSlot<TState> slot)
            slot.Value = state;
        else
            _typedSent[key] = new TypedSyncSlot<TState>(state);
        _sent.Remove(key);
    }

    /// <summary>Sends a state-sync call only when <paramref name="parameters"/> changed since the last send for <paramref name="key"/>.</summary>
    public void Sync(string key, string method, JsonObject parameters)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(parameters);
        var text = JsonUtil.ToCompactJson(parameters);
        if (_sent.TryGetValue(key, out var prev) && string.Equals(prev, text, StringComparison.Ordinal))
            return;
        _typedSent.Remove(key);
        _sent[key] = text;
        EditorAsync.Track(ForgetSentOnFailureAsync(key, text, CallAsync(method, parameters)), $"sync:{method}");
    }

    public void Assume(string key, JsonObject parameters)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(parameters);
        _typedSent.Remove(key);
        _sent[key] = JsonUtil.ToCompactJson(parameters);
    }

    /// <summary>
    /// Keeps per-pass GPU timing on while any <paramref name="owner"/> holds it, sending <c>render.set_pass_timing</c>
    /// only when the combined answer changes; a failed send forgets this owner's change and rethrows.
    /// </summary>
    public async Task HoldPassTimingAsync(string owner, bool on)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        if (!(on ? _passTimingHolders.Add(owner) : _passTimingHolders.Remove(owner))) return;
        var want = _passTimingHolders.Count > 0;
        if (want == _passTimingOn) return;
        _passTimingOn = want;
        try
        {
            await CallAsync("render.set_pass_timing", new JsonObject { ["enabled"] = want });
        }
        catch
        {
            if (on) _passTimingHolders.Remove(owner);
            else _passTimingHolders.Add(owner);
            _passTimingOn = _passTimingHolders.Count > 0;
            throw;
        }
    }

    public bool IsSynced(string key) => _typedSent.ContainsKey(key) || _sent.ContainsKey(key);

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

    private ProtocolClient EnsureClient() =>
        _client ??= new ProtocolClient(_options.Connect(_options.Id));

    private Task<JsonNode?> SendAsync(string method, JsonObject? parameters)
    {
        var client = EnsureClient();
        var converted = parameters is null ? null : SelectionIds.WithEntityRefs(parameters) as JsonObject;
        return client.CallAsync(method, converted);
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
        _typedSent.Clear();
        _views.Clear();
        _passTimingOn = _passTimingHolders.Count > 0;
        if (_passTimingOn)
            EditorAsync.Track(CallAsync("render.set_pass_timing", new JsonObject { ["enabled"] = true }), "app.pass_timing");
        foreach (var fn in _replacedListeners) fn();
    }

    private async Task EvictFactOnFailureAsync(string method, Task<JsonNode?> task)
    {
        try { await task; }
        catch (Exception)
        {
            // Caller awaiting the returned task observes the failure; evict cached faulted entry.
            if (_facts.TryGetValue(method, out var cur) && ReferenceEquals(cur, task))
                _facts.Remove(method);
        }
    }

    // Only a transient failure is worth resending; any other one would fail the same way on every frame.
    private static bool IsTransient(Exception ex) => ex switch
    {
        IcicleError err => err.Code is IcicleErrorCodes.Disconnected or IcicleErrorCodes.Timeout or IcicleErrorCodes.Busy,
        IOException or TimeoutException or OperationCanceledException => true,
        _ => false,
    };

    // A failed sync leaves the App without that state, so the next equal Sync must send it again.
    private async Task ForgetSentOnFailureAsync<TState>(string key, TState state, Task<JsonNode?> call)
        where TState : struct, IEquatable<TState>
    {
        try { await call; }
        catch (Exception ex)
        {
            if (IsTransient(ex) &&
                _typedSent.TryGetValue(key, out var raw) && raw is TypedSyncSlot<TState> slot && slot.Value.Equals(state))
                _typedSent.Remove(key);
            throw;
        }
    }

    private async Task ForgetSentOnFailureAsync(string key, string text, Task<JsonNode?> call)
    {
        try { await call; }
        catch (Exception ex)
        {
            if (IsTransient(ex) && _sent.TryGetValue(key, out var cur) && ReferenceEquals(cur, text))
                _sent.Remove(key);
            throw;
        }
    }

    private static async Task EvictOnFailureAsync(
        Dictionary<string, (double At, Task<JsonNode?> Answer)> map,
        string key,
        Task<JsonNode?> task)
    {
        try { await task; }
        catch (Exception)
        {
            // Caller awaiting the returned task observes the failure; evict cached faulted entry.
            if (map.TryGetValue(key, out var cur) && ReferenceEquals(cur.Answer, task))
                map.Remove(key);
        }
    }
}
