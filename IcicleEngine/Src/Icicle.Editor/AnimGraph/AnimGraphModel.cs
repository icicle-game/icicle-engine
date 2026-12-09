using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Editor.AnimGraph;

public readonly record struct AnimVec2(double X, double Y);

public readonly record struct AnimView(double X, double Y, double Zoom);

public sealed record AnimTransitionCurve(
    int TransitionIndex,
    AnimationTransitionData Transition,
    AnimVec2[] Points,
    AnimVec2 MidPoint,
    AnimVec2 ArrowTip,
    AnimVec2 ArrowLeft,
    AnimVec2 ArrowRight);

public sealed class AnimGraphStoreData(
    Dictionary<string, Dictionary<string, Dictionary<string, AnimVec2>>> places,
    List<string> recent)
{
    public Dictionary<string, Dictionary<string, Dictionary<string, AnimVec2>>> Places { get; } = places;
    public List<string> Recent { get; } = recent;
}

/// <summary>
/// Pure immutable Animation Graph editor model, <c>.animgraph</c> TOML codec wrapper,
/// transition curve geometry, and per-layer layout persistence.
/// </summary>
public static class AnimGraphModel
{
    public const string GraphKind = AnimationGraphCodec.KindId;
    public const string ClipKind = "icicle.animationClip";
    public const string DefaultClipRef = "icicle.animationClip:idle.anim";
    public const string BaseLayerKey = "base";
    public const string AnyStateId = "*";

    public const double NodeWidth = 176.0;
    public const double NodeHeight = 68.0;
    public const double HeaderHeight = 28.0;
    public const double AnyStateWidth = 128.0;
    public const double AnyStateHeight = 44.0;
    public const double ColumnStride = 240.0;
    public const double RowStride = 116.0;
    public const double MinZoom = 0.25;
    public const double MaxZoom = 2.0;
    public const int MaxRecent = 6;

    public static string NormalizeClipRef(string? raw, string? fallback = null)
    {
        var candidate = string.IsNullOrWhiteSpace(raw) ? fallback : raw;
        if (string.IsNullOrWhiteSpace(candidate))
            return DefaultClipRef;
        var trimmed = candidate.Trim();
        if (trimmed.Contains(':', StringComparison.Ordinal))
        {
            var colon = trimmed.IndexOf(':', StringComparison.Ordinal);
            var target = trimmed[(colon + 1)..].Trim();
            if (target.Length == 0)
                return string.IsNullOrWhiteSpace(fallback) ? DefaultClipRef : NormalizeClipRef(fallback);
            return $"{ClipKind}:{target}";
        }
        return $"{ClipKind}:{trimmed}";
    }

    /// <summary>Returns a canonical minimal valid <c>icicle.animationGraph@1</c> document.</summary>
    public static AnimationGraphData DefaultGraph(string? initialClip = null) => new(
        DefaultState: "idle",
        Parameters: [],
        States: [new AnimationStateData("idle", AnimationStateKind.Clip, Clip: NormalizeClipRef(initialClip))],
        Transitions: [],
        Layers: []);

    public static AnimationGraphData ParseToml(string text, string path = "<animgraph>") =>
        AnimationGraphCodec.FromToml(text, path);

    public static string ToToml(AnimationGraphData graph) =>
        AnimationGraphCodec.ToToml(graph);

    public static AnimationGraphData FromJson(JsonObject doc, string path = "<animgraph>") =>
        AnimationGraphCodec.FromJson(doc, path);

    public static JsonObject ToJson(AnimationGraphData graph) =>
        AnimationGraphCodec.ToJson(graph);

    // ---- Layer inspection ----

    public static int LayerCount(AnimationGraphData graph) => 1 + graph.Layers.Count;

    public static int ClampLayer(AnimationGraphData graph, int layerIndex) =>
        Math.Clamp(layerIndex, 0, graph.Layers.Count);

    public static string LayerKey(AnimationGraphData graph, int layerIndex)
    {
        var idx = ClampLayer(graph, layerIndex);
        return idx == 0 ? BaseLayerKey : graph.Layers[idx - 1].Name;
    }

    public static IReadOnlyList<AnimationStateData> StatesOf(AnimationGraphData graph, int layerIndex)
    {
        var idx = ClampLayer(graph, layerIndex);
        return idx == 0 ? graph.States : graph.Layers[idx - 1].States;
    }

    public static IReadOnlyList<AnimationTransitionData> TransitionsOf(AnimationGraphData graph, int layerIndex)
    {
        var idx = ClampLayer(graph, layerIndex);
        return idx == 0 ? graph.Transitions : graph.Layers[idx - 1].Transitions;
    }

    public static string DefaultStateOf(AnimationGraphData graph, int layerIndex)
    {
        var idx = ClampLayer(graph, layerIndex);
        return idx == 0 ? graph.DefaultState : graph.Layers[idx - 1].DefaultState;
    }

    public static string FallbackClipOf(AnimationGraphData graph, string? preferred = null)
    {
        if (!string.IsNullOrWhiteSpace(preferred)) return NormalizeClipRef(preferred);
        foreach (var s in graph.States)
        {
            if (FirstClipOf(s) is { } c) return c;
        }
        foreach (var layer in graph.Layers)
        {
            foreach (var s in layer.States)
            {
                if (FirstClipOf(s) is { } c) return c;
            }
        }
        return DefaultClipRef;
    }

    private static string? FirstClipOf(AnimationStateData s)
    {
        if (s.Kind == AnimationStateKind.Clip && !string.IsNullOrWhiteSpace(s.Clip))
            return s.Clip;
        foreach (var child in s.Children)
        {
            if (!string.IsNullOrWhiteSpace(child.Clip)) return child.Clip;
        }
        return null;
    }

    // ---- Immutable graph edits ----

    public static (AnimationGraphData Graph, string StateName) WithAddedState(
        AnimationGraphData graph,
        int layerIndex,
        string? desiredName = null,
        AnimationStateKind kind = AnimationStateKind.Clip,
        string? clipRef = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var layer = ClampLayer(graph, layerIndex);
        var existingStates = StatesOf(graph, layer);
        var name = UniqueStateName(desiredName ?? DefaultStatePrefix(kind), existingStates, ignoreName: null);
        var clip = NormalizeClipRef(clipRef, FallbackClipOf(graph));

        var parameters = new List<AnimationParameterData>(graph.Parameters);
        var created = CreateDefaultState(name, kind, clip, parameters);
        var nextGraph = graph with { Parameters = parameters };
        var nextStates = new List<AnimationStateData>(existingStates) { created };
        return (ReplaceLayerContent(nextGraph, layer, DefaultStateOf(nextGraph, layer), nextStates, TransitionsOf(nextGraph, layer)), name);
    }

    public static AnimationGraphData WithUpdatedState(
        AnimationGraphData graph,
        int layerIndex,
        string stateName,
        AnimationStateData updated)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(updated);
        var layer = ClampLayer(graph, layerIndex);
        var states = StatesOf(graph, layer);
        var idx = FindStateIndex(states, stateName);
        if (idx < 0) return graph;

        var fallbackClip = FirstClipOf(states[idx]) ?? FallbackClipOf(graph);
        var parameters = new List<AnimationParameterData>(graph.Parameters);
        var normalizedName = UniqueStateName(
            string.IsNullOrWhiteSpace(updated.Name) ? stateName : updated.Name.Trim(),
            states,
            ignoreName: stateName);
        var normalized = NormalizeState(updated with { Name = normalizedName }, fallbackClip, parameters);

        var nextStates = new List<AnimationStateData>(states) { [idx] = normalized };
        var defaultState = DefaultStateOf(graph, layer);
        var transitions = TransitionsOf(graph, layer);
        List<AnimationTransitionData>? nextTransitions = null;

        if (!string.Equals(normalizedName, stateName, StringComparison.Ordinal))
        {
            if (string.Equals(defaultState, stateName, StringComparison.Ordinal))
                defaultState = normalizedName;
            nextTransitions = new List<AnimationTransitionData>(transitions.Count);
            foreach (var t in transitions)
            {
                var from = string.Equals(t.From, stateName, StringComparison.Ordinal) ? normalizedName : t.From;
                var to = string.Equals(t.To, stateName, StringComparison.Ordinal) ? normalizedName : t.To;
                nextTransitions.Add(t with { From = from, To = to });
            }
        }

        var withParams = graph with { Parameters = parameters };
        return ReplaceLayerContent(withParams, layer, defaultState, nextStates, nextTransitions ?? transitions);
    }

    public static AnimationGraphData WithRemovedStates(
        AnimationGraphData graph,
        int layerIndex,
        IEnumerable<string> stateNames)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(stateNames);
        var layer = ClampLayer(graph, layerIndex);
        var states = StatesOf(graph, layer);
        if (states.Count <= 1) return graph;

        var toRemove = new HashSet<string>(stateNames, StringComparer.Ordinal);
        toRemove.Remove(AnyStateId);
        if (toRemove.Count == 0) return graph;

        var kept = new List<AnimationStateData>(states.Count);
        foreach (var s in states)
        {
            if (!toRemove.Contains(s.Name)) kept.Add(s);
        }
        if (kept.Count == 0)
            kept.Add(states[0]);

        var keptNames = new HashSet<string>(kept.Count, StringComparer.Ordinal);
        foreach (var s in kept) keptNames.Add(s.Name);

        var defaultState = DefaultStateOf(graph, layer);
        if (!keptNames.Contains(defaultState))
            defaultState = kept[0].Name;

        var transitions = TransitionsOf(graph, layer);
        var nextTransitions = new List<AnimationTransitionData>(transitions.Count);
        foreach (var t in transitions)
        {
            var fromOk = string.Equals(t.From, AnyStateId, StringComparison.Ordinal) || keptNames.Contains(t.From);
            if (fromOk && keptNames.Contains(t.To))
                nextTransitions.Add(t);
        }

        return ReplaceLayerContent(graph, layer, defaultState, kept, nextTransitions);
    }

    public static AnimationGraphData WithDefaultState(AnimationGraphData graph, int layerIndex, string stateName)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var layer = ClampLayer(graph, layerIndex);
        var states = StatesOf(graph, layer);
        if (FindStateIndex(states, stateName) < 0) return graph;
        return ReplaceLayerContent(graph, layer, stateName, states, TransitionsOf(graph, layer));
    }

    public static (AnimationGraphData Graph, int TransitionIndex) WithAddedTransition(
        AnimationGraphData graph,
        int layerIndex,
        string from,
        string to,
        float duration = 0.2f,
        float? exitTime = null,
        IReadOnlyList<AnimationConditionData>? conditions = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var layer = ClampLayer(graph, layerIndex);
        var states = StatesOf(graph, layer);
        if (!string.Equals(from, AnyStateId, StringComparison.Ordinal) && FindStateIndex(states, from) < 0)
            return (graph, -1);
        if (FindStateIndex(states, to) < 0)
            return (graph, -1);

        var clampedDuration = SanitizeNonNegative(duration, 0f);
        float? clampedExit = exitTime.HasValue ? SanitizeUnit(exitTime.Value) : null;
        var validConditions = SanitizeConditions(conditions, graph.Parameters);
        var nextTransitions = new List<AnimationTransitionData>(TransitionsOf(graph, layer))
        {
            new(from, to, clampedDuration, clampedExit, validConditions),
        };
        var next = ReplaceLayerContent(graph, layer, DefaultStateOf(graph, layer), states, nextTransitions);
        return (next, nextTransitions.Count - 1);
    }

    public static AnimationGraphData WithUpdatedTransition(
        AnimationGraphData graph,
        int layerIndex,
        int transitionIndex,
        AnimationTransitionData updated)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(updated);
        var layer = ClampLayer(graph, layerIndex);
        var states = StatesOf(graph, layer);
        var transitions = TransitionsOf(graph, layer);
        if (transitionIndex < 0 || transitionIndex >= transitions.Count) return graph;
        if (!string.Equals(updated.From, AnyStateId, StringComparison.Ordinal) && FindStateIndex(states, updated.From) < 0)
            return graph;
        if (FindStateIndex(states, updated.To) < 0)
            return graph;

        var sanitized = new AnimationTransitionData(
            updated.From,
            updated.To,
            SanitizeNonNegative(updated.Duration, 0f),
            updated.ExitTime.HasValue ? SanitizeUnit(updated.ExitTime.Value) : null,
            SanitizeConditions(updated.Conditions, graph.Parameters));

        var nextTransitions = new List<AnimationTransitionData>(transitions) { [transitionIndex] = sanitized };
        return ReplaceLayerContent(graph, layer, DefaultStateOf(graph, layer), states, nextTransitions);
    }

    public static (AnimationGraphData Graph, int NewIndex) WithReorderedTransition(
        AnimationGraphData graph,
        int layerIndex,
        int transitionIndex,
        int delta)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var layer = ClampLayer(graph, layerIndex);
        var transitions = TransitionsOf(graph, layer);
        if (transitionIndex < 0 || transitionIndex >= transitions.Count)
            return (graph, transitionIndex);
        var target = Math.Clamp(transitionIndex + delta, 0, transitions.Count - 1);
        if (target == transitionIndex)
            return (graph, transitionIndex);

        var nextTransitions = new List<AnimationTransitionData>(transitions);
        var item = nextTransitions[transitionIndex];
        nextTransitions.RemoveAt(transitionIndex);
        nextTransitions.Insert(target, item);
        return (ReplaceLayerContent(graph, layer, DefaultStateOf(graph, layer), StatesOf(graph, layer), nextTransitions), target);
    }

    public static AnimationGraphData WithRemovedTransition(AnimationGraphData graph, int layerIndex, int transitionIndex)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var layer = ClampLayer(graph, layerIndex);
        var transitions = TransitionsOf(graph, layer);
        if (transitionIndex < 0 || transitionIndex >= transitions.Count) return graph;
        var nextTransitions = new List<AnimationTransitionData>(transitions);
        nextTransitions.RemoveAt(transitionIndex);
        return ReplaceLayerContent(graph, layer, DefaultStateOf(graph, layer), StatesOf(graph, layer), nextTransitions);
    }

    public static (AnimationGraphData Graph, string? ParamName) WithAddedParameter(
        AnimationGraphData graph,
        string? desiredName = null,
        AnimationParameterType type = AnimationParameterType.Float,
        float defaultValue = 0f)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (graph.Parameters.Count >= AnimationGraphCodec.MaxParameters)
            return (graph, null);
        var name = UniqueParamName(desiredName ?? "param", graph.Parameters, ignoreName: null);
        var def = NormalizeParamValue(type, defaultValue);
        var nextParams = new List<AnimationParameterData>(graph.Parameters) { new(name, type, def) };
        return (graph with { Parameters = nextParams }, name);
    }

    public static AnimationGraphData WithUpdatedParameter(
        AnimationGraphData graph,
        string oldName,
        AnimationParameterData updated)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(updated);
        var idx = FindParamIndex(graph.Parameters, oldName);
        if (idx < 0) return graph;

        var newName = UniqueParamName(
            string.IsNullOrWhiteSpace(updated.Name) ? oldName : updated.Name.Trim(),
            graph.Parameters,
            ignoreName: oldName);
        var normalized = new AnimationParameterData(newName, updated.Type, NormalizeParamValue(updated.Type, updated.DefaultValue));
        var nextParams = new List<AnimationParameterData>(graph.Parameters) { [idx] = normalized };

        var renamed = !string.Equals(oldName, newName, StringComparison.Ordinal);
        var baseStates = RenameParamInStates(graph.States, oldName, newName, renamed);
        var baseTrans = UpdateParamInTransitions(graph.Transitions, oldName, newName, normalized.Type);

        var nextLayers = new List<AnimationGraphLayerData>(graph.Layers.Count);
        foreach (var layer in graph.Layers)
        {
            var wp = layer.WeightParam;
            if (string.Equals(wp, oldName, StringComparison.Ordinal))
                wp = normalized.Type == AnimationParameterType.Float ? newName : null;
            nextLayers.Add(new AnimationGraphLayerData(
                layer.Name,
                layer.DefaultState,
                RenameParamInStates(layer.States, oldName, newName, renamed),
                UpdateParamInTransitions(layer.Transitions, oldName, newName, normalized.Type),
                layer.BlendMode,
                layer.Weight,
                wp,
                layer.Mask));
        }

        return new AnimationGraphData(
            graph.DefaultState,
            nextParams,
            baseStates,
            baseTrans,
            nextLayers);
    }

    public static AnimationGraphData WithRemovedParameter(AnimationGraphData graph, string paramName)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var idx = FindParamIndex(graph.Parameters, paramName);
        if (idx < 0) return graph;

        var nextParams = new List<AnimationParameterData>(graph.Parameters);
        nextParams.RemoveAt(idx);
        var fallbackParam = FindPreferredParam(nextParams);
        var fallbackClip = FallbackClipOf(graph);

        var baseStates = RemoveParamFromStates(graph.States, paramName, fallbackParam, fallbackClip);
        var baseTrans = RemoveParamFromTransitions(graph.Transitions, paramName);
        var nextLayers = new List<AnimationGraphLayerData>(graph.Layers.Count);
        foreach (var layer in graph.Layers)
        {
            var wp = string.Equals(layer.WeightParam, paramName, StringComparison.Ordinal) ? null : layer.WeightParam;
            nextLayers.Add(new AnimationGraphLayerData(
                layer.Name,
                layer.DefaultState,
                RemoveParamFromStates(layer.States, paramName, fallbackParam, fallbackClip),
                RemoveParamFromTransitions(layer.Transitions, paramName),
                layer.BlendMode,
                layer.Weight,
                wp,
                layer.Mask));
        }

        return new AnimationGraphData(
            graph.DefaultState,
            nextParams,
            baseStates,
            baseTrans,
            nextLayers);
    }

    public static (AnimationGraphData Graph, int LayerIndex) WithAddedLayer(
        AnimationGraphData graph,
        string? desiredName = null,
        string? initialClip = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (graph.Layers.Count >= AnimationGraphCodec.MaxOverlayLayers)
            return (graph, -1);

        var name = UniqueLayerName(desiredName ?? "layer", graph.Layers, ignoreIndex: -1);
        var clip = NormalizeClipRef(initialClip, FallbackClipOf(graph));
        var layer = new AnimationGraphLayerData(
            Name: name,
            DefaultState: "idle",
            States: [new AnimationStateData("idle", AnimationStateKind.Clip, Clip: clip)],
            Transitions: [],
            BlendMode: AnimationLayerBlendMode.Override,
            Weight: 1f,
            WeightParam: null,
            Mask: null);
        var nextLayers = new List<AnimationGraphLayerData>(graph.Layers) { layer };
        return (new AnimationGraphData(graph.DefaultState, graph.Parameters, graph.States, graph.Transitions, nextLayers), nextLayers.Count);
    }

    public static AnimationGraphData WithUpdatedLayer(
        AnimationGraphData graph,
        int layerIndex,
        Func<AnimationGraphLayerData, AnimationGraphLayerData> update)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(update);
        var overlayIdx = layerIndex - 1;
        if (overlayIdx < 0 || overlayIdx >= graph.Layers.Count) return graph;

        var current = graph.Layers[overlayIdx];
        var next = update(current);
        var name = UniqueLayerName(
            string.IsNullOrWhiteSpace(next.Name) ? current.Name : next.Name.Trim(),
            graph.Layers,
            ignoreIndex: overlayIdx);
        var weight = SanitizeUnit(next.Weight);
        string? weightParam = null;
        if (!string.IsNullOrWhiteSpace(next.WeightParam))
        {
            var pIdx = FindParamIndex(graph.Parameters, next.WeightParam.Trim());
            if (pIdx >= 0 && graph.Parameters[pIdx].Type == AnimationParameterType.Float)
                weightParam = graph.Parameters[pIdx].Name;
        }
        var mask = NormalizeMask(next.Mask);

        var normalized = next with
        {
            Name = name,
            Weight = weight,
            WeightParam = weightParam,
            Mask = mask,
        };
        var nextLayers = new List<AnimationGraphLayerData>(graph.Layers) { [overlayIdx] = normalized };
        return new AnimationGraphData(graph.DefaultState, graph.Parameters, graph.States, graph.Transitions, nextLayers);
    }

    public static AnimationGraphData WithRemovedLayer(AnimationGraphData graph, int layerIndex)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var overlayIdx = layerIndex - 1;
        if (overlayIdx < 0 || overlayIdx >= graph.Layers.Count) return graph;
        var nextLayers = new List<AnimationGraphLayerData>(graph.Layers);
        nextLayers.RemoveAt(overlayIdx);
        return new AnimationGraphData(graph.DefaultState, graph.Parameters, graph.States, graph.Transitions, nextLayers);
    }

    // ---- Geometry & transition curves ----

    public static bool HasAnyStateTransitions(IReadOnlyList<AnimationTransitionData> transitions)
    {
        for (var i = 0; i < transitions.Count; i++)
        {
            if (string.Equals(transitions[i].From, AnyStateId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public static AnimVec2 AutoPosition(int stateIndex)
    {
        var col = stateIndex % 3;
        var row = stateIndex / 3;
        return new AnimVec2(48.0 + col * ColumnStride, 56.0 + row * RowStride);
    }

    public static AnimVec2 AnyStateAutoPosition() => new(48.0, -60.0);

    public static AnimVec2 ToGraph(AnimView view, AnimVec2 screen) =>
        new((screen.X - view.X) / view.Zoom, (screen.Y - view.Y) / view.Zoom);

    public static AnimVec2 ToScreen(AnimView view, AnimVec2 graph) =>
        new(graph.X * view.Zoom + view.X, graph.Y * view.Zoom + view.Y);

    public static AnimView ZoomAt(AnimView view, AnimVec2 screenPoint, double factor)
    {
        var zoom = Math.Clamp(view.Zoom * factor, MinZoom, MaxZoom);
        var k = zoom / view.Zoom;
        return new AnimView(
            screenPoint.X - (screenPoint.X - view.X) * k,
            screenPoint.Y - (screenPoint.Y - view.Y) * k,
            zoom);
    }

    public static (double Width, double Height) NodeSize(string nodeId) =>
        string.Equals(nodeId, AnyStateId, StringComparison.Ordinal)
            ? (AnyStateWidth, AnyStateHeight)
            : (NodeWidth, NodeHeight);

    public static AnimVec2 ConnectPinPoint(string nodeId, AnimVec2 origin)
    {
        var (w, h) = NodeSize(nodeId);
        return new AnimVec2(origin.X + w, origin.Y + h * 0.5);
    }

    public static string? NodeAt(
        IReadOnlyList<AnimationStateData> states,
        bool includeAnyState,
        Func<string, AnimVec2> positionOf,
        AnimVec2 graphPoint)
    {
        for (var i = states.Count - 1; i >= 0; i--)
        {
            var name = states[i].Name;
            var o = positionOf(name);
            if (graphPoint.X >= o.X && graphPoint.X < o.X + NodeWidth &&
                graphPoint.Y >= o.Y && graphPoint.Y < o.Y + NodeHeight)
            {
                return name;
            }
        }
        if (includeAnyState)
        {
            var o = positionOf(AnyStateId);
            if (graphPoint.X >= o.X && graphPoint.X < o.X + AnyStateWidth &&
                graphPoint.Y >= o.Y && graphPoint.Y < o.Y + AnyStateHeight)
            {
                return AnyStateId;
            }
        }
        return null;
    }

    public static List<AnimTransitionCurve> BuildTransitionCurves(
        IReadOnlyList<AnimationStateData> states,
        IReadOnlyList<AnimationTransitionData> transitions,
        Func<string, AnimVec2> positionOf,
        AnimView view)
    {
        var stateSet = new HashSet<string>(states.Count, StringComparer.Ordinal);
        foreach (var s in states) stateSet.Add(s.Name);

        var pairCounts = new Dictionary<(string From, string To), int>();
        var pairSeen = new Dictionary<(string From, string To), int>();
        foreach (var t in transitions)
        {
            var key = (t.From, t.To);
            pairCounts[key] = pairCounts.TryGetValue(key, out var c) ? c + 1 : 1;
        }

        var curves = new List<AnimTransitionCurve>(transitions.Count);
        for (var i = 0; i < transitions.Count; i++)
        {
            var t = transitions[i];
            var fromValid = string.Equals(t.From, AnyStateId, StringComparison.Ordinal) || stateSet.Contains(t.From);
            if (!fromValid || !stateSet.Contains(t.To)) continue;

            var key = (t.From, t.To);
            var dupIndex = pairSeen.TryGetValue(key, out var seen) ? seen : 0;
            pairSeen[key] = dupIndex + 1;

            var fromGraph = positionOf(t.From);
            var toGraph = positionOf(t.To);
            var (fw, fh) = NodeSize(t.From);
            var (tw, th) = NodeSize(t.To);
            var fOrigin = ToScreen(view, fromGraph);
            var tOrigin = ToScreen(view, toGraph);
            var fW = fw * view.Zoom;
            var fH = fh * view.Zoom;
            var tW = tw * view.Zoom;
            var tH = th * view.Zoom;

            if (string.Equals(t.From, t.To, StringComparison.Ordinal))
            {
                var loopHeight = (34.0 + dupIndex * 16.0) * view.Zoom;
                var start = new AnimVec2(fOrigin.X + fW * 0.35, fOrigin.Y);
                var end = new AnimVec2(fOrigin.X + fW * 0.65, fOrigin.Y);
                var ctrl1 = new AnimVec2(fOrigin.X + fW * 0.25, fOrigin.Y - loopHeight);
                var mid = new AnimVec2(fOrigin.X + fW * 0.50, fOrigin.Y - loopHeight);
                var ctrl2 = new AnimVec2(fOrigin.X + fW * 0.75, fOrigin.Y - loopHeight);
                var (tip, left, right) = ArrowHead(mid, new AnimVec2(1.0, 0.0), 6.5 * Math.Clamp(view.Zoom, 0.6, 1.4));
                curves.Add(new AnimTransitionCurve(i, t, [start, ctrl1, mid, ctrl2, end], mid, tip, left, right));
                continue;
            }

            var fCenter = new AnimVec2(fOrigin.X + fW * 0.5, fOrigin.Y + fH * 0.5);
            var tCenter = new AnimVec2(tOrigin.X + tW * 0.5, tOrigin.Y + tH * 0.5);
            var dx = tCenter.X - fCenter.X;
            var dy = tCenter.Y - fCenter.Y;
            var len = double.Hypot(dx, dy);
            if (len < 1e-4) continue;
            var ux = dx / len;
            var uy = dy / len;
            // Left-hand normal of (From -> To): flips sign for (To -> From) so bidirectional edges separate cleanly.
            var nx = -uy;
            var ny = ux;

            var hasReverse = pairCounts.ContainsKey((t.To, t.From));
            var count = pairCounts[key];
            double offset;
            if (hasReverse)
                offset = (18.0 + dupIndex * 14.0) * view.Zoom;
            else if (count > 1)
                offset = ((dupIndex - (count - 1) * 0.5) * 18.0) * view.Zoom;
            else
                offset = 0.0;

            var startAnchor = RectEdgePoint(fCenter, fW * 0.5, fH * 0.5, ux, uy);
            var endAnchor = RectEdgePoint(tCenter, tW * 0.5, tH * 0.5, -ux, -uy);
            var p0 = new AnimVec2(startAnchor.X + nx * offset * 0.5, startAnchor.Y + ny * offset * 0.5);
            var p1 = new AnimVec2(endAnchor.X + nx * offset * 0.5, endAnchor.Y + ny * offset * 0.5);

            var bow = hasReverse || count > 1 ? offset * 1.15 : 0.0;
            var ctrl = new AnimVec2((p0.X + p1.X) * 0.5 + nx * bow, (p0.Y + p1.Y) * 0.5 + ny * bow);
            var midPt = new AnimVec2(
                0.25 * p0.X + 0.5 * ctrl.X + 0.25 * p1.X,
                0.25 * p0.Y + 0.5 * ctrl.Y + 0.25 * p1.Y);

            var arrowSize = 6.5 * Math.Clamp(view.Zoom, 0.6, 1.4);
            var (aTip, aLeft, aRight) = ArrowHead(midPt, new AnimVec2(ux, uy), arrowSize);
            curves.Add(new AnimTransitionCurve(i, t, [p0, ctrl, p1], midPt, aTip, aLeft, aRight));
        }

        return curves;
    }

    public static int TransitionAt(
        IReadOnlyList<AnimTransitionCurve> curves,
        AnimVec2 screenPoint,
        double tolerance)
    {
        var found = -1;
        var best = tolerance;
        foreach (var curve in curves)
        {
            var dist = DistanceToCurve(curve.Points, screenPoint);
            if (dist <= best)
            {
                best = dist;
                found = curve.TransitionIndex;
            }
        }
        return found;
    }

    public static AnimView Framed(
        IReadOnlyList<AnimationStateData> states,
        bool includeAnyState,
        Func<string, AnimVec2> positionOf,
        double width,
        double height)
    {
        if (states.Count == 0 && !includeAnyState)
            return new AnimView(0.0, 0.0, 1.0);

        var left = double.PositiveInfinity;
        var top = double.PositiveInfinity;
        var right = double.NegativeInfinity;
        var bottom = double.NegativeInfinity;

        foreach (var s in states)
        {
            var o = positionOf(s.Name);
            left = Math.Min(left, o.X);
            top = Math.Min(top, o.Y);
            right = Math.Max(right, o.X + NodeWidth);
            bottom = Math.Max(bottom, o.Y + NodeHeight);
        }
        if (includeAnyState)
        {
            var o = positionOf(AnyStateId);
            left = Math.Min(left, o.X);
            top = Math.Min(top, o.Y);
            right = Math.Max(right, o.X + AnyStateWidth);
            bottom = Math.Max(bottom, o.Y + AnyStateHeight);
        }

        const double pad = 40.0;
        var spanX = Math.Max(1.0, right - left);
        var spanY = Math.Max(1.0, bottom - top);
        var availW = Math.Max(120.0, width - 2.0 * pad);
        var availH = Math.Max(120.0, height - 2.0 * pad);
        var zoom = Math.Clamp(Math.Min(1.0, Math.Min(availW / spanX, availH / spanY)), MinZoom, MaxZoom);
        var x = (width - spanX * zoom) * 0.5 - left * zoom;
        var y = (height - spanY * zoom) * 0.5 - top * zoom;
        return new AnimView(x, y, zoom);
    }

    // ---- Layout store codec (per-asset, per-layer node positions + recent list) ----

    public static AnimGraphStoreData ParseStore(string? text)
    {
        var places = new Dictionary<string, Dictionary<string, Dictionary<string, AnimVec2>>>(StringComparer.Ordinal);
        var recent = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            return new AnimGraphStoreData(places, recent);

        try
        {
            var root = TomlCodec.Parse(text);
            if (root["recent"] is JsonArray recentArr)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in recentArr)
                {
                    if (JsonNodeHelpers.TryGetString(item, out var p) && p.Length > 0 && seen.Add(p))
                    {
                        recent.Add(p);
                        if (recent.Count >= MaxRecent) break;
                    }
                }
            }

            foreach (var (assetPath, assetNode) in root)
            {
                if (string.Equals(assetPath, "recent", StringComparison.Ordinal)) continue;
                if (assetNode is not JsonObject assetObj) continue;
                var layers = new Dictionary<string, Dictionary<string, AnimVec2>>(StringComparer.Ordinal);
                foreach (var (layerKey, layerNode) in assetObj)
                {
                    if (layerNode is not JsonObject layerObj) continue;
                    var states = new Dictionary<string, AnimVec2>(StringComparer.Ordinal);
                    foreach (var (stateName, coords) in layerObj)
                    {
                        if (coords is JsonArray ca && ca.Count >= 2 &&
                            JsonNodeHelpers.TryGetDouble(ca[0], out var x) &&
                            JsonNodeHelpers.TryGetDouble(ca[1], out var y))
                        {
                            states[stateName] = new AnimVec2(x, y);
                        }
                    }
                    if (states.Count > 0)
                        layers[layerKey] = states;
                }
                if (layers.Count > 0)
                    places[assetPath] = layers;
            }
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpectedParseOrIo("animgraph.parse_places", ex);
            return new AnimGraphStoreData(
                new Dictionary<string, Dictionary<string, Dictionary<string, AnimVec2>>>(StringComparer.Ordinal),
                []);
        }

        return new AnimGraphStoreData(places, recent);
    }

    public static string EmitStore(AnimGraphStoreData store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var root = new JsonObject();
        if (store.Recent.Count > 0)
            root["recent"] = JsonUtil.StringArray(store.Recent);
        foreach (var (assetPath, layers) in store.Places)
        {
            if (layers.Count == 0) continue;
            var assetObj = new JsonObject();
            foreach (var (layerKey, states) in layers)
            {
                if (states.Count == 0) continue;
                var layerObj = new JsonObject();
                foreach (var (stateName, vec) in states)
                {
                    layerObj[stateName] = new JsonArray(
                        (JsonNode?)JsonValue.Create(vec.X),
                        (JsonNode?)JsonValue.Create(vec.Y));
                }
                assetObj[layerKey] = layerObj;
            }
            if (assetObj.Count > 0)
                root[assetPath] = assetObj;
        }
        return TomlCodec.Emit(root);
    }

    public static void RenameRecent(List<string> recent, string oldPath, string newPath)
    {
        var idx = recent.FindIndex(p => string.Equals(p, oldPath, StringComparison.Ordinal));
        if (idx < 0) return;
        recent[idx] = newPath;
        for (var i = recent.Count - 1; i >= 0; i--)
        {
            if (i != idx && string.Equals(recent[i], newPath, StringComparison.Ordinal))
                recent.RemoveAt(i);
        }
    }

    public static void RenameAssetPlaces(AnimGraphStoreData store, string oldPath, string newPath)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.Equals(oldPath, newPath, StringComparison.Ordinal)) return;
        if (store.Places.Remove(oldPath, out var existing))
            store.Places[newPath] = existing;
        RenameRecent(store.Recent, oldPath, newPath);
    }

    public static void RenameStatePlace(
        AnimGraphStoreData store,
        string assetPath,
        string layerKey,
        string oldName,
        string newName)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.Equals(oldName, newName, StringComparison.Ordinal)) return;
        if (!store.Places.TryGetValue(assetPath, out var layers)) return;
        if (!layers.TryGetValue(layerKey, out var states)) return;
        if (states.Remove(oldName, out var pos))
            states[newName] = pos;
    }

    public static void RenameLayerPlaces(
        AnimGraphStoreData store,
        string assetPath,
        string oldLayerKey,
        string newLayerKey)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.Equals(oldLayerKey, newLayerKey, StringComparison.Ordinal)) return;
        if (!store.Places.TryGetValue(assetPath, out var layers)) return;
        if (layers.Remove(oldLayerKey, out var states))
            layers[newLayerKey] = states;
    }

    // ---- Internal helpers ----

    private static string DefaultStatePrefix(AnimationStateKind kind) => kind switch
    {
        AnimationStateKind.Blend1D => "blend1d",
        AnimationStateKind.Blend2D => "blend2d",
        _ => "state",
    };

    private static AnimationStateData CreateDefaultState(
        string name,
        AnimationStateKind kind,
        string clipRef,
        List<AnimationParameterData> parameters)
    {
        if (kind == AnimationStateKind.Clip)
            return new AnimationStateData(name, AnimationStateKind.Clip, Clip: clipRef);

        if (kind == AnimationStateKind.Blend1D)
        {
            var p = EnsureFloatParam(parameters, "speed");
            return new AnimationStateData(
                name,
                AnimationStateKind.Blend1D,
                Param: p,
                Children:
                [
                    new AnimationBlendChildData(clipRef, Threshold: 0f),
                    new AnimationBlendChildData(clipRef, Threshold: 1f),
                ]);
        }

        var px = EnsureFloatParam(parameters, "moveX");
        var py = EnsureSecondFloatParam(parameters, px, "moveY");
        return new AnimationStateData(
            name,
            AnimationStateKind.Blend2D,
            ParamX: px,
            ParamY: py,
            Children:
            [
                new AnimationBlendChildData(clipRef, X: -1f, Y: 0f),
                new AnimationBlendChildData(clipRef, X: 1f, Y: 0f),
            ]);
    }

    private static AnimationStateData NormalizeState(
        AnimationStateData state,
        string fallbackClip,
        List<AnimationParameterData> parameters)
    {
        var speed = float.IsFinite(state.Speed) ? state.Speed : 1f;
        if (state.Kind == AnimationStateKind.Clip)
        {
            return new AnimationStateData(
                state.Name,
                AnimationStateKind.Clip,
                Clip: NormalizeClipRef(state.Clip, fallbackClip),
                Speed: speed,
                Mode: state.Mode);
        }

        var children = new List<AnimationBlendChildData>(Math.Max(1, state.Children.Count));
        foreach (var c in state.Children)
        {
            children.Add(new AnimationBlendChildData(
                NormalizeClipRef(c.Clip, fallbackClip),
                Threshold: float.IsFinite(c.Threshold) ? c.Threshold : 0f,
                X: float.IsFinite(c.X) ? c.X : 0f,
                Y: float.IsFinite(c.Y) ? c.Y : 0f,
                Speed: float.IsFinite(c.Speed) ? c.Speed : 1f));
        }

        if (state.Kind == AnimationStateKind.Blend1D)
        {
            var p = !string.IsNullOrWhiteSpace(state.Param) && FindParamIndex(parameters, state.Param) >= 0
                ? state.Param
                : EnsureFloatParam(parameters, "speed");
            if (children.Count == 0)
            {
                children.Add(new AnimationBlendChildData(NormalizeClipRef(state.Clip, fallbackClip), Threshold: 0f));
                children.Add(new AnimationBlendChildData(NormalizeClipRef(state.Clip, fallbackClip), Threshold: 1f));
            }
            return new AnimationStateData(
                state.Name,
                AnimationStateKind.Blend1D,
                Speed: speed,
                Mode: state.Mode,
                Param: p,
                Children: children);
        }

        var px = !string.IsNullOrWhiteSpace(state.ParamX) && FindParamIndex(parameters, state.ParamX) >= 0
            ? state.ParamX
            : EnsureFloatParam(parameters, "moveX");
        var py = !string.IsNullOrWhiteSpace(state.ParamY) && FindParamIndex(parameters, state.ParamY) >= 0
            ? state.ParamY
            : EnsureSecondFloatParam(parameters, px, "moveY");
        if (children.Count == 0)
        {
            children.Add(new AnimationBlendChildData(NormalizeClipRef(state.Clip, fallbackClip), X: -1f, Y: 0f));
            children.Add(new AnimationBlendChildData(NormalizeClipRef(state.Clip, fallbackClip), X: 1f, Y: 0f));
        }
        return new AnimationStateData(
            state.Name,
            AnimationStateKind.Blend2D,
            Speed: speed,
            Mode: state.Mode,
            ParamX: px,
            ParamY: py,
            Children: children);
    }

    private static string EnsureFloatParam(List<AnimationParameterData> parameters, string preferred)
    {
        foreach (var p in parameters)
        {
            if (p.Type == AnimationParameterType.Float) return p.Name;
        }
        if (parameters.Count < AnimationGraphCodec.MaxParameters)
        {
            var name = UniqueParamName(preferred, parameters, ignoreName: null);
            parameters.Add(new AnimationParameterData(name, AnimationParameterType.Float, 0f));
            return name;
        }
        return parameters[0].Name;
    }

    private static string EnsureSecondFloatParam(List<AnimationParameterData> parameters, string first, string preferred)
    {
        foreach (var p in parameters)
        {
            if (p.Type == AnimationParameterType.Float && !string.Equals(p.Name, first, StringComparison.Ordinal))
                return p.Name;
        }
        if (parameters.Count < AnimationGraphCodec.MaxParameters)
        {
            var name = UniqueParamName(preferred, parameters, ignoreName: null);
            parameters.Add(new AnimationParameterData(name, AnimationParameterType.Float, 0f));
            return name;
        }
        return first;
    }

    private static string? FindPreferredParam(IReadOnlyList<AnimationParameterData> parameters)
    {
        foreach (var p in parameters)
        {
            if (p.Type == AnimationParameterType.Float) return p.Name;
        }
        return parameters.Count > 0 ? parameters[0].Name : null;
    }

    private static AnimationGraphData ReplaceLayerContent(
        AnimationGraphData graph,
        int layerIndex,
        string defaultState,
        IReadOnlyList<AnimationStateData> states,
        IReadOnlyList<AnimationTransitionData> transitions)
    {
        if (layerIndex == 0)
        {
            return graph with
            {
                DefaultState = defaultState,
                States = states,
                Transitions = transitions,
            };
        }

        var overlayIdx = layerIndex - 1;
        var existing = graph.Layers[overlayIdx];
        var nextLayers = new List<AnimationGraphLayerData>(graph.Layers)
        {
            [overlayIdx] = new AnimationGraphLayerData(
                existing.Name,
                defaultState,
                states,
                transitions,
                existing.BlendMode,
                existing.Weight,
                existing.WeightParam,
                existing.Mask),
        };
        return new AnimationGraphData(graph.DefaultState, graph.Parameters, graph.States, graph.Transitions, nextLayers);
    }

    private static List<AnimationStateData> RenameParamInStates(
        IReadOnlyList<AnimationStateData> states,
        string oldName,
        string newName,
        bool renamed)
    {
        if (!renamed) return [.. states];
        var next = new List<AnimationStateData>(states.Count);
        foreach (var s in states)
        {
            var p = string.Equals(s.Param, oldName, StringComparison.Ordinal) ? newName : s.Param;
            var px = string.Equals(s.ParamX, oldName, StringComparison.Ordinal) ? newName : s.ParamX;
            var py = string.Equals(s.ParamY, oldName, StringComparison.Ordinal) ? newName : s.ParamY;
            next.Add(s with { Param = p, ParamX = px, ParamY = py });
        }
        return next;
    }

    private static List<AnimationTransitionData> UpdateParamInTransitions(
        IReadOnlyList<AnimationTransitionData> transitions,
        string oldName,
        string newName,
        AnimationParameterType nextType)
    {
        var next = new List<AnimationTransitionData>(transitions.Count);
        foreach (var t in transitions)
        {
            if (t.Conditions.Count == 0)
            {
                next.Add(t);
                continue;
            }
            var conds = new List<AnimationConditionData>(t.Conditions.Count);
            foreach (var c in t.Conditions)
            {
                if (!string.Equals(c.Param, oldName, StringComparison.Ordinal))
                {
                    conds.Add(c);
                    continue;
                }
                conds.Add(NormalizeCondition(newName, nextType, c.Op, c.Value));
            }
            next.Add(new AnimationTransitionData(t.From, t.To, t.Duration, t.ExitTime, conds));
        }
        return next;
    }

    private static List<AnimationStateData> RemoveParamFromStates(
        IReadOnlyList<AnimationStateData> states,
        string removedParam,
        string? fallbackParam,
        string fallbackClip)
    {
        var next = new List<AnimationStateData>(states.Count);
        foreach (var s in states)
        {
            if (s.Kind == AnimationStateKind.Blend1D && string.Equals(s.Param, removedParam, StringComparison.Ordinal))
            {
                if (fallbackParam is not null)
                    next.Add(s with { Param = fallbackParam });
                else
                    next.Add(new AnimationStateData(s.Name, AnimationStateKind.Clip, Clip: FirstClipOf(s) ?? fallbackClip, Speed: s.Speed, Mode: s.Mode));
            }
            else if (s.Kind == AnimationStateKind.Blend2D &&
                     (string.Equals(s.ParamX, removedParam, StringComparison.Ordinal) ||
                      string.Equals(s.ParamY, removedParam, StringComparison.Ordinal)))
            {
                if (fallbackParam is not null)
                {
                    next.Add(s with
                    {
                        ParamX = string.Equals(s.ParamX, removedParam, StringComparison.Ordinal) ? fallbackParam : s.ParamX,
                        ParamY = string.Equals(s.ParamY, removedParam, StringComparison.Ordinal) ? fallbackParam : s.ParamY,
                    });
                }
                else
                {
                    next.Add(new AnimationStateData(s.Name, AnimationStateKind.Clip, Clip: FirstClipOf(s) ?? fallbackClip, Speed: s.Speed, Mode: s.Mode));
                }
            }
            else
            {
                next.Add(s);
            }
        }
        return next;
    }

    private static List<AnimationTransitionData> RemoveParamFromTransitions(
        IReadOnlyList<AnimationTransitionData> transitions,
        string removedParam)
    {
        var next = new List<AnimationTransitionData>(transitions.Count);
        foreach (var t in transitions)
        {
            if (t.Conditions.Count == 0)
            {
                next.Add(t);
                continue;
            }
            var conds = new List<AnimationConditionData>(t.Conditions.Count);
            foreach (var c in t.Conditions)
            {
                if (!string.Equals(c.Param, removedParam, StringComparison.Ordinal))
                    conds.Add(c);
            }
            next.Add(new AnimationTransitionData(t.From, t.To, t.Duration, t.ExitTime, conds));
        }
        return next;
    }

    private static AnimationConditionData NormalizeCondition(
        string paramName,
        AnimationParameterType type,
        AnimationConditionOp op,
        float value)
    {
        if (type == AnimationParameterType.Trigger)
            return new AnimationConditionData(paramName, AnimationConditionOp.Set, 1f);
        if (type == AnimationParameterType.Bool)
        {
            var boolOp = op is AnimationConditionOp.Eq or AnimationConditionOp.Neq
                ? op
                : AnimationConditionOp.Eq;
            return new AnimationConditionData(paramName, boolOp, NormalizeParamValue(type, value));
        }
        var normalizedOp = op == AnimationConditionOp.Set ? AnimationConditionOp.Gt : op;
        return new AnimationConditionData(paramName, normalizedOp, NormalizeParamValue(type, value));
    }

    private static List<AnimationConditionData> SanitizeConditions(
        IReadOnlyList<AnimationConditionData>? conditions,
        IReadOnlyList<AnimationParameterData> parameters)
    {
        var list = new List<AnimationConditionData>();
        if (conditions is null) return list;
        foreach (var c in conditions)
        {
            var idx = FindParamIndex(parameters, c.Param);
            if (idx < 0) continue;
            var p = parameters[idx];
            list.Add(NormalizeCondition(p.Name, p.Type, c.Op, c.Value));
        }
        return list;
    }

    private static AnimationGraphMaskData? NormalizeMask(AnimationGraphMaskData? mask)
    {
        if (mask is null) return null;
        var inc = new List<string>();
        foreach (var p in mask.Include)
        {
            if (!string.IsNullOrWhiteSpace(p)) inc.Add(p.Trim());
        }
        var exc = new List<string>();
        foreach (var p in mask.Exclude)
        {
            if (!string.IsNullOrWhiteSpace(p)) exc.Add(p.Trim());
        }
        return inc.Count == 0 && exc.Count == 0 ? null : new AnimationGraphMaskData(inc, exc);
    }

    private static int FindStateIndex(IReadOnlyList<AnimationStateData> states, string name)
    {
        for (var i = 0; i < states.Count; i++)
        {
            if (string.Equals(states[i].Name, name, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    private static int FindParamIndex(IReadOnlyList<AnimationParameterData> parameters, string name)
    {
        for (var i = 0; i < parameters.Count; i++)
        {
            if (string.Equals(parameters[i].Name, name, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    private static string UniqueStateName(string rawBase, IReadOnlyList<AnimationStateData> existing, string? ignoreName)
    {
        var baseName = rawBase.Trim();
        if (baseName.Length == 0 || string.Equals(baseName, AnyStateId, StringComparison.Ordinal))
            baseName = "state";
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in existing)
        {
            if (!string.Equals(s.Name, ignoreName, StringComparison.Ordinal))
                used.Add(s.Name);
        }
        return UniqueFromSet(baseName, used);
    }

    private static string UniqueParamName(string rawBase, IReadOnlyList<AnimationParameterData> existing, string? ignoreName)
    {
        var baseName = rawBase.Trim();
        if (baseName.Length == 0) baseName = "param";
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in existing)
        {
            if (!string.Equals(p.Name, ignoreName, StringComparison.Ordinal))
                used.Add(p.Name);
        }
        return UniqueFromSet(baseName, used);
    }

    private static string UniqueLayerName(string rawBase, IReadOnlyList<AnimationGraphLayerData> existing, int ignoreIndex)
    {
        var baseName = rawBase.Trim();
        if (baseName.Length == 0 || string.Equals(baseName, BaseLayerKey, StringComparison.OrdinalIgnoreCase))
            baseName = "layer";
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < existing.Count; i++)
        {
            if (i != ignoreIndex) used.Add(existing[i].Name);
        }
        var candidate = baseName;
        var suffix = 2;
        while (used.Contains(candidate) || string.Equals(candidate, BaseLayerKey, StringComparison.OrdinalIgnoreCase))
        {
            candidate = string.Create(CultureInfo.InvariantCulture, $"{baseName}_{suffix}");
            suffix++;
        }
        return candidate;
    }

    private static string UniqueFromSet(string baseName, HashSet<string> used)
    {
        if (!used.Contains(baseName)) return baseName;
        var suffix = 2;
        while (true)
        {
            var candidate = string.Create(CultureInfo.InvariantCulture, $"{baseName}_{suffix}");
            if (!used.Contains(candidate)) return candidate;
            suffix++;
        }
    }

    private static float SanitizeNonNegative(float value, float fallback) =>
        float.IsFinite(value) && value >= 0f ? value : fallback;

    private static float SanitizeUnit(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;

    private static float NormalizeParamValue(AnimationParameterType type, float value)
    {
        if (!float.IsFinite(value)) return 0f;
        return type == AnimationParameterType.Float ? value : (value != 0f ? 1f : 0f);
    }

    private static AnimVec2 RectEdgePoint(AnimVec2 center, double halfW, double halfH, double dirX, double dirY)
    {
        var tx = Math.Abs(dirX) > 1e-6 ? halfW / Math.Abs(dirX) : double.PositiveInfinity;
        var ty = Math.Abs(dirY) > 1e-6 ? halfH / Math.Abs(dirY) : double.PositiveInfinity;
        var t = Math.Min(tx, ty);
        return new AnimVec2(center.X + dirX * t, center.Y + dirY * t);
    }

    private static (AnimVec2 Tip, AnimVec2 Left, AnimVec2 Right) ArrowHead(AnimVec2 center, AnimVec2 dir, double size)
    {
        var nx = -dir.Y;
        var ny = dir.X;
        var tip = new AnimVec2(center.X + dir.X * size * 0.65, center.Y + dir.Y * size * 0.65);
        var back = new AnimVec2(center.X - dir.X * size * 0.55, center.Y - dir.Y * size * 0.55);
        var wing = size * 0.52;
        var left = new AnimVec2(back.X + nx * wing, back.Y + ny * wing);
        var right = new AnimVec2(back.X - nx * wing, back.Y - ny * wing);
        return (tip, left, right);
    }

    private static double DistanceToSegment(AnimVec2 p, AnimVec2 a, AnimVec2 b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lenSq = dx * dx + dy * dy;
        var t = lenSq == 0.0 ? 0.0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        return double.Hypot(p.X - (a.X + t * dx), p.Y - (a.Y + t * dy));
    }

    private static double DistanceToCurve(IReadOnlyList<AnimVec2> points, AnimVec2 p)
    {
        var best = double.PositiveInfinity;
        for (var i = 0; i + 2 < points.Count; i += 2)
        {
            var p0 = points[i];
            var c = points[i + 1];
            var p1 = points[i + 2];
            var last = p0;
            for (var s = 1; s <= 16; s++)
            {
                var t = s / 16.0;
                var u = 1.0 - t;
                var next = new AnimVec2(
                    u * u * p0.X + 2.0 * u * t * c.X + t * t * p1.X,
                    u * u * p0.Y + 2.0 * u * t * c.Y + t * t * p1.Y);
                best = Math.Min(best, DistanceToSegment(p, last, next));
                last = next;
            }
        }
        return best;
    }
}
