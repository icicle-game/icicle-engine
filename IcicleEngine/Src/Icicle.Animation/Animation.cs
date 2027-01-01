using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Animation;

/// <summary>What a slot does when its clip ends.</summary>
public enum AnimationWrap
{
    /// <summary>Starts the clip over, from its end when Speed is negative.</summary>
    Loop,
    /// <summary>Stops at the end and holds that pose. A slot of an AnimationPlayer then sends AnimationFinished.</summary>
    Once,
}

/// <summary>One value for each playback slot of an <see cref="AnimationPlayer"/>.</summary>
[InlineArray(AnimationComponents.PlayerSlots)]
public struct PerSlot<T> where T : unmanaged
{
    private T _first;

    public PerSlot(T all) => ((Span<T>)this).Fill(all);
}

/// <summary>One value for each layer of <see cref="AnimationLayers"/>.</summary>
[InlineArray(AnimationComponents.MaxOverlayLayers)]
public struct PerLayer<T> where T : unmanaged
{
    private T _first;

    public PerLayer(T all) => ((Span<T>)this).Fill(all);
}

/// <summary>One value for each playback slot of <see cref="AnimationLayers"/>: those of the first layer, then the next.</summary>
[InlineArray(AnimationComponents.TotalOverlaySlots)]
public struct PerLayerSlot<T> where T : unmanaged
{
    private T _first;

    public PerLayerSlot(T all) => ((Span<T>)this).Fill(all);
}

/// <summary>Plays up to four Animation Clips at once, each at a weight.</summary>
[IcicleComponent("icicle.AnimationPlayer", Icon = "animation")]
public partial struct AnimationPlayer
{
    /// <summary>The Animation Clip of each slot. An empty slot plays nothing.</summary>
    [IcicleField(AssetKind = "icicle.animationClip")]
    public PerSlot<AssetHandle> Clip;

    /// <summary>Position of each slot in its clip. The engine advances it by Speed; write it to jump.</summary>
    [IcicleField(Unit = "s")]
    public PerSlot<float> Time;
    /// <summary>Playback rate of each slot: 1 is normal, 0 holds the pose, a negative value plays backwards.</summary>
    public PerSlot<float> Speed = new(1f);
    /// <summary>Share of each slot in the blend, relative to the other slots that drive the same property. At 0 the slot has no effect and sends no AnimationEvent.</summary>
    public PerSlot<float> Weight;
    /// <summary>Change of Weight per second, for fades. A rising Weight stops at 1; a falling one that reaches 0 empties the slot.</summary>
    public PerSlot<float> WeightRate;
    /// <summary>What each slot does when its clip ends.</summary>
    public PerSlot<AnimationWrap> Mode;
}

/// <summary>Drives the <see cref="AnimationPlayer"/> of its Entity by an Animation Graph.</summary>
[IcicleComponent("icicle.AnimationController", Icon = "animation", Requires = [typeof(AnimationPlayer)])]
public partial struct AnimationController
{
    /// <summary>The Animation Graph to run. Without one, the Animation Player plays on as it is.</summary>
    [IcicleField(AssetKind = AnimationGraphCodec.KindId)]
    public AssetHandle Graph;

    /// <summary>Off, the graph stands still and the Animation Player plays on with the slots it has.</summary>
    [IcicleField(AsNumber = true)]
    public bool Enabled = true;

    /// <summary>Index of the current state in the graph, written by the engine. -1 enters the default state in the next Step.</summary>
    public int StateIndex = -1;
    /// <summary>Index of the state a transition is fading to, written by the engine; -1 when no transition runs.</summary>
    public int NextStateIndex = -1;
    /// <summary>Time spent in the current state, multiplied by the speed of the state. The engine writes it and compares it with exit times.</summary>
    [IcicleField(Unit = "s")]
    public float StateTime;
    /// <summary>Time since the running transition began, written by the engine.</summary>
    [IcicleField(Unit = "s")]
    public float TransitionTime;
    /// <summary>Length of the running transition, written by the engine; 0 when none runs.</summary>
    [IcicleField(Unit = "s")]
    public float TransitionDuration;
    /// <summary>Value of the first parameter of the graph. A bool or trigger is on when it is not 0; a trigger returns to 0 when a transition uses it.</summary>
    public float Param0;
    /// <summary>Value of the second parameter of the graph, as <see cref="Param0"/>.</summary>
    public float Param1;
    /// <summary>Value of the third parameter of the graph, as <see cref="Param0"/>.</summary>
    public float Param2;
    /// <summary>Value of the fourth parameter of the graph, as <see cref="Param0"/>.</summary>
    public float Param3;
    /// <summary>Value of the fifth parameter of the graph, as <see cref="Param0"/>.</summary>
    public float Param4;
    /// <summary>Value of the sixth parameter of the graph, as <see cref="Param0"/>.</summary>
    public float Param5;
    /// <summary>Value of the seventh parameter of the graph, as <see cref="Param0"/>.</summary>
    public float Param6;
    /// <summary>Value of the eighth parameter of the graph, as <see cref="Param0"/>.</summary>
    public float Param7;
    /// <summary>Which parameters were set, one bit each, the lowest for Param0. One that is 0 and has no bit here starts at the default of the graph.</summary>
    public uint SetParams;

    /// <summary>The value of a parameter of the graph by its place there, from 0 to 7; throws for any other number.</summary>
    public float GetParam(int index) => index switch
    {
        0 => Param0,
        1 => Param1,
        2 => Param2,
        3 => Param3,
        4 => Param4,
        5 => Param5,
        6 => Param6,
        7 => Param7,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    /// <summary>These values with parameter <paramref name="index"/> set, in <see cref="SetParams"/> too: a parameter set to 0 is 0, not its default.</summary>
    public AnimationController WithParam(int index, float value) => (index switch
    {
        0 => this with { Param0 = value },
        1 => this with { Param1 = value },
        2 => this with { Param2 = value },
        3 => this with { Param3 = value },
        4 => this with { Param4 = value },
        5 => this with { Param5 = value },
        6 => this with { Param6 = value },
        7 => this with { Param7 = value },
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    }) with { SetParams = SetParams | (1u << index) };

    /// <summary>
    /// The value parameter <paramref name="index"/> has in <paramref name="graph"/>: its default when nothing set it before
    /// the first evaluation, which is while the controller is in no State of the graph.
    /// </summary>
    internal float ParamIn(AnimationGraph graph, int index)
    {
        var value = GetParam(index);
        return value == 0f && (SetParams & (1u << index)) == 0u && (StateIndex < 0 || StateIndex >= graph.States.Count)
            ? graph.Parameters[index].DefaultValue
            : value;
    }
}

public enum AnimationInterpolation
{
    Step,
    Linear,
    CubicSpline,
}

public static class AnimationInterpolationExtensions
{
    public static string ToWireName(this AnimationInterpolation interp) => interp switch
    {
        AnimationInterpolation.Step => "step",
        AnimationInterpolation.Linear => "linear",
        AnimationInterpolation.CubicSpline => "cubicSpline",
        _ => throw new ArgumentOutOfRangeException(nameof(interp), interp, null),
    };

    public static AnimationInterpolation Parse(string? text) => text switch
    {
        null or "" or "linear" => AnimationInterpolation.Linear,
        "step" => AnimationInterpolation.Step,
        "cubicSpline" => AnimationInterpolation.CubicSpline,
        _ => throw new FormatException($"Unknown animation interpolation \"{text}\"."),
    };
}

/// <summary>Raw channel data used when authoring or encoding an <see cref="AnimationClip"/>.</summary>
public sealed record AnimationChannelData(
    uint Target,
    string Path,
    float[] Times,
    float[] Values,
    AnimationInterpolation Interpolation = AnimationInterpolation.Linear);

/// <summary>Deterministic timed notify embedded in an <see cref="AnimationClip"/>.</summary>
public sealed record AnimationEventData(
    float Time,
    string Name,
    string Payload = "",
    float Value = 0f);

/// <summary>Authoring model for an <c>.anim</c> TOML or binary clip.</summary>
public sealed record AnimationClipData(
    IReadOnlyList<AnimationChannelData> Channels,
    float? Duration = null,
    IReadOnlyDictionary<uint, string>? TargetPaths = null,
    IReadOnlyList<AnimationEventData>? Events = null,
    AnimationRootTrack? Root = null);

/// <summary>Resolved channel inside a loaded <see cref="AnimationClip"/>.</summary>
public sealed record AnimationChannel(
    uint Target,
    string Path,
    AnimationInterpolation Interpolation,
    float[] Times,
    float[] Values,
    string Component,
    string Field,
    int Start,
    int Stride,
    bool IsRotation,
    bool IsInteger);

internal readonly record struct ResolvedChannel(AnimationChannel Channel, SchemaField Field);

/// <summary>Decoded <c>icicle.animationClip</c> asset sorted by <c>(Target asc, Path asc)</c>.</summary>
public sealed record AnimationClip(
    float Duration,
    IReadOnlyList<AnimationChannel> Channels,
    IReadOnlyDictionary<uint, string>? TargetPaths = null,
    IReadOnlyList<AnimationEventData>? Events = null,
    AnimationRootTrack? Root = null)
{
    private static readonly Dictionary<uint, ResolvedChannel[]> EmptyResolvedChannels = [];
    private ConcurrentDictionary<ComponentDefinition, Dictionary<uint, ResolvedChannel[]>>? _resolvedChannels;
    private ConditionalWeakTable<AnimationGraphMask, ConcurrentDictionary<ComponentDefinition, Dictionary<uint, ResolvedChannel[]>>>? _maskedResolvedChannels;

    public IReadOnlyList<AnimationEventData> Events { get; init; } = Events ?? [];

    // Exclude lazy cache from `with` copies and record equality.
    private AnimationClip(AnimationClip original)
    {
        Duration = original.Duration;
        Channels = original.Channels;
        TargetPaths = original.TargetPaths;
        Events = original.Events;
        Root = original.Root;
    }

    public bool Equals(AnimationClip? other) =>
        other is not null &&
        EqualityComparer<float>.Default.Equals(Duration, other.Duration) &&
        EqualityComparer<IReadOnlyList<AnimationChannel>>.Default.Equals(Channels, other.Channels) &&
        EqualityComparer<IReadOnlyDictionary<uint, string>?>.Default.Equals(TargetPaths, other.TargetPaths) &&
        Events.SequenceEqual(other.Events) &&
        Root == other.Root;

    public override int GetHashCode() => HashCode.Combine(Duration, Channels, TargetPaths, Events.Count);

    internal Dictionary<uint, ResolvedChannel[]> GetResolvedChannels(ComponentDefinition component)
    {
        var cache = Volatile.Read(ref _resolvedChannels);
        if (cache is null)
        {
            var created = new ConcurrentDictionary<ComponentDefinition, Dictionary<uint, ResolvedChannel[]>>(ReferenceEqualityComparer.Instance);
            cache = Interlocked.CompareExchange(ref _resolvedChannels, created, null) ?? created;
        }
        if (cache.TryGetValue(component, out var existing)) return existing;
        var built = BuildResolvedChannels(component);
        return cache.GetOrAdd(component, built);
    }

    internal Dictionary<uint, ResolvedChannel[]> GetResolvedChannels(ComponentDefinition component, AnimationGraphMask? mask)
    {
        if (mask is null || mask.IsEmpty) return GetResolvedChannels(component);
        var table = Volatile.Read(ref _maskedResolvedChannels);
        if (table is null)
        {
            var created = new ConditionalWeakTable<AnimationGraphMask, ConcurrentDictionary<ComponentDefinition, Dictionary<uint, ResolvedChannel[]>>>();
            table = Interlocked.CompareExchange(ref _maskedResolvedChannels, created, null) ?? created;
        }
        var byComp = table.GetValue(
            mask,
            static _ => new ConcurrentDictionary<ComponentDefinition, Dictionary<uint, ResolvedChannel[]>>(ReferenceEqualityComparer.Instance));
        if (byComp.TryGetValue(component, out var existing)) return existing;
        var unfiltered = GetResolvedChannels(component);
        if (unfiltered.Count == 0) return byComp.GetOrAdd(component, EmptyResolvedChannels);
        Dictionary<uint, ResolvedChannel[]>? filtered = null;
        foreach (var (targetId, channels) in unfiltered)
        {
            string? targetPath = null;
            TargetPaths?.TryGetValue(targetId, out targetPath);
            if (!mask.Matches(targetId, targetPath)) continue;
            filtered ??= new Dictionary<uint, ResolvedChannel[]>();
            filtered[targetId] = channels;
        }
        return byComp.GetOrAdd(component, filtered ?? EmptyResolvedChannels);
    }

    private Dictionary<uint, ResolvedChannel[]> BuildResolvedChannels(ComponentDefinition component)
    {
        var compId = component.Id;
        var schema = component.Schema;
        Dictionary<uint, List<ResolvedChannel>>? grouped = null;
        for (var i = 0; i < Channels.Count; i++)
        {
            var ch = Channels[i];
            if (!string.Equals(ch.Component, compId, StringComparison.Ordinal)) continue;
            grouped ??= new Dictionary<uint, List<ResolvedChannel>>();
            if (!grouped.TryGetValue(ch.Target, out var list))
            {
                list = [];
                grouped[ch.Target] = list;
            }
            list.Add(new ResolvedChannel(ch, schema.GetField(ch.Field)));
        }
        if (grouped is null) return EmptyResolvedChannels;
        var result = new Dictionary<uint, ResolvedChannel[]>(grouped.Count);
        foreach (var (target, list) in grouped) result[target] = [.. list];
        return result;
    }
}

/// <summary>Plays up to three layers of Animation Clips over the <see cref="AnimationPlayer"/> of its Entity, with four slots each. The engine adds it when the Animation Graph has layers, and an enabled <see cref="AnimationController"/> then writes all of it.</summary>
[IcicleComponent("icicle.AnimationLayers", Icon = "animation", Requires = [typeof(AnimationPlayer)])]
public partial struct AnimationLayers
{
    /// <summary>Index of the current state of each layer in the graph, written by the engine; -1 before the first Step and for a layer the graph does not have.</summary>
    public PerLayer<int> StateIndex = new(-1);
    /// <summary>Index of the state each layer is fading to, written by the engine; -1 when no transition runs.</summary>
    public PerLayer<int> NextStateIndex = new(-1);
    /// <summary>Time each layer has spent in its current state, multiplied by the speed of the state. The engine writes it.</summary>
    [IcicleField(Unit = "s")]
    public PerLayer<float> StateTime;
    /// <summary>Time since the running transition of each layer began, written by the engine.</summary>
    [IcicleField(Unit = "s")]
    public PerLayer<float> TransitionTime;
    /// <summary>Length of the running transition of each layer, written by the engine; 0 when none runs.</summary>
    [IcicleField(Unit = "s")]
    public PerLayer<float> TransitionDuration;
    /// <summary>How strongly each layer applies over what is below it, from 0 to 1. 0 turns the layer off.</summary>
    public PerLayer<float> LayerWeight = new(1f);
    /// <summary>How each layer combines with what is below it.</summary>
    public PerLayer<AnimationLayerBlendMode> BlendMode;

    /// <summary>The Animation Clip of each slot: four slots of the first layer, then of the second, then of the third. An empty slot plays nothing.</summary>
    [IcicleField(AssetKind = "icicle.animationClip")]
    public PerLayerSlot<AssetHandle> Clip;

    /// <summary>Position of each slot in its clip. The engine advances it by Speed.</summary>
    [IcicleField(Unit = "s")]
    public PerLayerSlot<float> Time;
    /// <summary>Playback rate of each slot: 1 is normal, 0 holds the pose, a negative value plays backwards.</summary>
    public PerLayerSlot<float> Speed = new(1f);
    /// <summary>Share of each slot in the blend of its own layer, relative to the other slots of that layer. At 0 the slot has no effect.</summary>
    public PerLayerSlot<float> Weight;
    /// <summary>What each slot does when its clip ends.</summary>
    public PerLayerSlot<AnimationWrap> Mode;
}

/// <summary>Up to two Animation Clips over everything that the <see cref="AnimationPlayer"/> of the Entity plays, which goes on beneath. A Cutscene writes it in every Step and takes it away again.</summary>
[IcicleComponent("icicle.AnimationOverride", Derived = true)]
public partial struct AnimationOverride
{
    /// <summary>The Animation Clips. An empty place plays nothing.</summary>
    [IcicleField(AssetKind = "icicle.animationClip")]
    public InlineArray2<AssetHandle> Clip;
    /// <summary>Position in each clip.</summary>
    [IcicleField(Unit = "s")]
    public InlineArray2<float> Time;
    /// <summary>Share of each clip, relative to the other.</summary>
    public InlineArray2<float> Share;
    /// <summary>How much of the pose is theirs, from 0 to 1. What they do not drive stays as it is beneath.</summary>
    public float Weight;
}

/// <summary>A slot of an <see cref="AnimationPlayer"/> in Once mode reached the end of its clip, or its beginning when it plays backwards. Slots of <see cref="AnimationLayers"/> send none.</summary>
[IcicleMessage("icicle.AnimationFinished")]
public partial struct AnimationFinished
{
    /// <summary>The Entity with the AnimationPlayer.</summary>
    public Entity Player;
    /// <summary>Index of the slot that ended, from 0 to 3.</summary>
    public uint Slot;
}

/// <summary>Playback passed an event placed in an Animation Clip. A slot or layer at weight 0 sends none.</summary>
[IcicleMessage("icicle.AnimationEvent")]
public partial struct AnimationEvent
{
    /// <summary>The Entity with the AnimationPlayer or AnimationLayers that plays the clip.</summary>
    public Entity Player;

    /// <summary>The Animation Clip that holds the event.</summary>
    [IcicleField(AssetKind = "icicle.animationClip")]
    public AssetHandle Clip;

    /// <summary>Index of the slot that plays the clip, from 0 to 3 within its Layer.</summary>
    public uint Slot;
    /// <summary>0 for a slot of the AnimationPlayer, 1 to 3 for the layers of AnimationLayers, 4 for a clip that a Cutscene plays.</summary>
    public uint Layer;
    /// <summary>Where the event is in the clip, in seconds.</summary>
    public float Time;
    /// <summary>Name of the event, as written in the clip.</summary>
    public FixedString64 Name;
    /// <summary>Free text of the event, as written in the clip; empty when it has none.</summary>
    public FixedString64 Payload;
    /// <summary>Number of the event, as written in the clip; 0 when it has none.</summary>
    public float Value;
}

/// <summary>Built-in animation playback components.</summary>
public static class AnimationComponents
{
    public const int PlayerSlots = 4;
    public const int MaxOverlayLayers = 3;
    public const int OverlaySlotsPerLayer = 4;
    public const int TotalOverlaySlots = MaxOverlayLayers * OverlaySlotsPerLayer;

    public static ComponentDefinition<AnimationPlayer> AnimationPlayer => global::Icicle.Animation.AnimationPlayer.Definition;

    public static ComponentDefinition<AnimationController> AnimationController => global::Icicle.Animation.AnimationController.Definition;

    public static ComponentDefinition<AnimationLayers> AnimationLayers => global::Icicle.Animation.AnimationLayers.Definition;

    public static ComponentDefinition<TwoBoneIk> TwoBoneIk => global::Icicle.Animation.TwoBoneIk.Definition;
    public static ComponentDefinition<FabrikIk> FabrikIk => global::Icicle.Animation.FabrikIk.Definition;

    public static MessageDefinition<AnimationFinished> AnimationFinished => global::Icicle.Animation.AnimationFinished.Definition;

    public static MessageDefinition<AnimationEvent> AnimationEvent => global::Icicle.Animation.AnimationEvent.Definition;
}

/// <summary>Binary &amp; <c>.anim</c> TOML encoding, property path resolution, keyframe sampling, and playback helpers.</summary>
public static partial class AnimationCodec
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["translation"] = "icicle.Transform.translation",
        ["rotation"] = "icicle.Transform.rotation",
        ["scale"] = "icicle.Transform.scale",
        ["morphWeights"] = "icicle.MorphWeights.weights",
    };

    [GeneratedRegex(@"^(.+)\.(\w+)(?:\[(\d+)\])?$")]
    private static partial Regex PropertyPathRegex();

    private static readonly JsonObject AnimTomlSchema = new()
    {
        ["properties"] = new JsonObject
        {
            ["duration"] = new JsonObject { ["type"] = "number" },
            ["targetPaths"] = new JsonObject { ["type"] = "object" },
            ["root"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["target"] = new JsonObject { ["type"] = "integer" },
                    ["height"] = new JsonObject { ["type"] = "boolean" },
                    ["times"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                    ["move"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                    ["turn"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                },
            },
            ["channels"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["target"] = new JsonObject { ["type"] = "integer" },
                        ["path"] = new JsonObject { ["type"] = "string" },
                        ["interpolation"] = new JsonObject { ["type"] = "string" },
                        ["times"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                        ["values"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" } },
                    },
                },
            },
            ["events"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["time"] = new JsonObject { ["type"] = "number" },
                        ["name"] = new JsonObject { ["type"] = "string" },
                        ["payload"] = new JsonObject { ["type"] = "string" },
                        ["value"] = new JsonObject { ["type"] = "number" },
                    },
                },
            },
        },
    };

    public const int MaxEventStringBytes = 64;

    internal static AnimationEventData[] ValidateAndSortEvents(IReadOnlyList<AnimationEventData>? events, string path)
    {
        if (events is null || events.Count == 0) return [];
        var indexed = new (AnimationEventData Event, int Index)[events.Count];
        for (var i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            if (!float.IsFinite(ev.Time) || ev.Time < 0f)
                throw new FormatException($"\"{path}\" event {i} time must be finite and non-negative.");
            if (string.IsNullOrWhiteSpace(ev.Name))
                throw new FormatException($"\"{path}\" event {i} name must be non-empty.");
            if (Encoding.UTF8.GetByteCount(ev.Name) > MaxEventStringBytes)
                throw new FormatException($"\"{path}\" event \"{ev.Name}\" exceeds {MaxEventStringBytes} UTF-8 bytes.");
            var payload = ev.Payload ?? string.Empty;
            if (Encoding.UTF8.GetByteCount(payload) > MaxEventStringBytes)
                throw new FormatException($"\"{path}\" event \"{ev.Name}\" payload exceeds {MaxEventStringBytes} UTF-8 bytes.");
            if (!float.IsFinite(ev.Value))
                throw new FormatException($"\"{path}\" event \"{ev.Name}\" value must be a finite number.");
            indexed[i] = (ev.Payload is null ? ev with { Payload = string.Empty } : ev, i);
        }
        Array.Sort(indexed, static (a, b) =>
        {
            var cmp = a.Event.Time.CompareTo(b.Event.Time);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.Event.Name, b.Event.Name);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });
        var sorted = new AnimationEventData[indexed.Length];
        for (var i = 0; i < indexed.Length; i++) sorted[i] = indexed[i].Event;
        return sorted;
    }

    private static AnimationEventData[] ParseEventsJson(JsonNode? node, string path)
    {
        if (node is null) return [];
        if (node is not JsonArray arr)
            throw new FormatException($"\"{path}\" events must be an array.");
        if (arr.Count == 0) return [];
        var list = new AnimationEventData[arr.Count];
        for (var i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonObject eo)
                throw new FormatException($"\"{path}\" event {i} must be a table.");
            if (!JsonSchemaValidator.TryGetDouble(eo["time"], out var td))
                throw new FormatException($"\"{path}\" event {i} must declare a numeric time.");
            if (!JsonSchemaValidator.TryGetString(eo["name"], out var name))
                throw new FormatException($"\"{path}\" event {i} must declare a string name.");
            var payload = string.Empty;
            if (eo.TryGetPropertyValue("payload", out var pn) && pn is not null)
            {
                if (!JsonSchemaValidator.TryGetString(pn, out var ps))
                    throw new FormatException($"\"{path}\" event {i} payload must be a string.");
                payload = ps;
            }
            var val = 0f;
            if (eo.TryGetPropertyValue("value", out var vn) && vn is not null)
            {
                if (!JsonSchemaValidator.TryGetDouble(vn, out var vd))
                    throw new FormatException($"\"{path}\" event {i} value must be a finite number.");
                val = (float)vd;
            }
            list[i] = new AnimationEventData((float)td, name, payload, val);
        }
        return ValidateAndSortEvents(list, path);
    }

    private static JsonArray EventsToJsonArray(IReadOnlyList<AnimationEventData> events, bool omitDefaults)
    {
        var arr = new JsonArray();
        foreach (var ev in events)
        {
            var eo = new JsonObject
            {
                ["time"] = ValueCodec.ShortestF32(ev.Time),
                ["name"] = ev.Name,
            };
            if (!omitDefaults || !string.IsNullOrEmpty(ev.Payload))
                eo["payload"] = ev.Payload;
            if (!omitDefaults || ev.Value != 0f)
                eo["value"] = ValueCodec.ShortestF32(ev.Value);
            arr.Add((JsonNode?)eo);
        }
        return arr;
    }

    /// <summary>Computes the FNV-1a 32-bit Target Id for a node name path.</summary>
    public static uint TargetId(string namePath) => Fnv1a.Hash32Value(namePath);

    /// <summary>Encodes an <see cref="AnimationClipData"/> into canonical <c>.anim</c> TOML text.</summary>
    public static string ToToml(AnimationClipData clip) => TomlEmitter.Emit(ToJson(clip), AnimTomlSchema);

    /// <summary>The document a <c>.anim</c> file holds for <paramref name="clip"/>.</summary>
    public static JsonObject ToJson(AnimationClipData clip)
    {
        var duration = clip.Duration ?? ComputeDuration(clip);
        var doc = new JsonObject { ["duration"] = ValueCodec.ShortestF32(duration) };
        if (clip.TargetPaths is { Count: > 0 })
        {
            var tp = new JsonObject();
            foreach (var (k, v) in clip.TargetPaths.OrderBy(static kv => kv.Key))
                tp[k.ToString(CultureInfo.InvariantCulture)] = v;
            doc["targetPaths"] = tp;
        }
        if (clip.Root is { } root)
        {
            doc["root"] = new JsonObject
            {
                ["target"] = root.Target,
                ["height"] = root.Height,
                ["times"] = Floats(root.Times),
                ["move"] = Floats(root.Move),
                ["turn"] = Floats(root.Turn),
            };
        }
        var chArr = new JsonArray();
        foreach (var ch in clip.Channels)
        {
            chArr.Add((JsonNode?)new JsonObject
            {
                ["target"] = ch.Target,
                ["path"] = ch.Path,
                ["interpolation"] = ch.Interpolation.ToWireName(),
                ["times"] = Floats(ch.Times),
                ["values"] = Floats(ch.Values),
            });
        }
        doc["channels"] = chArr;
        var sortedEvents = ValidateAndSortEvents(clip.Events, "<anim>");
        if (sortedEvents.Length > 0)
            doc["events"] = EventsToJsonArray(sortedEvents, omitDefaults: true);
        return doc;
    }

    internal static JsonArray Floats(IEnumerable<float> values) =>
        new([.. values.Select(static v => (JsonNode?)JsonValue.Create(ValueCodec.ShortestF32(v)))]);

    /// <summary>The numbers of an array; what is no number reads as one that is refused later.</summary>
    private static float[] ReadFloats(JsonArray from) =>
        [.. from.Select(static node => JsonSchemaValidator.TryGetDouble(node, out var number) ? (float)number : float.NaN)];

    public static AnimationClipData FromToml(string text, string path = "<anim>")
    {
        var doc = TomlParser.Parse(AssetId.WithoutAssetId(text));
        return FromJson(doc, path);
    }

    public static AnimationClipData FromJson(JsonObject doc, string path = "<anim>")
    {
        if (doc["channels"] is not JsonArray chArr)
            throw new FormatException($"\"{path}\" must hold channels, each with times and values arrays.");
        var channels = new List<AnimationChannelData>(chArr.Count);
        foreach (var item in chArr)
        {
            if (item is not JsonObject co || co["times"] is not JsonArray tArr || co["values"] is not JsonArray vArr)
                throw new FormatException($"\"{path}\" must hold channels, each with times and values arrays.");
            if (!JsonSchemaValidator.TryGetInt64(co["target"], out var tgt) || tgt < 0 || tgt > uint.MaxValue)
                throw new FormatException($"\"{path}\" channel target must be a u32.");
            if (!JsonSchemaValidator.TryGetString(co["path"], out var cPath))
                throw new FormatException($"\"{path}\" channel path must be a string.");
            var interpStr = JsonSchemaValidator.TryGetString(co["interpolation"], out var isStr) ? isStr : null;
            var interp = AnimationInterpolationExtensions.Parse(interpStr);
            channels.Add(new AnimationChannelData((uint)tgt, cPath, ReadFloats(tArr), ReadFloats(vArr), interp));
        }

        float? duration = JsonSchemaValidator.TryGetDouble(doc["duration"], out var dur) ? (float)dur : null;
        Dictionary<uint, string>? targetPaths = null;
        if (doc["targetPaths"] is JsonObject tpObj)
        {
            targetPaths = [];
            foreach (var (k, v) in tpObj)
            {
                if (uint.TryParse(k, CultureInfo.InvariantCulture, out var id) && JsonSchemaValidator.TryGetString(v, out var name))
                    targetPaths[id] = name;
            }
        }
        var events = ParseEventsJson(doc["events"], path);
        return new AnimationClipData(channels, duration, targetPaths, events.Length > 0 ? events : null, ReadRoot(doc["root"], path));
    }

    private static AnimationRootTrack? ReadRoot(JsonNode? node, string path)
    {
        if (node is null) return null;
        if (node is not JsonObject root || root["times"] is not JsonArray times || root["move"] is not JsonArray move || root["turn"] is not JsonArray turn)
            throw new FormatException($"\"{path}\" root must be a table with the arrays times, move and turn.");
        if (!JsonSchemaValidator.TryGetInt64(root["target"], out var target) || target < 0 || target > uint.MaxValue)
            throw new FormatException($"\"{path}\" root target must be a u32.");
        return new AnimationRootTrack((uint)target, ReadFloats(times), ReadFloats(move), ReadFloats(turn), new JsonFields(root).BoolOrNull("height") ?? false).Checked(path);
    }

    /// <summary>Encodes an <see cref="AnimationClipData"/> into the binary wire format: <c>[u32 headerLen][JSON header padded to 4B][Float32 times+values]</c>.</summary>
    public static byte[] EncodeBinary(AnimationClipData clip)
    {
        var duration = clip.Duration ?? ComputeDuration(clip);
        var chArr = new JsonArray();
        var totalFloats = 0;
        foreach (var c in clip.Channels)
        {
            chArr.Add((JsonNode?)new JsonObject
            {
                ["target"] = c.Target,
                ["path"] = c.Path,
                ["interpolation"] = c.Interpolation.ToWireName(),
                ["keys"] = c.Times.Length,
                ["values"] = c.Values.Length,
            });
            totalFloats += c.Times.Length + c.Values.Length;
        }
        var header = new JsonObject
        {
            ["duration"] = (double)duration,
            ["channels"] = chArr,
        };
        if (clip.TargetPaths is { Count: > 0 })
        {
            var tp = new JsonObject();
            foreach (var (k, v) in clip.TargetPaths.OrderBy(static kv => kv.Key))
                tp[k.ToString(CultureInfo.InvariantCulture)] = v;
            header["targetPaths"] = tp;
        }
        if (clip.Root?.Checked("<anim>") is { } root)
        {
            header["root"] = new JsonObject { ["target"] = root.Target, ["height"] = root.Height, ["keys"] = root.Times.Length };
            totalFloats += root.Times.Length + root.Move.Length + root.Turn.Length;
        }
        var sortedEvents = ValidateAndSortEvents(clip.Events, "<anim>");
        if (sortedEvents.Length > 0)
            header["events"] = EventsToJsonArray(sortedEvents, omitDefaults: false);

        var jsonBytes = Encoding.UTF8.GetBytes(JsonUtil.ToCompactJson(header));
        var headerWords = (jsonBytes.Length + 3) / 4;
        var outBytes = new byte[4 * (1 + headerWords + totalFloats)];
        BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(0, 4), (uint)jsonBytes.Length);
        Buffer.BlockCopy(jsonBytes, 0, outBytes, 4, jsonBytes.Length);

        var floatSpan = MemoryMarshal.Cast<byte, float>(outBytes.AsSpan(4 * (1 + headerWords)));
        var at = 0;
        foreach (var c in clip.Channels)
        {
            c.Times.CopyTo(floatSpan.Slice(at, c.Times.Length));
            at += c.Times.Length;
            c.Values.CopyTo(floatSpan.Slice(at, c.Values.Length));
            at += c.Values.Length;
        }
        if (clip.Root is { } track)
        {
            track.Times.CopyTo(floatSpan[at..]);
            track.Move.CopyTo(floatSpan[(at + track.Times.Length)..]);
            track.Turn.CopyTo(floatSpan[(at + track.Times.Length * 4)..]);
        }
        return outBytes;
    }

    public static byte[] EncodeBinary(AnimationClip clip) => EncodeBinary(DataOf(clip));

    /// <summary>The authoring model of a decoded <paramref name="clip"/>.</summary>
    public static AnimationClipData DataOf(AnimationClip clip) => new(
        clip.Channels.Select(static c => new AnimationChannelData(c.Target, c.Path, c.Times, c.Values, c.Interpolation)).ToArray(),
        clip.Duration,
        clip.TargetPaths,
        clip.Events.Count > 0 ? clip.Events : null,
        clip.Root);

    public static (string Component, string Field, int Start, int Stride, bool IsRotation, bool IsInteger) ResolvePropertyPath(
        IRegistry registry,
        string path,
        int width,
        AnimationInterpolation interpolation)
    {
        FormatException Fail(string why) => new($"Property Path \"{path}\" {why}.");
        var expanded = Aliases.TryGetValue(path, out var alias) ? alias : path;
        var m = PropertyPathRegex().Match(expanded);
        if (!m.Success) throw Fail("is not \"<Component>.<field>\" with an optional \"[index]\"");

        var compId = m.Groups[1].Value;
        var fieldName = m.Groups[2].Value;
        var start = m.Groups[3].Success ? int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;

        var c = registry.GetEntry(ComponentDefinition.Kind, compId)?.Value
            ?? throw Fail($"names no registered Component \"{compId}\"{(registry.HowToRegister(compId) is { } how ? $": {how.TrimEnd('.')}" : "")}");
        if (c.IsObject || !c.Schema.TryGetField(fieldName, out var sf))
            throw Fail($"names no field \"{fieldName}\" of \"{compId}\"");
        var f = sf.Field;
        if (f.AnimateMode is null)
            throw Fail("names a field that is not animatable");

        var elem = f.Element ?? f;
        var isInteger = elem.Kind is FieldKind.I32 or FieldKind.U32 or FieldKind.Enum;
        var length = f.Element is not null ? f.ElementCount : 1;
        var isRotation = f.AnimateMode == "rotation";
        if (isRotation && width != 4)
            throw Fail($"drives a rotation, which takes 4 numbers per keyframe, not {width}");
        if (width < 1 || start + width > length)
            throw Fail($"drives items {start} to {start + width - 1}, but its field has {length}");
        if (f.AnimateMode == "discrete" && (width != length || interpolation != AnimationInterpolation.Step))
            throw Fail("drives a discrete field, which requires whole values and step interpolation");
        if (isInteger && interpolation != AnimationInterpolation.Step)
            throw Fail("drives integers, which only step interpolation can");

        return (c.Id, fieldName, start, width, isRotation, isInteger);
    }

    /// <summary>Fails for keyframe times that cannot be searched; <paramref name="at"/> is what the message begins with.</summary>
    internal static void CheckTimes(ReadOnlySpan<float> times, string at)
    {
        var prev = float.NegativeInfinity;
        foreach (var t in times)
        {
            if (!float.IsFinite(t) || t <= prev) throw new FormatException($"{at} must have finite, strictly increasing keyframe times.");
            prev = t;
        }
    }

    /// <summary>How many numbers a keyframe has.</summary>
    internal static int WidthOf(float[] times, float[] values, AnimationInterpolation interpolation, string at)
    {
        var perWidth = times.Length * (interpolation == AnimationInterpolation.CubicSpline ? 3 : 1);
        return values.Length > 0 && values.Length % perWidth == 0
            ? values.Length / perWidth
            : throw new FormatException($"{at} value count {values.Length} is not divisible by {perWidth}.");
    }

    internal static AnimationChannel ChannelOf(
        IRegistry registry, uint target, string path, AnimationInterpolation interpolation, float[] times, float[] values, string at)
    {
        CheckTimes(times, at);
        var resolved = ResolvePropertyPath(registry, path, WidthOf(times, values, interpolation, at), interpolation);
        return new AnimationChannel(
            target, path, interpolation, times, values,
            resolved.Component, resolved.Field, resolved.Start, resolved.Stride,
            resolved.IsRotation, resolved.IsInteger);
    }

    public static AnimationClip DecodeBinary(ReadOnlySpan<byte> bytes, IRegistry registry, string path = "<anim>")
    {
        if (bytes.Length < 4) throw new FormatException($"\"{path}\" is truncated.");
        var hdrLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes[..4]);
        var floatOffset = 4 + ((hdrLen + 3) / 4) * 4;
        if (hdrLen < 0 || floatOffset > bytes.Length)
            throw new FormatException($"\"{path}\" header extends past end of file.");

        var header = JsonNode.Parse(Encoding.UTF8.GetString(bytes.Slice(4, hdrLen))) as JsonObject
            ?? throw new FormatException($"\"{path}\" header is not a JSON object.");
        var duration = JsonSchemaValidator.TryGetDouble(header["duration"], out var d) ? (float)d : 0f;
        var chArr = header["channels"] as JsonArray ?? new JsonArray();
        var floats = MemoryMarshal.Cast<byte, float>(bytes[floatOffset..]);

        var channels = new List<AnimationChannel>(chArr.Count);
        var at = 0;
        for (var ci = 0; ci < chArr.Count; ci++)
        {
            var co = chArr[ci] as JsonObject ?? throw new FormatException($"\"{path}\" channel {ci} is invalid.");
            var tgt = (uint)co["target"]!.GetValue<long>();
            var cPath = co["path"]!.GetValue<string>();
            var interp = AnimationInterpolationExtensions.Parse(co["interpolation"]?.GetValue<string>());
            var keys = co["keys"]!.GetValue<int>();
            var valCount = co["values"]!.GetValue<int>();
            if (keys <= 0 || valCount <= 0 || at + keys + valCount > floats.Length)
                throw new FormatException($"The clip ends before Channel \"{cPath}\" does.");

            var times = floats.Slice(at, keys).ToArray();
            var values = floats.Slice(at + keys, valCount).ToArray();
            at += keys + valCount;

            channels.Add(ChannelOf(registry, tgt, cPath, interp, times, values, $"\"{path}\" Channel {ci} (\"{cPath}\")"));
        }

        AnimationRootTrack? root = null;
        if (header["root"] is JsonObject ro)
        {
            var keys = ro["keys"]!.GetValue<int>();
            if (keys <= 0 || keys > (floats.Length - at) / 5) throw new FormatException($"\"{path}\" ends before its root track does.");
            root = new AnimationRootTrack(
                (uint)ro["target"]!.GetValue<long>(),
                floats.Slice(at, keys).ToArray(),
                floats.Slice(at + keys, keys * 3).ToArray(),
                floats.Slice(at + keys * 4, keys).ToArray(),
                ro["height"]!.GetValue<bool>()).Checked(path);
        }

        channels.Sort(static (a, b) =>
        {
            var cmp = a.Target.CompareTo(b.Target);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Path, b.Path);
        });

        Dictionary<uint, string>? targetPaths = null;
        if (header["targetPaths"] is JsonObject tpObj)
        {
            targetPaths = [];
            foreach (var (k, v) in tpObj)
            {
                if (uint.TryParse(k, CultureInfo.InvariantCulture, out var id) && JsonSchemaValidator.TryGetString(v, out var name))
                    targetPaths[id] = name;
            }
        }
        var events = ParseEventsJson(header["events"], path);
        return new AnimationClip(duration, channels, targetPaths, events, root);
    }

    /// <summary>Samples <paramref name="channel"/> at <paramref name="time"/> into <paramref name="output"/> (length &gt;= <c>Stride</c>).</summary>
    public static void SampleChannel(AnimationChannel channel, float time, Span<float> output)
    {
        var times = channel.Times;
        var vals = channel.Values;
        var w = channel.Stride;
        var n = times.Length;
        var isCubic = channel.Interpolation == AnimationInterpolation.CubicSpline;

        if (n == 1 || time <= times[0])
        {
            var off = isCubic ? w : 0;
            vals.AsSpan(off, w).CopyTo(output);
            if (channel.IsRotation) NormalizeQuat(output);
            return;
        }
        if (time >= times[n - 1])
        {
            var off = isCubic ? (n - 1) * 3 * w + w : (n - 1) * w;
            vals.AsSpan(off, w).CopyTo(output);
            if (channel.IsRotation) NormalizeQuat(output);
            return;
        }

        // Binary search for largest index k with times[k] <= time.
        var lo = 0;
        var hi = n - 1;
        while (lo + 1 < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (times[mid] <= time) lo = mid;
            else hi = mid;
        }

        if (channel.Interpolation == AnimationInterpolation.Step)
        {
            vals.AsSpan(lo * w, w).CopyTo(output);
            if (channel.IsRotation) NormalizeQuat(output);
            return;
        }

        var dt = times[hi] - times[lo];
        var s = dt > 0f ? (time - times[lo]) / dt : 0f;

        if (channel.Interpolation == AnimationInterpolation.Linear)
        {
            var a = vals.AsSpan(lo * w, w);
            var b = vals.AsSpan(hi * w, w);
            if (channel.IsRotation)
            {
                Slerp(a, b, s, output);
                return;
            }
            for (var i = 0; i < w; i++) output[i] = a[i] + (b[i] - a[i]) * s;
            return;
        }

        // Cubic Hermite spline: each keyframe stores [inTangent, value, outTangent].
        var s2 = s * s;
        var s3 = s2 * s;
        var h00 = 2f * s3 - 3f * s2 + 1f;
        var h10 = s3 - 2f * s2 + s;
        var h01 = -2f * s3 + 3f * s2;
        var h11 = s3 - s2;
        var baseA = lo * 3 * w;
        var baseB = hi * 3 * w;
        for (var i = 0; i < w; i++)
        {
            var vk = vals[baseA + w + i];
            var bk = vals[baseA + 2 * w + i];
            var vk1 = vals[baseB + w + i];
            var ak1 = vals[baseB + i];
            output[i] = h00 * vk + h10 * dt * bk + h01 * vk1 + h11 * dt * ak1;
        }
        if (channel.IsRotation) NormalizeQuat(output);
    }

    /// <summary>Writes what <paramref name="channel"/> says at <paramref name="time"/> into the words of a row of its Component.</summary>
    internal static void SampleInto(Span<uint> words, ComponentDefinition component, AnimationChannel channel, float time)
    {
        Span<float> values = channel.Stride <= 16 ? stackalloc float[channel.Stride] : new float[channel.Stride];
        SampleChannel(channel, time, values);
        AnimationPlugin.WriteAnimatedField(words, 0, component.Schema.GetField(channel.Field), channel.Start, values);
    }

    public static void Slerp(ReadOnlySpan<float> a, ReadOnlySpan<float> b, float t, Span<float> dst)
    {
        double ax = a[0], ay = a[1], az = a[2], aw = a[3];
        double bx = b[0], by = b[1], bz = b[2], bw = b[3];
        var dot = ax * bx + ay * by + az * bz + aw * bw;
        if (dot < 0.0)
        {
            dot = -dot;
            bx = -bx; by = -by; bz = -bz; bw = -bw;
        }
        if (dot >= 0.9995)
        {
            dst[0] = (float)(ax + (bx - ax) * t);
            dst[1] = (float)(ay + (by - ay) * t);
            dst[2] = (float)(az + (bz - az) * t);
            dst[3] = (float)(aw + (bw - aw) * t);
            NormalizeQuat(dst);
            return;
        }
        var theta = SimMath.Acos(Math.Clamp(dot, -1.0, 1.0));
        var sinTheta = SimMath.Sin(theta);
        var wa = SimMath.Sin((1.0 - t) * theta) / sinTheta;
        var wb = SimMath.Sin(t * theta) / sinTheta;
        dst[0] = (float)(wa * ax + wb * bx);
        dst[1] = (float)(wa * ay + wb * by);
        dst[2] = (float)(wa * az + wb * bz);
        dst[3] = (float)(wa * aw + wb * bw);
        NormalizeQuat(dst);
    }

    internal static void NormalizeQuat(Span<float> q)
    {
        var len = Math.Sqrt((double)q[0] * q[0] + (double)q[1] * q[1] + (double)q[2] * q[2] + (double)q[3] * q[3]);
        if (len > 1e-12)
        {
            q[0] = (float)(q[0] / len);
            q[1] = (float)(q[1] / len);
            q[2] = (float)(q[2] / len);
            q[3] = (float)(q[3] / len);
        }
        else
        {
            q[0] = 0f; q[1] = 0f; q[2] = 0f; q[3] = 1f;
        }
    }

    private static float ComputeDuration(AnimationClipData clip)
    {
        var max = clip.Root is { Times.Length: > 0 } root ? MathF.Max(0f, root.Times[^1]) : 0f;
        foreach (var c in clip.Channels)
        {
            if (c.Times.Length > 0 && c.Times[^1] > max) max = c.Times[^1];
        }
        return max;
    }

    /// <summary>Asset Kind <c>icicle.animationClip</c> supporting <c>.anim</c> TOML and encoded binary payloads.</summary>
    public static AssetKindDefinition ClipKind { get; } = AssetKindDefinition.DefineSync(
        "icicle.animationClip",
        static (source, ctx) =>
        {
            var bytes = AssetId.EndsIn(ctx.Path, AssetSuffixes.Anim)
                ? EncodeBinary(FromToml(Encoding.UTF8.GetString(source), ctx.Path))
                : source;
            return DecodeBinary(bytes, ctx.Registry, ctx.Path);
        },
        extensions: [AssetSuffixes.Anim],
        look: new AssetLook("Animation Clip", "animation", "animation"),
        author: static (json, _) => Encoding.UTF8.GetBytes(ToToml(FromJson(json as JsonObject ?? new JsonObject()))),
        encode: EncodeBinary,
        describe: static clip =>
        {
            var chArr = new JsonArray();
            foreach (var c in clip.Channels)
            {
                var co = new JsonObject
                {
                    ["target"] = c.Target,
                    ["path"] = c.Path,
                    ["interpolation"] = c.Interpolation.ToWireName(),
                    ["keys"] = c.Times.Length,
                };
                if (clip.TargetPaths is not null && clip.TargetPaths.TryGetValue(c.Target, out var tp))
                    co["targetPath"] = tp;
                chArr.Add((JsonNode?)co);
            }
            var desc = new JsonObject
            {
                ["duration"] = (double)clip.Duration,
                ["channels"] = chArr,
            };
            if (clip.TargetPaths is { Count: > 0 })
            {
                var tpObj = new JsonObject();
                foreach (var (k, v) in clip.TargetPaths) tpObj[k.ToString(CultureInfo.InvariantCulture)] = v;
                desc["targetPaths"] = tpObj;
            }
            if (clip.Root is { } root)
            {
                var travel = root.Between(0f, clip.Duration);
                desc["root"] = new JsonObject
                {
                    ["target"] = root.Target,
                    ["height"] = root.Height,
                    ["keys"] = root.Times.Length,
                    ["move"] = Floats([travel.Move.X, travel.Move.Y, travel.Move.Z]),
                    ["turn"] = ValueCodec.ShortestF32(travel.Turn),
                };
            }
            if (clip.Events.Count > 0)
                desc["events"] = EventsToJsonArray(clip.Events, omitDefaults: false);
            return desc;
        });

    /// <summary>Plays <paramref name="clipHandle"/> immediately on <paramref name="slot"/> (clearing other slots' weight only when requested).</summary>
    public static void Play(World world, Entity player, uint clipHandle, int slot = 0, string mode = "loop", float speed = 1f, float weight = 1f)
    {
        Span<uint> row = stackalloc uint[AnimationComponents.AnimationPlayer.Schema.StrideWords];
        AnimationSlots.CopyRow(world, player, AnimationComponents.AnimationPlayer, row);
        AnimationSlots.Player(row, 0).Play(slot, clipHandle, mode, speed, weight);
        world.SetRawWords(player, AnimationComponents.AnimationPlayer, row);
    }

    /// <summary>Plays <paramref name="clipHandle"/> directly on overlay <paramref name="layer"/> (<c>0..2</c>) and <paramref name="slot"/> (<c>0..3</c>).</summary>
    public static void PlayLayer(
        World world,
        Entity player,
        int layer,
        uint clipHandle,
        int slot = 0,
        string mode = "loop",
        float speed = 1f,
        float weight = 1f,
        float layerWeight = 1f,
        string blendMode = "override")
    {
        Span<uint> row = stackalloc uint[AnimationComponents.AnimationLayers.Schema.StrideWords];
        AnimationSlots.CopyRow(world, player, AnimationComponents.AnimationLayers, row);
        AnimationSlots.Layers(row, 0).Play(layer, slot, clipHandle, mode, speed, weight, layerWeight, blendMode);
        world.SetRawWords(player, AnimationComponents.AnimationLayers, row);
    }

    /// <summary>Crossfades smoothly into <paramref name="clipHandle"/> over <paramref name="duration"/> seconds.</summary>
    public static int Crossfade(World world, Entity player, uint clipHandle, float duration, string mode = "loop", float speed = 1f)
    {
        Span<uint> row = stackalloc uint[AnimationComponents.AnimationPlayer.Schema.StrideWords];
        AnimationSlots.CopyRow(world, player, AnimationComponents.AnimationPlayer, row);
        var chosen = AnimationSlots.Player(row, 0).Crossfade(clipHandle, duration, mode, speed);
        world.SetRawWords(player, AnimationComponents.AnimationPlayer, row);
        return chosen;
    }

    public static float[] ToFloatArray(object raw)
    {
        if (raw is float[] fa) return (float[])fa.Clone();
        var list = (System.Collections.IList)raw;
        var res = new float[list.Count];
        for (var i = 0; i < list.Count; i++) res[i] = Convert.ToSingle(list[i]!, CultureInfo.InvariantCulture);
        return res;
    }

    public static object[] BoxArray<T>(T[] items)
    {
        var boxed = new object[items.Length];
        for (var i = 0; i < items.Length; i++) boxed[i] = items[i]!;
        return boxed;
    }
}

/// <summary>One field item mutated by an Edit Mode <see cref="PosePreview"/>.</summary>
public sealed record PreviewWrittenItem(
    Entity Entity,
    ComponentDefinition Component,
    string Field,
    int Index,
    object? Before,
    object? After);

public delegate void PreviewWriteDelegate(Entity entity, ComponentDefinition component, IReadOnlyDictionary<string, object?> values);

/// <summary>One overlay layer inside an Edit Mode <see cref="PosePreview"/>.</summary>
public interface IPreviewLayer
{
    void Apply(World world, PreviewWriteDelegate write);
    void End(World world) { }
}

public sealed class PosePreviewLayer(
    string clipRef,
    float time,
    float duration,
    Action<World, PreviewWriteDelegate> apply) : IPreviewLayer
{
    public string Clip { get; } = clipRef;
    public float Time { get; } = time;
    public float Duration { get; } = duration;
    public void Apply(World world, PreviewWriteDelegate write) => apply(world, write);
    public void End(World world) { }
}

public sealed class ExpressionPreviewLayer(
    float[] weights,
    Action<World, PreviewWriteDelegate> apply,
    Action<World>? end = null) : IPreviewLayer
{
    public float[] Weights { get; } = (float[])weights.Clone();
    public void Apply(World world, PreviewWriteDelegate write) => apply(world, write);
    public void End(World world) => end?.Invoke(world);
}

/// <summary>Active Edit Mode two-layer pose preview snapshot for a single root Entity.</summary>
public sealed record ActivePosePreview(
    Entity Entity,
    bool BoundToSceneInstance,
    uint Spawn,
    PosePreviewLayer? Pose,
    ExpressionPreviewLayer? Expressions,
    IReadOnlyList<Entity> Targets,
    IReadOnlyList<PreviewWrittenItem> Written);

/// <summary>
/// Manages per-World dual-layer Edit Mode pose previews (clip pose + VRM expression).
/// Restoring writes back entries in reverse order ONLY when the current field element still matches
/// the previewed value, leaving subsequent manual edits untouched.
/// </summary>
public static class PosePreview
{
    private sealed class Holder
    {
        public ActivePosePreview? Current;
    }

    private static readonly ConditionalWeakTable<World, Holder> Store = new();

    public static ActivePosePreview? GetCurrent(World world) =>
        Store.TryGetValue(world, out var h) ? h.Current : null;

    /// <summary>The active preview while what it posed is still there.</summary>
    public static ActivePosePreview? GetLive(World world) =>
        GetCurrent(world) is { } cur && IsLive(world, cur) ? cur : null;

    public static void RequireEditMode(App app)
    {
        if (app.Mode != AppMode.Edit)
            throw new IcicleError(IcicleErrorCodes.BadState, "Pose previews run only in Edit Mode.");
    }

    /// <summary>The answer of a state method one can subscribe to: no updates while the state equals the one read with cursor <paramref name="since"/>.</summary>
    public static JsonObject StateSince(JsonNode? state, string? since)
    {
        var cursor = Fnv1a.Hash64(JsonUtil.ToCompactJson(state));
        return new JsonObject { ["cursor"] = cursor, ["updates"] = since == cursor ? new JsonArray() : new JsonArray(state) };
    }

    public static bool IsLive(World world, ActivePosePreview preview)
    {
        if (!world.Alive(preview.Entity)) return false;
        if (preview.BoundToSceneInstance)
        {
            if (world.Get(preview.Entity, SceneComponents.SceneInstance) is null) return false;
            var spawned = world.Get(preview.Entity, SceneComponents.SpawnedScene);
            if (spawned is null || (uint)spawned["spawn"]! != preview.Spawn) return false;
        }
        foreach (var t in preview.Targets)
        {
            if (!world.Alive(t)) return false;
        }
        return true;
    }

    public static ActivePosePreview? GetLiveFor(World world, Entity entity)
    {
        var cur = GetCurrent(world);
        if (cur is not null && cur.Entity == entity && IsLive(world, cur)) return cur;
        Restore(world);
        return null;
    }

    public static void RestoreInvalid(World world)
    {
        var cur = GetCurrent(world);
        if (cur is not null && !IsLive(world, cur)) Restore(world);
    }

    public static void Restore(World world)
    {
        if (!Store.TryGetValue(world, out var holder) || holder.Current is null) return;
        var prev = holder.Current;
        PutBack(world, prev.Written);
        prev.Pose?.End(world);
        prev.Expressions?.End(world);
        holder.Current = null;
    }

    public static void Repose(World world, Entity entity, PosePreviewLayer? pose, ExpressionPreviewLayer? expressions)
    {
        var holder = Store.GetOrCreateValue(world);
        if (holder.Current is { } old)
        {
            PutBack(world, old.Written);
            if (!ReferenceEquals(old.Pose, pose)) old.Pose?.End(world);
            if (!ReferenceEquals(old.Expressions, expressions)) old.Expressions?.End(world);
            holder.Current = null;
        }
        if (pose is null && expressions is null) return;

        var written = new List<PreviewWrittenItem>();
        var targets = new HashSet<Entity>();

        void Write(Entity e, ComponentDefinition component, IReadOnlyDictionary<string, object?> value)
        {
            targets.Add(e);
            var beforeRec = world.Get(e, component);
            world.Insert(e, component, value);
            var afterRec = world.Get(e, component);
            if (beforeRec is null || afterRec is null) return;

            foreach (var (field, afterRaw) in afterRec)
            {
                beforeRec.TryGetValue(field, out var beforeRaw);
                if (afterRaw is System.Collections.IList afterList && beforeRaw is System.Collections.IList beforeList)
                {
                    var len = Math.Min(afterList.Count, beforeList.Count);
                    for (var i = 0; i < len; i++)
                    {
                        if (!Equals(beforeList[i], afterList[i]))
                            written.Add(new PreviewWrittenItem(e, component, field, i, beforeList[i], afterList[i]));
                    }
                }
                else if (!Equals(beforeRaw, afterRaw))
                {
                    written.Add(new PreviewWrittenItem(e, component, field, -1, beforeRaw, afterRaw));
                }
            }
        }

        pose?.Apply(world, Write);
        expressions?.Apply(world, Write);

        var isInstance = world.Get(entity, SceneComponents.SceneInstance) is not null;
        var spawn = isInstance && world.Get(entity, SceneComponents.SpawnedScene) is { } ss ? (uint)ss["spawn"]! : 0u;
        holder.Current = new ActivePosePreview(entity, isInstance, spawn, pose, expressions, [.. targets], written);
    }

    private static void PutBack(World world, IReadOnlyList<PreviewWrittenItem> written)
    {
        var snapshots = new Dictionary<(Entity, ComponentDefinition), Dictionary<string, object?>>();
        for (var i = written.Count - 1; i >= 0; i--)
        {
            var w = written[i];
            if (!world.Alive(w.Entity)) continue;
            var key = (w.Entity, w.Component);
            if (!snapshots.TryGetValue(key, out var rec))
            {
                var live = world.Get(w.Entity, w.Component);
                if (live is null) continue;
                rec = live;
                snapshots[key] = rec;
            }
            if (!rec.TryGetValue(w.Field, out var current)) continue;
            if (w.Index >= 0 && current is System.Collections.IList list && w.Index < list.Count)
            {
                if (Equals(list[w.Index], w.After)) list[w.Index] = w.Before;
            }
            else if (w.Index < 0 && Equals(current, w.After))
            {
                rec[w.Field] = w.Before;
            }
        }
        foreach (var ((e, c), rec) in snapshots) world.Insert(e, c, rec);
    }

    /// <summary>
    /// The layer that samples <paramref name="clip"/> over the Animation Targets under <paramref name="root"/>, or null
    /// when it drives no Component of theirs.
    /// </summary>
    public static PosePreviewLayer? CreateClipLayer(World world, Entity root, string clipRef, AnimationClip clip, float time)
    {
        var targetsById = IndexTargets(world, root);
        var posed = new Dictionary<(Entity Entity, ComponentDefinition Component), List<AnimationChannel>>();
        foreach (var ch in clip.Channels)
        {
            if (!targetsById.TryGetValue(ch.Target, out var te) ||
                world.Registry.GetEntry(ComponentDefinition.Kind, ch.Component)?.Value is not { } comp ||
                world.Get(te, comp) is null)
            {
                continue;
            }
            if (!posed.TryGetValue((te, comp), out var list)) posed[(te, comp)] = list = [];
            list.Add(ch);
        }
        if (posed.Count == 0) return null;

        return new PosePreviewLayer(clipRef, time, clip.Duration, (world, write) =>
        {
            foreach (var ((te, comp), channels) in posed)
            {
                var current = world.Get(te, comp);
                if (current is null) continue;

                var patch = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var ch in channels)
                {
                    var sample = new float[ch.Stride];
                    AnimationCodec.SampleChannel(ch, time, sample);
                    var sf = comp.Schema.GetField(ch.Field);
                    sf.Field.ClampToBounds(sample);
                    if (sf.Field.Element is null)
                    {
                        patch[ch.Field] = ScalarFromFloat(sf.Field, sample[0]);
                    }
                    else
                    {
                        var curArr = patch.TryGetValue(ch.Field, out var existing) ? existing! : current[ch.Field]!;
                        var updated = CopyAndPatchArray(sf.Field, curArr, ch.Start, sample);
                        patch[ch.Field] = updated;
                    }
                }
                write(te, comp, patch);
            }
        });
    }

    public static Dictionary<uint, Entity> IndexTargets(World world, Entity root)
    {
        var map = new Dictionary<uint, Entity>();
        void Visit(Entity e)
        {
            var t = world.Get(e, RigComponents.AnimationTarget);
            if (t is not null)
            {
                var id = (uint)t["id"]!;
                map.TryAdd(id, e);
            }
            foreach (var child in world.Children(e)) Visit(child);
        }
        Visit(root);
        return map;
    }

    internal static object ScalarFromFloat(FieldSchema field, float v) => field.Kind switch
    {
        FieldKind.F32 => v,
        FieldKind.I32 => (int)MathF.Round(v),
        FieldKind.U32 => (uint)MathF.Max(0f, MathF.Round(v)),
        FieldKind.Enum => field.EnumNames![Math.Clamp((int)MathF.Round(v), 0, field.EnumNames!.Count - 1)],
        _ => v,
    };

    internal static object CopyAndPatchArray(FieldSchema field, object current, int start, ReadOnlySpan<float> sample)
    {
        var elem = field.Element!;
        if (current is float[] fa)
        {
            var copy = (float[])fa.Clone();
            sample.CopyTo(copy.AsSpan(start, sample.Length));
            return copy;
        }
        if (current is int[] ia)
        {
            var copy = (int[])ia.Clone();
            for (var i = 0; i < sample.Length; i++) copy[start + i] = (int)MathF.Round(sample[i]);
            return copy;
        }
        if (current is uint[] ua)
        {
            var copy = (uint[])ua.Clone();
            for (var i = 0; i < sample.Length; i++) copy[start + i] = (uint)MathF.Max(0f, MathF.Round(sample[i]));
            return copy;
        }
        var list = (System.Collections.IList)current;
        var arr = new object[list.Count];
        for (var i = 0; i < list.Count; i++) arr[i] = list[i]!;
        for (var i = 0; i < sample.Length; i++) arr[start + i] = ScalarFromFloat(elem, sample[i]);
        return arr;
    }
}

/// <summary>
/// Registers <c>icicle.animationClip</c>, animation/skeleton components, bind/advance systems,
/// dynamic per-component <c>icicle.animation.apply.&lt;ComponentId&gt;</c> systems during <c>Finish</c>,
/// Edit Mode preview cleanup, and <c>animation.*</c> RPC methods.
/// </summary>
public static class AnimationPlugin
{
    /// <summary>
    /// The Systems of <see cref="CoreSchedules.PostUpdate"/> that write what Animation Clips drive: a System that changes an
    /// animated pose runs after it and before <see cref="TransformPlugin.TransformSetId"/>.
    /// </summary>
    public const string AnimationSetId = "icicle.animation";
    /// <summary>The Systems that place limbs after the clips: what follows the finished figure, such as a gaze or swinging hair, runs after it.</summary>
    public const string LimbsSetId = "icicle.animation.limbs";
    public const string BindSystemId = "icicle.animation.bind";
    public const string EnsureLayersSystemId = "icicle.animation.ensureLayers";
    public const string ControllerSystemId = "icicle.animation.controller";
    public const string AdvanceSystemId = "icicle.animation.advance";
    internal const string FixedControllerSystemId = "icicle.animation.fixedController";
    internal const string FixedAdvanceSystemId = "icicle.animation.fixedAdvance";
    public const string EndInvalidPreviewSystemId = "icicle.animation.endInvalidPreview";
    public const string TwoBoneIkSystemId = "icicle.ik.twoBone";
    public const string FabrikIkSystemId = "icicle.ik.fabrik";

    private static readonly ColumnField<Entity> TargetPlayer = RigComponents.AnimationTarget.Schema.Column<Entity>("player");
    private static readonly ColumnField<uint> TargetId = RigComponents.AnimationTarget.Schema.Column<uint>("id");
    private static readonly ColumnField<Entity> ChildOfParent = CoreComponents.ChildOf.Schema.Column<Entity>("parent");

    private struct BlendEntry
    {
        public SchemaField Field;
        public int Start;
        public int Stride;
        public bool IsRotation;
        public bool IsDiscrete;
        public float WeightSum;
        public float BestWeight;
        public float V0, V1, V2, V3;
        public int PoolOffset;
    }

    private sealed class BlendScratch
    {
        public readonly List<BlendEntry> Entries = [];
        public float[] Pool = new float[256];
        public int PoolLen;

        public void Reset()
        {
            Entries.Clear();
            PoolLen = 0;
        }

        public int Alloc(int count)
        {
            var off = PoolLen;
            var need = off + count;
            if (need > Pool.Length) Array.Resize(ref Pool, Math.Max(Pool.Length * 2, need));
            PoolLen = need;
            return off;
        }
    }

    private sealed class EntityRestPose
    {
        public uint[] Words;
        public ulong Mask0;
        public ulong[]? ExtraMask;
        public ulong Touched0;
        public ulong[]? ExtraTouched;
        public int Count;

        public EntityRestPose(int strideWords)
        {
            Words = new uint[strideWords];
            if (strideWords > 64)
            {
                var extra = (strideWords - 1) >> 6;
                ExtraMask = new ulong[extra];
                ExtraTouched = new ulong[extra];
            }
        }

        public EntityRestPose Copy()
        {
            var copy = (EntityRestPose)MemberwiseClone();
            (copy.Words, copy.ExtraMask, copy.ExtraTouched) = ([.. Words], ExtraMask?.ToArray(), ExtraTouched?.ToArray());
            return copy;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BeginFrame()
        {
            Touched0 = 0UL;
            if (ExtraTouched is not null) Array.Clear(ExtraTouched);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void CaptureAndTouch(int wordOffset, uint rawWord)
        {
            if (wordOffset < 64)
            {
                var bit = 1UL << wordOffset;
                if ((Mask0 & bit) == 0UL)
                {
                    Words[wordOffset] = rawWord;
                    Mask0 |= bit;
                    Count++;
                }
                Touched0 |= bit;
            }
            else
            {
                var idx = (wordOffset >> 6) - 1;
                var bit = 1UL << (wordOffset & 63);
                if ((ExtraMask![idx] & bit) == 0UL)
                {
                    Words[wordOffset] = rawWord;
                    ExtraMask[idx] |= bit;
                    Count++;
                }
                ExtraTouched![idx] |= bit;
            }
        }

        public void RestoreAllTo(Span<uint> cWords, int cBase)
        {
            var bits = Mask0;
            while (bits != 0UL)
            {
                var w = BitOperations.TrailingZeroCount(bits);
                cWords[cBase + w] = Words[w];
                bits &= bits - 1UL;
            }
            if (ExtraMask is not null)
            {
                for (var i = 0; i < ExtraMask.Length; i++)
                {
                    bits = ExtraMask[i];
                    var baseOff = (i + 1) << 6;
                    while (bits != 0UL)
                    {
                        var w = baseOff + BitOperations.TrailingZeroCount(bits);
                        cWords[cBase + w] = Words[w];
                        bits &= bits - 1UL;
                    }
                }
            }
        }

        public bool EvictUntouched()
        {
            Mask0 &= Touched0;
            var count = BitOperations.PopCount(Mask0);
            if (ExtraMask is not null)
            {
                for (var i = 0; i < ExtraMask.Length; i++)
                {
                    ExtraMask[i] &= ExtraTouched![i];
                    count += BitOperations.PopCount(ExtraMask[i]);
                }
            }
            Count = count;
            return count == 0;
        }
    }

    private sealed class ComponentRestPoseStore
    {
        private readonly ConcurrentDictionary<Entity, EntityRestPose> _entries = new();
        private int _count;

        public bool HasEntries => Volatile.Read(ref _count) > 0;

        public KeyValuePair<Entity, EntityRestPose>[] Capture() =>
            HasEntries ? [.. _entries.Select(static entry => KeyValuePair.Create(entry.Key, entry.Value.Copy()))] : [];

        public void GoBack(KeyValuePair<Entity, EntityRestPose>[] was)
        {
            if (!HasEntries && was.Length == 0) return;
            _entries.Clear();
            foreach (var (entity, pose) in was) _entries[entity] = pose.Copy();
            _count = was.Length;
        }

        public bool TryGet(Entity entity, out EntityRestPose? pose) => _entries.TryGetValue(entity, out pose);

        public EntityRestPose GetOrAdd(Entity entity, int strideWords)
        {
            if (_entries.TryGetValue(entity, out var existing)) return existing;
            var created = new EntityRestPose(strideWords);
            if (_entries.TryAdd(entity, created))
            {
                Interlocked.Increment(ref _count);
                return created;
            }
            return _entries[entity];
        }

        public void Remove(Entity entity)
        {
            if (_entries.TryRemove(entity, out _))
                Interlocked.Decrement(ref _count);
        }

        public void PruneDead(World world, ComponentDefinition component, List<Entity> scratch)
        {
            if (!HasEntries) return;
            scratch.Clear();
            foreach (var kv in _entries)
            {
                if (!world.Has(kv.Key, RigComponents.AnimationTarget) || !world.Has(kv.Key, component))
                {
                    scratch.Add(kv.Key);
                }
            }
            for (var i = 0; i < scratch.Count; i++)
                Remove(scratch[i]);
        }
    }

    /// <summary>What lay in the fields that a layer or an <see cref="AnimationOverride"/> writes over, for when it ends.</summary>
    private sealed class RestPoses : IResource<RestPoses>, IGoesBack
    {
        public static ResourceDefinition<RestPoses> Definition { get; } = ResourceDefinition.DefineObject<RestPoses>("icicle.RestPoses", state: false, threadSafe: true);

        private readonly ConcurrentDictionary<ComponentDefinition, ComponentRestPoseStore> _byComponent = new();
        private readonly List<Entity> _pruneScratch = [];

        public ComponentRestPoseStore GetStore(ComponentDefinition component) =>
            _byComponent.GetOrAdd(component, static _ => new ComponentRestPoseStore());

        object IGoesBack.Capture() => _byComponent.Select(static entry => (entry.Value, entry.Value.Capture())).ToArray();

        void IGoesBack.GoBack(object image)
        {
            foreach (var store in _byComponent.Values) store.GoBack([]);
            foreach (var (store, was) in ((ComponentRestPoseStore, KeyValuePair<Entity, EntityRestPose>[])[])image) store.GoBack(was);
        }

        public void PruneDead(World world)
        {
            if (_byComponent.IsEmpty) return;
            foreach (var (comp, store) in _byComponent)
            {
                if (store.HasEntries) store.PruneDead(world, comp, _pruneScratch);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MarkChannelWords(SchemaField sf, int start, int stride, ref ulong mask0, Span<ulong> extraMask)
    {
        var field = sf.Field;
        var fieldBase = sf.WordOffset;
        if (field.Element is null)
        {
            if (fieldBase < 64) mask0 |= 1UL << fieldBase;
            else extraMask[(fieldBase >> 6) - 1] |= 1UL << (fieldBase & 63);
            return;
        }
        for (var i = 0; i < stride; i++)
        {
            var w = fieldBase + field.ItemWordOffset(start + i);
            if (w < 64) mask0 |= 1UL << w;
            else extraMask[(w >> 6) - 1] |= 1UL << (w & 63);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasWordBit(int wordOffset, ulong mask0, ReadOnlySpan<ulong> extraMask) =>
        wordOffset < 64
            ? (mask0 & (1UL << wordOffset)) != 0UL
            : (extraMask[(wordOffset >> 6) - 1] & (1UL << (wordOffset & 63))) != 0UL;

    [ThreadStatic]
    private static BlendScratch? t_blendScratch;

    [ThreadStatic]
    private static BlendScratch? t_layerScratch;

    [ThreadStatic]
    private static BlendScratch? t_refScratch;

    [ThreadStatic]
    private static Dictionary<uint, ResolvedChannel[]>?[]? t_baseMaps;

    [ThreadStatic]
    private static Dictionary<uint, ResolvedChannel[]>?[]? t_layerMaps;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float DecodeScalarWord(FieldSchema field, uint rawWord) => field.Kind switch
    {
        FieldKind.F32 => BitConverter.UInt32BitsToSingle(rawWord),
        FieldKind.I32 => unchecked((int)rawWord),
        FieldKind.U32 => rawWord,
        FieldKind.Enum => rawWord,
        _ => BitConverter.UInt32BitsToSingle(rawWord),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadCurrentFieldValues(ReadOnlySpan<uint> words, int rowBase, SchemaField sf, int start, Span<float> dst)
    {
        var field = sf.Field;
        var fieldBase = rowBase + sf.WordOffset;
        var mask = field.Mask;
        if (field.Element is null)
        {
            var raw = mask is not null ? words[fieldBase] ^ mask[0] : words[fieldBase];
            dst[0] = DecodeScalarWord(field, raw);
            return;
        }
        var elem = field.Element;
        for (var i = 0; i < dst.Length; i++)
        {
            var itemWord = field.ItemWordOffset(start + i);
            var raw = mask is not null ? words[fieldBase + itemWord] ^ mask[itemWord] : words[fieldBase + itemWord];
            dst[i] = DecodeScalarWord(elem, raw);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint EncodeScalarWord(FieldSchema field, float v) => field.Kind switch
    {
        FieldKind.F32 => FieldSchema.FloatToCanonicalBits(v),
        FieldKind.I32 => unchecked((uint)(int)MathF.Round(v)),
        FieldKind.U32 => (uint)MathF.Max(0f, MathF.Round(v)),
        FieldKind.Enum => (uint)Math.Clamp((int)MathF.Round(v), 0, field.EnumNames!.Count - 1),
        _ => FieldSchema.FloatToCanonicalBits(v),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteAnimatedField(Span<uint> words, int rowBase, SchemaField sf, int start, Span<float> values)
    {
        var field = sf.Field;
        field.ClampToBounds(values);
        var fieldBase = rowBase + sf.WordOffset;
        var mask = field.Mask;
        if (field.Element is null)
        {
            var encoded = EncodeScalarWord(field, values[0]);
            words[fieldBase] = mask is not null ? encoded ^ mask[0] : encoded;
            return;
        }
        var elem = field.Element;
        if (elem.Kind == FieldKind.F32 && field.Kind == FieldKind.Vector)
        {
            for (var i = 0; i < values.Length; i++)
            {
                var itemWord = start + i;
                var bits = FieldSchema.FloatToCanonicalBits(values[i]);
                words[fieldBase + itemWord] = mask is not null ? bits ^ mask[itemWord] : bits;
            }
            return;
        }
        for (var i = 0; i < values.Length; i++)
        {
            var itemWord = field.ItemWordOffset(start + i);
            var encoded = EncodeScalarWord(elem, values[i]);
            words[fieldBase + itemWord] = mask is not null ? encoded ^ mask[itemWord] : encoded;
        }
    }

    public static SystemSetDefinition AnimationSet { get; } = new(
        AnimationSetId,
        new Anchors(Before: [TransformPlugin.TransformSetId]));

    public static SystemSetDefinition LimbsSet { get; } = new(LimbsSetId);

    public static SystemDefinition BindSystem { get; } = SystemDefinition.Define(
        BindSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [AnimationSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["targets"] = SystemParam.ParallelQuery([QueryTerm.Write(RigComponents.AnimationTarget)]),
            ["players"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationPlayer)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
        },
        run: static ctx =>
        {
            var players = ctx.Query("players");
            var parents = ctx.Query("parents");

            ctx.Query("targets").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(RigComponents.AnimationTarget, out var tCol)) return;
                var tWords = tCol.Words;
                var tStride = tCol.StrideWords;
                var entities = chunk.Entities;
                var links = new QueryLinks(players, parents);
                var lastValidPlayer = Entity.None;

                for (var row = from; row < to; row++)
                {
                    var curPlayer = TargetPlayer.Read(tWords, row * tStride);
                    if (!curPlayer.IsNone && curPlayer == lastValidPlayer) continue;
                    var player = BindPlayer(ref links, entities[row], curPlayer);
                    // With no Player at or above it, a target keeps what it holds.
                    if (player.IsNone) continue;
                    if (player != curPlayer) TargetPlayer.Write(tWords, row * tStride, player);
                    lastValidPlayer = player;
                }
            });
        });

    /// <summary>How <see cref="BindPlayer"/> sees Players and ChildOf parents.</summary>
    private interface IPlayerLinks
    {
        bool IsPlayer(Entity entity);

        /// <summary>The ChildOf parent of <paramref name="entity"/>, or <see cref="Entity.None"/>.</summary>
        Entity ParentOf(Entity entity);
    }

    /// <summary>
    /// The Player an Animation Target binds to: <paramref name="bound"/>, the one it holds, while that is still a Player,
    /// else the nearest of <paramref name="target"/> and its ChildOf ancestors that is one; <see cref="Entity.None"/> when none is.
    /// </summary>
    private static Entity BindPlayer<TLinks>(ref TLinks links, Entity target, Entity bound) where TLinks : struct, IPlayerLinks
    {
        if (!bound.IsNone && links.IsPlayer(bound)) return bound;
        for (var scan = target; !scan.IsNone; scan = links.ParentOf(scan))
        {
            if (links.IsPlayer(scan)) return scan;
        }
        return Entity.None;
    }

    /// <summary>Players and parents as <see cref="BindSystem"/>'s queries see them.</summary>
    private struct QueryLinks(Query players, Query parents) : IPlayerLinks
    {
        private RowLocation _at;

        public readonly bool IsPlayer(Entity entity) => players.Has(entity);

        public Entity ParentOf(Entity entity)
        {
            if (!parents.Locate(entity, ref _at) || _at.Chunk is null) return Entity.None;
            return _at.Chunk.GetColumn(_at.Chunk.Archetype.ChildOfSlot).Get(ChildOfParent, _at.Row);
        }
    }

    /// <summary>Players and parents as the World holds them, between Steps.</summary>
    private readonly struct WorldLinks(World world) : IPlayerLinks
    {
        public bool IsPlayer(Entity entity) => world.Has(entity, AnimationComponents.AnimationPlayer);

        public Entity ParentOf(Entity entity) => ValueCodec.TryGetParent(world, entity) ?? Entity.None;
    }

    public static SystemDefinition EnsureLayersSystem { get; } = AnimationGraphRuntime.CreateEnsureLayersSystem();

    public static SystemDefinition TwoBoneIkSystem { get; } = IkRuntime.CreateTwoBoneIkSystem();

    public static SystemDefinition FabrikIkSystem { get; } = IkRuntime.CreateFabrikIkSystem();

    public static SystemDefinition ControllerSystem { get; } = AnimationGraphRuntime.CreateControllerSystem();

    public static SystemDefinition AdvanceSystem { get; } = SystemDefinition.Define(
        AdvanceSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [AnimationSetId],
        after: [BindSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new(MoverParams)
        {
            ["players"] = SystemParam.Query([QueryTerm.Write(AnimationComponents.AnimationPlayer)], new QueryFilter(Without: [RootMotion.Definition])),
            ["layers"] = SystemParam.Query([QueryTerm.Write(AnimationComponents.AnimationLayers)], new QueryFilter(Without: [RootMotion.Definition])),
            ["places"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform)], new QueryFilter(With: [RootMotion.Definition])),
            ["fixed"] = SystemParam.Res(FixedAnimation.Definition),
            ["rest"] = SystemParam.Res(RestPoses.Definition),
        },
        run: static ctx =>
        {
            ctx.Resource<RestPoses>("rest").PruneDead(ctx.UndeclaredWorld);

            var dt = ctx.Resource<TimeData>("time").Dt;
            var assets = ctx.Resource<AssetStore>("assets");
            var finished = ctx.MessagesWriter("finished");
            var events = ctx.MessagesWriter("events");

            ctx.Query("players").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AnimationComponents.AnimationPlayer, out var col)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                    AnimationSlots.Player(col.Words, row * col.StrideWords).Advance(dt, assets, entities[row], events, finished);
            });

            ctx.Query("layers").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AnimationComponents.AnimationLayers, out var col)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var layers = AnimationSlots.Layers(col.Words, row * col.StrideWords);
                    for (var l = 0; l < AnimationComponents.MaxOverlayLayers; l++)
                        layers.Slots(l).Advance(dt, assets, entities[row], events, finished);
                }
            });

            if (ctx.Query("movers").Any()) AdvanceMovers(ctx, RootMotionDrive.Transform);
        });

    /// <summary>
    /// The Systems that advance the Players which drive a character, on the clock of the physics.
    /// <paramref name="set"/> is where they run, before <paramref name="before"/> takes what they leave in RootMotionStep.
    /// </summary>
    internal static SystemDefinition[] CreateFixedSystems(string set, string before) =>
    [
        SystemDefinition.Define(
            "icicle.animation.fixedBefore",
            on: CoreSchedules.FixedUpdate,
            @in: [set],
            before: [FixedControllerSystemId],
            run: static (FixedAnimation shown, Query<AnimationPlayer, RootMotion, Opt<AnimationLayers>> movers) =>
            {
                shown.Before.Clear();
                foreach (var (entity, slots, motion, layers) in movers)
                {
                    if (motion.Drive == RootMotionDrive.Character) shown.Before[entity] = (slots, layers.TryGet(out var held) ? held : default);
                }
            }),
        AnimationGraphRuntime.CreateFixedControllerSystem(set),
        SystemDefinition.Define(
            FixedAdvanceSystemId,
            on: CoreSchedules.FixedUpdate,
            @in: [set],
            after: [FixedControllerSystemId],
            before: [before],
            paramsMap: MoverParams,
            run: static ctx =>
            {
                if (ctx.Query("movers").Any()) AdvanceMovers(ctx, RootMotionDrive.Character);
            }),
    ];

    /// <summary>What <see cref="AdvanceMovers"/> reads and writes.</summary>
    private static Dictionary<string, SystemParam> MoverParams => new()
    {
        ["movers"] = SystemParam.Query([
            QueryTerm.Write(AnimationComponents.AnimationPlayer),
            QueryTerm.Read(RootMotion.Definition),
            QueryTerm.Write(RootMotionStep.Definition),
            QueryTerm.Opt(AnimationComponents.AnimationController),
        ]),
        ["moverLayers"] = SystemParam.Query([QueryTerm.Write(AnimationComponents.AnimationLayers)], new QueryFilter(With: [RootMotion.Definition])),
        ["time"] = SystemParam.Res(CoreResources.Time),
        ["assets"] = SystemParam.Res(AssetStore.Resource),
        ["finished"] = SystemParam.WriteMessages(AnimationComponents.AnimationFinished),
        ["events"] = SystemParam.WriteMessages(AnimationComponents.AnimationEvent),
    };

    /// <summary>Advances the Players with Root Motion that <paramref name="drive"/> the same thing, and works out how far their clips went.</summary>
    private static void AdvanceMovers(SystemContext ctx, RootMotionDrive drive)
    {
        var dt = ctx.Resource<TimeData>("time").Dt;
        var assets = ctx.Resource<AssetStore>("assets");
        var finished = ctx.MessagesWriter("finished");
        var events = ctx.MessagesWriter("events");
        var layersQuery = ctx.Query("moverLayers");

        ctx.Query("movers").ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(AnimationComponents.AnimationPlayer, out var players) ||
                !chunk.TryGetColumn(RootMotion.Definition, out var motions) ||
                !chunk.TryGetColumn(RootMotionStep.Definition, out var steps))
                return;
            var hasController = chunk.TryGetColumn(AnimationComponents.AnimationController, out var controllers);
            var entities = chunk.Entities;
            var at = new RowLocation();
            for (var row = from; row < to; row++)
            {
                var entity = entities[row];
                if (motions.Get<RootMotion>(row).Drive != drive)
                {
                    if (drive == RootMotionDrive.Transform && !ctx.TryResource<FixedAnimation>("fixed", out _))
                        throw new InvalidOperationException($"RootMotion on {entity} drives a character, which needs the Plugin icicle.rootMotion.");
                    continue;
                }

                var travel = new RootMotionSum { IsWanted = true };
                AnimationSlots.Player(players.Words, row * players.StrideWords).Advance(dt, assets, entity, events, finished, ref travel);
                var step = travel.Mean;

                if (layersQuery.Locate(entity, ref at) && at.Chunk is not null &&
                    at.Chunk.TryGetColumn(AnimationComponents.AnimationLayers, out var layerCol))
                {
                    var graph = hasController ? assets.GetData<AnimationGraph>(controllers.Get<AnimationController>(row).Graph) : null;
                    var layers = AnimationSlots.Layers(layerCol.Words, at.Row * layerCol.StrideWords);
                    for (var l = 0; l < AnimationComponents.MaxOverlayLayers; l++)
                    {
                        var over = new RootMotionSum
                        {
                            IsWanted = layers.BlendMode(l) == (uint)AnimationLayerBlendMode.Override,
                            IsLayer = true,
                            Mask = graph is not null && l < graph.OverlayLayers.Count ? graph.OverlayLayers[l].Mask : null,
                            Node = travel.Node,
                        };
                        layers.Slots(l).Advance(dt, assets, entity, events, finished, ref over);
                        step = over.Over(step, layers.Weight(l));
                        travel.Node = over.Node;
                    }
                }
                steps.Set(row, in step);

                if (drive == RootMotionDrive.Transform && (step.Move != Vector3.Zero || step.Turn != 0f) &&
                    ctx.Query("places").Locate(entity, ref at) && at.Chunk is not null &&
                    at.Chunk.TryGetColumn(CoreComponents.Transform, out var places))
                {
                    var place = places.Get<Transform>(at.Row);
                    place.Translation += Vector3.Transform(step.Move * place.Scale, place.Rotation);
                    // In a mirror a turn to the left is one to the right.
                    var turn = place.Scale.X * place.Scale.Z < 0f ? -step.Turn : step.Turn;
                    place.Rotation = Quaternion.Normalize(place.Rotation * SimMath.AxisAngle(Vector3.UnitY, turn));
                    places.Set(at.Row, in place);
                }
            }
        });
    }

    internal static float AdvanceClipSlot(
        AnimationClip clip,
        float curT,
        float speed,
        float dt,
        bool isLoop,
        bool emitEvents,
        Entity player,
        uint clipHandle,
        uint slot,
        uint layer,
        MessageWriter events,
        out bool justFinished)
    {
        justFinished = false;
        if (!float.IsFinite(speed) || !float.IsFinite(dt) || !float.IsFinite(curT))
            return float.IsFinite(curT) ? curT : 0f;
        var dur = clip.Duration;
        var rawNext = curT + speed * dt;
        var canEmit = emitEvents && dt > 0f && speed != 0f && clip.Events.Count > 0;

        if (isLoop)
        {
            if (dur <= 0f) return 0f;

            var rawNextD = (double)curT + (double)speed * (double)dt;
            float nextT;

            if (speed > 0f && dt > 0f)
            {
                if (rawNextD < dur)
                {
                    nextT = (float)rawNextD;
                    if (nextT < 0f) nextT = 0f;
                    if (nextT < dur)
                    {
                        if (canEmit)
                            EmitForwardRange(clip.Events, curT, nextT, includeUpper: false, player, clipHandle, slot, layer, events);
                        return nextT;
                    }
                    nextT = 0f;
                    if (canEmit)
                        EmitForwardRange(clip.Events, curT, dur, includeUpper: true, player, clipHandle, slot, layer, events);
                    return nextT;
                }
                else
                {
                    var wrapsD = Math.Floor(rawNextD / dur);
                    nextT = (float)(rawNextD - wrapsD * dur);
                    if (nextT < 0f) nextT = 0f;
                    if (nextT >= dur) { nextT = 0f; wrapsD += 1.0; }

                    if (canEmit)
                    {
                        var evList = clip.Events;
                        // Keep wrap count bounded on pathological dt.
                        var fullCycles = wrapsD > 1025.0 ? 1024 : Math.Max(0, (int)wrapsD - 1);
                        EmitForwardRange(evList, curT, dur, includeUpper: true, player, clipHandle, slot, layer, events);
                        for (var c = 0; c < fullCycles; c++)
                            EmitForwardRange(evList, 0f, dur, includeUpper: true, player, clipHandle, slot, layer, events);
                        if (nextT > 0f)
                            EmitForwardRange(evList, 0f, nextT, includeUpper: false, player, clipHandle, slot, layer, events);
                    }
                    return nextT;
                }
            }

            if (speed < 0f && dt > 0f)
            {
                if (rawNextD >= 0.0)
                {
                    if (rawNextD >= dur)
                    {
                        nextT = (float)(rawNextD % dur);
                        if (nextT < 0f) nextT = 0f;
                        if (nextT >= dur) nextT = MathF.BitDecrement(dur);
                    }
                    else
                    {
                        nextT = (float)rawNextD;
                        if (nextT < 0f) nextT = 0f;
                        if (nextT >= dur) nextT = MathF.BitDecrement(dur);
                    }
                    if (canEmit)
                        EmitReverseRange(clip.Events, nextT, curT, includeLower: false, player, clipHandle, slot, layer, events);
                    return nextT;
                }
                else
                {
                    var wrapsD = Math.Ceiling(-rawNextD / dur);
                    nextT = (float)(rawNextD + wrapsD * dur);
                    if (nextT < 0f) nextT = 0f;
                    if (nextT >= dur) nextT = MathF.BitDecrement(dur);

                    if (canEmit)
                    {
                        var evList = clip.Events;
                        var fullCycles = wrapsD > 1025.0 ? 1024 : Math.Max(0, (int)wrapsD - 1);
                        EmitReverseRange(evList, 0f, curT, includeLower: true, player, clipHandle, slot, layer, events);
                        for (var c = 0; c < fullCycles; c++)
                            EmitReverseRange(evList, 0f, dur, includeLower: true, player, clipHandle, slot, layer, events);
                        if (nextT < dur)
                            EmitReverseRange(evList, nextT, dur, includeLower: false, player, clipHandle, slot, layer, events);
                    }
                    return nextT;
                }
            }

            nextT = curT % dur;
            if (nextT < 0f) nextT += dur;
            if (nextT >= dur) nextT = 0f;
            return nextT;
        }

        var clampedDur = MathF.Max(0f, dur);
        if (clampedDur == 0f)
        {
            // Sentinel marks zero-duration once clips done so t==0 events and AnimationFinished fire exactly once.
            var doneSentinel = MathF.BitIncrement(0f);
            if (dt > 0f && speed != 0f && curT != doneSentinel)
            {
                if (canEmit)
                {
                    if (speed > 0f)
                        EmitForwardRange(clip.Events, 0f, 0f, includeUpper: true, player, clipHandle, slot, layer, events);
                    else
                        EmitReverseRange(clip.Events, 0f, 0f, includeLower: true, player, clipHandle, slot, layer, events);
                }
                justFinished = true;
                return doneSentinel;
            }
            return curT == doneSentinel ? doneSentinel : 0f;
        }
        if (speed >= 0f && curT < clampedDur && rawNext >= clampedDur)
        {
            if (canEmit)
                EmitForwardRange(clip.Events, curT, clampedDur, includeUpper: true, player, clipHandle, slot, layer, events);
            justFinished = true;
            return clampedDur;
        }
        if (speed < 0f && curT > 0f && rawNext <= 0f)
        {
            if (canEmit)
                EmitReverseRange(clip.Events, 0f, curT, includeLower: true, player, clipHandle, slot, layer, events);
            justFinished = true;
            return 0f;
        }

        if (canEmit)
        {
            if (speed > 0f && curT < clampedDur)
                EmitForwardRange(clip.Events, curT, rawNext, includeUpper: false, player, clipHandle, slot, layer, events);
            else if (speed < 0f && curT > 0f)
                EmitReverseRange(clip.Events, rawNext, curT, includeLower: false, player, clipHandle, slot, layer, events);
        }
        return Math.Clamp(rawNext, 0f, clampedDur);
    }

    private static void EmitForwardRange(
        IReadOnlyList<AnimationEventData> evList,
        float lo,
        float hi,
        bool includeUpper,
        Entity player,
        uint clipHandle,
        uint slot,
        uint layer,
        MessageWriter writer)
    {
        for (var i = 0; i < evList.Count; i++)
        {
            var ev = evList[i];
            if (ev.Time < lo) continue;
            if (includeUpper ? ev.Time > hi : ev.Time >= hi) break;
            writer.Write(
                ("player", player),
                ("clip", clipHandle),
                ("slot", slot),
                ("layer", layer),
                ("time", ev.Time),
                ("name", ev.Name),
                ("payload", ev.Payload),
                ("value", ev.Value));
        }
    }

    private static void EmitReverseRange(
        IReadOnlyList<AnimationEventData> evList,
        float lo,
        float hi,
        bool includeLower,
        Entity player,
        uint clipHandle,
        uint slot,
        uint layer,
        MessageWriter writer)
    {
        for (var i = evList.Count - 1; i >= 0; i--)
        {
            var ev = evList[i];
            if (ev.Time > hi) continue;
            if (includeLower ? ev.Time < lo : ev.Time <= lo) break;
            writer.Write(
                ("player", player),
                ("clip", clipHandle),
                ("slot", slot),
                ("layer", layer),
                ("time", ev.Time),
                ("name", ev.Name),
                ("payload", ev.Payload),
                ("value", ev.Value));
        }
    }

    public static SystemDefinition EndInvalidPreviewSystem { get; } = SystemDefinition.Define(
        EndInvalidPreviewSystemId,
        on: CoreSchedules.First,
        @in: [TransformPlugin.EndPreviewSetId],
        after: [SceneCodec.SpawnSceneInstancesSystemId],
        edit: EditPolicy.Run,
        paramsMap: new() { ["world"] = SystemParam.World() },
        run: static ctx => PosePreview.RestoreInvalid(ctx.World));

    private static void AccumulateSlotsIntoScratch(
        BlendScratch scratch,
        uint targetId,
        int count,
        ReadOnlySpan<Dictionary<uint, ResolvedChannel[]>?> maps,
        ReadOnlySpan<float> times,
        ReadOnlySpan<float> weights,
        bool forceTimeZero,
        Span<float> sampleSmall,
        Span<float> sampleMed)
    {
        scratch.Reset();
        var entries = scratch.Entries;

        for (var a = 0; a < count; a++)
        {
            var map = maps[a];
            if (map is null || !map.TryGetValue(targetId, out var channels)) continue;
            var time = forceTimeZero ? 0f : times[a];
            var w = weights[a];

            for (var ci = 0; ci < channels.Length; ci++)
            {
                ref readonly var rc = ref channels[ci];
                var ch = rc.Channel;
                var sf = rc.Field;
                bool discrete = ch.IsInteger || sf.Field.AnimateMode == "discrete";
                var stride = ch.Stride;
                float[]? rented = null;
                Span<float> sample = stride <= 4
                    ? sampleSmall[..stride]
                    : stride <= RigComponents.MaxMorphWeights
                        ? sampleMed[..stride]
                        : (rented = ArrayPool<float>.Shared.Rent(stride)).AsSpan(0, stride);
                try
                {
                    AnimationCodec.SampleChannel(ch, time, sample);

                    var foundIdx = -1;
                    for (var ei = 0; ei < entries.Count; ei++)
                    {
                        ref var ex = ref CollectionsMarshal.AsSpan(entries)[ei];
                        if (ReferenceEquals(ex.Field, sf) && ex.Start == ch.Start && ex.Stride == stride)
                        {
                            foundIdx = ei;
                            break;
                        }
                    }

                    if (foundIdx < 0)
                    {
                        var entry = new BlendEntry
                        {
                            Field = sf,
                            Start = ch.Start,
                            Stride = stride,
                            IsRotation = ch.IsRotation,
                            IsDiscrete = discrete,
                            WeightSum = w,
                            BestWeight = w,
                            PoolOffset = -1,
                        };
                        if (stride <= 4)
                        {
                            var mult = discrete ? 1f : w;
                            entry.V0 = sample[0] * mult;
                            if (stride > 1) entry.V1 = sample[1] * mult;
                            if (stride > 2) entry.V2 = sample[2] * mult;
                            if (stride > 3) entry.V3 = sample[3] * mult;
                        }
                        else
                        {
                            var off = scratch.Alloc(stride);
                            entry.PoolOffset = off;
                            var dst = scratch.Pool.AsSpan(off, stride);
                            if (discrete) sample.CopyTo(dst);
                            else for (var k = 0; k < stride; k++) dst[k] = sample[k] * w;
                        }
                        entries.Add(entry);
                    }
                    else
                    {
                        ref var acc = ref CollectionsMarshal.AsSpan(entries)[foundIdx];
                        if (discrete)
                        {
                            if (w > acc.BestWeight)
                            {
                                acc.BestWeight = w;
                                acc.WeightSum += w;
                                if (stride <= 4)
                                {
                                    acc.V0 = sample[0];
                                    if (stride > 1) acc.V1 = sample[1];
                                    if (stride > 2) acc.V2 = sample[2];
                                    if (stride > 3) acc.V3 = sample[3];
                                }
                                else
                                {
                                    sample.CopyTo(scratch.Pool.AsSpan(acc.PoolOffset, stride));
                                }
                            }
                        }
                        else if (ch.IsRotation)
                        {
                            var dot = acc.V0 * sample[0] + acc.V1 * sample[1] + acc.V2 * sample[2] + acc.V3 * sample[3];
                            var sign = dot < 0f ? -w : w;
                            acc.V0 += sample[0] * sign;
                            acc.V1 += sample[1] * sign;
                            acc.V2 += sample[2] * sign;
                            acc.V3 += sample[3] * sign;
                            acc.WeightSum += w;
                        }
                        else
                        {
                            if (stride <= 4)
                            {
                                acc.V0 += sample[0] * w;
                                if (stride > 1) acc.V1 += sample[1] * w;
                                if (stride > 2) acc.V2 += sample[2] * w;
                                if (stride > 3) acc.V3 += sample[3] * w;
                            }
                            else
                            {
                                var dst = scratch.Pool.AsSpan(acc.PoolOffset, stride);
                                for (var k = 0; k < stride; k++) dst[k] += sample[k] * w;
                            }
                            acc.WeightSum += w;
                        }
                    }
                }
                finally
                {
                    if (rented is not null) ArrayPool<float>.Shared.Return(rented);
                }
            }
        }

        // Normalize accumulated entries in-place so values can be written directly or blended across layers.
        var spanEntries = CollectionsMarshal.AsSpan(entries);
        for (var ei = 0; ei < spanEntries.Length; ei++)
        {
            ref var acc = ref spanEntries[ei];
            if (acc.IsDiscrete) continue;
            if (acc.Stride <= 4)
            {
                if (acc.IsRotation)
                {
                    sampleSmall[0] = acc.V0; sampleSmall[1] = acc.V1; sampleSmall[2] = acc.V2; sampleSmall[3] = acc.V3;
                    AnimationCodec.NormalizeQuat(sampleSmall);
                    acc.V0 = sampleSmall[0]; acc.V1 = sampleSmall[1]; acc.V2 = sampleSmall[2]; acc.V3 = sampleSmall[3];
                }
                else if (acc.WeightSum > 0f)
                {
                    var inv = 1f / acc.WeightSum;
                    acc.V0 *= inv;
                    if (acc.Stride > 1) acc.V1 *= inv;
                    if (acc.Stride > 2) acc.V2 *= inv;
                    if (acc.Stride > 3) acc.V3 *= inv;
                }
            }
            else if (acc.WeightSum > 0f)
            {
                var dst = scratch.Pool.AsSpan(acc.PoolOffset, acc.Stride);
                var inv = 1f / acc.WeightSum;
                for (var k = 0; k < acc.Stride; k++) dst[k] *= inv;
            }
            acc.WeightSum = 1f;
        }
    }

    private static void ReadEntrySlice(in BlendEntry entry, BlendScratch scratch, Span<float> dst)
    {
        if (entry.Stride <= 4)
        {
            dst[0] = entry.V0;
            if (entry.Stride > 1) dst[1] = entry.V1;
            if (entry.Stride > 2) dst[2] = entry.V2;
            if (entry.Stride > 3) dst[3] = entry.V3;
        }
        else
        {
            scratch.Pool.AsSpan(entry.PoolOffset, entry.Stride).CopyTo(dst);
        }
    }

    private static void WriteEntrySlice(ref BlendEntry entry, BlendScratch scratch, ReadOnlySpan<float> src)
    {
        if (entry.Stride <= 4)
        {
            entry.V0 = src[0];
            if (entry.Stride > 1) entry.V1 = src[1];
            if (entry.Stride > 2) entry.V2 = src[2];
            if (entry.Stride > 3) entry.V3 = src[3];
        }
        else
        {
            src.CopyTo(scratch.Pool.AsSpan(entry.PoolOffset, entry.Stride));
        }
    }

    private static void ApplyOverlayScratchIntoBase(
        BlendScratch baseScratch,
        BlendScratch layerScratch,
        BlendScratch? refScratch,
        float lw,
        bool isAdditive,
        ReadOnlySpan<uint> cWords,
        int cBase,
        int cStride,
        Entity entity,
        ComponentRestPoseStore compStore,
        ref EntityRestPose? entityRest,
        ulong baseMask0,
        ReadOnlySpan<ulong> baseExtraMask,
        Span<float> tmpBaseSmall,
        Span<float> tmpLayerSmall,
        Span<float> tmpRefSmall)
    {
        var layerEntries = CollectionsMarshal.AsSpan(layerScratch.Entries);
        var refEntries = refScratch is not null ? CollectionsMarshal.AsSpan(refScratch.Entries) : ReadOnlySpan<BlendEntry>.Empty;
        Span<float> quatTmp = stackalloc float[4];
        Span<float> idQuat = [0f, 0f, 0f, 1f];
        Span<float> deltaQuat = stackalloc float[4];

        for (var li = 0; li < layerEntries.Length; li++)
        {
            ref readonly var le = ref layerEntries[li];
            if (isAdditive && le.IsDiscrete) continue;

            var stride = le.Stride;
            var field = le.Field.Field;
            var fieldWordBase = le.Field.WordOffset;
            for (var k = 0; k < stride; k++)
            {
                var wOff = field.Element is null ? fieldWordBase : fieldWordBase + field.ItemWordOffset(le.Start + k);
                if (!HasWordBit(wOff, baseMask0, baseExtraMask))
                {
                    entityRest ??= compStore.GetOrAdd(entity, cStride);
                    entityRest.CaptureAndTouch(wOff, cWords[cBase + wOff]);
                }
            }

            var baseEntries = baseScratch.Entries;
            var baseIdx = -1;
            var baseSubOffset = 0;
            var hasPartialOverlap = false;
            var leEnd = le.Start + stride;
            for (var bi = 0; bi < baseEntries.Count; bi++)
            {
                ref readonly var ex = ref CollectionsMarshal.AsSpan(baseEntries)[bi];
                if (!ReferenceEquals(ex.Field, le.Field)) continue;
                var exEnd = ex.Start + ex.Stride;
                if (ex.Start <= le.Start && leEnd <= exEnd)
                {
                    baseIdx = bi;
                    baseSubOffset = le.Start - ex.Start;
                    break;
                }
                if (ex.Start < leEnd && le.Start < exEnd)
                {
                    hasPartialOverlap = true;
                }
            }

            if (baseIdx < 0 && hasPartialOverlap)
            {
                // Merge any overlapping scalar/sub-range entries on the same field into one covering range.
                var unionStart = le.Start;
                var unionEnd = leEnd;
                bool expanded;
                do
                {
                    expanded = false;
                    for (var bi = 0; bi < baseEntries.Count; bi++)
                    {
                        ref readonly var ex = ref CollectionsMarshal.AsSpan(baseEntries)[bi];
                        if (!ReferenceEquals(ex.Field, le.Field)) continue;
                        var exEnd = ex.Start + ex.Stride;
                        if (ex.Start < unionEnd && unionStart < exEnd)
                        {
                            if (ex.Start < unionStart) { unionStart = ex.Start; expanded = true; }
                            if (exEnd > unionEnd) { unionEnd = exEnd; expanded = true; }
                        }
                    }
                } while (expanded);

                var unionStride = unionEnd - unionStart;
                float[]? rentedUnion = null;
                Span<float> unionVals = unionStride <= 4
                    ? tmpBaseSmall[..unionStride]
                    : (rentedUnion = ArrayPool<float>.Shared.Rent(unionStride)).AsSpan(0, unionStride);
                try
                {
                    ReadCurrentFieldValues(cWords, cBase, le.Field, unionStart, unionVals);
                    for (var bi = 0; bi < baseEntries.Count; bi++)
                    {
                        ref readonly var ex = ref CollectionsMarshal.AsSpan(baseEntries)[bi];
                        if (!ReferenceEquals(ex.Field, le.Field)) continue;
                        if (ex.Start < unionEnd && unionStart < ex.Start + ex.Stride)
                            ReadEntrySlice(in ex, baseScratch, unionVals.Slice(ex.Start - unionStart, ex.Stride));
                    }

                    for (var bi = baseEntries.Count - 1; bi >= 0; bi--)
                    {
                        ref readonly var ex = ref CollectionsMarshal.AsSpan(baseEntries)[bi];
                        if (ReferenceEquals(ex.Field, le.Field) && ex.Start < unionEnd && unionStart < ex.Start + ex.Stride)
                            baseEntries.RemoveAt(bi);
                    }

                    var merged = new BlendEntry
                    {
                        Field = le.Field,
                        Start = unionStart,
                        Stride = unionStride,
                        IsRotation = le.IsRotation,
                        IsDiscrete = le.IsDiscrete,
                        WeightSum = 1f,
                        BestWeight = 1f,
                        PoolOffset = unionStride <= 4 ? -1 : baseScratch.Alloc(unionStride),
                    };
                    WriteEntrySlice(ref merged, baseScratch, unionVals);
                    baseIdx = baseEntries.Count;
                    baseEntries.Add(merged);
                    baseSubOffset = le.Start - unionStart;
                }
                finally
                {
                    if (rentedUnion is not null) ArrayPool<float>.Shared.Return(rentedUnion);
                }
            }
            else if (baseIdx < 0)
            {
                var seeded = new BlendEntry
                {
                    Field = le.Field,
                    Start = le.Start,
                    Stride = stride,
                    IsRotation = le.IsRotation,
                    IsDiscrete = le.IsDiscrete,
                    WeightSum = 1f,
                    BestWeight = 1f,
                    PoolOffset = -1,
                };
                if (stride <= 4)
                {
                    var dst = tmpBaseSmall[..stride];
                    ReadCurrentFieldValues(cWords, cBase, le.Field, le.Start, dst);
                    if (le.IsRotation) AnimationCodec.NormalizeQuat(dst);
                    seeded.V0 = dst[0];
                    if (stride > 1) seeded.V1 = dst[1];
                    if (stride > 2) seeded.V2 = dst[2];
                    if (stride > 3) seeded.V3 = dst[3];
                }
                else
                {
                    var off = baseScratch.Alloc(stride);
                    seeded.PoolOffset = off;
                    ReadCurrentFieldValues(cWords, cBase, le.Field, le.Start, baseScratch.Pool.AsSpan(off, stride));
                }
                baseIdx = baseEntries.Count;
                baseEntries.Add(seeded);
                baseSubOffset = 0;
            }

            ref var be = ref CollectionsMarshal.AsSpan(baseScratch.Entries)[baseIdx];
            float[]? rentedBase = null, rentedLayer = null, rentedRef = null;
            Span<float> baseVals = stride <= 4
                ? tmpBaseSmall[..stride]
                : (rentedBase = ArrayPool<float>.Shared.Rent(stride)).AsSpan(0, stride);
            Span<float> layerVals = stride <= 4
                ? tmpLayerSmall[..stride]
                : (rentedLayer = ArrayPool<float>.Shared.Rent(stride)).AsSpan(0, stride);
            Span<float> refVals = isAdditive
                ? (stride <= 4 ? tmpRefSmall[..stride] : (rentedRef = ArrayPool<float>.Shared.Rent(stride)).AsSpan(0, stride))
                : Span<float>.Empty;

            try
            {
                if (be.Stride <= 4)
                {
                    for (var k = 0; k < stride; k++)
                    {
                        var slot = baseSubOffset + k;
                        baseVals[k] = slot switch { 0 => be.V0, 1 => be.V1, 2 => be.V2, _ => be.V3 };
                    }
                }
                else
                {
                    baseScratch.Pool.AsSpan(be.PoolOffset + baseSubOffset, stride).CopyTo(baseVals);
                }

                ReadEntrySlice(in le, layerScratch, layerVals);

                if (!isAdditive)
                {
                    if (le.IsDiscrete)
                    {
                        if (lw >= 0.5f) layerVals.CopyTo(baseVals);
                    }
                    else if (le.IsRotation)
                    {
                        AnimationCodec.Slerp(baseVals, layerVals, lw, quatTmp);
                        quatTmp.CopyTo(baseVals);
                    }
                    else
                    {
                        for (var k = 0; k < stride; k++)
                            baseVals[k] += (layerVals[k] - baseVals[k]) * lw;
                    }
                }
                else
                {
                    var refIdx = -1;
                    if (li < refEntries.Length &&
                        ReferenceEquals(refEntries[li].Field, le.Field) &&
                        refEntries[li].Start == le.Start &&
                        refEntries[li].Stride == stride)
                    {
                        refIdx = li;
                    }
                    else
                    {
                        for (var ri = 0; ri < refEntries.Length; ri++)
                        {
                            if (ReferenceEquals(refEntries[ri].Field, le.Field) &&
                                refEntries[ri].Start == le.Start &&
                                refEntries[ri].Stride == stride)
                            {
                                refIdx = ri;
                                break;
                            }
                        }
                    }

                    if (refIdx >= 0)
                        ReadEntrySlice(in refEntries[refIdx], refScratch!, refVals);
                    else if (le.IsRotation)
                    {
                        refVals[0] = 0f; refVals[1] = 0f; refVals[2] = 0f; refVals[3] = 1f;
                    }
                    else
                    {
                        refVals.Clear();
                    }

                    if (le.IsRotation)
                    {
                        var refInv = new Quaternion(-refVals[0], -refVals[1], -refVals[2], refVals[3]);
                        var delta = TransformMath.MultiplyRotations(refInv, new Quaternion(layerVals[0], layerVals[1], layerVals[2], layerVals[3]));
                        if (delta.W < 0f) delta = -delta;
                        deltaQuat[0] = delta.X; deltaQuat[1] = delta.Y; deltaQuat[2] = delta.Z; deltaQuat[3] = delta.W;
                        AnimationCodec.Slerp(idQuat, deltaQuat, lw, quatTmp);
                        var composed = TransformMath.MultiplyRotations(
                            new Quaternion(baseVals[0], baseVals[1], baseVals[2], baseVals[3]),
                            new Quaternion(quatTmp[0], quatTmp[1], quatTmp[2], quatTmp[3]));
                        baseVals[0] = composed.X; baseVals[1] = composed.Y; baseVals[2] = composed.Z; baseVals[3] = composed.W;
                        AnimationCodec.NormalizeQuat(baseVals);
                    }
                    else
                    {
                        for (var k = 0; k < stride; k++)
                            baseVals[k] += (layerVals[k] - refVals[k]) * lw;
                    }
                }

                if (be.Stride <= 4)
                {
                    for (var k = 0; k < stride; k++)
                    {
                        var slot = baseSubOffset + k;
                        switch (slot)
                        {
                            case 0: be.V0 = baseVals[k]; break;
                            case 1: be.V1 = baseVals[k]; break;
                            case 2: be.V2 = baseVals[k]; break;
                            default: be.V3 = baseVals[k]; break;
                        }
                    }
                }
                else
                {
                    baseVals.CopyTo(baseScratch.Pool.AsSpan(be.PoolOffset + baseSubOffset, stride));
                }
            }
            finally
            {
                if (rentedBase is not null) ArrayPool<float>.Shared.Return(rentedBase);
                if (rentedLayer is not null) ArrayPool<float>.Shared.Return(rentedLayer);
                if (rentedRef is not null) ArrayPool<float>.Shared.Return(rentedRef);
            }
        }
    }

    private static void FlushScratchToColumns(
        BlendScratch scratch,
        Span<uint> cWords,
        int cBase,
        Span<float> sampleSmall)
    {
        var spanEntries = CollectionsMarshal.AsSpan(scratch.Entries);
        for (var ei = 0; ei < spanEntries.Length; ei++)
        {
            ref var acc = ref spanEntries[ei];
            if (acc.Stride <= 4)
            {
                sampleSmall[0] = acc.V0;
                if (acc.Stride > 1) sampleSmall[1] = acc.V1;
                if (acc.Stride > 2) sampleSmall[2] = acc.V2;
                if (acc.Stride > 3) sampleSmall[3] = acc.V3;
                WriteAnimatedField(cWords, cBase, acc.Field, acc.Start, sampleSmall[..acc.Stride]);
            }
            else
            {
                WriteAnimatedField(cWords, cBase, acc.Field, acc.Start, scratch.Pool.AsSpan(acc.PoolOffset, acc.Stride));
            }
        }
    }

    /// <summary>
    /// Works out the pose that <paramref name="over"/> gives the figure of <paramref name="player"/> when nothing else moves it, as in
    /// Edit Mode, and hands <paramref name="write"/> the new words of each Component it drives.
    /// </summary>
    internal static void PoseStanding(World world, Entity player, AnimationOverride over, Action<Entity, ComponentDefinition, uint[]> write)
    {
        var clips = Enumerable.Range(0, 2).Where(s => over.Share[s] > 0f)
            .Select(s => (Data: AssetStore.Of(world)!.GetData<AnimationClip>(over.Clip[s]), Time: over.Time[s], Share: over.Share[s])).Where(static c => c.Data is not null).ToArray();
        if (clips.Length == 0 || !(over.Weight > 0f)) return;
        float[] times = [.. clips.Select(static c => c.Time)], shares = [.. clips.Select(static c => c.Share)];
        var targets = PosePreview.IndexTargets(world, player);
        var (own, pose, unused) = (new BlendScratch(), new BlendScratch(), new ComponentRestPoseStore());
        Span<float> small = stackalloc float[4], medium = stackalloc float[RigComponents.MaxMorphWeights];
        Span<float> a = stackalloc float[4], b = stackalloc float[4], c = stackalloc float[4];
        foreach (var id in clips.SelectMany(static clip => clip.Data!.Channels).Select(static channel => channel.Component).Distinct())
        {
            var component = world.Registry.GetEntry(ComponentDefinition.Kind, id)!.Value;
            Dictionary<uint, ResolvedChannel[]>?[] maps = [.. clips.Select(clip => clip.Data!.GetResolvedChannels(component))];
            foreach (var (target, entity) in targets)
            {
                if (!world.Has(entity, component)) continue;
                AccumulateSlotsIntoScratch(pose, target, clips.Length, maps, times, shares, forceTimeZero: false, small, medium);
                if (pose.Entries.Count == 0) continue;
                own.Reset();
                var words = world.GetRawWords(entity, component).ToArray();
                EntityRestPose? rest = null;
                ApplyOverlayScratchIntoBase(
                    own, pose, null, over.Weight, isAdditive: false, words, 0, words.Length, entity, unused, ref rest, 0UL, new ulong[words.Length >> 6], a, b, c);
                FlushScratchToColumns(own, words, 0, small);
                write(entity, component, words);
            }
        }
    }

    /// <summary>Reads the <see cref="AnimationOverride"/> of <paramref name="player"/> into the slots of a layer, and returns how many of its clips drive <paramref name="component"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadOverride(
        Query overrides, Entity player, AssetStore assets, ComponentDefinition component,
        ref float weight, Span<Dictionary<uint, ResolvedChannel[]>?> maps, Span<float> times, Span<float> shares)
    {
        var at = new RowLocation();
        if (!overrides.Locate(player, ref at) || at.Chunk is null || !at.Chunk.TryGetColumn(AnimationOverride.Definition, out var col)) return 0;
        var over = col.Get<AnimationOverride>(at.Row);
        weight = over.Weight;
        var count = 0;
        for (var s = 0; s < 2 && over.Weight > 0f; s++)
        {
            if (!(over.Share[s] > 0f) || assets.GetData<AnimationClip>(over.Clip[s]) is not { } clip) continue;
            var map = clip.GetResolvedChannels(component);
            if (map.Count == 0) continue;
            (maps[count], times[count], shares[count]) = (map, over.Time[s], over.Share[s]);
            count++;
        }
        return count;
    }

    private static SystemDefinition CreateApplySystem(ComponentDefinition component)
    {
        return SystemDefinition.Define(
            $"icicle.animation.apply.{component.Id}",
            on: CoreSchedules.PostUpdate,
            @in: [AnimationSetId],
            after: [AdvanceSystemId],
            edit: EditPolicy.Skip,
            paramsMap: new()
            {
                ["targets"] = SystemParam.ParallelQuery([QueryTerm.Read(RigComponents.AnimationTarget), QueryTerm.Write(component)]),
                ["players"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationPlayer), QueryTerm.Opt(RootMotion.Definition)]),
                ["layers"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationLayers)]),
                ["overrides"] = SystemParam.Query([QueryTerm.Read(AnimationOverride.Definition)]),
                ["controllers"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationController)]),
                ["assets"] = SystemParam.Res(AssetStore.Resource),
                ["fixed"] = SystemParam.Res(FixedAnimation.Definition),
                ["fixedTime"] = SystemParam.Res(CoreResources.FixedTime),
                ["rest"] = SystemParam.Res(RestPoses.Definition),
            },
            run: ctx =>
            {
                var players = ctx.Query("players");
                var layersQuery = ctx.Query("layers");
                var controllersQuery = ctx.Query("controllers");
                var overrides = ctx.Query("overrides");
                var hasOverrides = overrides.Any();
                var assets = ctx.Resource<AssetStore>("assets");
                var compStore = ctx.Resource<RestPoses>("rest").GetStore(component);
                var fixedTime = ctx.Resource<FixedTimeData>("fixedTime");
                var fixedStep = fixedTime.Step;
                var fixedLate = ctx.TryResource<FixedAnimation>("fixed", out var fixedAnimation) ? fixedAnimation.Late(fixedTime) : 0f;

                ctx.Query("targets").ForEachChunk((chunk, from, to) =>
                {
                    if (!chunk.TryGetColumn(RigComponents.AnimationTarget, out var tCol) ||
                        !chunk.TryGetColumn(component, out var cCol))
                        return;

                    var entities = chunk.Entities;
                    var tWords = tCol.Words;
                    var tStride = tCol.StrideWords;
                    var cWords = cCol.Words;
                    var cStride = cCol.StrideWords;
                    var baseExtraLen = cStride > 64 ? (cStride - 1) >> 6 : 0;
                    Span<ulong> baseExtraMask = baseExtraLen == 0
                        ? Span<ulong>.Empty
                        : baseExtraLen <= 16
                            ? stackalloc ulong[baseExtraLen]
                            : new ulong[baseExtraLen];
                    var pLoc = new RowLocation();
                    var lLoc = new RowLocation();
                    var ctrlLoc = new RowLocation();

                    Span<float> sampleSmall = stackalloc float[4];
                    Span<float> sampleMed = stackalloc float[RigComponents.MaxMorphWeights];
                    Span<float> tmpBaseSmall = stackalloc float[4];
                    Span<float> tmpLayerSmall = stackalloc float[4];
                    Span<float> tmpRefSmall = stackalloc float[4];

                    Span<float> slotTimes = stackalloc float[AnimationComponents.PlayerSlots];
                    Span<float> slotWeights = stackalloc float[AnimationComponents.PlayerSlots];
                    var baseMaps = t_baseMaps ??= new Dictionary<uint, ResolvedChannel[]>?[AnimationComponents.PlayerSlots];

                    // The layers of the graph, and an AnimationOverride as the last one.
                    const int Layers = AnimationComponents.MaxOverlayLayers + 1;
                    Span<float> layerWeights = stackalloc float[Layers];
                    Span<uint> layerBlendModes = stackalloc uint[Layers];
                    Span<int> layerActiveCounts = stackalloc int[Layers];
                    Span<float> layerSlotTimes = stackalloc float[Layers * AnimationComponents.OverlaySlotsPerLayer];
                    Span<float> layerSlotWeights = stackalloc float[Layers * AnimationComponents.OverlaySlotsPerLayer];
                    var layerMaps = t_layerMaps ??= new Dictionary<uint, ResolvedChannel[]>?[Layers * AnimationComponents.OverlaySlotsPerLayer];

                    var lastPlayer = Entity.None;
                    var activeCount = 0;
                    var hasActiveLayers = false;
                    (AnimationPlayer Slots, AnimationLayers Layers) before = default;

                    for (var row = from; row < to; row++)
                    {
                        var tBase = row * tStride;
                        var playerEntity = TargetPlayer.Read(tWords, tBase);
                        if (playerEntity.IsNone)
                        {
                            if (compStore.HasEntries && compStore.TryGet(entities[row], out var orphanedRest))
                            {
                                orphanedRest!.RestoreAllTo(cWords, row * cStride);
                                compStore.Remove(entities[row]);
                            }
                            continue;
                        }

                        if (playerEntity != lastPlayer)
                        {
                            lastPlayer = playerEntity;
                            activeCount = 0;
                            hasActiveLayers = false;
                            layerActiveCounts.Clear();
                            baseMaps[0] = baseMaps[1] = baseMaps[2] = baseMaps[3] = null;
                            // The character is drawn between two physics steps, and so is its pose: this long and this part of a step before the latest.
                            var (late, part) = (0f, 0f);

                            if (players.Locate(playerEntity, ref pLoc) &&
                                pLoc.Chunk is not null &&
                                pLoc.Chunk.TryGetColumn(AnimationComponents.AnimationPlayer, out var pCol))
                            {
                                if (fixedLate != 0f && pLoc.Chunk.TryGetColumn(RootMotion.Definition, out var motions) && motions.Get<RootMotion>(pLoc.Row).Drive == RootMotionDrive.Character)
                                {
                                    (late, part) = (fixedLate, fixedLate / fixedStep);
                                    fixedAnimation!.Before.TryGetValue(playerEntity, out before);
                                }
                                var slots = AnimationSlots.Player(pCol.Words, pLoc.Row * pCol.StrideWords);
                                for (var s = 0; s < AnimationComponents.PlayerSlots; s++)
                                {
                                    if (!slots.IsLive(s)) continue;
                                    var clip = assets.GetData<AnimationClip>(slots.Clip(s));
                                    if (clip is null) continue;
                                    baseMaps[activeCount] = clip.GetResolvedChannels(component);
                                    slotTimes[activeCount] = slots.TimeBefore(s, late, clip);
                                    slotWeights[activeCount] = slots.WeightBefore(s, before.Slots.Clip, before.Slots.Weight, part);
                                    activeCount++;
                                }
                            }

                            if (layersQuery.Locate(playerEntity, ref lLoc) &&
                                lLoc.Chunk is not null &&
                                lLoc.Chunk.TryGetColumn(AnimationComponents.AnimationLayers, out var lCol))
                            {
                                AnimationGraph? graph = null;
                                if (controllersQuery.Locate(playerEntity, ref ctrlLoc) &&
                                    ctrlLoc.Chunk is not null &&
                                    ctrlLoc.Chunk.TryGetColumn(AnimationComponents.AnimationController, out var ctrlCol))
                                {
                                    var gh = ctrlCol.Get<AnimationController>(ctrlLoc.Row).Graph;
                                    if (gh != 0u) graph = assets.GetData<AnimationGraph>(gh);
                                }

                                var layers = AnimationSlots.Layers(lCol.Words, lLoc.Row * lCol.StrideWords);
                                for (var l = 0; l < AnimationComponents.MaxOverlayLayers; l++)
                                {
                                    var lw = layers.Weight(l);
                                    if (part > 0f && AnimationSlots.EffectiveLayerWeight(before.Layers.LayerWeight[l]) is > 0f and var was)
                                        lw += (was - lw) * part;
                                    layerWeights[l] = lw;
                                    layerBlendModes[l] = layers.BlendMode(l);
                                    layerActiveCounts[l] = 0;
                                    if (!(lw > 0f)) continue;

                                    var mask = graph is not null && l < graph.OverlayLayers.Count
                                        ? graph.OverlayLayers[l].Mask
                                        : null;
                                    var slotStart = l * AnimationComponents.OverlaySlotsPerLayer;
                                    var slots = layers.Slots(l);
                                    var count = 0;
                                    for (var s = 0; s < AnimationComponents.OverlaySlotsPerLayer; s++)
                                    {
                                        if (!slots.IsLive(s)) continue;
                                        var clip = assets.GetData<AnimationClip>(slots.Clip(s));
                                        if (clip is null) continue;
                                        var map = clip.GetResolvedChannels(component, mask);
                                        if (map.Count == 0) continue;
                                        layerMaps[slotStart + count] = map;
                                        layerSlotTimes[slotStart + count] = slots.TimeBefore(s, late, clip);
                                        layerSlotWeights[slotStart + count] = slots.WeightBefore(
                                            s, ((ReadOnlySpan<AssetHandle>)before.Layers.Clip).Slice(slotStart, AnimationSlots.Count), ((ReadOnlySpan<float>)before.Layers.Weight).Slice(slotStart, AnimationSlots.Count), part);
                                        count++;
                                    }
                                    layerActiveCounts[l] = count;
                                    if (count > 0) hasActiveLayers = true;
                                }
                            }

                            const int Top = Layers - 1, TopSlots = Top * AnimationComponents.OverlaySlotsPerLayer;
                            if (hasOverrides && ReadOverride(
                                overrides, playerEntity, assets, component, ref layerWeights[Top], layerMaps.AsSpan(TopSlots), layerSlotTimes[TopSlots..], layerSlotWeights[TopSlots..]) is > 0 and var clips)
                            {
                                (layerBlendModes[Top], layerActiveCounts[Top], hasActiveLayers) = ((uint)AnimationLayerBlendMode.Override, clips, true);
                            }
                        }

                        var entity = entities[row];
                        var cBase = row * cStride;
                        EntityRestPose? entityRest = null;
                        var hasCachedRest = compStore.HasEntries && compStore.TryGet(entity, out entityRest);

                        if (activeCount == 0 && !hasActiveLayers)
                        {
                            if (hasCachedRest)
                            {
                                entityRest!.RestoreAllTo(cWords, cBase);
                                compStore.Remove(entity);
                            }
                            continue;
                        }

                        var targetId = TargetId.Read(tWords, tBase);

                        // Unchanged fast path: single active base clip and no overlay layers.
                        if (!hasActiveLayers && activeCount == 1)
                        {
                            if (hasCachedRest)
                            {
                                entityRest!.RestoreAllTo(cWords, cBase);
                                compStore.Remove(entity);
                            }
                            if (!baseMaps[0]!.TryGetValue(targetId, out var channels)) continue;
                            var time = slotTimes[0];
                            for (var ci = 0; ci < channels.Length; ci++)
                            {
                                ref readonly var rc = ref channels[ci];
                                var ch = rc.Channel;
                                var sf = rc.Field;
                                var stride = ch.Stride;
                                if (stride <= 4)
                                {
                                    var dst = sampleSmall[..stride];
                                    AnimationCodec.SampleChannel(ch, time, dst);
                                    WriteAnimatedField(cWords, cBase, sf, ch.Start, dst);
                                }
                                else if (stride <= RigComponents.MaxMorphWeights)
                                {
                                    var dst = sampleMed[..stride];
                                    AnimationCodec.SampleChannel(ch, time, dst);
                                    WriteAnimatedField(cWords, cBase, sf, ch.Start, dst);
                                }
                                else
                                {
                                    var rented = ArrayPool<float>.Shared.Rent(stride);
                                    try
                                    {
                                        var dst = rented.AsSpan(0, stride);
                                        AnimationCodec.SampleChannel(ch, time, dst);
                                        WriteAnimatedField(cWords, cBase, sf, ch.Start, dst);
                                    }
                                    finally
                                    {
                                        ArrayPool<float>.Shared.Return(rented);
                                    }
                                }
                            }
                            continue;
                        }

                        if (hasCachedRest)
                        {
                            entityRest!.RestoreAllTo(cWords, cBase);
                            entityRest.BeginFrame();
                        }

                        var baseScratch = t_blendScratch ??= new BlendScratch();
                        if (activeCount > 0)
                        {
                            AccumulateSlotsIntoScratch(
                                baseScratch, targetId, activeCount,
                                baseMaps.AsSpan(0, activeCount),
                                slotTimes[..activeCount],
                                slotWeights[..activeCount],
                                forceTimeZero: false,
                                sampleSmall, sampleMed);
                        }
                        else
                        {
                            baseScratch.Reset();
                        }

                        if (hasActiveLayers)
                        {
                            ulong baseMask0 = 0UL;
                            if (baseExtraLen > 0) baseExtraMask.Clear();
                            var baseSpan = CollectionsMarshal.AsSpan(baseScratch.Entries);
                            for (var bi = 0; bi < baseSpan.Length; bi++)
                            {
                                ref readonly var be = ref baseSpan[bi];
                                MarkChannelWords(be.Field, be.Start, be.Stride, ref baseMask0, baseExtraMask);
                            }

                            var layerScratch = t_layerScratch ??= new BlendScratch();
                            BlendScratch? refScratch = null;
                            for (var l = 0; l < Layers; l++)
                            {
                                var lCount = layerActiveCounts[l];
                                var lw = layerWeights[l];
                                if (lCount == 0 || !(lw > 0f)) continue;

                                var slotStart = l * AnimationComponents.OverlaySlotsPerLayer;
                                var lMaps = layerMaps.AsSpan(slotStart, lCount);
                                var lTimes = layerSlotTimes.Slice(slotStart, lCount);
                                var lWeights = layerSlotWeights.Slice(slotStart, lCount);

                                AccumulateSlotsIntoScratch(
                                    layerScratch, targetId, lCount,
                                    lMaps, lTimes, lWeights,
                                    forceTimeZero: false,
                                    sampleSmall, sampleMed);
                                if (layerScratch.Entries.Count == 0) continue;

                                var isAdditive = layerBlendModes[l] == (uint)AnimationLayerBlendMode.Additive;
                                if (isAdditive)
                                {
                                    refScratch ??= t_refScratch ??= new BlendScratch();
                                    AccumulateSlotsIntoScratch(
                                        refScratch, targetId, lCount,
                                        lMaps, lTimes, lWeights,
                                        forceTimeZero: true,
                                        sampleSmall, sampleMed);
                                }

                                ApplyOverlayScratchIntoBase(
                                    baseScratch,
                                    layerScratch,
                                    isAdditive ? refScratch : null,
                                    lw,
                                    isAdditive,
                                    cWords,
                                    cBase,
                                    cStride,
                                    entity,
                                    compStore,
                                    ref entityRest,
                                    baseMask0,
                                    baseExtraMask,
                                    tmpBaseSmall,
                                    tmpLayerSmall,
                                    tmpRefSmall);
                            }
                        }

                        if (entityRest is not null && entityRest.EvictUntouched())
                            compStore.Remove(entity);

                        FlushScratchToColumns(baseScratch, cWords, cBase, sampleSmall);
                    }
                });
            });
    }

    /// <summary>The canonical reference and data of the Animation Clip <paramref name="given"/> names, asking for it when nobody has; it must be ready.</summary>
    private static (string Ref, AnimationClip Clip) ReadyClip(App app, string given)
    {
        AssetInfo info;
        try
        {
            if (AssetReference.Parse(given).Kind != AnimationCodec.ClipKind.Id)
                throw IcicleError.InvalidParams("clip", $"names \"{given}\", which is no {AnimationCodec.ClipKind.Id}");
            // Loading a failed clip once more would only hide why it failed.
            var known = app.Assets.Lookup(given) is { } handle ? app.Assets.GetInfo(handle) : null;
            info = known is { State: not AssetState.Released } ? known : app.Assets.GetInfo(app.Assets.Load(given))!;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw IcicleError.InvalidParams("clip", $"is invalid: {ex.Message}");
        }
        if (info.State == AssetState.Ready && app.Assets.GetData<AnimationClip>(info.Handle) is { } clip) return (info.Ref, clip);
        var state = info.State.ToWireName();
        throw new IcicleError(
            IcicleErrorCodes.BadState,
            $"Animation Clip \"{given}\" is {state}{(info.Error is null ? "" : $": {info.Error}")}.",
            new JsonObject { ["state"] = state },
            hint: info.State == AssetState.Loading ? "Step the App until it is ready, then call again." : null,
            path: "clip");
    }

    public static InspectionMethodDefinition PreviewMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.preview",
        "In Edit Mode, poses a Scene Instance's subtree as an Animation Clip does at a time in seconds, clamped to the clip, without modifying authored state.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["clip"] = JsonSchemaValidator.StringSchema(),
                ["time"] = JsonSchemaValidator.NumberSchema(),
            },
            required: ["entity", "clip", "time"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            PosePreview.RequireEditMode(ctx.App);
            var world = ctx.App.World;
            var root = p.Entity(world, "entity");
            SceneCodec.RequireReadyInstance(world, root);
            var (clipRef, clip) = ReadyClip(ctx.App, p.String("clip"));
            var time = Math.Clamp(p.Float("time"), 0f, clip.Duration);
            var layer = PosePreview.CreateClipLayer(world, root, clipRef, clip, time)
                ?? throw IcicleError.InvalidParams("clip", $"drives no Component of an Animation Target under Scene Instance {root}");
            PosePreview.Repose(world, root, layer, PosePreview.GetLiveFor(world, root)?.Expressions);
            return PoseJson(root, layer);
        });

    private static JsonObject PoseJson(Entity root, PosePreviewLayer pose) => new()
    {
        ["entity"] = ValueCodec.EncodeEntityId(root),
        ["clip"] = pose.Clip,
        ["time"] = ValueCodec.ShortestF32(pose.Time),
        ["duration"] = ValueCodec.ShortestF32(pose.Duration),
    };

    public static InspectionMethodDefinition ClearPreviewMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.clear_preview",
        "Restores untouched fields written by the active Edit Mode pose preview.",
        InspectionEffect.Write,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.OpenObjectSchema(),
        static (_, ctx) =>
        {
            PosePreview.RequireEditMode(ctx.App);
            PosePreview.Restore(ctx.App.World);
            return new JsonObject { ["cleared"] = true };
        });

    public static InspectionMethodDefinition PreviewStateMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.preview_state",
        "Reads the pose preview (null when there is none) and the state of the Scene Instance entity names; with the cursor of an earlier read as since, only when either changed (subscribable via since).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["entity"] = ValueCodec.EntityRefSchema,
            ["since"] = JsonSchemaValidator.StringSchema(),
        }),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var live = PosePreview.GetLive(world);
            // An Entity that is gone, as when its Scene was replaced, reads as no instance.
            var instance = ValueCodec.FindEntity(world, p.Json("entity")) is { } root ? SceneCodec.GetSceneInstanceState(world, root) : null;
            return PosePreview.StateSince(
                new JsonObject
                {
                    ["preview"] = live?.Pose is { } pose ? PoseJson(live.Entity, pose) : null,
                    ["instance"] = instance?.ToJson(),
                },
                p.StringOrNull("since"));
        });

    public static InspectionMethodDefinition ClipChannelsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.clip_channels",
        "Reads a ready Animation Clip as a .anim file holds it: duration, targetPaths, events, and its Channels by Target Id then Property Path, each with its interpolation, key times in seconds and values one key after another; with at, also each Channel's value sampled at that second.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["clip"] = JsonSchemaValidator.StringSchema(),
                ["at"] = JsonSchemaValidator.NumberSchema(),
            },
            required: ["clip"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var (clipRef, clip) = ReadyClip(ctx.App, p.String("clip"));
            var result = AnimationCodec.ToJson(AnimationCodec.DataOf(clip));
            result["clip"] = clipRef;
            if (p.NumberOrNull("at") is not { } at) return result;
            for (var i = 0; i < clip.Channels.Count; i++)
            {
                var value = new float[clip.Channels[i].Stride];
                AnimationCodec.SampleChannel(clip.Channels[i], (float)at, value);
                result["channels"]![i]!["value"] = AnimationCodec.Floats(value);
            }
            return result;
        });

    public static InspectionMethodDefinition ClipKeysMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.clip_keys",
        "Reads a ready Animation Clip's key times by Animation Target: the Property Paths its Channels drive and every key time of them, merged.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["clip"] = JsonSchemaValidator.StringSchema() },
            required: ["clip"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var (clipRef, clip) = ReadyClip(ctx.App, p.String("clip"));
            var targets = new JsonArray();
            foreach (var channels in clip.Channels.GroupBy(static c => c.Target))
            {
                var target = new JsonObject { ["target"] = channels.Key };
                if (clip.TargetPaths?.GetValueOrDefault(channels.Key) is { } name) target["targetPath"] = name;
                target["paths"] = JsonUtil.StringArray([.. channels.Select(static c => c.Path)]);
                target["times"] = AnimationCodec.Floats(channels.SelectMany(static c => c.Times).Distinct().Order());
                targets.Add((JsonNode)target);
            }
            return new JsonObject { ["clip"] = clipRef, ["duration"] = ValueCodec.ShortestF32(clip.Duration), ["targets"] = targets };
        });

    public static InspectionMethodDefinition AssignClipMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.assign_clip",
        "Assigns an Animation Clip to the first empty slot of an Entity's icicle.AnimationPlayer (slot 0 when none is empty), with weight 1 when that slot has none; returns the slot and inverse ops for undo.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["clip"] = JsonSchemaValidator.StringSchema(),
            },
            required: ["entity", "clip"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var e = p.Entity(world, "entity");
            if (!world.TryGet(e, AnimationComponents.AnimationPlayer, out _))
                throw new IcicleError(IcicleErrorCodes.UnknownName, $"Entity {e.Raw} has no icicle.AnimationPlayer.");
            var slot = AnimationSlots.Player(world, e).AssignSlot(out var needsWeight);
            var key = slot.ToString(CultureInfo.InvariantCulture);
            var patch = new JsonObject { ["clip"] = new JsonObject { [key] = p.String("clip") } };
            if (needsWeight) patch["weight"] = new JsonObject { [key] = 1.0 };
            var applied = WorldOpBatch.Apply(world, new JsonArray((JsonNode?)new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = ValueCodec.EncodeEntityId(e),
                ["components"] = new JsonObject { [AnimationComponents.AnimationPlayer.Id] = patch },
            }));
            applied["slot"] = slot;
            return applied;
        });

    public static InspectionMethodDefinition FindPlayerMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.find_player",
        "Finds the icicle.AnimationPlayer that drives an Entity (the one an Animation Target is bound to while it is still a Player, else the nearest of the Entity and its ChildOf ancestors carrying one, as Animation Targets bind) and the nearest icicle.SceneInstance at or above it. Returns player (null when none), its non-empty clip slots, sceneInstance (null when none) and that instance's scene; Entities are their Scene Id when they have one.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema },
            required: ["entity"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var e = p.Entity(world, "entity");
            JsonNode? Ref(Entity? x) => x is not { } v ? null
                : ValueCodec.SceneIdOf(world, v) is { } sid ? JsonValue.Create(sid) : ValueCodec.EncodeEntityId(v);

            var links = new WorldLinks(world);
            var bound = world.Get(e, RigComponents.AnimationTarget)?["player"] is Entity held ? held : Entity.None;
            var player = BindPlayer(ref links, e, bound);
            var slots = new JsonArray();
            if (!player.IsNone)
            {
                var group = AnimationSlots.Player(world, player);
                for (var s = 0; s < AnimationSlots.Count; s++)
                {
                    if (ValueCodec.RefOf(world, group.Clip(s)) is { Length: > 0 } clip) slots.Add((JsonNode?)JsonValue.Create(clip));
                }
            }
            var instance = e;
            while (!instance.IsNone && !world.Has(instance, SceneComponents.SceneInstance))
                instance = links.ParentOf(instance);
            var scene = !instance.IsNone && world.Get(instance, SceneComponents.SceneInstance)!["scene"] is uint handle
                ? ValueCodec.RefOf(world, handle)
                : null;
            return new JsonObject
            {
                ["player"] = Ref(player.IsNone ? null : player),
                ["slots"] = slots,
                ["sceneInstance"] = Ref(instance.IsNone ? null : instance),
                ["scene"] = scene,
            };
        });

    public static PluginDefinition Instance { get; } = new(
        "icicle.animation",
        icon: "animation",
        requires: [TransformPlugin.Instance, RigPlugin.Instance],
        register:
        [
            AnimationCodec.ClipKind,
            AnimationGraphCodec.GraphKind,
            AnimationComponents.AnimationPlayer,
            AnimationComponents.AnimationController,
            AnimationComponents.AnimationLayers,
            AnimationOverride.Definition,
            RootMotion.Definition,
            RootMotionStep.Definition,
            FixedAnimation.Definition,
            RestPoses.Definition,
            AnimationComponents.TwoBoneIk,
            AnimationComponents.FabrikIk,
            AnimationComponents.AnimationFinished,
            AnimationComponents.AnimationEvent,
            AnimationSet,
            LimbsSet,
            EnsureLayersSystem,
            BindSystem,
            ControllerSystem,
            AdvanceSystem,
            TwoBoneIkSystem,
            FabrikIkSystem,
            EndInvalidPreviewSystem,
            PreviewMethod,
            ClearPreviewMethod,
            PreviewStateMethod,
            ClipChannelsMethod,
            ClipKeysMethod,
            AssignClipMethod,
            FindPlayerMethod,
            AnimationGraphRuntime.ControllerSetParamMethod,
            AnimationGraphRuntime.ControllerStateMethod,
        ],
        startSync: static (ctx, _) => ctx.World.SetResource(new RestPoses()),
        finish: static (app, _) =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var comp in app.Added(ComponentDefinition.Kind))
            {
                if (comp.IsObject || comp.IsTag || !seen.Add(comp.Id)) continue;
                if (comp.Schema.Fields.Any(static sf => sf.Field.AnimateMode is not null))
                {
                    app.Register(CreateApplySystem(comp));
                }
            }
        });
}
