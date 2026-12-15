using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Menus;
using Icicle.Editor.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.AnimGraph;

public sealed record AnimGraphOptions(
    AppSession Main,
    IAssetCatalogue Assets,
    EditorFields Fields,
    IMenuController Menus,
    Func<UiSurface?> Surface,
    Action<string, CommandSource> Run,
    Action<EditorToast> Toast,
    Action Rebuild,
    Func<double> Now,
    ILayoutStore? Store = null,
    Func<CommandContext, string, string?, string?, Task<(bool Picked, string? Ref)>>? PickAssetAsync = null,
    Func<Selection<string>>? Selection = null,
    Func<bool>? Playing = null,
    AppSession? Game = null,
    Func<Task>? RelistAssets = null,
    Func<string?>? AssetsDir = null);

/// <summary>
/// Visual Animation Graph panel: edits <c>.animgraph</c> state machines, 1D/2D Blend Trees,
/// multi-layer <c>[[layers]]</c> with Avatar Masks, parameters, and transitions with Play Mode
/// live state inspection and parameter controls.
/// </summary>
public sealed class AnimGraphPanel : IEditorPanel
{
    public const string GraphKind = AnimGraphModel.GraphKind;
    private const string ControllerComponent = "icicle.AnimationController";
    private const string CanvasKey = "animgraph-canvas";
    private const double SidebarWidth = 304.0;
    private const double ConnectPinRadius = 8.0;
    private const double TransitionHitPx = 7.0;
    private const double RuntimePollIntervalMs = 60.0;
    private const int MaxProjectAssets = 8;

    private sealed record LayerRuntimeState(
        string? State,
        string? NextState,
        bool Transitioning,
        double TransitionProgress);

    private sealed record RuntimeSnapshot(
        string? Entity,
        string? Graph,
        bool Ready,
        LayerRuntimeState BaseLayer,
        ImmutableArray<LayerRuntimeState> OverlayLayers,
        ImmutableDictionary<string, double> Parameters)
    {
        public LayerRuntimeState? LayerAt(int layerIndex)
        {
            if (layerIndex == 0) return BaseLayer;
            var oi = layerIndex - 1;
            return oi >= 0 && oi < OverlayLayers.Length ? OverlayLayers[oi] : null;
        }

        public bool ContentEquals(RuntimeSnapshot? other)
        {
            if (other is null) return false;
            if (!string.Equals(Entity, other.Entity, StringComparison.Ordinal) ||
                !string.Equals(Graph, other.Graph, StringComparison.Ordinal) ||
                Ready != other.Ready ||
                BaseLayer != other.BaseLayer ||
                OverlayLayers.Length != other.OverlayLayers.Length ||
                Parameters.Count != other.Parameters.Count)
            {
                return false;
            }
            for (var i = 0; i < OverlayLayers.Length; i++)
            {
                if (OverlayLayers[i] != other.OverlayLayers[i]) return false;
            }
            foreach (var (k, v) in Parameters)
            {
                if (!other.Parameters.TryGetValue(k, out var ov) || Math.Abs(v - ov) > 1e-4)
                    return false;
            }
            return true;
        }
    }

    private abstract record TargetState;
    private sealed record NoTarget : TargetState;
    private sealed record NonControllerTarget(string Entity) : TargetState;
    private sealed record ControllerTarget(JsonNode Entity, string EntityId, string? GraphRef, string? GraphPath) : TargetState;

    private abstract class GestureState;
    private sealed class PanGesture : GestureState;
    private sealed class MoveGesture(
        string layerKey,
        AnimVec2 start,
        Dictionary<string, AnimVec2> starts,
        Dictionary<string, AnimVec2> before) : GestureState
    {
        public string LayerKey { get; } = layerKey;
        public AnimVec2 Start { get; } = start;
        public Dictionary<string, AnimVec2> Starts { get; } = starts;
        public Dictionary<string, AnimVec2> Before { get; } = before;
        public bool Moved { get; set; }
    }
    private sealed class ConnectGesture(string fromState, AnimVec2 at) : GestureState
    {
        public string FromState { get; } = fromState;
        public AnimVec2 At { get; set; } = at;
    }

    private sealed class DelegateUndoAction(Func<Task> undo, Func<Task> redo) : IUndoAction
    {
        public Task UndoAsync(bool force) => undo();
        public Task RedoAsync(bool force) => redo();
    }

    private readonly record struct CommitSideEffects(Action? Applied, Action? Undone, Action? Redone);

    private sealed class GraphFieldTarget<T>(
        string key,
        UndoLabel label,
        UndoStack undo,
        Func<T> start,
        Func<T, AnimationGraphData?> set,
        AssetDocument<AnimationGraphData> document,
        Func<string, T, T, AnimationGraphData, AnimationGraphData, CommitSideEffects>? planCommit = null,
        bool previewDocument = true) : IFieldTarget<T, T, (T From, T Value, AnimationGraphData? Graph)>
    {
        public string Key => key;
        public UndoLabel Label => label;
        public UndoStack Undo => undo;
        public T Start() => start();
        public (T From, T Value, AnimationGraphData? Graph) Next(T from, Func<T, T> apply)
        {
            var value = apply(from);
            return (from, value, set(value));
        }
        public void Preview((T From, T Value, AnimationGraphData? Graph) next, IUndoRecorder group)
        {
            if (previewDocument && next.Graph is { } graph) document.Preview(graph);
        }
        public async Task WriteAsync((T From, T Value, AnimationGraphData? Graph) next, IUndoRecorder group)
        {
            if (next.Graph is not { } graph) return;
            var beforeGraph = document.File;
            if (beforeGraph is null || ReferenceEquals(graph, beforeGraph)) return;

            var assetPath = document.Path;
            var effects = planCommit is not null
                ? planCommit(assetPath, next.From, next.Value, beforeGraph, graph)
                : default;
            var commitOpts = effects.Applied is not null || effects.Undone is not null || effects.Redone is not null
                ? new CommitOptions(Applied: effects.Applied, Undone: effects.Undone, Redone: effects.Redone)
                : null;
            await document.CommitAsync(graph, group, commitOpts);
        }
        public Task RevertAsync() => previewDocument ? document.RevertAsync() : Task.CompletedTask;
    }

    private static readonly JsonObject OpenArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject> { ["path"] = JsonSchemaValidator.StringSchema() },
        required: ["path"]);

    private static readonly JsonObject NewArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject> { ["path"] = JsonSchemaValidator.StringSchema() },
        required: ["path"]);

    private static readonly JsonObject AddStateArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["name"] = JsonSchemaValidator.StringSchema(),
            ["kind"] = JsonSchemaValidator.EnumSchema("clip", "1d", "2d"),
            ["clip"] = JsonSchemaValidator.StringSchema(),
            ["layer"] = JsonSchemaValidator.IntegerSchema(min: 0),
        });

    private static readonly JsonObject AddTransitionArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["from"] = JsonSchemaValidator.StringSchema(),
            ["to"] = JsonSchemaValidator.StringSchema(),
            ["duration"] = new JsonObject { ["type"] = "number", ["minimum"] = 0.0 },
            ["exitTime"] = new JsonObject { ["type"] = "number", ["minimum"] = 0.0, ["maximum"] = 1.0 },
            ["layer"] = JsonSchemaValidator.IntegerSchema(min: 0),
        },
        required: ["from", "to"]);

    private static readonly JsonObject DeleteArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["states"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema()),
            ["transition"] = JsonSchemaValidator.IntegerSchema(min: 0),
            ["layer"] = JsonSchemaValidator.IntegerSchema(min: 0),
        });

    private static readonly JsonObject MoveNodeArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["state"] = JsonSchemaValidator.StringSchema(),
            ["x"] = JsonSchemaValidator.NumberSchema(),
            ["y"] = JsonSchemaValidator.NumberSchema(),
            ["layer"] = JsonSchemaValidator.IntegerSchema(min: 0),
        },
        required: ["state", "x", "y"]);

    private static readonly JsonObject SetDefaultArgsSchema = JsonSchemaValidator.ObjectSchema(
        new Dictionary<string, JsonObject>
        {
            ["state"] = JsonSchemaValidator.StringSchema(),
            ["layer"] = JsonSchemaValidator.IntegerSchema(min: 0),
        });

    private readonly AnimGraphOptions _options;
    private readonly AssetDocuments<AnimationGraphData> _documents;
    private readonly FieldGestures _gestures;
    private readonly Dictionary<string, AnimView> _views = new(StringComparer.Ordinal);
    private AnimGraphStoreData _store = new(new Dictionary<string, Dictionary<string, Dictionary<string, AnimVec2>>>(StringComparer.Ordinal), []);

    private AssetDocument<AnimationGraphData>? _open;
    private string? _openRef;
    private bool _autoLinked;
    private int _activeLayer;
    private Selection<string> _selection = Selection<string>.Empty;
    private int _selectedTransition = -1;
    private TargetState _target = new NoTarget();
    private string _followed = string.Empty;
    private int _resolving;
    private int _storeGeneration;
    private GestureState? _gesture;
    private DesignTokens? _tokens;
    private EditorCommandRegistry? _registry;
    private string _drawnFor = SizeOf(null);
    private bool _playing;
    private RuntimeSnapshot? _runtime;
    private bool _pollingRuntime;
    private double _lastPollMs = double.NegativeInfinity;
    private int _version;

    public AnimGraphPanel(AnimGraphOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _playing = options.Playing?.Invoke() ?? false;
        _gestures = new FieldGestures(
            options.Now,
            () => _tokens?.Motion.Delay.KeyBurst ?? KeyBurstTracker.DefaultWindowMs);

        _documents = new AssetDocuments<AnimationGraphData>(new AssetDocumentsOptions<AnimationGraphData>(
            Main: options.Main,
            Kind: GraphKind,
            Extension: AssetSuffixes.AnimGraph,
            Decode: static (info, json) =>
            {
                var state = JsonNodeHelpers.TryGetString(info["state"], out var st) ? st : "ready";
                if (!string.Equals(state, "ready", StringComparison.Ordinal))
                {
                    var err = JsonNodeHelpers.TryGetString(info["error"], out var e) ? e : $"Asset state is \"{state}\".";
                    throw new InvalidOperationException(err);
                }
                if (info["details"] is JsonObject details && details.Count > 0)
                    return Task.FromResult(AnimGraphModel.FromJson(details));
                if (json is { Count: > 0 })
                    return Task.FromResult(AnimGraphModel.FromJson(json));
                throw new InvalidOperationException($"Asset \"{info["ref"]}\" returned no Animation Graph data.");
            },
            NameOf: options.Assets.NameOf,
            Encode: AnimGraphModel.ToJson,
            Toast: options.Toast,
            Rebuild: Bump));

        options.Assets.OnChanged(() =>
        {
            _followed = string.Empty;
            var save = false;
            if (_open is not null)
            {
                _documents.Changed([Paths.FileOf(_open.Path)]);
                var path = _openRef is null ? null : _options.Assets.PathOf(_openRef);
                if (path is not null)
                {
                    if (!string.Equals(path, _open.Path, StringComparison.Ordinal) &&
                        _options.Assets.AssetOf(path) is not null)
                    {
                        var oldPath = _open.Path;
                        if (_views.TryGetValue(oldPath, out var existingView))
                            _views[path] = existingView;
                        AnimGraphModel.RenameAssetPlaces(_store, oldPath, path);
                        save = true;
                        _open = _documents.At(path);
                    }
                    _openRef = _options.Assets.RefOf(GraphKind, path) ?? $"{GraphKind}:{path}";
                }
            }
            if (PruneRecent()) save = true;
            if (save) SavePlaces();
            Bump();
        });
    }

    /// <inheritdoc />
    public int Version
    {
        get
        {
            var isPlaying = _options.Playing?.Invoke() ?? false;
            if (isPlaying != _playing)
            {
                _playing = isPlaying;
                if (!isPlaying)
                    _runtime = null;
                _lastPollMs = double.NegativeInfinity;
                _version++;
            }
            var c = CanvasBox();
            if (!string.Equals(SizeOf(c), _drawnFor, StringComparison.Ordinal))
                _version++;
            return _version;
        }
    }

    public Selection<string> Selection => _selection;
    public int SelectedTransition => _selectedTransition;
    public int ActiveLayer => _activeLayer;

    /// <summary>Marks the panel's build boundary dirty when owned <see cref="EditorFields"/> updates inline text.</summary>
    public void Invalidate() => _version++;

    /// <summary>Cancels any active canvas pointer drag or sidebar field gesture cleanly.</summary>
    public Task CancelGesturesAsync()
    {
        if (_gesture is MoveGesture mg && _open is not null)
        {
            var map = LayerPlacesOf(_open.Path, mg.LayerKey);
            foreach (var (id, p) in mg.Starts) map[id] = p;
        }
        if (_gesture is not null)
        {
            _gesture = null;
            Bump();
        }
        return _gestures.CancelAsync();
    }

    private void Bump()
    {
        _version++;
        _options.Rebuild();
    }

    /// <summary>Notifies the panel that components changed in <c>main</c> (null triggers full reread).</summary>
    public void Changed(IReadOnlySet<string>? components)
    {
        if (components is null || components.Contains(ControllerComponent))
            _followed = string.Empty;
    }

    /// <summary>Resets open state and loads persisted per-layer node positions for the newly opened project.</summary>
    public async Task OpenedAsync()
    {
        EditorAsync.Track(_gestures.CancelAsync(), "animgraph.cancel_gestures");
        var storeGen = ++_storeGeneration;
        _resolving++;
        _followed = string.Empty;
        _target = new NoTarget();
        _open = null;
        _openRef = null;
        _autoLinked = false;
        _activeLayer = 0;
        _views.Clear();
        _store = new AnimGraphStoreData(new Dictionary<string, Dictionary<string, Dictionary<string, AnimVec2>>>(StringComparer.Ordinal), []);
        _selection = Selection<string>.Empty;
        _selectedTransition = -1;
        _gesture = null;
        _runtime = null;
        _lastPollMs = double.NegativeInfinity;

        string? text = null;
        if (_options.Store is not null)
        {
            try { text = await _options.Store.ReadAsync(); }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpectedParseOrIo("animgraph.load_places", ex);
                text = null;
            }
        }
        if (storeGen != _storeGeneration) return;
        _store = AnimGraphModel.ParseStore(text);
        Bump();
    }

    public void Frame()
    {
        _open?.Frame();

        var active = _options.Selection?.Invoke().Active;
        var playing = _options.Playing?.Invoke() ?? false;
        if (playing != _playing)
        {
            _playing = playing;
            if (!playing)
                _runtime = null;
            _lastPollMs = double.NegativeInfinity;
            Bump();
        }

        var key = $"{(playing ? "1" : "0")}:{active ?? string.Empty}";
        if (!string.Equals(key, _followed, StringComparison.Ordinal))
        {
            _followed = key;
            EditorAsync.Track(FollowAsync(active), "animgraph.follow");
        }

        if (_playing && _target is ControllerTarget ct && !_pollingRuntime)
        {
            var now = _options.Now();
            if (_runtime is null || now - _lastPollMs >= RuntimePollIntervalMs)
            {
                _lastPollMs = now;
                EditorAsync.Track(PollRuntimeAsync(ct), "animgraph.poll_runtime");
            }
        }
    }

    public EditorAnimGraphState State() =>
        new(_open?.Path, _activeLayer, [.. _selection.Ids], _selectedTransition);

    public AnimVec2 GetNodePosition(string stateName)
    {
        if (_open?.Doc is not { } graph)
            return AnimGraphModel.AutoPosition(0);
        return PositionOf(graph, _activeLayer, stateName);
    }

    // ---- Target & Play Mode polling ----

    private AppSession ActiveSession() =>
        _playing && _options.Game is not null ? _options.Game : _options.Main;

    private async Task<TargetState> ReadTargetAsync(string id)
    {
        var app = (_options.Playing?.Invoke() ?? false) &&
            _options.Game is not null &&
            SelectionIds.TryParseEntityNumber(id, out _)
            ? _options.Game
            : _options.Main;

        JsonObject? res;
        try
        {
            res = await app.CallAsync("world.get_components", new JsonObject
            {
                ["entity"] = JsonValue.Create(id),
                ["components"] = JsonUtil.StringArray([ControllerComponent]),
            }) as JsonObject;
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("animgraph.read_target", ex);
            return new NonControllerTarget(id);
        }

        var comps = res?["components"] as JsonObject;
        if (comps is null || comps[ControllerComponent] is not JsonObject ctrl)
            return new NonControllerTarget(id);

        var entityRef = res?["sceneId"] is JsonValue sv && JsonNodeHelpers.TryGetString(sv, out _)
            ? sv.DeepClone()
            : res?["entity"]?.DeepClone() ?? JsonValue.Create(id)!;

        var graphRef = JsonNodeHelpers.TryGetString(ctrl["graph"], out var g) && g.Length > 0 ? g : null;
        string? graphPath = null;
        if (graphRef is not null)
        {
            var resolved = _options.Assets.PathOf(graphRef);
            if (resolved is not null && resolved.EndsWith(AssetSuffixes.AnimGraph, StringComparison.OrdinalIgnoreCase))
                graphPath = resolved;
        }
        return new ControllerTarget(entityRef, id, graphRef, graphPath);
    }

    private async Task FollowAsync(string? active)
    {
        var token = ++_resolving;
        var next = active is null ? new NoTarget() : await ReadTargetAsync(active);
        if (token != _resolving) return;

        var changed = !SameTarget(_target, next);
        _target = next;
        if (next is not ControllerTarget)
            _runtime = null;
        else
            _lastPollMs = double.NegativeInfinity;

        if (next is ControllerTarget { GraphPath: { } graphPath } && (_open is null || _autoLinked))
        {
            if (_open is null || !string.Equals(_open.Path, graphPath, StringComparison.Ordinal))
            {
                LoadCore(graphPath, autoLinked: true);
                return;
            }
        }

        if (changed) Bump();
    }

    private static bool SameTarget(TargetState a, TargetState b) => (a, b) switch
    {
        (NoTarget, NoTarget) => true,
        (NonControllerTarget na, NonControllerTarget nb) => string.Equals(na.Entity, nb.Entity, StringComparison.Ordinal),
        (ControllerTarget ca, ControllerTarget cb) =>
            string.Equals(ca.EntityId, cb.EntityId, StringComparison.Ordinal) &&
            string.Equals(ca.GraphRef, cb.GraphRef, StringComparison.Ordinal) &&
            string.Equals(ca.GraphPath, cb.GraphPath, StringComparison.Ordinal),
        _ => false,
    };

    private async Task PollRuntimeAsync(ControllerTarget target)
    {
        if (_pollingRuntime) return;
        var gen = _resolving;
        _pollingRuntime = true;
        try
        {
            var res = await ActiveSession().CallAsync(
                "animation.controller_state",
                new JsonObject { ["entity"] = target.Entity.DeepClone() }) as JsonObject;
            if (gen != _resolving || !_playing || !SameTarget(_target, target)) return;
            var next = ParseRuntimeSnapshot(res);
            if ((next is null && _runtime is not null) || (next is not null && !next.ContentEquals(_runtime)))
            {
                _runtime = next;
                Bump();
            }
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("animgraph.poll_runtime", ex);
        }
        finally
        {
            _pollingRuntime = false;
        }
    }

    private static RuntimeSnapshot? ParseRuntimeSnapshot(JsonObject? obj)
    {
        if (obj is null) return null;
        string? entity = null;
        if (JsonNodeHelpers.TryGetString(obj["entity"], out var e))
            entity = e;
        else if (JsonNodeHelpers.TryGetInt64(obj["entity"], out var eInt))
            entity = eInt.ToString(CultureInfo.InvariantCulture);
        else if (obj["entity"] is JsonValue ev && ev.TryGetValue<ulong>(out var eUlong))
            entity = eUlong.ToString(CultureInfo.InvariantCulture);
        var graph = JsonNodeHelpers.TryGetString(obj["graph"], out var g) ? g : null;
        var ready = JsonNodeHelpers.TryGetBool(obj["ready"], out var r) && r;
        var baseLayer = ParseLayerRuntime(obj);

        var overlays = ImmutableArray.CreateBuilder<LayerRuntimeState>();
        if (obj["layers"] is JsonArray lArr)
        {
            foreach (var item in lArr)
            {
                if (item is JsonObject lo)
                    overlays.Add(ParseLayerRuntime(lo));
            }
        }

        var paramBuilder = ImmutableDictionary.CreateBuilder<string, double>(StringComparer.Ordinal);
        if (obj["parameters"] is JsonObject po)
        {
            foreach (var (k, v) in po)
            {
                if (JsonNodeHelpers.TryGetDouble(v, out var d))
                    paramBuilder[k] = d;
                else if (JsonNodeHelpers.TryGetBool(v, out var b))
                    paramBuilder[k] = b ? 1.0 : 0.0;
            }
        }

        return new RuntimeSnapshot(entity, graph, ready, baseLayer, overlays.ToImmutable(), paramBuilder.ToImmutable());
    }

    private static LayerRuntimeState ParseLayerRuntime(JsonObject obj)
    {
        var state = JsonNodeHelpers.TryGetString(obj["state"], out var s) && s.Length > 0 ? s : null;
        var nextState = JsonNodeHelpers.TryGetString(obj["nextState"], out var ns) && ns.Length > 0 ? ns : null;
        var transitioning = JsonNodeHelpers.TryGetBool(obj["transitioning"], out var tr) && tr;
        var progress = JsonNodeHelpers.TryGetDouble(obj["transitionProgress"], out var p) ? Math.Clamp(p, 0.0, 1.0) : 0.0;
        return new LayerRuntimeState(state, nextState, transitioning, progress);
    }

    private async Task SetRuntimeParameterAsync(string paramName, JsonNode value)
    {
        if (!_playing || _target is not ControllerTarget ct) return;
        var gen = _resolving;
        try
        {
            await ActiveSession().CallAsync("animation.controller_set_param", new JsonObject
            {
                ["entity"] = ct.Entity.DeepClone(),
                ["name"] = paramName,
                ["value"] = value.DeepClone(),
            });
            if (gen != _resolving || !_playing || !SameTarget(_target, ct)) return;
            _lastPollMs = double.NegativeInfinity;
            if (!_pollingRuntime)
                await PollRuntimeAsync(ct);
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("animgraph.set_runtime_param", ex);
        }
    }

    // ---- Layout & Document helpers ----

    private LaidOutUiNode? CanvasBox() => _options.Surface()?.Tree.FindKey(CanvasKey);

    private static string SizeOf(LaidOutUiNode? c) =>
        c is null ? "0x0" : string.Create(CultureInfo.InvariantCulture, $"{c.Width}x{c.Height}");

    private AnimVec2 LocalPoint(double x, double y)
    {
        var c = CanvasBox();
        return c is null ? new AnimVec2(x, y) : new AnimVec2(x - c.X, y - c.Y);
    }

    private Dictionary<string, AnimVec2> LayerPlacesOf(string assetPath, string layerKey)
    {
        if (!_store.Places.TryGetValue(assetPath, out var layers))
        {
            layers = new Dictionary<string, Dictionary<string, AnimVec2>>(StringComparer.Ordinal);
            _store.Places[assetPath] = layers;
        }
        if (!layers.TryGetValue(layerKey, out var states))
        {
            states = new Dictionary<string, AnimVec2>(StringComparer.Ordinal);
            layers[layerKey] = states;
        }
        return states;
    }

    private AnimVec2 PositionOf(AnimationGraphData graph, int layerIndex, string nodeId)
    {
        var layerKey = AnimGraphModel.LayerKey(graph, layerIndex);
        if (_open is not null &&
            _store.Places.TryGetValue(_open.Path, out var layers) &&
            layers.TryGetValue(layerKey, out var states) &&
            states.TryGetValue(nodeId, out var stored))
        {
            return stored;
        }
        if (string.Equals(nodeId, AnimGraphModel.AnyStateId, StringComparison.Ordinal))
            return AnimGraphModel.AnyStateAutoPosition();
        var list = AnimGraphModel.StatesOf(graph, layerIndex);
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Name, nodeId, StringComparison.Ordinal))
                return AnimGraphModel.AutoPosition(i);
        }
        return AnimGraphModel.AutoPosition(list.Count);
    }

    private string ViewKey(AnimationGraphData graph, int layerIndex) =>
        $"{_open?.Path ?? string.Empty}::{AnimGraphModel.LayerKey(graph, layerIndex)}";

    private AnimView ViewOf(AnimationGraphData graph, int layerIndex, double width, double height, bool cacheView)
    {
        var key = ViewKey(graph, layerIndex);
        if (_views.TryGetValue(key, out var v)) return v;
        var states = AnimGraphModel.StatesOf(graph, layerIndex);
        var hasAny = AnimGraphModel.HasAnyStateTransitions(AnimGraphModel.TransitionsOf(graph, layerIndex));
        var framed = AnimGraphModel.Framed(states, hasAny, id => PositionOf(graph, layerIndex, id), width, height);
        if (cacheView) _views[key] = framed;
        return framed;
    }

    private void SetView(AnimationGraphData graph, int layerIndex, AnimView view)
    {
        _views[ViewKey(graph, layerIndex)] = view;
        Bump();
    }

    private void SavePlaces()
    {
        if (_options.Store is null) return;
        EditorAsync.Track(_options.Store.WriteAsync(AnimGraphModel.EmitStore(_store)), "animgraph.save_places");
    }

    private void RecordRecent(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _store.Recent.RemoveAll(p => string.Equals(p, path, StringComparison.Ordinal));
        _store.Recent.Insert(0, path);
        if (_store.Recent.Count > AnimGraphModel.MaxRecent)
            _store.Recent.RemoveRange(AnimGraphModel.MaxRecent, _store.Recent.Count - AnimGraphModel.MaxRecent);
        SavePlaces();
    }

    private bool PruneRecent()
    {
        if (_store.Recent.Count == 0) return false;
        var existing = new HashSet<string>(ProjectGraphPaths(), StringComparer.Ordinal);
        var before = _store.Recent.Count;
        _store.Recent.RemoveAll(p => !existing.Contains(p) || _options.Assets.AssetOf(p) is null);
        return _store.Recent.Count != before;
    }

    private List<string> ProjectGraphPaths()
    {
        var items = _options.Assets.Items(GraphKind);
        var result = new List<string>(items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (JsonNodeHelpers.TryGetString(item.Value["path"], out var p) && p.Length > 0 && seen.Add(p))
                result.Add(p);
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private string DefaultProjectClipRef()
    {
        foreach (var item in _options.Assets.Items(AnimGraphModel.ClipKind))
        {
            if (JsonNodeHelpers.TryGetString(item.Value["ref"], out var r) && !string.IsNullOrWhiteSpace(r))
                return r;
            if (JsonNodeHelpers.TryGetString(item.Value["path"], out var p) && !string.IsNullOrWhiteSpace(p))
                return _options.Assets.RefOf(AnimGraphModel.ClipKind, p) ?? $"{AnimGraphModel.ClipKind}:{p}";
        }
        return AnimGraphModel.DefaultClipRef;
    }

    private void LoadCore(string path, bool autoLinked)
    {
        EditorAsync.Track(_gestures.CancelAsync(), "animgraph.cancel_gestures");
        _open = _documents.At(path);
        _openRef = _options.Assets.RefOf(GraphKind, path) ?? $"{GraphKind}:{path}";
        _autoLinked = autoLinked;
        _activeLayer = 0;
        _selection = Selection<string>.Empty;
        _selectedTransition = -1;
        _gesture = null;
        RecordRecent(path);
        _open.Frame();
        Bump();
    }

    private void OpenAsset(string path)
    {
        LoadCore(path, autoLinked: false);
        _options.Run($"panel.focus.{PanelIds.AnimGraph}", CommandSource.Button);
    }

    private void FrameAll()
    {
        if (_open?.Doc is not { } graph) return;
        var c = CanvasBox();
        var w = c is { Width: > 0 } ? c.Width : 640.0;
        var h = c is { Height: > 0 } ? c.Height : 360.0;
        var layer = AnimGraphModel.ClampLayer(graph, _activeLayer);
        var states = AnimGraphModel.StatesOf(graph, layer);
        var hasAny = AnimGraphModel.HasAnyStateTransitions(AnimGraphModel.TransitionsOf(graph, layer));
        SetView(graph, layer, AnimGraphModel.Framed(states, hasAny, id => PositionOf(graph, layer, id), w, h));
    }

    private void ClampUiSelection(AnimationGraphData graph)
    {
        _activeLayer = AnimGraphModel.ClampLayer(graph, _activeLayer);
        var states = AnimGraphModel.StatesOf(graph, _activeLayer);
        var stateNames = new HashSet<string>(states.Count, StringComparer.Ordinal);
        foreach (var s in states) stateNames.Add(s.Name);
        var transitions = AnimGraphModel.TransitionsOf(graph, _activeLayer);
        if (AnimGraphModel.HasAnyStateTransitions(transitions))
            stateNames.Add(AnimGraphModel.AnyStateId);

        if (_selection.Count > 0)
        {
            var kept = new List<string>(_selection.Count);
            foreach (var id in _selection.Ids)
            {
                if (stateNames.Contains(id)) kept.Add(id);
            }
            if (kept.Count != _selection.Count)
                _selection = kept.Count == 0 ? Selection<string>.Empty : SelectionOps.Of(kept, kept[^1], StringComparer.Ordinal);
        }

        if (_selectedTransition >= transitions.Count)
            _selectedTransition = -1;
    }

    private async Task CommitGraphEditAsync(
        AnimationGraphData next,
        UndoLabel label,
        Action? afterApply = null,
        Action? onUndo = null,
        Action? onRedo = null)
    {
        if (_open is not { HasFile: true } doc) return;
        var assetPath = doc.Path;
        var beforeGraph = doc.File;
        await _options.Main.Undo.GroupAsync(label, async group =>
        {
            await doc.CommitAsync(next, group, new CommitOptions(
                Applied: () =>
                {
                    if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                    {
                        afterApply?.Invoke();
                        ClampUiSelection(doc.File ?? next);
                    }
                    Bump();
                },
                Undone: () =>
                {
                    if (!string.Equals(_open?.Path, assetPath, StringComparison.Ordinal)) return;
                    onUndo?.Invoke();
                    if (beforeGraph is not null) ClampUiSelection(beforeGraph);
                },
                Redone: () =>
                {
                    if (!string.Equals(_open?.Path, assetPath, StringComparison.Ordinal)) return;
                    onRedo?.Invoke();
                    ClampUiSelection(next);
                }));
        });
    }

    private void ShowLayerPlaces(string assetPath, string layerKey, Dictionary<string, AnimVec2> places)
    {
        var target = LayerPlacesOf(assetPath, layerKey);
        target.Clear();
        foreach (var (k, v) in places) target[k] = v;
        SavePlaces();
        Bump();
    }

    private void CommitPlaces(
        string assetPath,
        string layerKey,
        Dictionary<string, AnimVec2> before,
        Dictionary<string, AnimVec2> after,
        IUndoRecorder? recorder = null)
    {
        var snapBefore = new Dictionary<string, AnimVec2>(before, StringComparer.Ordinal);
        var snapAfter = new Dictionary<string, AnimVec2>(after, StringComparer.Ordinal);
        ShowLayerPlaces(assetPath, layerKey, snapAfter);
        var write = UndoWrite.FromAction(new DelegateUndoAction(
            () => { ShowLayerPlaces(assetPath, layerKey, snapBefore); return Task.CompletedTask; },
            () => { ShowLayerPlaces(assetPath, layerKey, snapAfter); return Task.CompletedTask; }));
        if (recorder is not null)
        {
            recorder.Record(write);
        }
        else
        {
            EditorAsync.Track(_options.Main.Undo.GroupAsync(
                static m => m.Get(I18nKeys.AnimGraphMoveNode),
                g =>
                {
                    g.Record(write);
                    return Task.CompletedTask;
                }), "animgraph.undo_move");
        }
    }

    private Task EditFieldAsync<T>(
        string key,
        Func<T> start,
        Func<T, AnimationGraphData?> set,
        UndoLabel label,
        FieldEdit<T> edit,
        Func<string, T, T, AnimationGraphData, AnimationGraphData, CommitSideEffects>? planCommit = null,
        bool previewDocument = true)
    {
        if (_open is not { HasFile: true } doc) return Task.CompletedTask;
        var target = new GraphFieldTarget<T>(key, label, _options.Main.Undo, start, set, doc, planCommit, previewDocument);
        return _gestures.EditAsync(target, edit);
    }

    internal Task EditStateNameAsync(int layer, string layerKey, string stateName, FieldEdit<string> edit) =>
        EditFieldAsync(
            $"ag/state/{layer}/{stateName}/name",
            () => stateName,
            nextName => UpdateStateIfPresent(layer, stateName, s => s with { Name = nextName }),
            m => m.Get(I18nKeys.AnimGraphStateName),
            edit,
            planCommit: (assetPath, fromName, _, beforeGraph, afterGraph) =>
            {
                var beforeStates = AnimGraphModel.StatesOf(beforeGraph, layer);
                var idx = -1;
                for (var i = 0; i < beforeStates.Count; i++)
                {
                    if (string.Equals(beforeStates[i].Name, fromName, StringComparison.Ordinal))
                    {
                        idx = i;
                        break;
                    }
                }
                var afterStates = AnimGraphModel.StatesOf(afterGraph, layer);
                var actual = idx >= 0 && idx < afterStates.Count ? afterStates[idx].Name : null;
                if (actual is null || string.Equals(actual, fromName, StringComparison.Ordinal))
                    return default;

                return new CommitSideEffects(
                    Applied: () =>
                    {
                        AnimGraphModel.RenameStatePlace(_store, assetPath, layerKey, fromName, actual);
                        SavePlaces();
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                            _selection = SelectionOps.Of([actual], actual, StringComparer.Ordinal);
                        Bump();
                    },
                    Undone: () =>
                    {
                        AnimGraphModel.RenameStatePlace(_store, assetPath, layerKey, actual, fromName);
                        SavePlaces();
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                            _selection = SelectionOps.Of([fromName], fromName, StringComparer.Ordinal);
                    },
                    Redone: () =>
                    {
                        AnimGraphModel.RenameStatePlace(_store, assetPath, layerKey, fromName, actual);
                        SavePlaces();
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                            _selection = SelectionOps.Of([actual], actual, StringComparer.Ordinal);
                    });
            },
            previewDocument: false);

    // ---- Rendering ----

    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        _tokens = ctx.Tokens;
        var t = ctx.Tokens;
        var msg = ctx.Messages;

        var c = CanvasBox();
        _drawnFor = SizeOf(c);

        if (_open is null)
            return BuildEmpty(ctx);

        if (_open.Error is { } err && !_open.HasDoc)
        {
            return new UiNode
            {
                Key = "animgraph-error",
                Style = new UiStyle
                {
                    FlexGrow = 1.0,
                    FlexDirection = FlexDirection.Column,
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.Center,
                    Gap = 8.0,
                    Padding = Edges.All(16.0),
                    Background = t.Color.Surface.Panel,
                },
                Children =
                [
                    new UiNode
                    {
                        Key = "err-text",
                        Style = new UiStyle { Color = t.Color.Status.Danger },
                        Text = new UiText(err, EditorControls.TextStyleOf(t.Type.Body), Verbatim: true),
                    },
                    SmallButton(t, "open-other", msg.Get(I18nKeys.AnimGraphOpen), () => _options.Run("animgraph.open", CommandSource.Button)),
                ],
            };
        }

        if (_open.Doc is not { } graph)
        {
            return new UiNode
            {
                Key = "animgraph-loading",
                Style = new UiStyle
                {
                    FlexGrow = 1.0,
                    Background = t.Color.Surface.Input,
                },
            };
        }

        ClampUiSelection(graph);
        var layer = _activeLayer;
        var hasMeasuredCanvas = c is { Width: > 0, Height: > 0 };
        var width = hasMeasuredCanvas ? c!.Width : 640.0;
        var height = hasMeasuredCanvas ? c!.Height : 360.0;

        var canvasColumn = new UiNode
        {
            Key = "animgraph-left",
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                FlexBasis = 0.0,
                MinWidth = 0.0,
                MinHeight = 0.0,
                FlexDirection = FlexDirection.Column,
            },
            Children =
            [
                BuildLayerTabBar(ctx, graph, layer),
                BuildCanvas(ctx, graph, layer, width, height, cacheView: hasMeasuredCanvas),
            ],
        };

        return new UiNode
        {
            Key = "animgraph-root",
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                FlexBasis = 0.0,
                MinWidth = 0.0,
                MinHeight = 0.0,
                FlexDirection = FlexDirection.Row,
                Background = t.Color.Surface.Panel,
            },
            Children =
            [
                canvasColumn,
                BuildSidebar(ctx, graph, layer),
            ],
        };
    }

    private UiNode BuildEmpty(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var items = new List<UiNode>
        {
            new UiNode
            {
                Key = "empty-title",
                Style = new UiStyle { Color = t.Color.Text.Primary },
                Text = new UiText(msg.Get(I18nKeys.AnimGraphEmpty), EditorControls.TextStyleOf(t.Type.Heading)),
            },
            new UiNode
            {
                Key = "empty-hint",
                Style = new UiStyle { Color = t.Color.Text.Secondary },
                Text = new UiText(msg.Get(I18nKeys.AnimGraphEmptyHint), EditorControls.TextStyleOf(t.Type.Body)),
            },
            new UiNode
            {
                Key = "empty-actions",
                Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = 8.0 },
                Children =
                [
                    SmallButton(t, "empty-new", msg.Get(I18nKeys.AnimGraphNew), () => _options.Run("animgraph.new", CommandSource.Button), IconName.Add),
                    SmallButton(t, "empty-open", msg.Get(I18nKeys.AnimGraphOpen), () => _options.Run("animgraph.open", CommandSource.Button), IconName.FolderOpen),
                ],
            },
        };

        var recent = _store.Recent.Where(p => _options.Assets.AssetOf(p) is not null).ToList();
        if (recent.Count > 0)
        {
            items.Add(SectionLabel(t, "recent-hdr", msg.Get(I18nKeys.AnimGraphRecent)));
            foreach (var p in recent)
            {
                var path = p;
                items.Add(SmallButton(t, $"recent:{path}", _options.Assets.NameOf(path), () => OpenAsset(path), IconName.Animation, verbatim: true));
            }
        }
        else
        {
            var all = ProjectGraphPaths();
            if (all.Count > 0)
            {
                items.Add(SectionLabel(t, "project-hdr", msg.Get(I18nKeys.AnimGraphInProject)));
                for (var i = 0; i < Math.Min(MaxProjectAssets, all.Count); i++)
                {
                    var path = all[i];
                    items.Add(SmallButton(t, $"proj:{path}", _options.Assets.NameOf(path), () => OpenAsset(path), IconName.Animation, verbatim: true));
                }
            }
        }

        return new UiNode
        {
            Key = "animgraph-empty",
            Style = new UiStyle
            {
                FlexGrow = 1.0,
                FlexDirection = FlexDirection.Column,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Gap = 8.0,
                Padding = Edges.All(16.0),
                Background = t.Color.Surface.Panel,
            },
            Children = items,
        };
    }

    private UiNode BuildLayerTabBar(BuildContext ctx, AnimationGraphData graph, int activeLayer)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var tabs = new List<UiNode>(graph.Layers.Count + 4);

        tabs.Add(BuildLayerTab(t, 0, msg.Get(I18nKeys.AnimGraphBaseLayer), verbatim: false, active: activeLayer == 0));
        for (var i = 0; i < graph.Layers.Count; i++)
        {
            var idx = i + 1;
            var layerData = graph.Layers[i];
            var modeTag = layerData.BlendMode == AnimationLayerBlendMode.Additive ? "+" : "";
            var label = string.Create(CultureInfo.InvariantCulture, $"{layerData.Name} {modeTag}{Math.Round(layerData.Weight * 100f)}%");
            tabs.Add(BuildLayerTab(t, idx, label, verbatim: true, active: activeLayer == idx));
        }

        var canAddLayer = graph.Layers.Count < AnimationGraphCodec.MaxOverlayLayers;
        tabs.Add(new UiNode
        {
            Key = "animgraph-add-layer",
            Role = UiRole.Button,
            Name = msg.Get(I18nKeys.AnimGraphAddLayer),
            States = new UiStates { Disabled = !canAddLayer },
            Tooltip = new UiTooltip(msg.Get(I18nKeys.AnimGraphAddLayer)),
            Style = new UiStyle
            {
                Height = 22.0,
                Padding = Edges.Symmetric(2.0, 6.0),
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Radius = t.Radius.Sm,
                Background = t.Color.Surface.Raised,
                Color = canAddLayer ? t.Color.Text.Primary : t.Color.Text.Disabled,
            },
            Children = [EditorControls.IconNode("add-layer-icon", IconName.Add, 12, new UiStyle { Color = canAddLayer ? t.Color.Text.Primary : t.Color.Text.Disabled })],
            OnClick = canAddLayer
                ? _ => EditorAsync.Track(AddLayerAsync(), "animgraph.add_layer")
                : null,
        });

        if (activeLayer > 0)
        {
            var removeIdx = activeLayer;
            tabs.Add(new UiNode
            {
                Key = "animgraph-remove-layer",
                Role = UiRole.Button,
                Name = msg.Get(I18nKeys.AnimGraphRemoveLayer),
                Tooltip = new UiTooltip(msg.Get(I18nKeys.AnimGraphRemoveLayer)),
                Style = new UiStyle
                {
                    Height = 22.0,
                    Padding = Edges.Symmetric(2.0, 6.0),
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.Center,
                    Radius = t.Radius.Sm,
                    Background = t.Color.Surface.Raised,
                    Color = t.Color.Status.Danger,
                },
                Children = [EditorControls.IconNode("rm-layer-icon", IconName.Remove, 12, new UiStyle { Color = t.Color.Status.Danger })],
                OnClick = _ => EditorAsync.Track(RemoveLayerAsync(removeIdx), "animgraph.remove_layer"),
            });
        }

        if (_playing)
        {
            tabs.Add(new UiNode
            {
                Key = "animgraph-live-badge",
                Style = new UiStyle
                {
                    Margin = new Edges(0.0, 0.0, 0.0, 8.0),
                    Padding = Edges.Symmetric(2.0, 6.0),
                    Radius = t.Radius.Sm,
                    Background = t.Color.Accent.Muted,
                    Color = t.Color.Accent.Base,
                },
                Text = new UiText(msg.Get(I18nKeys.AnimGraphLivePlay), EditorControls.TextStyleOf(t.Type.Caption)),
            });
        }

        return new UiNode
        {
            Key = "animgraph-layers",
            Style = new UiStyle
            {
                Height = 30.0,
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                Gap = 4.0,
                Padding = Edges.Symmetric(4.0, 8.0),
                Background = t.Color.Surface.Raised,
                Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Subtle),
            },
            Children = tabs,
        };
    }

    private UiNode BuildLayerTab(DesignTokens t, int layerIndex, string label, bool verbatim, bool active) =>
        new()
        {
            Key = string.Create(CultureInfo.InvariantCulture, $"layer:{layerIndex}"),
            Role = UiRole.Tab,
            Name = label,
            States = new UiStates { Selected = active },
            Style = new UiStyle
            {
                Height = 22.0,
                Padding = Edges.Symmetric(2.0, 8.0),
                AlignItems = AlignItems.Center,
                Radius = t.Radius.Sm,
                Background = active ? t.Color.Accent.Muted : t.Color.Surface.Panel,
                Border = new UiBorder(t.Stroke.Hairline, active ? t.Color.Accent.Base : t.Color.Border.Subtle),
                Color = active ? t.Color.Text.Primary : t.Color.Text.Secondary,
            },
            Text = new UiText(label, EditorControls.TextStyleOf(t.Type.Caption), Verbatim: verbatim),
            OnClick = _ =>
            {
                if (_activeLayer == layerIndex) return;
                _activeLayer = layerIndex;
                _selection = Selection<string>.Empty;
                _selectedTransition = -1;
                Bump();
            },
        };

    private async Task AddLayerAsync()
    {
        if (_open is not { File: { } doc }) return;
        var (next, layerIdx) = AnimGraphModel.WithAddedLayer(doc, initialClip: DefaultProjectClipRef());
        if (layerIdx < 0) return;
        var prevLayer = _activeLayer;
        await CommitGraphEditAsync(
            next,
            static m => m.Get(I18nKeys.AnimGraphAddLayer),
            afterApply: () =>
            {
                _activeLayer = layerIdx;
                _selection = Selection<string>.Empty;
                _selectedTransition = -1;
            },
            onUndo: () => _activeLayer = prevLayer,
            onRedo: () => _activeLayer = layerIdx);
    }

    private async Task RemoveLayerAsync(int layerIndex)
    {
        if (_open is not { File: { } doc } || layerIndex <= 0) return;
        var next = AnimGraphModel.WithRemovedLayer(doc, layerIndex);
        var nextActive = Math.Max(0, layerIndex - 1);
        await CommitGraphEditAsync(
            next,
            static m => m.Get(I18nKeys.AnimGraphRemoveLayer),
            afterApply: () =>
            {
                _activeLayer = nextActive;
                _selection = Selection<string>.Empty;
                _selectedTransition = -1;
            },
            onUndo: () => _activeLayer = layerIndex,
            onRedo: () => _activeLayer = nextActive);
    }

    private UiNode BuildCanvas(BuildContext ctx, AnimationGraphData graph, int layer, double width, double height, bool cacheView)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var v = ViewOf(graph, layer, width, height, cacheView);
        var states = AnimGraphModel.StatesOf(graph, layer);
        var transitions = AnimGraphModel.TransitionsOf(graph, layer);
        var defaultState = AnimGraphModel.DefaultStateOf(graph, layer);
        var hasAny = AnimGraphModel.HasAnyStateTransitions(transitions);
        var layerRuntime = _playing ? _runtime?.LayerAt(layer) : null;

        var strokes = BuildGrid(t, v, width, height);
        var curves = AnimGraphModel.BuildTransitionCurves(states, transitions, id => PositionOf(graph, layer, id), v);

        foreach (var curve in curves)
        {
            var isSelected = curve.TransitionIndex == _selectedTransition;
            var isActiveTransition = layerRuntime is { Transitioning: true } &&
                (string.Equals(curve.Transition.From, AnimGraphModel.AnyStateId, StringComparison.Ordinal) ||
                 string.Equals(curve.Transition.From, layerRuntime.State, StringComparison.Ordinal)) &&
                string.Equals(curve.Transition.To, layerRuntime.NextState, StringComparison.Ordinal);

            var color = isActiveTransition
                ? t.Color.Status.Success
                : isSelected
                    ? t.Color.Accent.Base
                    : t.Color.Text.Tertiary;
            var strokeW = isActiveTransition ? 3.0 : isSelected ? 2.5 : 1.75;

            strokes.Add(new UiVectorStroke(
                ToTuples(curve.Points),
                Width: strokeW,
                Color: color,
                Curve: UiStrokeCurve.Quadratic));
            strokes.Add(new UiVectorStroke(
                [(curve.ArrowLeft.X, curve.ArrowLeft.Y), (curve.ArrowTip.X, curve.ArrowTip.Y), (curve.ArrowRight.X, curve.ArrowRight.Y)],
                Width: strokeW,
                Color: color,
                Cap: UiStrokeCap.Round));
        }

        if (_gesture is ConnectGesture cg)
        {
            var fromPos = AnimGraphModel.ToScreen(v, AnimGraphModel.ConnectPinPoint(cg.FromState, PositionOf(graph, layer, cg.FromState)));
            var mid = new AnimVec2((fromPos.X + cg.At.X) * 0.5, (fromPos.Y + cg.At.Y) * 0.5);
            strokes.Add(new UiVectorStroke(
                [(fromPos.X, fromPos.Y), (mid.X, mid.Y), (cg.At.X, cg.At.Y)],
                Width: 2.0,
                Color: t.Color.Accent.Base,
                Curve: UiStrokeCurve.Quadratic));
        }

        var children = new List<UiNode>(states.Count + 4);
        if (hasAny)
            children.Add(BuildAnyStateCard(ctx, graph, layer, v));

        foreach (var state in states)
            children.Add(BuildStateCard(ctx, graph, layer, state, defaultState, v, layerRuntime));

        children.Add(BuildCanvasToolbar(ctx, graph, layer, v, width, height));

        return new UiNode
        {
            Key = CanvasKey,
            Role = UiRole.Group,
            Name = msg.Get(I18nKeys.PanelsAnimGraph),
            Focusable = true,
            DefaultFocus = true,
            VectorPaths = strokes,
            Style = new UiStyle
            {
                Position = PositionMode.Relative,
                FlexGrow = 1.0,
                FlexBasis = 0.0,
                MinWidth = 0.0,
                MinHeight = 0.0,
                Overflow = OverflowMode.Clip,
                Background = t.Color.Surface.Input,
            },
            Variants = new UiVariants
            {
                FocusVisible = new UiPaintStyle { Outline = new UiOutline(t.Stroke.Focus, -t.Stroke.Focus, t.Color.Focus.Ring) },
            },
            Children = children,
            OnPointerDown = e => HandlePointerDown(e, graph, layer, curves, v),
            OnDrag = e => HandleDrag(e, graph, layer, v),
            OnPointerUp = _ => HandlePointerUp(graph, layer, v),
            OnPointerCancel = () =>
            {
                if (_gesture is MoveGesture mg && _open is not null)
                {
                    var map = LayerPlacesOf(_open.Path, mg.LayerKey);
                    foreach (var (id, p) in mg.Starts) map[id] = p;
                }
                _gesture = null;
                Bump();
            },
            OnWheel = e =>
            {
                var pt = LocalPoint(e.X, e.Y);
                var factor = e.Dy < 0 ? 1.1 : 1.0 / 1.1;
                SetView(graph, layer, AnimGraphModel.ZoomAt(v, pt, factor));
            },
            OnRightClick = e => OpenCanvasContextMenu(e, graph, layer, v),
        };
    }

    private UiNode BuildCanvasToolbar(BuildContext ctx, AnimationGraphData graph, int layer, AnimView v, double width, double height)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var path = _open?.Path ?? string.Empty;
        var name = _options.Assets.NameOf(path);
        if (_open?.IsDirty == true) name = $"{name} •";

        var groups = new List<UiNode>(3)
        {
            EditorControls.ChromeGroup(t, "asset", msg.Get(I18nKeys.PanelsAnimGraph),
            [
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "open",
                    Tooltip: ctx.CommandTooltip("animgraph.open"),
                    OnClick: () => _options.Run("animgraph.open", CommandSource.Button),
                    Icon: IconName.Animation,
                    Label: name,
                    Verbatim: true,
                    Chevron: true)),
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "add-state",
                    Tooltip: ctx.CommandTooltip("animgraph.add-state"),
                    OnClick: () => _options.Run("animgraph.add-state", CommandSource.Button),
                    Icon: IconName.Add)),
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "add-transition",
                    Tooltip: ctx.CommandTooltip("animgraph.add-transition"),
                    OnClick: () => _options.Run("animgraph.add-transition", CommandSource.Button),
                    Icon: IconName.ChevronRight)),
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "set-default",
                    Tooltip: ctx.CommandTooltip("animgraph.set-default-state"),
                    OnClick: () => _options.Run("animgraph.set-default-state", CommandSource.Button),
                    Icon: IconName.Favorite)),
            ]),
            EditorControls.ChromeGroup(t, "view", msg.Get(I18nKeys.AnimGraphZoom),
            [
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "frame",
                    Tooltip: ctx.CommandTooltip("animgraph.frame-all"),
                    OnClick: FrameAll,
                    Icon: IconName.FrameSelection)),
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "zoom",
                    Tooltip: new UiTooltip(msg.Get(I18nKeys.AnimGraphZoom), Description: msg.Get(I18nKeys.AnimGraphZoomHint)),
                    OnClick: () => SetView(graph, layer, AnimGraphModel.ZoomAt(v, new AnimVec2(width * 0.5, height * 0.5), 1.0 / v.Zoom)),
                    Label: ctx.Formatters.Percent(v.Zoom),
                    Verbatim: true)),
            ]),
        };

        if (_target is ControllerTarget { GraphPath: { } entityPath } &&
            !string.Equals(entityPath, path, StringComparison.Ordinal))
        {
            groups.Add(EditorControls.ChromeGroup(t, "entity", msg.Get(I18nKeys.AnimGraphSwitchToEntity),
            [
                EditorControls.ChromeButton(t, new ChromeButtonSpec(
                    Key: "entity-graph",
                    Tooltip: new UiTooltip(msg.Get(I18nKeys.AnimGraphSwitchToEntity), Data: [entityPath]),
                    OnClick: () => OpenAsset(entityPath),
                    Icon: IconName.Animation,
                    Label: _options.Assets.NameOf(entityPath),
                    Verbatim: true)),
            ]));
        }

        return new UiNode
        {
            Key = "tools",
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = 8.0,
                Top = 8.0,
                FlexDirection = FlexDirection.Row,
                Gap = 4.0,
            },
            Children = groups,
        };
    }

    private UiNode BuildAnyStateCard(BuildContext ctx, AnimationGraphData graph, int layer, AnimView v)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var origin = AnimGraphModel.ToScreen(v, PositionOf(graph, layer, AnimGraphModel.AnyStateId));
        var w = Math.Round(AnimGraphModel.AnyStateWidth * v.Zoom);
        var h = Math.Round(AnimGraphModel.AnyStateHeight * v.Zoom);
        var selected = _selection.Contains(AnimGraphModel.AnyStateId, StringComparer.Ordinal);

        return new UiNode
        {
            Key = $"node:{AnimGraphModel.AnyStateId}",
            Role = UiRole.Group,
            Name = msg.Get(I18nKeys.AnimGraphAnyState),
            PointerEvents = UiPointerEvents.None,
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = Math.Round(origin.X),
                Top = Math.Round(origin.Y),
                Width = w,
                Height = h,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Radius = t.Radius.Md,
                Background = t.Color.Surface.Overlay,
                Border = new UiBorder(selected ? 2.0 : t.Stroke.Hairline, selected ? t.Color.Accent.Base : t.Color.Border.Strong),
                Color = t.Color.Text.Primary,
            },
            Text = ScaledText(t, true, msg.Get(I18nKeys.AnimGraphAnyState), v.Zoom),
        };
    }

    private UiNode BuildStateCard(
        BuildContext ctx,
        AnimationGraphData graph,
        int layer,
        AnimationStateData state,
        string defaultState,
        AnimView v,
        LayerRuntimeState? runtime)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var origin = AnimGraphModel.ToScreen(v, PositionOf(graph, layer, state.Name));
        var w = Math.Round(AnimGraphModel.NodeWidth * v.Zoom);
        var h = Math.Round(AnimGraphModel.NodeHeight * v.Zoom);
        var isSelected = _selection.Contains(state.Name, StringComparer.Ordinal);
        var isDefault = string.Equals(state.Name, defaultState, StringComparison.Ordinal);
        var isActiveRuntime = runtime is not null && string.Equals(runtime.State, state.Name, StringComparison.Ordinal);
        var isTransitionTarget = runtime is { Transitioning: true } && string.Equals(runtime.NextState, state.Name, StringComparison.Ordinal);

        var borderColor = isActiveRuntime
            ? t.Color.Status.Success
            : isTransitionTarget
                ? t.Color.Accent.Base
                : isSelected
                    ? t.Color.Accent.Base
                    : t.Color.Border.Default;
        var borderWidth = isActiveRuntime || isTransitionTarget || isSelected ? 2.0 : t.Stroke.Hairline;

        var badgeText = state.Kind switch
        {
            AnimationStateKind.Blend1D => "1D",
            AnimationStateKind.Blend2D => "2D",
            _ => "Clip",
        };
        var summary = state.Kind switch
        {
            AnimationStateKind.Clip => _options.Assets.NameOf(_options.Assets.PathOf(state.Clip ?? string.Empty) ?? state.Clip ?? string.Empty),
            AnimationStateKind.Blend1D => state.Param ?? string.Empty,
            AnimationStateKind.Blend2D => $"{state.ParamX} / {state.ParamY}",
            _ => string.Empty,
        };

        var headerChildren = new List<UiNode>(4);
        if (isDefault)
        {
            headerChildren.Add(new UiNode
            {
                Key = $"default-star:{state.Name}",
                Style = new UiStyle { Width = 14.0, Height = 14.0, AlignItems = AlignItems.Center, JustifyContent = JustifyContent.Center },
                Children = [EditorControls.IconNode($"star-ico:{state.Name}", IconName.Favorite, 12, new UiStyle { Color = t.Color.Status.Warning })],
            });
        }
        headerChildren.Add(new UiNode
        {
            Key = $"title:{state.Name}",
            Style = new UiStyle { FlexGrow = 1.0, MinWidth = 0.0, Overflow = OverflowMode.Clip, Color = t.Color.Text.Primary },
            Text = ScaledText(t, false, state.Name, v.Zoom, verbatim: true),
        });
        headerChildren.Add(new UiNode
        {
            Key = $"badge:{state.Name}",
            Style = new UiStyle
            {
                Padding = Edges.Symmetric(1.0 * v.Zoom, 4.0 * v.Zoom),
                Radius = t.Radius.Sm,
                Background = t.Color.Surface.Panel,
                Color = t.Color.Text.Secondary,
            },
            Text = ScaledText(t, true, badgeText, v.Zoom, verbatim: true),
        });

        var cardChildren = new List<UiNode>(4)
        {
            new UiNode
            {
                Key = $"hdr:{state.Name}",
                Style = new UiStyle
                {
                    Height = Math.Round(AnimGraphModel.HeaderHeight * v.Zoom),
                    FlexDirection = FlexDirection.Row,
                    AlignItems = AlignItems.Center,
                    Gap = 4.0 * v.Zoom,
                    Padding = Edges.Symmetric(2.0 * v.Zoom, 6.0 * v.Zoom),
                    Background = isActiveRuntime ? t.Color.Accent.Muted : t.Color.Surface.Overlay,
                },
                Children = headerChildren,
            },
            new UiNode
            {
                Key = $"body:{state.Name}",
                Style = new UiStyle
                {
                    FlexGrow = 1.0,
                    Padding = Edges.Symmetric(4.0 * v.Zoom, 6.0 * v.Zoom),
                    Overflow = OverflowMode.Clip,
                    Color = t.Color.Text.Secondary,
                },
                Text = ScaledText(t, true, summary, v.Zoom, verbatim: true),
            },
        };

        if (isTransitionTarget && runtime is not null)
        {
            var barW = Math.Max(2.0, Math.Round((w - 12.0) * Math.Clamp(runtime.TransitionProgress, 0.0, 1.0)));
            cardChildren.Add(new UiNode
            {
                Key = $"progress:{state.Name}",
                Style = new UiStyle
                {
                    Height = 4.0,
                    Margin = new Edges(0.0, 6.0, 4.0, 6.0),
                    Radius = t.Radius.Sm,
                    Background = t.Color.Surface.Panel,
                    Overflow = OverflowMode.Clip,
                },
                Children =
                [
                    new UiNode
                    {
                        Key = $"progress-fill:{state.Name}",
                        Style = new UiStyle
                        {
                            Width = barW,
                            Height = 4.0,
                            Background = t.Color.Status.Success,
                        },
                    },
                ],
            });
        }

        // Right-edge outgoing transition handle indicator.
        var pinSize = Math.Max(6.0, Math.Round(8.0 * v.Zoom));
        cardChildren.Add(new UiNode
        {
            Key = $"connect-pin:{state.Name}",
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = w - pinSize * 0.5,
                Top = (h - pinSize) * 0.5,
                Width = pinSize,
                Height = pinSize,
                Radius = pinSize * 0.5,
                Background = t.Color.Accent.Base,
            },
        });

        return new UiNode
        {
            Key = $"node:{state.Name}",
            Role = UiRole.Group,
            Name = state.Name,
            PointerEvents = UiPointerEvents.None,
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = Math.Round(origin.X),
                Top = Math.Round(origin.Y),
                Width = w,
                Height = h,
                FlexDirection = FlexDirection.Column,
                Radius = t.Radius.Md,
                Background = t.Color.Surface.Raised,
                Border = new UiBorder(borderWidth, borderColor),
                Overflow = OverflowMode.Clip,
            },
            Children = cardChildren,
        };
    }

    // ---- Sidebar UI ----

    private UiNode BuildSidebar(BuildContext ctx, AnimationGraphData graph, int layer)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var sections = new List<UiNode>();

        var states = AnimGraphModel.StatesOf(graph, layer);
        var transitions = AnimGraphModel.TransitionsOf(graph, layer);

        if (_selectedTransition >= 0 && _selectedTransition < transitions.Count)
        {
            sections.Add(BuildTransitionSidebar(ctx, graph, layer, _selectedTransition, transitions[_selectedTransition]));
        }
        else if (_selection.Active is { } activeStateName &&
                 !string.Equals(activeStateName, AnimGraphModel.AnyStateId, StringComparison.Ordinal))
        {
            var st = states.FirstOrDefault(s => string.Equals(s.Name, activeStateName, StringComparison.Ordinal));
            if (st is not null)
                sections.Add(BuildStateSidebar(ctx, graph, layer, st));
        }

        if (layer > 0 && layer - 1 < graph.Layers.Count)
            sections.Add(BuildLayerSidebar(ctx, graph, layer, graph.Layers[layer - 1]));

        sections.Add(BuildParametersSidebar(ctx, graph));

        return new UiNode
        {
            Key = "animgraph-sidebar",
            Style = new UiStyle
            {
                Width = SidebarWidth,
                MinWidth = SidebarWidth,
                FlexDirection = FlexDirection.Column,
                Background = t.Color.Surface.Raised,
                Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Subtle),
                Overflow = OverflowMode.Scroll,
                Padding = Edges.All(10.0),
                Gap = 12.0,
            },
            Children = sections,
        };
    }

    private UiNode BuildStateSidebar(BuildContext ctx, AnimationGraphData graph, int layer, AnimationStateData state)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var fields = _options.Fields;
        var stateName = state.Name;
        var layerKey = AnimGraphModel.LayerKey(graph, layer);
        var isDefault = string.Equals(AnimGraphModel.DefaultStateOf(graph, layer), stateName, StringComparison.Ordinal);

        var rows = new List<UiNode>
        {
            SectionLabel(t, "state-hdr", msg.Get(I18nKeys.AnimGraphStateSettings)),
            fields.Text(ctx, new TextFieldSpec(
                Key: $"ag/state/{layer}/{stateName}/name",
                Label: msg.Get(I18nKeys.AnimGraphStateName),
                Value: state.Name,
                OnEdit: e => EditorAsync.Track(EditStateNameAsync(layer, layerKey, stateName, e), "animgraph.rename_state"))),
            fields.Dropdown(ctx, new DropdownFieldSpec(
                Key: $"ag/state/{layer}/{stateName}/kind",
                Label: msg.Get(I18nKeys.AnimGraphStateKind),
                Value: KindToWire(state.Kind),
                Options:
                [
                    new("clip", msg.Get(I18nKeys.AnimGraphKindClip)),
                    new("1d", msg.Get(I18nKeys.AnimGraphKindBlend1D)),
                    new("2d", msg.Get(I18nKeys.AnimGraphKindBlend2D)),
                ],
                OnEdit: e => EditorAsync.Track(EditFieldAsync(
                    $"ag/state/{layer}/{stateName}/kind",
                    () => KindToWire(TryGetState(layer, stateName)?.Kind ?? state.Kind),
                    k => UpdateStateIfPresent(layer, stateName, s => s with { Kind = WireToKind(k) }),
                    m => m.Get(I18nKeys.AnimGraphStateKind),
                    e), "animgraph.edit_state_kind"))),
            fields.Dropdown(ctx, new DropdownFieldSpec(
                Key: $"ag/state/{layer}/{stateName}/mode",
                Label: msg.Get(I18nKeys.AnimGraphMode),
                Value: state.Mode.ToWireName(),
                Options:
                [
                    new("loop", "loop"),
                    new("once", "once"),
                    new("clamp", "clamp"),
                ],
                OnEdit: e => EditorAsync.Track(EditFieldAsync(
                    $"ag/state/{layer}/{stateName}/mode",
                    () => (TryGetState(layer, stateName)?.Mode ?? state.Mode).ToWireName(),
                    mStr => UpdateStateIfPresent(layer, stateName, s => s with { Mode = AnimationGraphWireNames.ParseStateMode(mStr, "<editor>") }),
                    m => m.Get(I18nKeys.AnimGraphMode),
                    e), "animgraph.edit_state_mode"))),
            fields.Number(ctx, new NumberFieldSpec(
                Key: $"ag/state/{layer}/{stateName}/speed",
                Label: msg.Get(I18nKeys.AnimGraphSpeed),
                Value: state.Speed,
                Number: new NumberSpec(Step: 0.05),
                OnEdit: e => EditorAsync.Track(EditFieldAsync(
                    $"ag/state/{layer}/{stateName}/speed",
                    () => (double)(TryGetState(layer, stateName)?.Speed ?? state.Speed),
                    v => UpdateStateIfPresent(layer, stateName, s => s with { Speed = (float)v }),
                    m => m.Get(I18nKeys.AnimGraphSpeed),
                    e), "animgraph.edit_state_speed"))),
        };

        if (!isDefault)
        {
            rows.Add(SmallButton(
                t,
                "sidebar-set-default",
                msg.Get(I18nKeys.AnimGraphSetDefaultState),
                () => _options.Run("animgraph.set-default-state", CommandSource.Button),
                IconName.Favorite));
        }

        if (state.Kind == AnimationStateKind.Clip)
        {
            rows.Add(BuildClipAssetField(
                ctx,
                $"ag/state/{layer}/{stateName}/clip",
                msg.Get(I18nKeys.AnimGraphClip),
                state.Clip,
                () => TryGetState(layer, stateName)?.Clip ?? state.Clip,
                nextClip => UpdateStateIfPresent(layer, stateName, s => s with { Clip = nextClip })));
        }
        else
        {
            var paramOptions = graph.Parameters.Select(static p => new DropdownOption(p.Name, p.Name)).ToArray();
            if (state.Kind == AnimationStateKind.Blend1D)
            {
                rows.Add(fields.Dropdown(ctx, new DropdownFieldSpec(
                    Key: $"ag/state/{layer}/{stateName}/param",
                    Label: msg.Get(I18nKeys.AnimGraphParam),
                    Value: state.Param ?? string.Empty,
                    Options: paramOptions,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        $"ag/state/{layer}/{stateName}/param",
                        () => TryGetState(layer, stateName)?.Param ?? state.Param ?? string.Empty,
                        p => UpdateStateIfPresent(layer, stateName, s => s with { Param = p }),
                        m => m.Get(I18nKeys.AnimGraphParam),
                        e), "animgraph.edit_blend_param"))));
            }
            else
            {
                rows.Add(fields.Dropdown(ctx, new DropdownFieldSpec(
                    Key: $"ag/state/{layer}/{stateName}/paramX",
                    Label: msg.Get(I18nKeys.AnimGraphParamX),
                    Value: state.ParamX ?? string.Empty,
                    Options: paramOptions,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        $"ag/state/{layer}/{stateName}/paramX",
                        () => TryGetState(layer, stateName)?.ParamX ?? state.ParamX ?? string.Empty,
                        p => UpdateStateIfPresent(layer, stateName, s => s with { ParamX = p }),
                        m => m.Get(I18nKeys.AnimGraphParamX),
                        e), "animgraph.edit_blend_paramx"))));
                rows.Add(fields.Dropdown(ctx, new DropdownFieldSpec(
                    Key: $"ag/state/{layer}/{stateName}/paramY",
                    Label: msg.Get(I18nKeys.AnimGraphParamY),
                    Value: state.ParamY ?? string.Empty,
                    Options: paramOptions,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        $"ag/state/{layer}/{stateName}/paramY",
                        () => TryGetState(layer, stateName)?.ParamY ?? state.ParamY ?? string.Empty,
                        p => UpdateStateIfPresent(layer, stateName, s => s with { ParamY = p }),
                        m => m.Get(I18nKeys.AnimGraphParamY),
                        e), "animgraph.edit_blend_paramy"))));
            }

            rows.Add(SectionLabel(t, "blend-children-hdr", msg.Get(I18nKeys.AnimGraphBlendChildren)));
            for (var i = 0; i < state.Children.Count; i++)
            {
                var childIdx = i;
                var child = state.Children[i];
                var entryRows = new List<UiNode>
                {
                    BuildClipAssetField(
                        ctx,
                        $"ag/state/{layer}/{stateName}/child/{childIdx}/clip",
                        msg.Get(I18nKeys.AnimGraphClip),
                        child.Clip,
                        () => TryGetBlendChild(layer, stateName, childIdx)?.Clip ?? child.Clip,
                        nextClip => ReplaceBlendChild(layer, stateName, childIdx, c => c with { Clip = nextClip })),
                };
                if (state.Kind == AnimationStateKind.Blend1D)
                {
                    entryRows.Add(fields.Number(ctx, new NumberFieldSpec(
                        Key: $"ag/state/{layer}/{stateName}/child/{childIdx}/threshold",
                        Label: msg.Get(I18nKeys.AnimGraphThreshold),
                        Value: child.Threshold,
                        Number: new NumberSpec(Step: 0.1),
                        OnEdit: e => EditorAsync.Track(EditFieldAsync(
                            $"ag/state/{layer}/{stateName}/child/{childIdx}/threshold",
                            () => (double)(TryGetBlendChild(layer, stateName, childIdx)?.Threshold ?? child.Threshold),
                            v => ReplaceBlendChild(layer, stateName, childIdx, c => c with { Threshold = (float)v }),
                            m => m.Get(I18nKeys.AnimGraphThreshold),
                            e), "animgraph.edit_child_threshold"))));
                }
                else
                {
                    entryRows.Add(fields.Number(ctx, new NumberFieldSpec(
                        Key: $"ag/state/{layer}/{stateName}/child/{childIdx}/x",
                        Label: "X",
                        LabelVerbatim: true,
                        Value: child.X,
                        Number: new NumberSpec(Step: 0.1),
                        OnEdit: e => EditorAsync.Track(EditFieldAsync(
                            $"ag/state/{layer}/{stateName}/child/{childIdx}/x",
                            () => (double)(TryGetBlendChild(layer, stateName, childIdx)?.X ?? child.X),
                            v => ReplaceBlendChild(layer, stateName, childIdx, c => c with { X = (float)v }),
                            static _ => "X",
                            e), "animgraph.edit_child_x"))));
                    entryRows.Add(fields.Number(ctx, new NumberFieldSpec(
                        Key: $"ag/state/{layer}/{stateName}/child/{childIdx}/y",
                        Label: "Y",
                        LabelVerbatim: true,
                        Value: child.Y,
                        Number: new NumberSpec(Step: 0.1),
                        OnEdit: e => EditorAsync.Track(EditFieldAsync(
                            $"ag/state/{layer}/{stateName}/child/{childIdx}/y",
                            () => (double)(TryGetBlendChild(layer, stateName, childIdx)?.Y ?? child.Y),
                            v => ReplaceBlendChild(layer, stateName, childIdx, c => c with { Y = (float)v }),
                            static _ => "Y",
                            e), "animgraph.edit_child_y"))));
                }

                if (state.Children.Count > 1)
                {
                    entryRows.Add(SmallButton(
                        t,
                        $"rm-child:{childIdx}",
                        msg.Get(I18nKeys.AnimGraphDelete),
                        () => EditorAsync.Track(RemoveBlendChildAsync(layer, stateName, childIdx), "animgraph.rm_child"),
                        IconName.Delete));
                }

                rows.Add(SubCard(t, $"child-card:{childIdx}", entryRows));
            }

            rows.Add(SmallButton(
                t,
                "add-blend-child",
                msg.Get(I18nKeys.AnimGraphAddChild),
                () => EditorAsync.Track(AddBlendChildAsync(layer, stateName), "animgraph.add_child"),
                IconName.Add));
        }

        return SidebarSection(t, "state-section", rows);
    }

    private AnimationStateData? TryGetState(int layer, string stateName)
    {
        if (_open?.File is not { } doc) return null;
        foreach (var s in AnimGraphModel.StatesOf(doc, layer))
        {
            if (string.Equals(s.Name, stateName, StringComparison.Ordinal)) return s;
        }
        return null;
    }

    private AnimationBlendChildData? TryGetBlendChild(int layer, string stateName, int childIdx) =>
        TryGetState(layer, stateName) is { } s && childIdx >= 0 && childIdx < s.Children.Count
            ? s.Children[childIdx]
            : null;

    private AnimationGraphLayerData? TryGetLayer(int layer) =>
        _open?.File is { } doc && layer > 0 && layer - 1 < doc.Layers.Count
            ? doc.Layers[layer - 1]
            : null;

    private AnimationTransitionData? TryGetTransition(int layer, int transIdx)
    {
        if (_open?.File is not { } doc) return null;
        var list = AnimGraphModel.TransitionsOf(doc, layer);
        return transIdx >= 0 && transIdx < list.Count ? list[transIdx] : null;
    }

    private AnimationParameterData? TryGetParam(string name)
    {
        if (_open?.File is not { } doc) return null;
        foreach (var p in doc.Parameters)
        {
            if (string.Equals(p.Name, name, StringComparison.Ordinal)) return p;
        }
        return null;
    }

    private AnimationGraphData? UpdateStateIfPresent(
        int layer,
        string stateName,
        Func<AnimationStateData, AnimationStateData> update) =>
        _open?.File is { } doc && TryGetState(layer, stateName) is { } cur
            ? AnimGraphModel.WithUpdatedState(doc, layer, stateName, update(cur))
            : null;

    private AnimationGraphData? UpdateLayerIfPresent(
        int layer,
        Func<AnimationGraphLayerData, AnimationGraphLayerData> update) =>
        _open?.File is { } doc && TryGetLayer(layer) is not null
            ? AnimGraphModel.WithUpdatedLayer(doc, layer, update)
            : null;

    private AnimationGraphData? UpdateParamIfPresent(
        string name,
        Func<AnimationParameterData, AnimationParameterData> update) =>
        _open?.File is { } doc && TryGetParam(name) is { } cur
            ? AnimGraphModel.WithUpdatedParameter(doc, name, update(cur))
            : null;

    private AnimationGraphData? ReplaceBlendChild(
        int layer,
        string stateName,
        int childIdx,
        Func<AnimationBlendChildData, AnimationBlendChildData> update)
    {
        if (_open?.File is not { } doc || TryGetState(layer, stateName) is not { } cur) return null;
        if (childIdx < 0 || childIdx >= cur.Children.Count) return null;
        var list = new List<AnimationBlendChildData>(cur.Children);
        list[childIdx] = update(list[childIdx]);
        var nextState = new AnimationStateData(
            cur.Name, cur.Kind, cur.Clip, cur.Speed, cur.Mode, cur.Param, cur.ParamX, cur.ParamY, list);
        return AnimGraphModel.WithUpdatedState(doc, layer, stateName, nextState);
    }

    private Task AddBlendChildAsync(int layer, string stateName)
    {
        if (_open is not { File: { } doc } || TryGetState(layer, stateName) is not { } cur) return Task.CompletedTask;
        var list = new List<AnimationBlendChildData>(cur.Children)
        {
            new(AnimGraphModel.FallbackClipOf(doc, DefaultProjectClipRef()), Threshold: cur.Children.Count, X: 0f, Y: 0f, Speed: 1f),
        };
        var nextState = new AnimationStateData(
            cur.Name, cur.Kind, cur.Clip, cur.Speed, cur.Mode, cur.Param, cur.ParamX, cur.ParamY, list);
        return CommitGraphEditAsync(
            AnimGraphModel.WithUpdatedState(doc, layer, stateName, nextState),
            static m => m.Get(I18nKeys.AnimGraphAddChild));
    }

    private Task RemoveBlendChildAsync(int layer, string stateName, int childIdx)
    {
        if (_open is not { File: { } doc } || TryGetState(layer, stateName) is not { } cur) return Task.CompletedTask;
        if (cur.Children.Count <= 1 || childIdx < 0 || childIdx >= cur.Children.Count) return Task.CompletedTask;
        var list = new List<AnimationBlendChildData>(cur.Children);
        list.RemoveAt(childIdx);
        var nextState = new AnimationStateData(
            cur.Name, cur.Kind, cur.Clip, cur.Speed, cur.Mode, cur.Param, cur.ParamX, cur.ParamY, list);
        return CommitGraphEditAsync(
            AnimGraphModel.WithUpdatedState(doc, layer, stateName, nextState),
            static m => m.Get(I18nKeys.AnimGraphDelete));
    }

    private UiNode BuildClipAssetField(
        BuildContext ctx,
        string key,
        string label,
        string? currentRef,
        Func<string?> start,
        Func<string, AnimationGraphData?> set)
    {
        var t = ctx.Tokens;
        var shown = string.IsNullOrWhiteSpace(currentRef) ? null : _options.Assets.Shown(currentRef);
        var look = _options.Assets.LookOf(AnimGraphModel.ClipKind, t);
        return _options.Fields.Asset(ctx, new AssetFieldSpec(
            Key: key,
            Label: label,
            Value: currentRef,
            AssetKind: AnimGraphModel.ClipKind,
            Look: look,
            Asset: shown,
            OnPick: _ =>
            {
                if (_options.PickAssetAsync is null || _registry is null) return;
                EditorAsync.Track(PickClipAsync(label, start, set), "animgraph.pick_clip");
            },
            OnEdit: e => EditorAsync.Track(EditFieldAsync(
                key,
                start,
                v => SetClip(label, v, set),
                _ => label,
                e), "animgraph.edit_clip")));
    }

    private async Task PickClipAsync(string label, Func<string?> start, Func<string, AnimationGraphData?> set)
    {
        if (_options.PickAssetAsync is null || _registry is null || _open is not { HasFile: true }) return;
        var (picked, assetRef) = await _options.PickAssetAsync(
            _registry.CreateContext(CommandSource.Button, interactive: true),
            AnimGraphModel.ClipKind,
            start(),
            null);
        if (!picked || string.IsNullOrWhiteSpace(assetRef)) return;
        if (SetClip(label, assetRef, set) is { } next)
            await CommitGraphEditAsync(next, static m => m.Get(I18nKeys.AnimGraphClip));
    }

    /// <summary>Empty input takes the project's default clip; a reference the codec rejects is reported on the field and not written.</summary>
    private AnimationGraphData? SetClip(string label, string? raw, Func<string, AnimationGraphData?> set)
    {
        string clip;
        try
        {
            clip = AnimGraphModel.NormalizeClipRef(raw, DefaultProjectClipRef());
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            _options.Toast(new EditorToast(
                ToastKind.Error,
                m => m.Format(I18nKeys.CommandsFailed, ("title", label)),
                Detail: ex.Message));
            return null;
        }
        return set(clip);
    }

    private UiNode BuildTransitionSidebar(
        BuildContext ctx,
        AnimationGraphData graph,
        int layer,
        int transIdx,
        AnimationTransitionData trans)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var fields = _options.Fields;
        var states = AnimGraphModel.StatesOf(graph, layer);
        var transitions = AnimGraphModel.TransitionsOf(graph, layer);

        var fromOpts = new List<DropdownOption>(states.Count + 1)
        {
            new(AnimGraphModel.AnyStateId, msg.Get(I18nKeys.AnimGraphAnyState)),
        };
        var toOpts = new List<DropdownOption>(states.Count);
        foreach (var s in states)
        {
            fromOpts.Add(new DropdownOption(s.Name, s.Name));
            toOpts.Add(new DropdownOption(s.Name, s.Name));
        }

        var rows = new List<UiNode>
        {
            SectionLabel(t, "trans-hdr", msg.Get(I18nKeys.AnimGraphTransitionSettings)),
            new UiNode
            {
                Key = "trans-priority-bar",
                Style = new UiStyle { FlexDirection = FlexDirection.Row, Gap = 4.0 },
                Children =
                [
                    SmallButton(t, "trans-up", msg.Get(I18nKeys.AnimGraphMoveUp),
                        transIdx > 0 ? () => EditorAsync.Track(ReorderTransitionAsync(layer, transIdx, -1), "animgraph.trans_up") : null,
                        IconName.ChevronUp),
                    SmallButton(t, "trans-down", msg.Get(I18nKeys.AnimGraphMoveDown),
                        transIdx + 1 < transitions.Count ? () => EditorAsync.Track(ReorderTransitionAsync(layer, transIdx, +1), "animgraph.trans_down") : null,
                        IconName.ChevronDown),
                    SmallButton(t, "trans-del", msg.Get(I18nKeys.AnimGraphDelete),
                        () => _options.Run("animgraph.delete", CommandSource.Button),
                        IconName.Delete),
                ],
            },
            fields.Dropdown(ctx, new DropdownFieldSpec(
                Key: $"ag/trans/{layer}/{transIdx}/from",
                Label: msg.Get(I18nKeys.AnimGraphFrom),
                Value: trans.From,
                Options: fromOpts,
                OnEdit: e => TrackTransitionEdit(layer, transIdx, "from", trans.From, static tr => tr.From, static (tr, v) => tr with { From = v }, m => m.Get(I18nKeys.AnimGraphFrom), e, "animgraph.edit_trans_from"))),
            fields.Dropdown(ctx, new DropdownFieldSpec(
                Key: $"ag/trans/{layer}/{transIdx}/to",
                Label: msg.Get(I18nKeys.AnimGraphTo),
                Value: trans.To,
                Options: toOpts,
                OnEdit: e => TrackTransitionEdit(layer, transIdx, "to", trans.To, static tr => tr.To, static (tr, v) => tr with { To = v }, m => m.Get(I18nKeys.AnimGraphTo), e, "animgraph.edit_trans_to"))),
            fields.Number(ctx, new NumberFieldSpec(
                Key: $"ag/trans/{layer}/{transIdx}/duration",
                Label: msg.Get(I18nKeys.AnimGraphDuration),
                Value: trans.Duration,
                Number: new NumberSpec(Min: 0.0, Step: 0.05, Unit: "s"),
                OnEdit: e => TrackTransitionEdit(layer, transIdx, "duration", (double)trans.Duration, static tr => (double)tr.Duration, static (tr, v) => tr with { Duration = (float)v }, m => m.Get(I18nKeys.AnimGraphDuration), e, "animgraph.edit_trans_dur"))),
            fields.Checkbox(ctx, new FieldSpec<bool>(
                Key: $"ag/trans/{layer}/{transIdx}/hasExit",
                Label: msg.Get(I18nKeys.AnimGraphHasExitTime),
                Value: trans.ExitTime.HasValue,
                OnEdit: e => TrackTransitionEdit(layer, transIdx, "hasExit", trans.ExitTime.HasValue, static tr => tr.ExitTime.HasValue, static (tr, v) => tr with { ExitTime = v ? 0.9f : null }, m => m.Get(I18nKeys.AnimGraphHasExitTime), e, "animgraph.edit_trans_has_exit"))),
        };

        if (trans.ExitTime.HasValue)
        {
            rows.Add(fields.Slider(ctx, new SliderFieldSpec(
                Key: $"ag/trans/{layer}/{transIdx}/exitTime",
                Label: msg.Get(I18nKeys.AnimGraphExitTime),
                Value: trans.ExitTime.Value,
                Min: 0.0,
                Max: 1.0,
                OnEdit: e => TrackTransitionEdit(layer, transIdx, "exitTime", (double)trans.ExitTime.Value, static tr => (double)(tr.ExitTime ?? 0.9f), static (tr, v) => tr with { ExitTime = (float)v }, m => m.Get(I18nKeys.AnimGraphExitTime), e, "animgraph.edit_trans_exit"))));
        }

        rows.Add(SectionLabel(t, "cond-hdr", msg.Get(I18nKeys.AnimGraphConditions)));
        var paramOpts = graph.Parameters.Select(static p => new DropdownOption(p.Name, p.Name)).ToArray();
        var opOpts = new DropdownOption[]
        {
            new("eq", "=="),
            new("neq", "!="),
            new("gt", ">"),
            new("gte", ">="),
            new("lt", "<"),
            new("lte", "<="),
            new("set", "Set"),
        };

        for (var i = 0; i < trans.Conditions.Count; i++)
        {
            var cIdx = i;
            var cond = trans.Conditions[i];
            var pType = graph.Parameters.FirstOrDefault(p => string.Equals(p.Name, cond.Param, StringComparison.Ordinal))?.Type ?? AnimationParameterType.Float;
            var cRows = new List<UiNode>
            {
                fields.Dropdown(ctx, new DropdownFieldSpec(
                    Key: $"ag/trans/{layer}/{transIdx}/cond/{cIdx}/param",
                    Label: msg.Get(I18nKeys.AnimGraphParam),
                    Value: cond.Param,
                    Options: paramOpts,
                    OnEdit: e => TrackConditionEdit(layer, transIdx, cIdx, "param", cond.Param, static c => c.Param, static (c, v) => c with { Param = v }, m => m.Get(I18nKeys.AnimGraphParam), e, "animgraph.edit_cond_param"))),
                fields.Dropdown(ctx, new DropdownFieldSpec(
                    Key: $"ag/trans/{layer}/{transIdx}/cond/{cIdx}/op",
                    Label: "Op",
                    LabelVerbatim: true,
                    Value: cond.Op.ToWireName(),
                    Options: opOpts,
                    OnEdit: e => TrackConditionEdit(layer, transIdx, cIdx, "op", cond.Op.ToWireName(), static c => c.Op.ToWireName(), static (c, v) => c with { Op = AnimationGraphWireNames.ParseConditionOp(v, "<editor>") }, static _ => "Op", e, "animgraph.edit_cond_op"))),
            };

            if (cond.Op != AnimationConditionOp.Set && pType != AnimationParameterType.Trigger)
            {
                if (pType == AnimationParameterType.Bool)
                {
                    cRows.Add(fields.Checkbox(ctx, new FieldSpec<bool>(
                        Key: $"ag/trans/{layer}/{transIdx}/cond/{cIdx}/val",
                        Label: msg.Get(I18nKeys.AnimGraphDefaultValue),
                        Value: cond.Value != 0f,
                        OnEdit: e => TrackConditionEdit(layer, transIdx, cIdx, "val", cond.Value != 0f, static c => c.Value != 0f, static (c, v) => c with { Value = v ? 1f : 0f }, m => m.Get(I18nKeys.AnimGraphDefaultValue), e, "animgraph.edit_cond_bool"))));
                }
                else
                {
                    cRows.Add(fields.Number(ctx, new NumberFieldSpec(
                        Key: $"ag/trans/{layer}/{transIdx}/cond/{cIdx}/val",
                        Label: msg.Get(I18nKeys.AnimGraphDefaultValue),
                        Value: cond.Value,
                        Number: new NumberSpec(Step: 0.1),
                        OnEdit: e => TrackConditionEdit(layer, transIdx, cIdx, "val", (double)cond.Value, static c => (double)c.Value, static (c, v) => c with { Value = (float)v }, m => m.Get(I18nKeys.AnimGraphDefaultValue), e, "animgraph.edit_cond_num"))));
                }
            }

            cRows.Add(SmallButton(t, $"rm-cond:{cIdx}", msg.Get(I18nKeys.AnimGraphDelete),
                () => EditorAsync.Track(RemoveConditionAsync(layer, transIdx, cIdx), "animgraph.rm_cond"),
                IconName.Delete));
            rows.Add(SubCard(t, $"cond-card:{cIdx}", cRows));
        }

        rows.Add(SmallButton(
            t,
            "add-cond",
            msg.Get(I18nKeys.AnimGraphAddCondition),
            graph.Parameters.Count > 0 ? () => EditorAsync.Track(AddConditionAsync(layer, transIdx), "animgraph.add_cond") : null,
            IconName.Add));

        return SidebarSection(t, "trans-section", rows);
    }

    private void TrackTransitionEdit<T>(
        int layer,
        int transIdx,
        string suffix,
        T fallback,
        Func<AnimationTransitionData, T> get,
        Func<AnimationTransitionData, T, AnimationTransitionData> update,
        UndoLabel label,
        FieldEdit<T> edit,
        string tag) =>
        EditorAsync.Track(EditFieldAsync(
            $"ag/trans/{layer}/{transIdx}/{suffix}",
            () => TryGetTransition(layer, transIdx) is { } tr ? get(tr) : fallback,
            v => _open?.File is { } doc && TryGetTransition(layer, transIdx) is { } tr
                ? AnimGraphModel.WithUpdatedTransition(doc, layer, transIdx, update(tr, v))
                : null,
            label,
            edit), tag);

    private void TrackConditionEdit<T>(
        int layer,
        int transIdx,
        int condIdx,
        string suffix,
        T fallback,
        Func<AnimationConditionData, T> get,
        Func<AnimationConditionData, T, AnimationConditionData> update,
        UndoLabel label,
        FieldEdit<T> edit,
        string tag) =>
        EditorAsync.Track(EditFieldAsync(
            $"ag/trans/{layer}/{transIdx}/cond/{condIdx}/{suffix}",
            () => TryGetTransition(layer, transIdx) is { } tr && condIdx >= 0 && condIdx < tr.Conditions.Count
                ? get(tr.Conditions[condIdx])
                : fallback,
            v => ReplaceCondition(layer, transIdx, condIdx, c => update(c, v)),
            label,
            edit), tag);

    private AnimationGraphData? ReplaceCondition(
        int layer,
        int transIdx,
        int condIdx,
        Func<AnimationConditionData, AnimationConditionData> update)
    {
        if (_open?.File is not { } doc || TryGetTransition(layer, transIdx) is not { } tr) return null;
        if (condIdx < 0 || condIdx >= tr.Conditions.Count) return null;
        var conds = new List<AnimationConditionData>(tr.Conditions);
        conds[condIdx] = update(conds[condIdx]);
        return AnimGraphModel.WithUpdatedTransition(doc, layer, transIdx, new AnimationTransitionData(tr.From, tr.To, tr.Duration, tr.ExitTime, conds));
    }

    private Task AddConditionAsync(int layer, int transIdx)
    {
        if (_open is not { File: { } doc } || doc.Parameters.Count == 0 || TryGetTransition(layer, transIdx) is not { } tr)
            return Task.CompletedTask;
        var first = doc.Parameters[0];
        var (op, val) = first.Type switch
        {
            AnimationParameterType.Trigger => (AnimationConditionOp.Set, 1f),
            AnimationParameterType.Bool => (AnimationConditionOp.Eq, 1f),
            _ => (AnimationConditionOp.Gt, 0.5f),
        };
        var conds = new List<AnimationConditionData>(tr.Conditions) { new(first.Name, op, val) };
        return CommitGraphEditAsync(
            AnimGraphModel.WithUpdatedTransition(doc, layer, transIdx, new AnimationTransitionData(tr.From, tr.To, tr.Duration, tr.ExitTime, conds)),
            static m => m.Get(I18nKeys.AnimGraphAddCondition));
    }

    private Task RemoveConditionAsync(int layer, int transIdx, int condIdx)
    {
        if (_open is not { File: { } doc } || TryGetTransition(layer, transIdx) is not { } tr)
            return Task.CompletedTask;
        if (condIdx < 0 || condIdx >= tr.Conditions.Count) return Task.CompletedTask;
        var conds = new List<AnimationConditionData>(tr.Conditions);
        conds.RemoveAt(condIdx);
        return CommitGraphEditAsync(
            AnimGraphModel.WithUpdatedTransition(doc, layer, transIdx, new AnimationTransitionData(tr.From, tr.To, tr.Duration, tr.ExitTime, conds)),
            static m => m.Get(I18nKeys.AnimGraphDelete));
    }

    private async Task ReorderTransitionAsync(int layer, int transIdx, int delta)
    {
        if (_open is not { File: { } doc }) return;
        var (next, newIdx) = AnimGraphModel.WithReorderedTransition(doc, layer, transIdx, delta);
        if (newIdx == transIdx) return;
        await CommitGraphEditAsync(
            next,
            delta < 0 ? static m => m.Get(I18nKeys.AnimGraphMoveUp) : static m => m.Get(I18nKeys.AnimGraphMoveDown),
            afterApply: () => _selectedTransition = newIdx,
            onUndo: () => _selectedTransition = transIdx,
            onRedo: () => _selectedTransition = newIdx);
    }

    private UiNode BuildLayerSidebar(BuildContext ctx, AnimationGraphData graph, int layer, AnimationGraphLayerData layerData)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var fields = _options.Fields;

        var floatParamOpts = new List<DropdownOption> { new(string.Empty, msg.Get(I18nKeys.AnimGraphNone)) };
        foreach (var p in graph.Parameters)
        {
            if (p.Type == AnimationParameterType.Float)
                floatParamOpts.Add(new DropdownOption(p.Name, p.Name));
        }

        var rows = new List<UiNode>
        {
            SectionLabel(t, "layer-hdr", msg.Get(I18nKeys.AnimGraphLayerSettings)),
            fields.Text(ctx, new TextFieldSpec(
                Key: $"ag/layer/{layer}/name",
                Label: msg.Get(I18nKeys.AnimGraphLayerName),
                Value: layerData.Name,
                OnEdit: e => EditorAsync.Track(EditFieldAsync(
                    $"ag/layer/{layer}/name",
                    () => TryGetLayer(layer)?.Name ?? layerData.Name,
                    v => UpdateLayerIfPresent(layer, l => l with { Name = v }),
                    m => m.Get(I18nKeys.AnimGraphLayerName),
                    e,
                    planCommit: (assetPath, fromName, _, _, afterGraph) =>
                    {
                        if (layer <= 0 || layer - 1 >= afterGraph.Layers.Count) return default;
                        var actual = afterGraph.Layers[layer - 1].Name;
                        if (string.Equals(fromName, actual, StringComparison.Ordinal)) return default;
                        return new CommitSideEffects(
                            Applied: () =>
                            {
                                AnimGraphModel.RenameLayerPlaces(_store, assetPath, fromName, actual);
                                SavePlaces();
                                Bump();
                            },
                            Undone: () =>
                            {
                                AnimGraphModel.RenameLayerPlaces(_store, assetPath, actual, fromName);
                                SavePlaces();
                            },
                            Redone: () =>
                            {
                                AnimGraphModel.RenameLayerPlaces(_store, assetPath, fromName, actual);
                                SavePlaces();
                            });
                    },
                    previewDocument: false), "animgraph.edit_layer_name"))),
            fields.Dropdown(ctx, new DropdownFieldSpec(
                Key: $"ag/layer/{layer}/blendMode",
                Label: msg.Get(I18nKeys.AnimGraphBlendMode),
                Value: layerData.BlendMode.ToWireName(),
                Options:
                [
                    new("override", msg.Get(I18nKeys.AnimGraphBlendOverride)),
                    new("additive", msg.Get(I18nKeys.AnimGraphBlendAdditive)),
                ],
                OnEdit: e => EditorAsync.Track(EditFieldAsync(
                    $"ag/layer/{layer}/blendMode",
                    () => (TryGetLayer(layer)?.BlendMode ?? layerData.BlendMode).ToWireName(),
                    v => UpdateLayerIfPresent(layer, l => l with { BlendMode = AnimationGraphWireNames.ParseBlendMode(v, "<editor>") }),
                    m => m.Get(I18nKeys.AnimGraphBlendMode),
                    e), "animgraph.edit_layer_blend"))),
            fields.Slider(ctx, new SliderFieldSpec(
                Key: $"ag/layer/{layer}/weight",
                Label: msg.Get(I18nKeys.AnimGraphWeight),
                Value: layerData.Weight,
                Min: 0.0,
                Max: 1.0,
                OnEdit: e => EditorAsync.Track(EditFieldAsync(
                    $"ag/layer/{layer}/weight",
                    () => (double)(TryGetLayer(layer)?.Weight ?? layerData.Weight),
                    v => UpdateLayerIfPresent(layer, l => l with { Weight = (float)v }),
                    m => m.Get(I18nKeys.AnimGraphWeight),
                    e), "animgraph.edit_layer_weight"))),
            fields.Dropdown(ctx, new DropdownFieldSpec(
                Key: $"ag/layer/{layer}/weightParam",
                Label: msg.Get(I18nKeys.AnimGraphWeightParam),
                Value: layerData.WeightParam ?? string.Empty,
                Options: floatParamOpts,
                OnEdit: e => EditorAsync.Track(EditFieldAsync(
                    $"ag/layer/{layer}/weightParam",
                    () => TryGetLayer(layer)?.WeightParam ?? layerData.WeightParam ?? string.Empty,
                    v => UpdateLayerIfPresent(layer, l => l with { WeightParam = string.IsNullOrEmpty(v) ? null : v }),
                    m => m.Get(I18nKeys.AnimGraphWeightParam),
                    e), "animgraph.edit_layer_wparam"))),
            SectionLabel(t, "mask-hdr", msg.Get(I18nKeys.AnimGraphAvatarMask)),
        };

        rows.Add(BuildMaskList(ctx, layer, isInclude: true, layerData.Mask?.Include ?? []));
        rows.Add(BuildMaskList(ctx, layer, isInclude: false, layerData.Mask?.Exclude ?? []));
        return SidebarSection(t, "layer-section", rows);
    }

    private UiNode BuildMaskList(BuildContext ctx, int layer, bool isInclude, IReadOnlyList<string> patterns)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var fields = _options.Fields;
        var tag = isInclude ? "inc" : "exc";
        var label = msg.Get(isInclude ? I18nKeys.AnimGraphMaskInclude : I18nKeys.AnimGraphMaskExclude);

        var rows = new List<UiNode>
        {
            new UiNode
            {
                Key = $"mask-{tag}-title",
                Style = new UiStyle { Color = t.Color.Text.Secondary },
                Text = new UiText(label, EditorControls.TextStyleOf(t.Type.Caption)),
            },
        };

        for (var i = 0; i < patterns.Count; i++)
        {
            var idx = i;
            var pat = patterns[i];
            rows.Add(new UiNode
            {
                Key = $"mask-{tag}-row:{idx}",
                Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, Gap = 4.0 },
                Children =
                [
                    new UiNode
                    {
                        Key = $"mask-{tag}-wrap:{idx}",
                        Style = new UiStyle { FlexGrow = 1.0, MinWidth = 0.0 },
                        Children =
                        [
                            fields.Text(ctx, new TextFieldSpec(
                                Key: $"ag/layer/{layer}/mask/{tag}/{idx}",
                                Label: string.Create(CultureInfo.InvariantCulture, $"#{idx + 1}"),
                                LabelVerbatim: true,
                                Value: pat,
                                OnEdit: e => EditorAsync.Track(EditFieldAsync(
                                    $"ag/layer/{layer}/mask/{tag}/{idx}",
                                    () => TryGetLayer(layer) is { } l && idx < MaskListOf(l, isInclude).Count
                                        ? MaskListOf(l, isInclude)[idx]
                                        : pat,
                                    v => ReplaceMaskPattern(layer, isInclude, idx, v),
                                    _ => label,
                                    e), "animgraph.edit_mask"))),
                        ],
                    },
                    SmallButton(t, $"rm-mask-{tag}:{idx}", string.Empty,
                        () => EditorAsync.Track(RemoveMaskPatternAsync(layer, isInclude, idx), "animgraph.rm_mask"),
                        IconName.Remove),
                ],
            });
        }

        rows.Add(SmallButton(t, $"add-mask-{tag}", msg.Get(I18nKeys.AnimGraphAddPattern),
            () => EditorAsync.Track(AddMaskPatternAsync(layer, isInclude), "animgraph.add_mask"),
            IconName.Add));

        return SubCard(t, $"mask-{tag}-box", rows);
    }

    private static IReadOnlyList<string> MaskListOf(AnimationGraphLayerData layer, bool isInclude) =>
        isInclude ? (layer.Mask?.Include ?? []) : (layer.Mask?.Exclude ?? []);

    private AnimationGraphData? ReplaceMaskPattern(int layer, bool isInclude, int idx, string value)
    {
        if (_open?.File is not { } doc || TryGetLayer(layer) is not { } cur) return null;
        var inc = new List<string>(cur.Mask?.Include ?? []);
        var exc = new List<string>(cur.Mask?.Exclude ?? []);
        var list = isInclude ? inc : exc;
        if (idx < 0 || idx >= list.Count) return null;
        list[idx] = value;
        return AnimGraphModel.WithUpdatedLayer(doc, layer, l => l with { Mask = new AnimationGraphMaskData(inc, exc) });
    }

    private Task AddMaskPatternAsync(int layer, bool isInclude)
    {
        if (_open is not { File: { } doc }) return Task.CompletedTask;
        var next = AnimGraphModel.WithUpdatedLayer(doc, layer, l =>
        {
            var inc = new List<string>(l.Mask?.Include ?? []);
            var exc = new List<string>(l.Mask?.Exclude ?? []);
            (isInclude ? inc : exc).Add("*");
            return l with { Mask = new AnimationGraphMaskData(inc, exc) };
        });
        return CommitGraphEditAsync(next, static m => m.Get(I18nKeys.AnimGraphAddPattern));
    }

    private Task RemoveMaskPatternAsync(int layer, bool isInclude, int idx)
    {
        if (_open is not { File: { } doc }) return Task.CompletedTask;
        var next = AnimGraphModel.WithUpdatedLayer(doc, layer, l =>
        {
            var inc = new List<string>(l.Mask?.Include ?? []);
            var exc = new List<string>(l.Mask?.Exclude ?? []);
            var list = isInclude ? inc : exc;
            if (idx >= 0 && idx < list.Count) list.RemoveAt(idx);
            return l with { Mask = new AnimationGraphMaskData(inc, exc) };
        });
        return CommitGraphEditAsync(next, static m => m.Get(I18nKeys.AnimGraphDelete));
    }

    private UiNode BuildParametersSidebar(BuildContext ctx, AnimationGraphData graph)
    {
        var t = ctx.Tokens;
        var msg = ctx.Messages;
        var fields = _options.Fields;
        var liveControls = _playing && _target is ControllerTarget;

        var rows = new List<UiNode>
        {
            SectionLabel(t, "params-hdr", msg.Get(I18nKeys.AnimGraphParameters)),
        };

        var typeOpts = new DropdownOption[]
        {
            new("float", "float"),
            new("bool", "bool"),
            new("trigger", "trigger"),
        };

        for (var i = 0; i < graph.Parameters.Count; i++)
        {
            var p = graph.Parameters[i];
            var pName = p.Name;

            if (liveControls)
            {
                var liveVal = _runtime is not null && _runtime.Parameters.TryGetValue(pName, out var rv) ? rv : p.DefaultValue;
                if (p.Type == AnimationParameterType.Trigger)
                {
                    rows.Add(new UiNode
                    {
                        Key = $"live-param:{pName}",
                        Style = new UiStyle { FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center, JustifyContent = JustifyContent.SpaceBetween, Gap = 6.0 },
                        Children =
                        [
                            new UiNode
                            {
                                Key = $"live-label:{pName}",
                                Style = new UiStyle { Color = t.Color.Text.Primary },
                                Text = new UiText(pName, EditorControls.TextStyleOf(t.Type.Body), Verbatim: true),
                            },
                            SmallButton(t, $"trigger:{pName}", msg.Get(I18nKeys.AnimGraphFireTrigger),
                                () => EditorAsync.Track(SetRuntimeParameterAsync(pName, JsonValue.Create(true)), "animgraph.fire_trigger"),
                                IconName.Play),
                        ],
                    });
                }
                else if (p.Type == AnimationParameterType.Bool)
                {
                    rows.Add(fields.Checkbox(ctx, new FieldSpec<bool>(
                        Key: $"ag/live/{pName}",
                        Label: pName,
                        LabelVerbatim: true,
                        Value: liveVal != 0.0,
                        OnEdit: e =>
                        {
                            var next = e.Apply(liveVal != 0.0);
                            EditorAsync.Track(SetRuntimeParameterAsync(pName, JsonValue.Create(next)), "animgraph.live_bool");
                        })));
                }
                else
                {
                    rows.Add(fields.Slider(ctx, new SliderFieldSpec(
                        Key: $"ag/live/{pName}",
                        Label: pName,
                        LabelVerbatim: true,
                        Value: liveVal,
                        Min: -10.0,
                        Max: 10.0,
                        OnEdit: e =>
                        {
                            var next = e.Apply(liveVal);
                            EditorAsync.Track(SetRuntimeParameterAsync(pName, JsonValue.Create(next)), "animgraph.live_float");
                        })));
                }
                continue;
            }

            var pRows = new List<UiNode>
            {
                fields.Text(ctx, new TextFieldSpec(
                    Key: $"ag/param/{pName}/name",
                    Label: msg.Get(I18nKeys.AnimGraphStateName),
                    Value: p.Name,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        $"ag/param/{pName}/name",
                        () => pName,
                        v => UpdateParamIfPresent(pName, cur => cur with { Name = v }),
                        m => m.Get(I18nKeys.AnimGraphParam),
                        e,
                        previewDocument: false), "animgraph.rename_param"))),
                fields.Dropdown(ctx, new DropdownFieldSpec(
                    Key: $"ag/param/{pName}/type",
                    Label: msg.Get(I18nKeys.AnimGraphParamType),
                    Value: p.Type.ToWireName(),
                    Options: typeOpts,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        $"ag/param/{pName}/type",
                        () => (TryGetParam(pName)?.Type ?? p.Type).ToWireName(),
                        v => UpdateParamIfPresent(pName, cur => cur with { Type = AnimationGraphWireNames.ParseParameterType(v, "<editor>") }),
                        m => m.Get(I18nKeys.AnimGraphParamType),
                        e), "animgraph.edit_param_type"))),
            };

            if (p.Type == AnimationParameterType.Float)
            {
                pRows.Add(fields.Number(ctx, new NumberFieldSpec(
                    Key: $"ag/param/{pName}/def",
                    Label: msg.Get(I18nKeys.AnimGraphDefaultValue),
                    Value: p.DefaultValue,
                    Number: new NumberSpec(Step: 0.1),
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        $"ag/param/{pName}/def",
                        () => (double)(TryGetParam(pName)?.DefaultValue ?? p.DefaultValue),
                        v => UpdateParamIfPresent(pName, cur => cur with { DefaultValue = (float)v }),
                        m => m.Get(I18nKeys.AnimGraphDefaultValue),
                        e), "animgraph.edit_param_def"))));
            }
            else if (p.Type == AnimationParameterType.Bool)
            {
                pRows.Add(fields.Checkbox(ctx, new FieldSpec<bool>(
                    Key: $"ag/param/{pName}/def",
                    Label: msg.Get(I18nKeys.AnimGraphDefaultValue),
                    Value: p.DefaultValue != 0f,
                    OnEdit: e => EditorAsync.Track(EditFieldAsync(
                        $"ag/param/{pName}/def",
                        () => (TryGetParam(pName)?.DefaultValue ?? p.DefaultValue) != 0f,
                        v => UpdateParamIfPresent(pName, cur => cur with { DefaultValue = v ? 1f : 0f }),
                        m => m.Get(I18nKeys.AnimGraphDefaultValue),
                        e), "animgraph.edit_param_def_bool"))));
            }

            pRows.Add(SmallButton(t, $"rm-param:{pName}", msg.Get(I18nKeys.AnimGraphDelete),
                () => EditorAsync.Track(RemoveParameterAsync(pName), "animgraph.rm_param"),
                IconName.Delete));
            rows.Add(SubCard(t, $"param-card:{pName}", pRows));
        }

        if (!liveControls)
        {
            var canAdd = graph.Parameters.Count < AnimationGraphCodec.MaxParameters;
            rows.Add(SmallButton(t, "add-param", msg.Get(I18nKeys.AnimGraphAddParameter),
                canAdd ? () => EditorAsync.Track(AddParameterAsync(), "animgraph.add_param") : null,
                IconName.Add));
        }

        return SidebarSection(t, "params-section", rows);
    }

    private Task AddParameterAsync()
    {
        if (_open is not { File: { } doc }) return Task.CompletedTask;
        var (next, added) = AnimGraphModel.WithAddedParameter(doc);
        if (added is null) return Task.CompletedTask;
        return CommitGraphEditAsync(next, static m => m.Get(I18nKeys.AnimGraphAddParameter));
    }

    private Task RemoveParameterAsync(string name)
    {
        if (_open is not { File: { } doc }) return Task.CompletedTask;
        return CommitGraphEditAsync(
            AnimGraphModel.WithRemovedParameter(doc, name),
            static m => m.Get(I18nKeys.AnimGraphDelete));
    }

    // ---- Pointer & context menu interaction ----

    private void HandlePointerDown(
        UiPointerEvent e,
        AnimationGraphData graph,
        int layer,
        List<AnimTransitionCurve> curves,
        AnimView v)
    {
        if (e.Button == 1 || (e.Button == 0 && (e.Modifiers & InputModifier.Alt) != 0))
        {
            _gesture = new PanGesture();
            return;
        }
        if (e.Button != 0) return;

        var screenPt = LocalPoint(e.X, e.Y);
        var graphPt = AnimGraphModel.ToGraph(v, screenPt);
        var states = AnimGraphModel.StatesOf(graph, layer);
        var hasAny = AnimGraphModel.HasAnyStateTransitions(AnimGraphModel.TransitionsOf(graph, layer));

        // 1. Check outgoing connect pin hit on any state card.
        foreach (var st in states)
        {
            var pinScreen = AnimGraphModel.ToScreen(v, AnimGraphModel.ConnectPinPoint(st.Name, PositionOf(graph, layer, st.Name)));
            if (double.Hypot(screenPt.X - pinScreen.X, screenPt.Y - pinScreen.Y) <= ConnectPinRadius)
            {
                _gesture = new ConnectGesture(st.Name, screenPt);
                Bump();
                return;
            }
        }

        // 2. Check node card hit.
        var hitNode = AnimGraphModel.NodeAt(states, hasAny, id => PositionOf(graph, layer, id), graphPt);
        if (hitNode is not null)
        {
            _selectedTransition = -1;
            if ((e.Modifiers & (InputModifier.Control | InputModifier.Meta)) != 0)
                _selection = SelectionOps.WithToggled(_selection, hitNode, StringComparer.Ordinal);
            else if (!_selection.Contains(hitNode, StringComparer.Ordinal))
                _selection = SelectionOps.Of([hitNode], comparer: StringComparer.Ordinal);

            var layerKey = AnimGraphModel.LayerKey(graph, layer);
            var before = _open is not null
                ? new Dictionary<string, AnimVec2>(LayerPlacesOf(_open.Path, layerKey), StringComparer.Ordinal)
                : new Dictionary<string, AnimVec2>(StringComparer.Ordinal);
            var starts = new Dictionary<string, AnimVec2>(StringComparer.Ordinal);
            foreach (var id in _selection.Ids)
                starts[id] = PositionOf(graph, layer, id);
            _gesture = new MoveGesture(layerKey, graphPt, starts, before);
            Bump();
            return;
        }

        // 3. Check transition curve hit.
        var hitTrans = AnimGraphModel.TransitionAt(curves, screenPt, TransitionHitPx);
        if (hitTrans >= 0)
        {
            _selection = Selection<string>.Empty;
            _selectedTransition = hitTrans;
            Bump();
            return;
        }

        // 4. Empty canvas click: clear selection and pan.
        _selection = Selection<string>.Empty;
        _selectedTransition = -1;
        _gesture = new PanGesture();
        Bump();
    }

    private void HandleDrag(UiDragEvent e, AnimationGraphData graph, int layer, AnimView v)
    {
        switch (_gesture)
        {
            case PanGesture:
                SetView(graph, layer, new AnimView(v.X + e.Dx, v.Y + e.Dy, v.Zoom));
                break;

            case MoveGesture mg when _open is not null:
            {
                var pt = AnimGraphModel.ToGraph(v, LocalPoint(e.X, e.Y));
                var dx = pt.X - mg.Start.X;
                var dy = pt.Y - mg.Start.Y;
                if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5) mg.Moved = true;
                var map = LayerPlacesOf(_open.Path, mg.LayerKey);
                foreach (var (id, start) in mg.Starts)
                    map[id] = new AnimVec2(Math.Round(start.X + dx), Math.Round(start.Y + dy));
                Bump();
                break;
            }

            case ConnectGesture cg:
                cg.At = LocalPoint(e.X, e.Y);
                Bump();
                break;
        }
    }

    private void HandlePointerUp(AnimationGraphData graph, int layer, AnimView v)
    {
        var g = _gesture;
        _gesture = null;
        if (g is MoveGesture { Moved: true } mg && _open is not null)
        {
            CommitPlaces(_open.Path, mg.LayerKey, mg.Before, LayerPlacesOf(_open.Path, mg.LayerKey));
        }
        else if (g is ConnectGesture cg && _open is { File: { } doc })
        {
            var dropGraph = AnimGraphModel.ToGraph(v, cg.At);
            var target = AnimGraphModel.NodeAt(AnimGraphModel.StatesOf(doc, layer), includeAnyState: false, id => PositionOf(doc, layer, id), dropGraph);
            if (target is not null && !string.Equals(target, AnimGraphModel.AnyStateId, StringComparison.Ordinal))
            {
                var (next, newIdx) = AnimGraphModel.WithAddedTransition(doc, layer, cg.FromState, target, duration: 0.2f);
                if (newIdx >= 0)
                {
                    EditorAsync.Track(CommitGraphEditAsync(
                        next,
                        static m => m.Get(I18nKeys.AnimGraphAddTransition),
                        afterApply: () =>
                        {
                            _selection = Selection<string>.Empty;
                            _selectedTransition = newIdx;
                        }), "animgraph.drag_transition");
                }
            }
            Bump();
        }
        else if (g is not null)
        {
            Bump();
        }
    }

    private void OpenCanvasContextMenu(UiPointerEvent e, AnimationGraphData graph, int layer, AnimView v)
    {
        var graphPt = AnimGraphModel.ToGraph(v, LocalPoint(e.X, e.Y));
        var hit = AnimGraphModel.NodeAt(AnimGraphModel.StatesOf(graph, layer), includeAnyState: false, id => PositionOf(graph, layer, id), graphPt);
        var entries = new List<MenuEntry>();
        if (hit is not null)
        {
            _selection = SelectionOps.Of([hit], comparer: StringComparer.Ordinal);
            _selectedTransition = -1;
            Bump();
            entries.Add(new MenuCommand("animgraph.set-default-state"));
            entries.Add(new MenuCommand("animgraph.add-transition"));
            entries.Add(new MenuSeparator());
            entries.Add(new MenuCommand("animgraph.delete"));
        }
        else
        {
            entries.Add(new MenuCommand("animgraph.add-state"));
            entries.Add(new MenuCommand("animgraph.add-transition"));
            entries.Add(new MenuSeparator());
            entries.Add(new MenuCommand("animgraph.frame-all"));
        }
        _options.Menus.Context(entries, e.X, e.Y);
    }

    // ---- Command registration (8 animgraph.* commands) ----

    private Func<MessageCatalog, string>? NeedsGraph() =>
        _open is { HasFile: true } ? null : static m => m.Get(I18nKeys.AnimGraphRequiresGraph);

    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _registry = commands;

        commands.Register(new EditorCommand(
            Id: "animgraph.open",
            Title: static m => m.Get(I18nKeys.AnimGraphOpen),
            Run: async (ctx, args) =>
            {
                var path = ((JsonObject)args!)["path"]!.GetValue<string>();
                if (commands.Get($"panel.focus.{PanelIds.AnimGraph}") is not null)
                    await commands.RunAsync($"panel.focus.{PanelIds.AnimGraph}", null, ctx.Source, interactive: false);
                LoadCore(path, autoLinked: false);
                return null;
            })
        {
            Icon = IconName.Animation,
            ParamsSchema = OpenArgsSchema,
            Ask = async ctx =>
            {
                await _options.Assets.PullAsync();
                var items = ProjectGraphPaths().Select(p => new QuickPickItem<string>(
                    Id: p,
                    Value: p,
                    Label: _ => _options.Assets.NameOf(p),
                    Tooltip: _ => p,
                    Icon: IconName.Animation)).ToArray();
                var (picked, path) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
                    Placeholder: static m => m.Get(I18nKeys.AnimGraphSearchGraphs),
                    ActiveId: _open?.Path,
                    Items: items));
                return picked && path is not null ? (true, new JsonObject { ["path"] = path }) : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "animgraph.new",
            Title: static m => m.Get(I18nKeys.AnimGraphNew),
            Run: async (ctx, args) =>
            {
                var raw = ((JsonObject)args!)["path"]!.GetValue<string>().Trim();
                var path = raw.EndsWith(AssetSuffixes.AnimGraph, StringComparison.OrdinalIgnoreCase)
                    ? raw
                    : raw + AssetSuffixes.AnimGraph;
                var fresh = AnimGraphModel.DefaultGraph(DefaultProjectClipRef());
                await _options.Main.CallAsync("asset.write", new JsonObject
                {
                    ["path"] = path,
                    ["json"] = AnimGraphModel.ToJson(fresh),
                });
                if (_options.RelistAssets is not null)
                    await _options.RelistAssets();
                LoadCore(path, autoLinked: false);
                if (commands.Get($"panel.focus.{PanelIds.AnimGraph}") is not null)
                    await commands.RunAsync($"panel.focus.{PanelIds.AnimGraph}", null, ctx.Source, interactive: false);
                ctx.Status(m => m.Format(I18nKeys.AnimGraphCreatedGraph, ("name", _options.Assets.NameOf(path))));
                return new JsonObject { ["path"] = path };
            })
        {
            Icon = IconName.Add,
            ParamsSchema = NewArgsSchema,
            Ask = async ctx =>
            {
                var folder = string.IsNullOrWhiteSpace(_options.AssetsDir?.Invoke()) ? "assets" : _options.AssetsDir!()!.TrimEnd('/');
                var name = await ctx.InputBoxAsync(new InputBoxSpec(
                    Placeholder: static m => m.Get(I18nKeys.AnimGraphNewGraphName),
                    Value: "character"));
                if (string.IsNullOrWhiteSpace(name)) return (false, null);
                var clean = name.Trim();
                if (!clean.EndsWith(AssetSuffixes.AnimGraph, StringComparison.OrdinalIgnoreCase))
                    clean += AssetSuffixes.AnimGraph;
                var path = clean.Contains('/', StringComparison.Ordinal) ? clean : $"{folder}/{clean}";
                return (true, new JsonObject { ["path"] = path });
            },
        });

        commands.Register(new EditorCommand(
            Id: "animgraph.add-state",
            Title: static m => m.Get(I18nKeys.AnimGraphAddState),
            Run: async (ctx, args) =>
            {
                if (_open is not { File: { } doc } openDoc) return null;
                var obj = args as JsonObject;
                var layer = obj is not null && JsonNodeHelpers.TryGetInt64(obj["layer"], out var li)
                    ? AnimGraphModel.ClampLayer(doc, (int)li)
                    : AnimGraphModel.ClampLayer(doc, _activeLayer);
                var desiredName = obj is not null && JsonNodeHelpers.TryGetString(obj["name"], out var ns) ? ns : null;
                var kindStr = obj is not null && JsonNodeHelpers.TryGetString(obj["kind"], out var ks) ? ks : "clip";
                var clipRef = obj is not null && JsonNodeHelpers.TryGetString(obj["clip"], out var cs) ? cs : DefaultProjectClipRef();

                var assetPath = openDoc.Path;
                var (next, created) = AnimGraphModel.WithAddedState(doc, layer, desiredName, WireToKind(kindStr), clipRef);
                var ok = await openDoc.CommitAsync(next, ctx.Group, new CommitOptions(
                    Applied: () =>
                    {
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                        {
                            _activeLayer = layer;
                            _selection = SelectionOps.Of([created], comparer: StringComparer.Ordinal);
                            _selectedTransition = -1;
                        }
                        Bump();
                    },
                    Undone: () =>
                    {
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                            ClampUiSelection(doc);
                    },
                    Redone: () =>
                    {
                        if (!string.Equals(_open?.Path, assetPath, StringComparison.Ordinal)) return;
                        _selection = SelectionOps.Of([created], comparer: StringComparer.Ordinal);
                        _selectedTransition = -1;
                    }));
                return ok ? new JsonObject { ["state"] = created } : null;
            })
        {
            Icon = IconName.Add,
            ParamsSchema = AddStateArgsSchema,
            Enabled = _ => NeedsGraph(),
            Ask = async ctx =>
            {
                var (picked, kind) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
                    Placeholder: static m => m.Get(I18nKeys.AnimGraphPickStateKind),
                    Items:
                    [
                        new("clip", "clip", static m => m.Get(I18nKeys.AnimGraphKindClip), Icon: IconName.Animation),
                        new("1d", "1d", static m => m.Get(I18nKeys.AnimGraphKindBlend1D), Icon: IconName.Animation),
                        new("2d", "2d", static m => m.Get(I18nKeys.AnimGraphKindBlend2D), Icon: IconName.Animation),
                    ]));
                return picked && kind is not null ? (true, new JsonObject { ["kind"] = kind }) : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "animgraph.add-transition",
            Title: static m => m.Get(I18nKeys.AnimGraphAddTransition),
            Run: async (ctx, args) =>
            {
                if (_open is not { File: { } doc } openDoc) return null;
                var obj = (JsonObject)args!;
                var layer = JsonNodeHelpers.TryGetInt64(obj["layer"], out var li)
                    ? AnimGraphModel.ClampLayer(doc, (int)li)
                    : AnimGraphModel.ClampLayer(doc, _activeLayer);
                var from = obj["from"]!.GetValue<string>();
                var to = obj["to"]!.GetValue<string>();
                var duration = JsonNodeHelpers.TryGetDouble(obj["duration"], out var dur) ? (float)dur : 0.2f;
                float? exitTime = JsonNodeHelpers.TryGetDouble(obj["exitTime"], out var et) ? (float)et : null;

                var assetPath = openDoc.Path;
                var (next, newIdx) = AnimGraphModel.WithAddedTransition(doc, layer, from, to, duration, exitTime);
                if (newIdx < 0)
                    throw new InvalidOperationException($"Cannot add transition from \"{from}\" to \"{to}\".");
                var ok = await openDoc.CommitAsync(next, ctx.Group, new CommitOptions(
                    Applied: () =>
                    {
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                        {
                            _activeLayer = layer;
                            _selection = Selection<string>.Empty;
                            _selectedTransition = newIdx;
                        }
                        Bump();
                    },
                    Undone: () =>
                    {
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                            ClampUiSelection(doc);
                    },
                    Redone: () =>
                    {
                        if (!string.Equals(_open?.Path, assetPath, StringComparison.Ordinal)) return;
                        _selection = Selection<string>.Empty;
                        _selectedTransition = newIdx;
                    }));
                return ok ? new JsonObject { ["index"] = newIdx } : null;
            })
        {
            Icon = IconName.ChevronRight,
            ParamsSchema = AddTransitionArgsSchema,
            Enabled = _ => NeedsGraph(),
            Ask = async ctx =>
            {
                if (_open is not { File: { } doc }) return (false, null);
                var layer = AnimGraphModel.ClampLayer(doc, _activeLayer);
                var states = AnimGraphModel.StatesOf(doc, layer);
                var fromItems = new List<QuickPickItem<string>>(states.Count + 1)
                {
                    new(AnimGraphModel.AnyStateId, AnimGraphModel.AnyStateId, static m => m.Get(I18nKeys.AnimGraphAnyState)),
                };
                foreach (var s in states)
                    fromItems.Add(new QuickPickItem<string>(s.Name, s.Name, _ => s.Name));
                var (pickedFrom, from) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
                    Placeholder: static m => m.Get(I18nKeys.AnimGraphPickFromState),
                    ActiveId: _selection.Active,
                    Items: fromItems));
                if (!pickedFrom || from is null) return (false, null);

                var toItems = states.Select(s => new QuickPickItem<string>(s.Name, s.Name, _ => s.Name)).ToArray();
                var (pickedTo, to) = await ctx.QuickPickAsync(new QuickPickSpec<string>(
                    Placeholder: static m => m.Get(I18nKeys.AnimGraphPickToState),
                    Items: toItems));
                return pickedTo && to is not null
                    ? (true, new JsonObject { ["from"] = from, ["to"] = to, ["duration"] = 0.2 })
                    : (false, null);
            },
        });

        commands.Register(new EditorCommand(
            Id: "animgraph.delete",
            Title: static m => m.Get(I18nKeys.AnimGraphDelete),
            Run: async (ctx, args) =>
            {
                if (_open is not { File: { } doc } openDoc) return null;
                var obj = args as JsonObject;
                var layer = obj is not null && JsonNodeHelpers.TryGetInt64(obj["layer"], out var li)
                    ? AnimGraphModel.ClampLayer(doc, (int)li)
                    : AnimGraphModel.ClampLayer(doc, _activeLayer);

                var assetPath = openDoc.Path;
                if (obj is not null && JsonNodeHelpers.TryGetInt64(obj["transition"], out var explicitTrans))
                {
                    var next = AnimGraphModel.WithRemovedTransition(doc, layer, (int)explicitTrans);
                    await openDoc.CommitAsync(next, ctx.Group, new CommitOptions(Applied: () =>
                    {
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                            _selectedTransition = -1;
                        Bump();
                    }));
                    return null;
                }

                if (obj?["states"] is JsonArray statesArr)
                {
                    var names = new List<string>(statesArr.Count);
                    foreach (var item in statesArr)
                    {
                        if (JsonNodeHelpers.TryGetString(item, out var s)) names.Add(s);
                    }
                    var next = AnimGraphModel.WithRemovedStates(doc, layer, names);
                    await openDoc.CommitAsync(next, ctx.Group, new CommitOptions(Applied: () =>
                    {
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                            ClampUiSelection(openDoc.File ?? next);
                        Bump();
                    }));
                    return null;
                }

                if (_selectedTransition >= 0)
                {
                    var next = AnimGraphModel.WithRemovedTransition(doc, layer, _selectedTransition);
                    await openDoc.CommitAsync(next, ctx.Group, new CommitOptions(Applied: () =>
                    {
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                            _selectedTransition = -1;
                        Bump();
                    }));
                    return null;
                }

                if (_selection.Count > 0)
                {
                    var next = AnimGraphModel.WithRemovedStates(doc, layer, _selection.Ids);
                    await openDoc.CommitAsync(next, ctx.Group, new CommitOptions(Applied: () =>
                    {
                        if (string.Equals(_open?.Path, assetPath, StringComparison.Ordinal))
                            _selection = Selection<string>.Empty;
                        Bump();
                    }));
                    return null;
                }

                throw new InvalidOperationException("No selected Animation Graph state or transition to delete.");
            })
        {
            Icon = IconName.Delete,
            ParamsSchema = DeleteArgsSchema,
            Enabled = ctx => NeedsGraph() ?? (
                !ctx.Interactive || _selectedTransition >= 0 || _selection.Ids.Any(id => !string.Equals(id, AnimGraphModel.AnyStateId, StringComparison.Ordinal))
                    ? null
                    : static m => m.Get(I18nKeys.AnimGraphRequiresSelection)),
        });

        commands.Register(new EditorCommand(
            Id: "animgraph.move-node",
            Title: static m => m.Get(I18nKeys.AnimGraphMoveNode),
            Run: (ctx, args) =>
            {
                if (_open is not { File: { } doc } openDoc) return Task.FromResult<JsonNode?>(null);
                var obj = (JsonObject)args!;
                var layer = JsonNodeHelpers.TryGetInt64(obj["layer"], out var li)
                    ? AnimGraphModel.ClampLayer(doc, (int)li)
                    : AnimGraphModel.ClampLayer(doc, _activeLayer);
                var stateName = obj["state"]!.GetValue<string>();
                var x = JsonNodeHelpers.TryGetDouble(obj["x"], out var xv) ? xv : 0.0;
                var y = JsonNodeHelpers.TryGetDouble(obj["y"], out var yv) ? yv : 0.0;

                var states = AnimGraphModel.StatesOf(doc, layer);
                var exists = string.Equals(stateName, AnimGraphModel.AnyStateId, StringComparison.Ordinal) ||
                    states.Any(s => string.Equals(s.Name, stateName, StringComparison.Ordinal));
                if (!exists)
                    throw new InvalidOperationException($"The Animation Graph layer has no state \"{stateName}\".");

                var layerKey = AnimGraphModel.LayerKey(doc, layer);
                var before = new Dictionary<string, AnimVec2>(LayerPlacesOf(openDoc.Path, layerKey), StringComparer.Ordinal);
                var after = new Dictionary<string, AnimVec2>(before, StringComparer.Ordinal)
                {
                    [stateName] = new AnimVec2(Math.Round(x), Math.Round(y)),
                };
                CommitPlaces(openDoc.Path, layerKey, before, after, ctx.Group);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = MoveNodeArgsSchema,
            Enabled = _ => NeedsGraph(),
        });

        commands.Register(new EditorCommand(
            Id: "animgraph.set-default-state",
            Title: static m => m.Get(I18nKeys.AnimGraphSetDefaultState),
            Run: async (ctx, args) =>
            {
                if (_open is not { File: { } doc } openDoc) return null;
                var obj = args as JsonObject;
                var layer = obj is not null && JsonNodeHelpers.TryGetInt64(obj["layer"], out var li)
                    ? AnimGraphModel.ClampLayer(doc, (int)li)
                    : AnimGraphModel.ClampLayer(doc, _activeLayer);
                var stateName = obj is not null && JsonNodeHelpers.TryGetString(obj["state"], out var s)
                    ? s
                    : _selection.Active;
                if (string.IsNullOrWhiteSpace(stateName) ||
                    !AnimGraphModel.StatesOf(doc, layer).Any(st => string.Equals(st.Name, stateName, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException($"The Animation Graph layer has no state \"{stateName}\".");
                }
                var next = AnimGraphModel.WithDefaultState(doc, layer, stateName);
                if (!await openDoc.CommitAsync(next, ctx.Group, new CommitOptions(Applied: Bump)))
                    return null;
                return new JsonObject { ["defaultState"] = stateName };
            })
        {
            Icon = IconName.Favorite,
            ParamsSchema = SetDefaultArgsSchema,
            Enabled = ctx => NeedsGraph() ?? (
                !ctx.Interactive || (_selection.Active is { } a && !string.Equals(a, AnimGraphModel.AnyStateId, StringComparison.Ordinal))
                    ? null
                    : static m => m.Get(I18nKeys.AnimGraphRequiresState)),
        });

        commands.Register(new EditorCommand(
            Id: "animgraph.frame-all",
            Title: static m => m.Get(I18nKeys.AnimGraphFrameAll),
            Run: (_, _) =>
            {
                FrameAll();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.FrameSelection,
            Enabled = _ => NeedsGraph(),
        });
    }

    // ---- Small UI primitives ----

    private static string KindToWire(AnimationStateKind kind) => kind switch
    {
        AnimationStateKind.Blend1D => "1d",
        AnimationStateKind.Blend2D => "2d",
        _ => "clip",
    };

    private static AnimationStateKind WireToKind(string? wire) => wire switch
    {
        "1d" => AnimationStateKind.Blend1D,
        "2d" => AnimationStateKind.Blend2D,
        _ => AnimationStateKind.Clip,
    };

    private static UiText ScaledText(DesignTokens t, bool caption, string content, double zoom = 1.0, bool verbatim = false)
    {
        var style = EditorControls.TextStyleOf(caption ? t.Type.Caption : t.Type.Body);
        return new UiText(
            content,
            style with { Size = style.Size * zoom, LineHeight = style.LineHeight * zoom },
            Verbatim: verbatim);
    }

    private static (double X, double Y)[] ToTuples(AnimVec2[] pts)
    {
        var arr = new (double X, double Y)[pts.Length];
        for (var i = 0; i < pts.Length; i++) arr[i] = (pts[i].X, pts[i].Y);
        return arr;
    }

    private static List<UiVectorStroke> BuildGrid(DesignTokens t, AnimView v, double width, double height)
    {
        var step = 16.0 * v.Zoom;
        while (step < 8.0) step *= 4.0;
        var (r, g, b, a) = t.Color.Border.Subtle;
        var minor = new UiColor(r, g, b, a * 0.5f);
        var lines = new List<UiVectorStroke>();

        var firstX = (int)Math.Floor(-v.X / step);
        for (var i = firstX; i * step + v.X <= width; i++)
        {
            var px = Math.Round(i * step + v.X);
            lines.Add(new UiVectorStroke(
                [(px, 0.0), (px, height)],
                Width: t.Stroke.Hairline,
                Color: i % 4 == 0 ? t.Color.Border.Subtle : minor,
                Cap: UiStrokeCap.Butt));
        }

        var firstY = (int)Math.Floor(-v.Y / step);
        for (var i = firstY; i * step + v.Y <= height; i++)
        {
            var py = Math.Round(i * step + v.Y);
            lines.Add(new UiVectorStroke(
                [(0.0, py), (width, py)],
                Width: t.Stroke.Hairline,
                Color: i % 4 == 0 ? t.Color.Border.Subtle : minor,
                Cap: UiStrokeCap.Butt));
        }
        return lines;
    }

    private static UiNode SectionLabel(DesignTokens t, string key, string text) =>
        new()
        {
            Key = key,
            Style = new UiStyle { Color = t.Color.Text.Primary },
            Text = new UiText(text, EditorControls.TextStyleOf(t.Type.Heading)),
        };

    private static UiNode SidebarSection(DesignTokens t, string key, List<UiNode> children) =>
        new()
        {
            Key = key,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                Gap = 6.0,
                Padding = Edges.All(8.0),
                Radius = t.Radius.Md,
                Background = t.Color.Surface.Panel,
                Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Subtle),
            },
            Children = children,
        };

    private static UiNode SubCard(DesignTokens t, string key, List<UiNode> children) =>
        new()
        {
            Key = key,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                Gap = 4.0,
                Padding = Edges.All(6.0),
                Radius = t.Radius.Sm,
                Background = t.Color.Surface.Raised,
                Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Subtle),
            },
            Children = children,
        };

    private static UiNode SmallButton(
        DesignTokens t,
        string key,
        string label,
        Action? onClick,
        IconName? icon = null,
        bool verbatim = false)
    {
        var enabled = onClick is not null;
        var fg = enabled ? t.Color.Text.Primary : t.Color.Text.Disabled;
        var children = new List<UiNode>(2);
        if (icon.HasValue)
            children.Add(EditorControls.IconNode($"{key}-ico", icon.Value, 12, new UiStyle { Color = fg }));
        if (label.Length > 0)
        {
            children.Add(new UiNode
            {
                Key = $"{key}-lbl",
                Style = new UiStyle { Color = fg },
                Text = new UiText(label, EditorControls.TextStyleOf(t.Type.Caption), Verbatim: verbatim),
            });
        }
        return new UiNode
        {
            Key = key,
            Role = UiRole.Button,
            Name = label,
            States = new UiStates { Disabled = !enabled },
            Style = new UiStyle
            {
                Height = 24.0,
                Padding = Edges.Symmetric(2.0, 8.0),
                FlexDirection = FlexDirection.Row,
                AlignItems = AlignItems.Center,
                JustifyContent = JustifyContent.Center,
                Gap = 4.0,
                Radius = t.Radius.Sm,
                Background = t.Color.Surface.Overlay,
                Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
            },
            Children = children,
            OnClick = onClick is null ? null : _ => onClick(),
        };
    }
}
