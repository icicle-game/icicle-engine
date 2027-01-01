using System.Diagnostics.CodeAnalysis;
using System.Numerics;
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
/// <see cref="UndoStack"/>, render-state leases, and replacement lifecycle for one hosted App id.
/// </summary>
public sealed class AppSession
{
    /// <summary>Milliseconds between cached <c>render.view_info</c> reads and frame stats polling.</summary>
    public const double StatsMs = 250.0;

    private readonly AppSessionOptions _options;
    private readonly List<Action> _replacedListeners = [];
    private readonly Dictionary<string, Task<JsonNode?>> _facts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WindowLease> _windowLeases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LayerLease> _layerLeases = new(StringComparer.Ordinal);
    private AppLease? _appLease;
    private readonly Dictionary<string, (double At, Task<JsonNode?> Answer)> _views = new(StringComparer.Ordinal);
    private readonly List<AppPoll> _polls = [];

    private ProtocolClient? _client;
    private readonly HashSet<string> _passTimingHolders = new(StringComparer.Ordinal);
    private bool _passTimingOn;
    private EntityIndexReader _entities;
    private (JsonNode? Of, ComponentIcons Icons) _icons = (null, new());

    public string Id => _options.Id;
    public WorldCache Cache { get; }
    public UndoStack Undo { get; }

    /// <summary>This App's Step Profiles and GPU Frame Profiles, read with one cursor each for all telemetry readers.</summary>
    public ProfileFeed Profiles { get; }
    public EntityIndex? LastIndex => _entities.Last;
    public long? ChangeVersion => EnsureClient().ChangeVersion;

    public AppSession(AppSessionOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        Cache = new WorldCache(CallAsync, options.Changed, HandleReplaced, () => ChangeVersion);
        _entities = CreateReader();
        Undo = new UndoStack(ApplyOpsAsync, options.Selection, options.Files);
        Profiles = new ProfileFeed(this);
    }

    /// <summary>Calls a JSON-RPC method on this App, converting <c>#&lt;n&gt;</c> entity selection refs to numeric ids.</summary>
    public Task<JsonNode?> CallAsync(string method, JsonObject? parameters = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        if (method == "render.set_view_override")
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

    /// <summary>Applies <paramref name="ops"/> to this App's World as one batch and records in <paramref name="group"/> how to undo it.</summary>
    public async Task ApplyAsync(JsonArray ops, IUndoRecorder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (await CallAsync("world.apply", new JsonObject { ["ops"] = ops }) is JsonObject applied && applied["inverse"] is JsonArray inverse)
            group.Record(UndoWrite.FromInverse(inverse));
    }

    /// <summary>
    /// The 3x4 world matrix of <paramref name="entity"/>, or null when it has no Transform: its Transform under the
    /// Transforms of its parents. GlobalTransform has a spawn or a write only after the next Step.
    /// </summary>
    public async Task<float[]?> PlaceAsync(ulong entity)
    {
        var read = await CallAsync("world.get_components", new JsonObject
        {
            ["entity"] = entity,
            ["components"] = JsonUtil.StringArray(["icicle.Transform", "icicle.ChildOf"]),
        });
        if (read?["components"] is not { } components || components["icicle.Transform"] is not { } own) return null;
        float At(string field, int i) => JsonNodeHelpers.TryGetDouble(own[field]![i], out var number) ? (float)number : float.NaN;
        var local = new Transform(
            new Vector3(At("translation", 0), At("translation", 1), At("translation", 2)),
            new Quaternion(At("rotation", 0), At("rotation", 1), At("rotation", 2), At("rotation", 3)),
            new Vector3(At("scale", 0), At("scale", 1), At("scale", 2)));
        return TransformMath.GlobalMatrix(
            local,
            ValueCodec.TryDecodeEntityId(components["icicle.ChildOf"]?["parent"], out var parent) ? await PlaceAsync(parent.Raw) : null);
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

    /// <summary>The icons of its Components. They are read when somebody first asks, and while an App starts again the ones from before stay.</summary>
    public ComponentIcons Icons
    {
        get
        {
            if (OnceAsync("registry.schema") is { IsCompletedSuccessfully: true } read && read.Result is { } schema && !ReferenceEquals(schema, _icons.Of))
                _icons = (schema, new(schema["components"] as JsonObject));
            return _icons.Icons;
        }
    }

    /// <summary>
    /// A poll of this App named <paramref name="name"/>: <paramref name="read"/> runs at most every
    /// <paramref name="interval"/> ms of its owner's ticks, one at a time, and <paramref name="apply"/> takes its answer
    /// unless this App was replaced meanwhile.
    /// </summary>
    public AppPoll Poll<T>(string name, double interval, Func<Task<T>> read, Action<T> apply)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(apply);
        var poll = new AppPoll(name, interval, async () =>
        {
            var answer = await read();
            return () => apply(answer);
        });
        _polls.Add(poll);
        return poll;
    }

    /// <summary>
    /// The lease on <paramref name="window"/>'s render-side state for <paramref name="owner"/>; with <paramref name="add"/>
    /// the lease adds the Window first. Throws when another owner holds that Window.
    /// </summary>
    public WindowLease LeaseWindow(string owner, string window, bool add = false)
    {
        if (!Held(_windowLeases, owner, window, "Window", out var lease))
            _windowLeases.Add(window, lease = new WindowLease(this, owner, window, add));
        else if (lease.Adds != add)
            throw new ArgumentException($"Window \"{window}\" of App \"{Id}\" was leased with add {lease.Adds}.", nameof(add));
        return lease;
    }

    /// <summary>The lease on the Highlight or Debug Draw <paramref name="layer"/> for <paramref name="owner"/>. Throws when another owner holds it.</summary>
    public LayerLease LeaseLayer(string owner, string layer)
    {
        if (!Held(_layerLeases, owner, layer, "Layer", out var lease))
            _layerLeases.Add(layer, lease = new LayerLease(this, owner, layer));
        return lease;
    }

    /// <summary>The lease on this App's Render Hiding for <paramref name="owner"/>. Throws when another owner holds it.</summary>
    public AppLease LeaseApp(string owner)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        _appLease ??= new AppLease(this, owner);
        if (!string.Equals(_appLease.Owner, owner, StringComparison.Ordinal))
            throw new InvalidOperationException($"App \"{Id}\" Render Hiding is held by \"{_appLease.Owner}\", so \"{owner}\" cannot lease it.");
        return _appLease;
    }

    /// <summary>
    /// Keeps per-pass GPU timing on while any <paramref name="owner"/> holds it, sending <c>render.set_pass_timing</c>
    /// when the combined answer differs from the last one this App took. A replaced App took none, so the next call
    /// sends again. A failed send keeps the owner's wish, leaves the last answer as it was, and rethrows.
    /// </summary>
    public async Task HoldPassTimingAsync(string owner, bool on)
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        if (on) _passTimingHolders.Add(owner);
        else _passTimingHolders.Remove(owner);
        var want = _passTimingHolders.Count > 0;
        if (want == _passTimingOn) return;
        _passTimingOn = want;
        try
        {
            await CallAsync("render.set_pass_timing", new JsonObject { ["enabled"] = want });
        }
        catch
        {
            _passTimingOn = !want;
            throw;
        }
    }

    public void OnReplaced(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _replacedListeners.Add(listener);
    }

    /// <summary>Immediately clears undo, cache, facts, and what the leases sent, notifying replacement listeners.</summary>
    public void Forget()
    {
        Undo.Clear();
        Cache.Forget();
        HandleReplaced();
    }

    // A rebuild takes as long as the Game's code needs to compile, and continuing as long as it needs to play again.
    private ProtocolClient EnsureClient() =>
        _client ??= new ProtocolClient(_options.Connect(_options.Id), static method => method is "host.rebuild_app" or "host.set_plugins" or "host.continue_app" ? null : ProtocolClient.DefaultTimeout);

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
        foreach (var lease in _windowLeases.Values) lease.Reset();
        foreach (var lease in _layerLeases.Values) lease.Reset();
        _appLease?.Reset();
        _views.Clear();
        _passTimingOn = false;
        foreach (var poll in _polls) poll.Forget();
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

    /// <summary>
    /// Whether <paramref name="ex"/> is worth sending again: a lost connection, a timeout, a busy App, I/O, or
    /// cancellation. Any other failure would fail the same way on every frame.
    /// </summary>
    internal static bool IsTransient(Exception ex) => ex switch
    {
        IcicleError err => err.Code is IcicleErrorCodes.Disconnected or IcicleErrorCodes.Timeout or IcicleErrorCodes.Busy,
        IOException or TimeoutException or OperationCanceledException => true,
        _ => false,
    };

    private bool Held<TLease>(Dictionary<string, TLease> leases, string owner, string key, string kind, [MaybeNullWhen(false)] out TLease lease)
        where TLease : RenderLease
    {
        ArgumentException.ThrowIfNullOrEmpty(owner);
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (!leases.TryGetValue(key, out lease)) return false;
        if (!string.Equals(lease.Owner, owner, StringComparison.Ordinal))
            throw new InvalidOperationException($"{kind} \"{key}\" of App \"{Id}\" is held by \"{lease.Owner}\", so \"{owner}\" cannot lease it.");
        return true;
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
