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
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>Strongly-typed 4-slot <c>icicle.AnimationPlayer</c> row value.</summary>
public readonly record struct AnimationPlayerData(
    uint Clip0,
    uint Clip1,
    uint Clip2,
    uint Clip3,
    Vector4 Time,
    Vector4 Speed,
    Vector4 Weight,
    Vector4 WeightRate,
    uint Mode0,
    uint Mode1,
    uint Mode2,
    uint Mode3)
{
    public static AnimationPlayerData Default => new(0u, 0u, 0u, 0u, Vector4.Zero, Vector4.One, Vector4.Zero, Vector4.Zero, 0u, 0u, 0u, 0u);
}

/// <summary>Strongly-typed POD <c>icicle.AnimationController</c> row value.</summary>
public readonly record struct AnimationControllerData(
    uint Graph,
    uint Enabled,
    int StateIndex,
    int NextStateIndex,
    float StateTime,
    float TransitionTime,
    float TransitionDuration,
    float Param0,
    float Param1,
    float Param2,
    float Param3,
    float Param4,
    float Param5,
    float Param6,
    float Param7)
{
    public static AnimationControllerData Default => new(0u, 1u, -1, -1, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f);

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

    public AnimationControllerData WithParam(int index, float value) => index switch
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
    };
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
    IReadOnlyList<AnimationEventData>? Events = null);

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
    IReadOnlyList<AnimationEventData>? Events = null)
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
    }

    public bool Equals(AnimationClip? other) =>
        other is not null &&
        EqualityComparer<float>.Default.Equals(Duration, other.Duration) &&
        EqualityComparer<IReadOnlyList<AnimationChannel>>.Default.Equals(Channels, other.Channels) &&
        EqualityComparer<IReadOnlyDictionary<uint, string>?>.Default.Equals(TargetPaths, other.TargetPaths) &&
        Events.SequenceEqual(other.Events);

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

/// <summary>Built-in skeleton, skinning, morph, and animation playback components.</summary>
public static class AnimationComponents
{
    public const int MaxMorphWeights = 128;
    public const int PlayerSlots = 4;
    public const int MaxOverlayLayers = 3;
    public const int OverlaySlotsPerLayer = 4;
    public const int TotalOverlaySlots = MaxOverlayLayers * OverlaySlotsPerLayer;

    public static ComponentDefinition Skeleton { get; } = ComponentDefinition.DefineTag("icicle.Skeleton");

    public static ComponentDefinition Joint { get; } = ComponentDefinition.Define(
        "icicle.Joint",
        ComponentSchema.Create(
            ("skeleton", FieldSchema.EntityRef),
            ("index", FieldSchema.U32)),
        requires: [CoreComponents.Transform]);

    public static ComponentDefinition SkinnedMesh { get; } = ComponentDefinition.Define(
        "icicle.SkinnedMesh",
        ComponentSchema.Create(("skeleton", FieldSchema.EntityRef)));

    public static ComponentDefinition MorphWeights { get; } = ComponentDefinition.Define(
        "icicle.MorphWeights",
        ComponentSchema.Create(
            ("weights", FieldSchema.Array(FieldSchema.F32, MaxMorphWeights).Animatable())));

    public static ComponentDefinition AnimationTarget { get; } = ComponentDefinition.Define(
        "icicle.AnimationTarget",
        ComponentSchema.Create(
            ("player", FieldSchema.EntityRef.Default(Entity.None)),
            ("id", FieldSchema.U32)));

    private static readonly ComponentSchema AnimationPlayerSchema = ComponentSchema.Create(
        ("clip", FieldSchema.Array(FieldSchema.AssetRef("icicle.animationClip"), PlayerSlots)),
        ("time", FieldSchema.Array(FieldSchema.F32, PlayerSlots)),
        ("speed", FieldSchema.Array(FieldSchema.F32, PlayerSlots).Default(new object[] { 1f, 1f, 1f, 1f })),
        ("weight", FieldSchema.Array(FieldSchema.F32, PlayerSlots)),
        ("weightRate", FieldSchema.Array(FieldSchema.F32, PlayerSlots)),
        ("mode", FieldSchema.Array(FieldSchema.EnumOf("loop", "once"), PlayerSlots)));

    private static readonly int ApClipOff = AnimationPlayerSchema.GetField("clip").WordOffset;
    private static readonly int ApTimeOff = AnimationPlayerSchema.GetField("time").WordOffset;
    private static readonly int ApSpeedOff = AnimationPlayerSchema.GetField("speed").WordOffset;
    private static readonly uint[] ApSpeedMask = AnimationPlayerSchema.GetField("speed").Field.Mask!;
    private static readonly int ApWeightOff = AnimationPlayerSchema.GetField("weight").WordOffset;
    private static readonly int ApWeightRateOff = AnimationPlayerSchema.GetField("weightRate").WordOffset;
    private static readonly int ApModeOff = AnimationPlayerSchema.GetField("mode").WordOffset;

    public static ComponentDefinition<AnimationPlayerData> AnimationPlayer { get; } = ComponentDefinition.Define(
        "icicle.AnimationPlayer",
        AnimationPlayerSchema,
        readRow: static (words, baseWord) => new AnimationPlayerData(
            words[baseWord + ApClipOff], words[baseWord + ApClipOff + 1], words[baseWord + ApClipOff + 2], words[baseWord + ApClipOff + 3],
            new Vector4(
                BitConverter.UInt32BitsToSingle(words[baseWord + ApTimeOff]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApTimeOff + 1]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApTimeOff + 2]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApTimeOff + 3])),
            new Vector4(
                BitConverter.UInt32BitsToSingle(words[baseWord + ApSpeedOff] ^ ApSpeedMask[0]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApSpeedOff + 1] ^ ApSpeedMask[1]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApSpeedOff + 2] ^ ApSpeedMask[2]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApSpeedOff + 3] ^ ApSpeedMask[3])),
            new Vector4(
                BitConverter.UInt32BitsToSingle(words[baseWord + ApWeightOff]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApWeightOff + 1]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApWeightOff + 2]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApWeightOff + 3])),
            new Vector4(
                BitConverter.UInt32BitsToSingle(words[baseWord + ApWeightRateOff]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApWeightRateOff + 1]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApWeightRateOff + 2]),
                BitConverter.UInt32BitsToSingle(words[baseWord + ApWeightRateOff + 3])),
            words[baseWord + ApModeOff], words[baseWord + ApModeOff + 1], words[baseWord + ApModeOff + 2], words[baseWord + ApModeOff + 3]),
        writeRow: static (Span<uint> words, int baseWord, in AnimationPlayerData v) =>
        {
            words[baseWord + ApClipOff] = v.Clip0;
            words[baseWord + ApClipOff + 1] = v.Clip1;
            words[baseWord + ApClipOff + 2] = v.Clip2;
            words[baseWord + ApClipOff + 3] = v.Clip3;
            words[baseWord + ApTimeOff] = BitConverter.SingleToUInt32Bits(v.Time.X);
            words[baseWord + ApTimeOff + 1] = BitConverter.SingleToUInt32Bits(v.Time.Y);
            words[baseWord + ApTimeOff + 2] = BitConverter.SingleToUInt32Bits(v.Time.Z);
            words[baseWord + ApTimeOff + 3] = BitConverter.SingleToUInt32Bits(v.Time.W);
            words[baseWord + ApSpeedOff] = BitConverter.SingleToUInt32Bits(v.Speed.X) ^ ApSpeedMask[0];
            words[baseWord + ApSpeedOff + 1] = BitConverter.SingleToUInt32Bits(v.Speed.Y) ^ ApSpeedMask[1];
            words[baseWord + ApSpeedOff + 2] = BitConverter.SingleToUInt32Bits(v.Speed.Z) ^ ApSpeedMask[2];
            words[baseWord + ApSpeedOff + 3] = BitConverter.SingleToUInt32Bits(v.Speed.W) ^ ApSpeedMask[3];
            words[baseWord + ApWeightOff] = BitConverter.SingleToUInt32Bits(v.Weight.X);
            words[baseWord + ApWeightOff + 1] = BitConverter.SingleToUInt32Bits(v.Weight.Y);
            words[baseWord + ApWeightOff + 2] = BitConverter.SingleToUInt32Bits(v.Weight.Z);
            words[baseWord + ApWeightOff + 3] = BitConverter.SingleToUInt32Bits(v.Weight.W);
            words[baseWord + ApWeightRateOff] = BitConverter.SingleToUInt32Bits(v.WeightRate.X);
            words[baseWord + ApWeightRateOff + 1] = BitConverter.SingleToUInt32Bits(v.WeightRate.Y);
            words[baseWord + ApWeightRateOff + 2] = BitConverter.SingleToUInt32Bits(v.WeightRate.Z);
            words[baseWord + ApWeightRateOff + 3] = BitConverter.SingleToUInt32Bits(v.WeightRate.W);
            words[baseWord + ApModeOff] = v.Mode0;
            words[baseWord + ApModeOff + 1] = v.Mode1;
            words[baseWord + ApModeOff + 2] = v.Mode2;
            words[baseWord + ApModeOff + 3] = v.Mode3;
        });

    private static readonly ComponentSchema AnimationControllerSchema = ComponentSchema.Create(
        ("graph", FieldSchema.AssetRef(AnimationGraphCodec.KindId)),
        ("enabled", FieldSchema.U32.Default(1u)),
        ("stateIndex", FieldSchema.I32.Default(-1)),
        ("nextStateIndex", FieldSchema.I32.Default(-1)),
        ("stateTime", FieldSchema.F32),
        ("transitionTime", FieldSchema.F32),
        ("transitionDuration", FieldSchema.F32),
        ("param0", FieldSchema.F32),
        ("param1", FieldSchema.F32),
        ("param2", FieldSchema.F32),
        ("param3", FieldSchema.F32),
        ("param4", FieldSchema.F32),
        ("param5", FieldSchema.F32),
        ("param6", FieldSchema.F32),
        ("param7", FieldSchema.F32));

    private static readonly int AcGraphOff = AnimationControllerSchema.GetField("graph").WordOffset;
    private static readonly int AcEnabledOff = AnimationControllerSchema.GetField("enabled").WordOffset;
    private static readonly uint AcEnabledMask = AnimationControllerSchema.GetField("enabled").Field.Mask![0];
    private static readonly int AcStateIndexOff = AnimationControllerSchema.GetField("stateIndex").WordOffset;
    private static readonly uint AcStateIndexMask = AnimationControllerSchema.GetField("stateIndex").Field.Mask![0];
    private static readonly int AcNextStateIndexOff = AnimationControllerSchema.GetField("nextStateIndex").WordOffset;
    private static readonly uint AcNextStateIndexMask = AnimationControllerSchema.GetField("nextStateIndex").Field.Mask![0];
    private static readonly int AcStateTimeOff = AnimationControllerSchema.GetField("stateTime").WordOffset;
    private static readonly int AcTransTimeOff = AnimationControllerSchema.GetField("transitionTime").WordOffset;
    private static readonly int AcTransDurOff = AnimationControllerSchema.GetField("transitionDuration").WordOffset;
    private static readonly int AcParam0Off = AnimationControllerSchema.GetField("param0").WordOffset;

    public static ComponentDefinition<AnimationControllerData> AnimationController { get; } = ComponentDefinition.Define(
        "icicle.AnimationController",
        AnimationControllerSchema,
        requires: [AnimationPlayer],
        readRow: static (words, baseWord) => new AnimationControllerData(
            words[baseWord + AcGraphOff],
            words[baseWord + AcEnabledOff] ^ AcEnabledMask,
            unchecked((int)(words[baseWord + AcStateIndexOff] ^ AcStateIndexMask)),
            unchecked((int)(words[baseWord + AcNextStateIndexOff] ^ AcNextStateIndexMask)),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcStateTimeOff]),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcTransTimeOff]),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcTransDurOff]),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcParam0Off]),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcParam0Off + 1]),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcParam0Off + 2]),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcParam0Off + 3]),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcParam0Off + 4]),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcParam0Off + 5]),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcParam0Off + 6]),
            BitConverter.UInt32BitsToSingle(words[baseWord + AcParam0Off + 7])),
        writeRow: static (Span<uint> words, int baseWord, in AnimationControllerData v) =>
        {
            words[baseWord + AcGraphOff] = v.Graph;
            words[baseWord + AcEnabledOff] = v.Enabled ^ AcEnabledMask;
            words[baseWord + AcStateIndexOff] = unchecked((uint)v.StateIndex) ^ AcStateIndexMask;
            words[baseWord + AcNextStateIndexOff] = unchecked((uint)v.NextStateIndex) ^ AcNextStateIndexMask;
            words[baseWord + AcStateTimeOff] = FieldSchema.FloatToCanonicalBits(v.StateTime);
            words[baseWord + AcTransTimeOff] = FieldSchema.FloatToCanonicalBits(v.TransitionTime);
            words[baseWord + AcTransDurOff] = FieldSchema.FloatToCanonicalBits(v.TransitionDuration);
            words[baseWord + AcParam0Off] = FieldSchema.FloatToCanonicalBits(v.Param0);
            words[baseWord + AcParam0Off + 1] = FieldSchema.FloatToCanonicalBits(v.Param1);
            words[baseWord + AcParam0Off + 2] = FieldSchema.FloatToCanonicalBits(v.Param2);
            words[baseWord + AcParam0Off + 3] = FieldSchema.FloatToCanonicalBits(v.Param3);
            words[baseWord + AcParam0Off + 4] = FieldSchema.FloatToCanonicalBits(v.Param4);
            words[baseWord + AcParam0Off + 5] = FieldSchema.FloatToCanonicalBits(v.Param5);
            words[baseWord + AcParam0Off + 6] = FieldSchema.FloatToCanonicalBits(v.Param6);
            words[baseWord + AcParam0Off + 7] = FieldSchema.FloatToCanonicalBits(v.Param7);
        });

    private static readonly ComponentSchema AnimationLayersSchema = ComponentSchema.Create(
        ("stateIndex", FieldSchema.Array(FieldSchema.I32, MaxOverlayLayers).Default(new object[] { -1, -1, -1 })),
        ("nextStateIndex", FieldSchema.Array(FieldSchema.I32, MaxOverlayLayers).Default(new object[] { -1, -1, -1 })),
        ("stateTime", FieldSchema.Array(FieldSchema.F32, MaxOverlayLayers)),
        ("transitionTime", FieldSchema.Array(FieldSchema.F32, MaxOverlayLayers)),
        ("transitionDuration", FieldSchema.Array(FieldSchema.F32, MaxOverlayLayers)),
        ("layerWeight", FieldSchema.Array(FieldSchema.F32, MaxOverlayLayers).Default(new object[] { 1f, 1f, 1f })),
        ("blendMode", FieldSchema.Array(FieldSchema.EnumOf("override", "additive"), MaxOverlayLayers)),
        ("clip", FieldSchema.Array(FieldSchema.AssetRef("icicle.animationClip"), TotalOverlaySlots)),
        ("time", FieldSchema.Array(FieldSchema.F32, TotalOverlaySlots)),
        ("speed", FieldSchema.Array(FieldSchema.F32, TotalOverlaySlots).Default(new object[] { 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f })),
        ("weight", FieldSchema.Array(FieldSchema.F32, TotalOverlaySlots)),
        ("mode", FieldSchema.Array(FieldSchema.EnumOf("loop", "once"), TotalOverlaySlots)));

    internal static readonly int AlStateIndexOff = AnimationLayersSchema.GetField("stateIndex").WordOffset;
    internal static readonly uint[] AlStateIndexMask = AnimationLayersSchema.GetField("stateIndex").Field.Mask!;
    internal static readonly int AlNextStateIndexOff = AnimationLayersSchema.GetField("nextStateIndex").WordOffset;
    internal static readonly uint[] AlNextStateIndexMask = AnimationLayersSchema.GetField("nextStateIndex").Field.Mask!;
    internal static readonly int AlStateTimeOff = AnimationLayersSchema.GetField("stateTime").WordOffset;
    internal static readonly int AlTransTimeOff = AnimationLayersSchema.GetField("transitionTime").WordOffset;
    internal static readonly int AlTransDurOff = AnimationLayersSchema.GetField("transitionDuration").WordOffset;
    internal static readonly int AlLayerWeightOff = AnimationLayersSchema.GetField("layerWeight").WordOffset;
    internal static readonly uint[] AlLayerWeightMask = AnimationLayersSchema.GetField("layerWeight").Field.Mask!;
    internal static readonly int AlBlendModeOff = AnimationLayersSchema.GetField("blendMode").WordOffset;
    internal static readonly int AlClipOff = AnimationLayersSchema.GetField("clip").WordOffset;
    internal static readonly int AlTimeOff = AnimationLayersSchema.GetField("time").WordOffset;
    internal static readonly int AlSpeedOff = AnimationLayersSchema.GetField("speed").WordOffset;
    internal static readonly uint[] AlSpeedMask = AnimationLayersSchema.GetField("speed").Field.Mask!;
    internal static readonly int AlWeightOff = AnimationLayersSchema.GetField("weight").WordOffset;
    internal static readonly int AlModeOff = AnimationLayersSchema.GetField("mode").WordOffset;

    public static ComponentDefinition AnimationLayers { get; } = ComponentDefinition.Define(
        "icicle.AnimationLayers",
        AnimationLayersSchema);

    public static ComponentDefinition<TwoBoneIkData> TwoBoneIk => IkRuntime.TwoBoneIk;
    public static ComponentDefinition<FabrikIkData> FabrikIk => IkRuntime.FabrikIk;

    public static MessageDefinition AnimationFinished { get; } = MessageDefinition.Define(
        "icicle.AnimationFinished",
        ComponentSchema.Create(
            ("player", FieldSchema.EntityRef),
            ("slot", FieldSchema.U32)));

    public static MessageDefinition AnimationEvent { get; } = MessageDefinition.Define(
        "icicle.AnimationEvent",
        ComponentSchema.Create(
            ("player", FieldSchema.EntityRef),
            ("clip", FieldSchema.AssetRef("icicle.animationClip")),
            ("slot", FieldSchema.U32),
            ("layer", FieldSchema.U32),
            ("time", FieldSchema.F32),
            ("name", FieldSchema.FixedString(64)),
            ("payload", FieldSchema.FixedString(64)),
            ("value", FieldSchema.F32)));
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
    public static string ToToml(AnimationClipData clip)
    {
        var duration = clip.Duration ?? ComputeDuration(clip.Channels);
        var doc = new JsonObject { ["duration"] = ValueCodec.ShortestF32(duration) };
        if (clip.TargetPaths is { Count: > 0 })
        {
            var tp = new JsonObject();
            foreach (var (k, v) in clip.TargetPaths.OrderBy(static kv => kv.Key))
                tp[k.ToString(CultureInfo.InvariantCulture)] = v;
            doc["targetPaths"] = tp;
        }
        var chArr = new JsonArray();
        foreach (var ch in clip.Channels)
        {
            var times = new JsonArray();
            foreach (var t in ch.Times) times.Add((JsonNode?)JsonValue.Create(ValueCodec.ShortestF32(t)));
            var vals = new JsonArray();
            foreach (var v in ch.Values) vals.Add((JsonNode?)JsonValue.Create(ValueCodec.ShortestF32(v)));
            chArr.Add((JsonNode?)new JsonObject
            {
                ["target"] = ch.Target,
                ["path"] = ch.Path,
                ["interpolation"] = ch.Interpolation.ToWireName(),
                ["times"] = times,
                ["values"] = vals,
            });
        }
        doc["channels"] = chArr;
        var sortedEvents = ValidateAndSortEvents(clip.Events, "<anim>");
        if (sortedEvents.Length > 0)
            doc["events"] = EventsToJsonArray(sortedEvents, omitDefaults: true);
        return TomlEmitter.Emit(doc, AnimTomlSchema);
    }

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
            var times = new float[tArr.Count];
            for (var i = 0; i < tArr.Count; i++)
                times[i] = JsonSchemaValidator.TryGetDouble(tArr[i], out var td) ? (float)td : float.NaN;
            var vals = new float[vArr.Count];
            for (var i = 0; i < vArr.Count; i++)
                vals[i] = JsonSchemaValidator.TryGetDouble(vArr[i], out var vd) ? (float)vd : float.NaN;
            channels.Add(new AnimationChannelData((uint)tgt, cPath, times, vals, interp));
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
        return new AnimationClipData(channels, duration, targetPaths, events.Length > 0 ? events : null);
    }

    /// <summary>Encodes an <see cref="AnimationClipData"/> into the binary wire format: <c>[u32 headerLen][JSON header padded to 4B][Float32 times+values]</c>.</summary>
    public static byte[] EncodeBinary(AnimationClipData clip)
    {
        var duration = clip.Duration ?? ComputeDuration(clip.Channels);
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
        return outBytes;
    }

    public static byte[] EncodeBinary(AnimationClip clip) =>
        EncodeBinary(new AnimationClipData(
            clip.Channels.Select(static c => new AnimationChannelData(c.Target, c.Path, c.Times, c.Values, c.Interpolation)).ToArray(),
            clip.Duration,
            clip.TargetPaths,
            clip.Events.Count > 0 ? clip.Events : null));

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
            ?? throw Fail($"names no registered Component \"{compId}\"");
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

            var prev = float.NegativeInfinity;
            foreach (var t in times)
            {
                if (!float.IsFinite(t) || t <= prev)
                    throw new FormatException($"\"{path}\" Channel {ci} (\"{cPath}\") must have finite, strictly increasing keyframe times.");
                prev = t;
            }

            var factor = interp == AnimationInterpolation.CubicSpline ? 3 : 1;
            if (valCount % (keys * factor) != 0)
                throw new FormatException($"\"{path}\" Channel {ci} (\"{cPath}\") value count {valCount} is not divisible by {keys * factor}.");
            var width = valCount / (keys * factor);
            var resolved = ResolvePropertyPath(registry, cPath, width, interp);
            channels.Add(new AnimationChannel(
                tgt, cPath, interp, times, values,
                resolved.Component, resolved.Field, resolved.Start, resolved.Stride,
                resolved.IsRotation, resolved.IsInteger));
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
        return new AnimationClip(duration, channels, targetPaths, events);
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
        var theta = Math.Acos(Math.Clamp(dot, -1.0, 1.0));
        var sinTheta = Math.Sin(theta);
        var wa = Math.Sin((1.0 - t) * theta) / sinTheta;
        var wb = Math.Sin(t * theta) / sinTheta;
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

    private static float ComputeDuration(IReadOnlyList<AnimationChannelData> channels)
    {
        var max = 0f;
        foreach (var c in channels)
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
            if (clip.Events.Count > 0)
                desc["events"] = EventsToJsonArray(clip.Events, omitDefaults: false);
            return desc;
        });

    /// <summary>Plays <paramref name="clipHandle"/> immediately on <paramref name="slot"/> (clearing other slots' weight only when requested).</summary>
    public static void Play(World world, Entity player, uint clipHandle, int slot = 0, string mode = "loop", float speed = 1f, float weight = 1f)
    {
        var rec = world.Get(player, AnimationComponents.AnimationPlayer) ?? CreateDefaultPlayerRecord();
        var clips = ToUIntArray(rec["clip"]!);
        var times = ToFloatArray(rec["time"]!);
        var speeds = ToFloatArray(rec["speed"]!);
        var weights = ToFloatArray(rec["weight"]!);
        var rates = ToFloatArray(rec["weightRate"]!);
        var modes = ToStringArray(rec["mode"]!);
        clips[slot] = clipHandle;
        times[slot] = 0f;
        speeds[slot] = speed;
        weights[slot] = weight;
        rates[slot] = 0f;
        modes[slot] = mode;
        world.Insert(player, AnimationComponents.AnimationPlayer.Init(
            ("clip", BoxArray(clips)),
            ("time", BoxArray(times)),
            ("speed", BoxArray(speeds)),
            ("weight", BoxArray(weights)),
            ("weightRate", BoxArray(rates)),
            ("mode", BoxArray(modes))));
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
        ArgumentOutOfRangeException.ThrowIfNegative(layer);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(layer, AnimationComponents.MaxOverlayLayers);
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, AnimationComponents.OverlaySlotsPerLayer);

        var rec = world.Get(player, AnimationComponents.AnimationLayers) ?? CreateDefaultLayersRecord();
        var layerWeights = ToFloatArray(rec["layerWeight"]!);
        var blendModes = ToStringArray(rec["blendMode"]!);
        var clips = ToUIntArray(rec["clip"]!);
        var times = ToFloatArray(rec["time"]!);
        var speeds = ToFloatArray(rec["speed"]!);
        var weights = ToFloatArray(rec["weight"]!);
        var modes = ToStringArray(rec["mode"]!);

        var flat = layer * AnimationComponents.OverlaySlotsPerLayer + slot;
        layerWeights[layer] = Math.Clamp(layerWeight, 0f, 1f);
        blendModes[layer] = blendMode;
        clips[flat] = clipHandle;
        times[flat] = 0f;
        speeds[flat] = speed;
        weights[flat] = weight;
        modes[flat] = mode;

        world.Insert(player, AnimationComponents.AnimationLayers.Init(
            ("stateIndex", rec["stateIndex"]),
            ("nextStateIndex", rec["nextStateIndex"]),
            ("stateTime", rec["stateTime"]),
            ("transitionTime", rec["transitionTime"]),
            ("transitionDuration", rec["transitionDuration"]),
            ("layerWeight", BoxArray(layerWeights)),
            ("blendMode", BoxArray(blendModes)),
            ("clip", BoxArray(clips)),
            ("time", BoxArray(times)),
            ("speed", BoxArray(speeds)),
            ("weight", BoxArray(weights)),
            ("mode", BoxArray(modes))));
    }

    /// <summary>Crossfades smoothly into <paramref name="clipHandle"/> over <paramref name="duration"/> seconds.</summary>
    public static int Crossfade(World world, Entity player, uint clipHandle, float duration, string mode = "loop", float speed = 1f)
    {
        var rec = world.Get(player, AnimationComponents.AnimationPlayer) ?? CreateDefaultPlayerRecord();
        var clips = ToUIntArray(rec["clip"]!);
        var times = ToFloatArray(rec["time"]!);
        var speeds = ToFloatArray(rec["speed"]!);
        var weights = ToFloatArray(rec["weight"]!);
        var rates = ToFloatArray(rec["weightRate"]!);
        var modes = ToStringArray(rec["mode"]!);

        var chosen = -1;
        for (var i = 0; i < AnimationComponents.PlayerSlots; i++)
        {
            if (clips[i] == 0u) { chosen = i; break; }
        }
        if (chosen < 0)
        {
            chosen = 0;
            for (var i = 1; i < AnimationComponents.PlayerSlots; i++)
            {
                if (weights[i] < weights[chosen]) chosen = i;
            }
        }

        var rate = duration > 0f ? 1f / duration : 0f;
        for (var i = 0; i < AnimationComponents.PlayerSlots; i++)
        {
            if (i == chosen) continue;
            if (clips[i] != 0u)
            {
                if (duration <= 0f) { clips[i] = 0u; weights[i] = 0f; rates[i] = 0f; }
                else rates[i] = -rate;
            }
        }

        clips[chosen] = clipHandle;
        times[chosen] = 0f;
        speeds[chosen] = speed;
        weights[chosen] = duration <= 0f ? 1f : 0f;
        rates[chosen] = duration <= 0f ? 0f : rate;
        modes[chosen] = mode;

        world.Insert(player, AnimationComponents.AnimationPlayer.Init(
            ("clip", BoxArray(clips)),
            ("time", BoxArray(times)),
            ("speed", BoxArray(speeds)),
            ("weight", BoxArray(weights)),
            ("weightRate", BoxArray(rates)),
            ("mode", BoxArray(modes))));
        return chosen;
    }

    internal static Dictionary<string, object?> CreateDefaultPlayerRecord() => new(StringComparer.Ordinal)
    {
        ["clip"] = new object[] { 0u, 0u, 0u, 0u },
        ["time"] = new object[] { 0f, 0f, 0f, 0f },
        ["speed"] = new object[] { 1f, 1f, 1f, 1f },
        ["weight"] = new object[] { 0f, 0f, 0f, 0f },
        ["weightRate"] = new object[] { 0f, 0f, 0f, 0f },
        ["mode"] = new object[] { "loop", "loop", "loop", "loop" },
    };

    internal static Dictionary<string, object?> CreateDefaultLayersRecord() => new(StringComparer.Ordinal)
    {
        ["stateIndex"] = new object[] { -1, -1, -1 },
        ["nextStateIndex"] = new object[] { -1, -1, -1 },
        ["stateTime"] = new object[] { 0f, 0f, 0f },
        ["transitionTime"] = new object[] { 0f, 0f, 0f },
        ["transitionDuration"] = new object[] { 0f, 0f, 0f },
        ["layerWeight"] = new object[] { 1f, 1f, 1f },
        ["blendMode"] = new object[] { "override", "override", "override" },
        ["clip"] = new object[] { 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u, 0u },
        ["time"] = new object[] { 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f },
        ["speed"] = new object[] { 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f },
        ["weight"] = new object[] { 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f },
        ["mode"] = new object[] { "loop", "loop", "loop", "loop", "loop", "loop", "loop", "loop", "loop", "loop", "loop", "loop" },
    };

    internal static int[] ToIntArray(object raw)
    {
        if (raw is int[] ia) return (int[])ia.Clone();
        var list = (System.Collections.IList)raw;
        var res = new int[list.Count];
        for (var i = 0; i < list.Count; i++) res[i] = Convert.ToInt32(list[i]!, CultureInfo.InvariantCulture);
        return res;
    }

    internal static uint[] ToUIntArray(object raw)
    {
        if (raw is uint[] ua) return (uint[])ua.Clone();
        var list = (System.Collections.IList)raw;
        var res = new uint[list.Count];
        for (var i = 0; i < list.Count; i++) res[i] = (uint)list[i]!;
        return res;
    }

    internal static float[] ToFloatArray(object raw)
    {
        if (raw is float[] fa) return (float[])fa.Clone();
        var list = (System.Collections.IList)raw;
        var res = new float[list.Count];
        for (var i = 0; i < list.Count; i++) res[i] = Convert.ToSingle(list[i]!, CultureInfo.InvariantCulture);
        return res;
    }

    internal static string[] ToStringArray(object raw)
    {
        if (raw is string[] sa) return (string[])sa.Clone();
        var list = (System.Collections.IList)raw;
        var res = new string[list.Count];
        for (var i = 0; i < list.Count; i++) res[i] = (string)list[i]!;
        return res;
    }

    internal static object[] BoxArray<T>(T[] items)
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
        public long Cursor;
    }

    private static readonly ConditionalWeakTable<World, Holder> Store = new();

    public static ActivePosePreview? GetCurrent(World world) =>
        Store.TryGetValue(world, out var h) ? h.Current : null;

    public static long GetCursor(World world) =>
        Store.TryGetValue(world, out var h) ? h.Cursor : 0L;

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
        holder.Cursor++;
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
        if (pose is null && expressions is null)
        {
            holder.Cursor++;
            return;
        }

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
        holder.Cursor++;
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

    /// <summary>Builds a <see cref="PosePreviewLayer"/> sampling <paramref name="clip"/> over <paramref name="root"/>'s subtree.</summary>
    public static PosePreviewLayer CreateClipLayer(Entity root, string clipRef, AnimationClip clip, float time)
    {
        return new PosePreviewLayer(clipRef, time, clip.Duration, (world, write) =>
        {
            var targetsById = IndexTargets(world, root);
            var grouped = new Dictionary<(Entity Entity, string CompId), List<AnimationChannel>>();
            foreach (var ch in clip.Channels)
            {
                if (!targetsById.TryGetValue(ch.Target, out var te)) continue;
                var key = (te, ch.Component);
                if (!grouped.TryGetValue(key, out var list))
                {
                    list = [];
                    grouped[key] = list;
                }
                list.Add(ch);
            }

            foreach (var ((te, compId), channels) in grouped)
            {
                var comp = world.Registry.GetEntry(ComponentDefinition.Kind, compId)?.Value;
                if (comp is null) continue;
                var current = world.Get(te, comp);
                if (current is null) continue;

                var patch = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var ch in channels)
                {
                    var sample = new float[ch.Stride];
                    AnimationCodec.SampleChannel(ch, time, sample);
                    var sf = comp.Schema.GetField(ch.Field);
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

    internal static Dictionary<uint, Entity> IndexTargets(World world, Entity root)
    {
        var map = new Dictionary<uint, Entity>();
        void Visit(Entity e)
        {
            var t = world.Get(e, AnimationComponents.AnimationTarget);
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
    public const string AnimationSetId = "icicle.animation";
    public const string BindSystemId = "icicle.animation.bind";
    public const string EnsureLayersSystemId = "icicle.animation.ensureLayers";
    public const string ControllerSystemId = "icicle.animation.controller";
    public const string AdvanceSystemId = "icicle.animation.advance";
    public const string EndInvalidPreviewSystemId = "icicle.animation.endInvalidPreview";
    public const string TwoBoneIkSystemId = "icicle.ik.twoBone";
    public const string FabrikIkSystemId = "icicle.ik.fabrik";

    private static readonly int TargetPlayerOff = AnimationComponents.AnimationTarget.Schema.GetField("player").WordOffset;
    private static readonly uint TargetPlayerMask0 = AnimationComponents.AnimationTarget.Schema.GetField("player").Field.Mask is { } pm ? pm[0] : 0u;
    private static readonly uint TargetPlayerMask1 = AnimationComponents.AnimationTarget.Schema.GetField("player").Field.Mask is { } pm ? pm[1] : 0u;
    private static readonly int TargetIdOff = AnimationComponents.AnimationTarget.Schema.GetField("id").WordOffset;
    private static readonly int ChildOfParentOff = CoreComponents.ChildOf.Schema.GetField("parent").WordOffset;

    private static readonly int PlayerClipOff = AnimationComponents.AnimationPlayer.Schema.GetField("clip").WordOffset;
    private static readonly int PlayerTimeOff = AnimationComponents.AnimationPlayer.Schema.GetField("time").WordOffset;
    private static readonly int PlayerSpeedOff = AnimationComponents.AnimationPlayer.Schema.GetField("speed").WordOffset;
    private static readonly uint[] PlayerSpeedMask = AnimationComponents.AnimationPlayer.Schema.GetField("speed").Field.Mask!;
    private static readonly int PlayerWeightOff = AnimationComponents.AnimationPlayer.Schema.GetField("weight").WordOffset;
    private static readonly int PlayerRateOff = AnimationComponents.AnimationPlayer.Schema.GetField("weightRate").WordOffset;
    private static readonly int PlayerModeOff = AnimationComponents.AnimationPlayer.Schema.GetField("mode").WordOffset;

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
        public readonly uint[] Words;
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
                if (!world.TryLocate(kv.Key, out var arch, out _, out _) ||
                    !arch.Has(AnimationComponents.AnimationTarget) ||
                    !arch.Has(component))
                {
                    scratch.Add(kv.Key);
                }
            }
            for (var i = 0; i < scratch.Count; i++)
                Remove(scratch[i]);
        }
    }

    private sealed class WorldRestPoseCache
    {
        private readonly ConcurrentDictionary<ComponentDefinition, ComponentRestPoseStore> _byComponent = new();
        private readonly List<Entity> _pruneScratch = [];

        public ComponentRestPoseStore GetStore(ComponentDefinition component) =>
            _byComponent.GetOrAdd(component, static _ => new ComponentRestPoseStore());

        public void PruneDead(World world)
        {
            if (_byComponent.IsEmpty) return;
            foreach (var (comp, store) in _byComponent)
            {
                if (store.HasEntries) store.PruneDead(world, comp, _pruneScratch);
            }
        }
    }

    private static readonly ConditionalWeakTable<World, WorldRestPoseCache> RestPoseCaches = new();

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
    private static void WriteAnimatedField(Span<uint> words, int rowBase, SchemaField sf, int start, ReadOnlySpan<float> values)
    {
        var field = sf.Field;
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

    public static SystemDefinition BindSystem { get; } = SystemDefinition.Define(
        BindSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [AnimationSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["targets"] = SystemParam.ParallelQuery([QueryTerm.Write(AnimationComponents.AnimationTarget)]),
            ["players"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationPlayer)]),
            ["parents"] = SystemParam.Query([QueryTerm.Read(CoreComponents.ChildOf)]),
        },
        run: static ctx =>
        {
            var players = ctx.Query("players");
            var parents = ctx.Query("parents");

            ctx.Query("targets").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AnimationComponents.AnimationTarget, out var tCol)) return;
                var tWords = tCol.Words;
                var tStride = tCol.StrideWords;
                var entities = chunk.Entities;
                var pLoc = new RowLocation();
                var lastValidPlayer = Entity.None;

                for (var row = from; row < to; row++)
                {
                    var pAt = row * tStride + TargetPlayerOff;
                    var curPlayer = new Entity((tWords[pAt] ^ TargetPlayerMask0) | ((ulong)(tWords[pAt + 1] ^ TargetPlayerMask1) << 32));
                    if (!curPlayer.IsNone)
                    {
                        if (curPlayer == lastValidPlayer) continue;
                        if (players.Has(curPlayer))
                        {
                            lastValidPlayer = curPlayer;
                            continue;
                        }
                    }

                    var scan = entities[row];
                    while (true)
                    {
                        if (players.Has(scan))
                        {
                            tWords[pAt] = (uint)(scan.Raw & 0xFFFF_FFFFUL) ^ TargetPlayerMask0;
                            tWords[pAt + 1] = (uint)(scan.Raw >> 32) ^ TargetPlayerMask1;
                            lastValidPlayer = scan;
                            break;
                        }
                        if (!parents.Locate(scan, ref pLoc) || pLoc.Chunk is null) break;
                        var pCol = pLoc.Chunk.GetColumn(pLoc.Chunk.Archetype.ChildOfSlot);
                        var cAt = pLoc.Row * pCol.StrideWords + ChildOfParentOff;
                        var next = new Entity(pCol.Words[cAt] | ((ulong)pCol.Words[cAt + 1] << 32));
                        if (next.IsNone) break;
                        scan = next;
                    }
                }
            });
        });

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
        paramsMap: new()
        {
            ["players"] = SystemParam.Query([QueryTerm.Write(AnimationComponents.AnimationPlayer)]),
            ["layers"] = SystemParam.Query([QueryTerm.Write(AnimationComponents.AnimationLayers)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["assets"] = SystemParam.Res(AssetStore.Resource),
            ["finished"] = SystemParam.WriteMessages(AnimationComponents.AnimationFinished),
            ["events"] = SystemParam.WriteMessages(AnimationComponents.AnimationEvent),
        },
        run: static ctx =>
        {
            if (RestPoseCaches.TryGetValue(ctx.InternalWorld, out var restCache))
                restCache.PruneDead(ctx.InternalWorld);

            var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
            var assets = ctx.Resource<AssetStore>("assets");
            var finished = ctx.MessagesWriter("finished");
            var events = ctx.MessagesWriter("events");

            ctx.Query("players").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AnimationComponents.AnimationPlayer, out var col)) return;
                var words = col.Words;
                var floats = col.Floats;
                var stride = col.StrideWords;
                var entities = chunk.Entities;

                for (var row = from; row < to; row++)
                {
                    var baseW = row * stride;
                    var e = entities[row];

                    for (var s = 0; s < AnimationComponents.PlayerSlots; s++)
                    {
                        var clipHandle = words[baseW + PlayerClipOff + s];
                        if (clipHandle == 0u) continue;

                        var rate = floats[baseW + PlayerRateOff + s];
                        if (rate != 0f)
                        {
                            var nextW = floats[baseW + PlayerWeightOff + s] + rate * dt;
                            if (nextW <= 0f && rate <= 0f)
                            {
                                words[baseW + PlayerClipOff + s] = 0u;
                                words[baseW + PlayerTimeOff + s] = 0u;
                                words[baseW + PlayerWeightOff + s] = 0u;
                                words[baseW + PlayerRateOff + s] = 0u;
                                continue;
                            }
                            if (nextW >= 1f && rate > 0f)
                            {
                                words[baseW + PlayerWeightOff + s] = FieldSchema.FloatToCanonicalBits(1f);
                                words[baseW + PlayerRateOff + s] = 0u;
                            }
                            else
                            {
                                words[baseW + PlayerWeightOff + s] = FieldSchema.FloatToCanonicalBits(nextW);
                            }
                        }

                        var clip = assets.GetData<AnimationClip>(clipHandle);
                        if (clip is null) continue;
                        var curWeight = floats[baseW + PlayerWeightOff + s];
                        var curT = floats[baseW + PlayerTimeOff + s];
                        var speed = BitConverter.UInt32BitsToSingle(words[baseW + PlayerSpeedOff + s] ^ PlayerSpeedMask[s]);
                        var isLoop = words[baseW + PlayerModeOff + s] == 0u;
                        var nextT = AdvanceClipSlot(
                            clip,
                            curT,
                            speed,
                            dt,
                            isLoop,
                            emitEvents: curWeight > 0f && float.IsFinite(curWeight),
                            e,
                            clipHandle,
                            slot: (uint)s,
                            layer: 0u,
                            events,
                            out var justFinished);
                        if (justFinished)
                            finished.Write(("player", e), ("slot", (uint)s));

                        if (nextT != curT)
                        {
                            words[baseW + PlayerTimeOff + s] = FieldSchema.FloatToCanonicalBits(nextT);
                        }
                    }
                }
            });

            ctx.Query("layers").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AnimationComponents.AnimationLayers, out var col)) return;
                var words = col.Words;
                var floats = col.Floats;
                var stride = col.StrideWords;
                var entities = chunk.Entities;

                for (var row = from; row < to; row++)
                {
                    var baseW = row * stride;
                    var e = entities[row];

                    for (var l = 0; l < AnimationComponents.MaxOverlayLayers; l++)
                    {
                        var lw = BitConverter.UInt32BitsToSingle(
                            words[baseW + AnimationComponents.AlLayerWeightOff + l] ^ AnimationComponents.AlLayerWeightMask[l]);
                        var slotStart = l * AnimationComponents.OverlaySlotsPerLayer;
                        for (var s = 0; s < AnimationComponents.OverlaySlotsPerLayer; s++)
                        {
                            var idx = slotStart + s;
                            var clipHandle = words[baseW + AnimationComponents.AlClipOff + idx];
                            if (clipHandle == 0u) continue;
                            var clip = assets.GetData<AnimationClip>(clipHandle);
                            if (clip is null) continue;
                            var sw = floats[baseW + AnimationComponents.AlWeightOff + idx];
                            var curT = floats[baseW + AnimationComponents.AlTimeOff + idx];
                            var speed = BitConverter.UInt32BitsToSingle(
                                words[baseW + AnimationComponents.AlSpeedOff + idx] ^ AnimationComponents.AlSpeedMask[idx]);
                            var isLoop = words[baseW + AnimationComponents.AlModeOff + idx] == 0u;
                            var nextT = AdvanceClipSlot(
                                clip,
                                curT,
                                speed,
                                dt,
                                isLoop,
                                emitEvents: lw > 0f && float.IsFinite(lw) && sw > 0f && float.IsFinite(sw),
                                e,
                                clipHandle,
                                slot: (uint)s,
                                layer: (uint)(l + 1),
                                events,
                                out _);
                            if (nextT != curT)
                                words[baseW + AnimationComponents.AlTimeOff + idx] = FieldSchema.FloatToCanonicalBits(nextT);
                        }
                    }
                }
            });
        });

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
                    : stride <= AnimationComponents.MaxMorphWeights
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
                        var refInv = new Vector4(-refVals[0], -refVals[1], -refVals[2], refVals[3]);
                        var delta = TransformMath.MultiplyRotations(refInv, new Vector4(layerVals[0], layerVals[1], layerVals[2], layerVals[3]));
                        if (delta.W < 0f) delta = -delta;
                        deltaQuat[0] = delta.X; deltaQuat[1] = delta.Y; deltaQuat[2] = delta.Z; deltaQuat[3] = delta.W;
                        AnimationCodec.Slerp(idQuat, deltaQuat, lw, quatTmp);
                        var composed = TransformMath.MultiplyRotations(
                            new Vector4(baseVals[0], baseVals[1], baseVals[2], baseVals[3]),
                            new Vector4(quatTmp[0], quatTmp[1], quatTmp[2], quatTmp[3]));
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
                ["targets"] = SystemParam.ParallelQuery([QueryTerm.Read(AnimationComponents.AnimationTarget), QueryTerm.Write(component)]),
                ["players"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationPlayer)]),
                ["layers"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationLayers)]),
                ["controllers"] = SystemParam.Query([QueryTerm.Read(AnimationComponents.AnimationController)]),
                ["assets"] = SystemParam.Res(AssetStore.Resource),
            },
            run: ctx =>
            {
                var players = ctx.Query("players");
                var layersQuery = ctx.Query("layers");
                var controllersQuery = ctx.Query("controllers");
                var assets = ctx.Resource<AssetStore>("assets");
                var compStore = RestPoseCaches.GetOrCreateValue(ctx.InternalWorld).GetStore(component);

                ctx.Query("targets").ForEachChunk((chunk, from, to) =>
                {
                    if (!chunk.TryGetColumn(AnimationComponents.AnimationTarget, out var tCol) ||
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
                    Span<float> sampleMed = stackalloc float[AnimationComponents.MaxMorphWeights];
                    Span<float> tmpBaseSmall = stackalloc float[4];
                    Span<float> tmpLayerSmall = stackalloc float[4];
                    Span<float> tmpRefSmall = stackalloc float[4];

                    Span<float> slotTimes = stackalloc float[AnimationComponents.PlayerSlots];
                    Span<float> slotWeights = stackalloc float[AnimationComponents.PlayerSlots];
                    var baseMaps = t_baseMaps ??= new Dictionary<uint, ResolvedChannel[]>?[AnimationComponents.PlayerSlots];

                    Span<float> layerWeights = stackalloc float[AnimationComponents.MaxOverlayLayers];
                    Span<uint> layerBlendModes = stackalloc uint[AnimationComponents.MaxOverlayLayers];
                    Span<int> layerActiveCounts = stackalloc int[AnimationComponents.MaxOverlayLayers];
                    Span<float> layerSlotTimes = stackalloc float[AnimationComponents.TotalOverlaySlots];
                    Span<float> layerSlotWeights = stackalloc float[AnimationComponents.TotalOverlaySlots];
                    var layerMaps = t_layerMaps ??= new Dictionary<uint, ResolvedChannel[]>?[AnimationComponents.TotalOverlaySlots];

                    var lastPlayer = Entity.None;
                    var activeCount = 0;
                    var hasActiveLayers = false;

                    for (var row = from; row < to; row++)
                    {
                        var tBase = row * tStride;
                        var pAt = tBase + TargetPlayerOff;
                        var playerEntity = new Entity(
                            (tWords[pAt] ^ TargetPlayerMask0) |
                            ((ulong)(tWords[pAt + 1] ^ TargetPlayerMask1) << 32));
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
                            baseMaps[0] = baseMaps[1] = baseMaps[2] = baseMaps[3] = null;

                            if (players.Locate(playerEntity, ref pLoc) &&
                                pLoc.Chunk is not null &&
                                pLoc.Chunk.TryGetColumn(AnimationComponents.AnimationPlayer, out var pCol))
                            {
                                var pBase = pLoc.Row * pCol.StrideWords;
                                var pWords = pCol.Words;
                                var pFloats = pCol.Floats;
                                for (var s = 0; s < AnimationComponents.PlayerSlots; s++)
                                {
                                    var chHandle = pWords[pBase + PlayerClipOff + s];
                                    var w = pFloats[pBase + PlayerWeightOff + s];
                                    if (chHandle == 0u || !(w > 0f) || !float.IsFinite(w)) continue;
                                    var clip = assets.GetData<AnimationClip>(chHandle);
                                    if (clip is null) continue;
                                    baseMaps[activeCount] = clip.GetResolvedChannels(component);
                                    slotTimes[activeCount] = pFloats[pBase + PlayerTimeOff + s];
                                    slotWeights[activeCount] = w;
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
                                    var gh = ctrlCol.Get<AnimationControllerData>(ctrlLoc.Row).Graph;
                                    if (gh != 0u) graph = assets.GetData<AnimationGraph>(gh);
                                }

                                var lBase = lLoc.Row * lCol.StrideWords;
                                var lWords = lCol.Words;
                                var lFloats = lCol.Floats;
                                for (var l = 0; l < AnimationComponents.MaxOverlayLayers; l++)
                                {
                                    var rawLw = BitConverter.UInt32BitsToSingle(
                                        lWords[lBase + AnimationComponents.AlLayerWeightOff + l] ^ AnimationComponents.AlLayerWeightMask[l]);
                                    var lw = float.IsFinite(rawLw) ? Math.Clamp(rawLw, 0f, 1f) : 0f;
                                    layerWeights[l] = lw;
                                    layerBlendModes[l] = lWords[lBase + AnimationComponents.AlBlendModeOff + l];
                                    layerActiveCounts[l] = 0;
                                    if (!(lw > 0f)) continue;

                                    var mask = graph is not null && l < graph.OverlayLayers.Count
                                        ? graph.OverlayLayers[l].Mask
                                        : null;
                                    var slotStart = l * AnimationComponents.OverlaySlotsPerLayer;
                                    var count = 0;
                                    for (var s = 0; s < AnimationComponents.OverlaySlotsPerLayer; s++)
                                    {
                                        var idx = slotStart + s;
                                        var chHandle = lWords[lBase + AnimationComponents.AlClipOff + idx];
                                        var sw = lFloats[lBase + AnimationComponents.AlWeightOff + idx];
                                        if (chHandle == 0u || !(sw > 0f) || !float.IsFinite(sw)) continue;
                                        var clip = assets.GetData<AnimationClip>(chHandle);
                                        if (clip is null) continue;
                                        var map = clip.GetResolvedChannels(component, mask);
                                        if (map.Count == 0) continue;
                                        layerMaps[slotStart + count] = map;
                                        layerSlotTimes[slotStart + count] = lFloats[lBase + AnimationComponents.AlTimeOff + idx];
                                        layerSlotWeights[slotStart + count] = sw;
                                        count++;
                                    }
                                    layerActiveCounts[l] = count;
                                    if (count > 0) hasActiveLayers = true;
                                }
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

                        var targetId = tWords[tBase + TargetIdOff];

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
                                else if (stride <= AnimationComponents.MaxMorphWeights)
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
                            for (var l = 0; l < AnimationComponents.MaxOverlayLayers; l++)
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

    private static JsonObject ApplyPreviewRequest(JsonObject p, InspectionContext ctx)
    {
        if (ctx.App.Mode != AppMode.Edit)
            throw new IcicleError(IcicleErrorCodes.BadState, "Animation preview is available only in Edit Mode.");
        var e = ValueCodec.ResolveEntity(ctx.App.World, p["entity"], "entity");
        var clipRef = p["clip"]!.GetValue<string>();
        var time = JsonSchemaValidator.TryGetDouble(p["time"], out var t) ? (float)t : 0f;
        var handle = ctx.App.Assets.Lookup(clipRef)
            ?? throw IcicleError.InvalidParams("clip", $"Asset \"{clipRef}\" is not loaded");
        var clip = ctx.App.Assets.GetData<AnimationClip>(handle)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, $"Animation Clip \"{clipRef}\" is not ready.");
        var existing = PosePreview.GetLiveFor(ctx.App.World, e);
        var layer = PosePreview.CreateClipLayer(e, clipRef, clip, time);
        PosePreview.Repose(ctx.App.World, e, layer, existing?.Expressions);
        return new JsonObject
        {
            ["entity"] = ValueCodec.EncodeEntityId(e),
            ["clip"] = clipRef,
            ["time"] = (double)time,
            ["duration"] = (double)clip.Duration,
        };
    }

    public static InspectionMethodDefinition PreviewMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.preview",
        "Samples an Animation Clip onto a root Entity's subtree in Edit Mode without modifying authored state.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["clip"] = JsonSchemaValidator.StringSchema(),
                ["time"] = JsonSchemaValidator.NumberSchema(),
            },
            required: ["entity", "clip"]),
        JsonSchemaValidator.OpenObjectSchema(),
        ApplyPreviewRequest);

    public static InspectionMethodDefinition PosePreviewMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.pose_preview",
        "Sets or clears an Edit Mode Animation Clip pose preview.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["entity"] = ValueCodec.EntityRefSchema,
            ["clip"] = JsonSchemaValidator.StringSchema(),
            ["time"] = JsonSchemaValidator.NumberSchema(),
            ["clear"] = JsonSchemaValidator.BoolSchema(),
        }),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            if (ctx.App.Mode != AppMode.Edit)
                throw new IcicleError(IcicleErrorCodes.BadState, "Animation preview is available only in Edit Mode.");
            if ((JsonSchemaValidator.TryGetBool(p["clear"], out var clr) && clr) || !p.ContainsKey("clip") || p["clip"] is null)
            {
                PosePreview.Restore(ctx.App.World);
                return new JsonObject { ["active"] = false };
            }
            var res = ApplyPreviewRequest(p, ctx);
            res["active"] = true;
            return res;
        });

    public static InspectionMethodDefinition ClearPreviewMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.clear_preview",
        "Restores untouched fields written by the active Edit Mode pose preview.",
        InspectionEffect.Write,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.OpenObjectSchema(),
        static (_, ctx) =>
        {
            if (ctx.App.Mode != AppMode.Edit)
                throw new IcicleError(IcicleErrorCodes.BadState, "Animation preview is available only in Edit Mode.");
            PosePreview.Restore(ctx.App.World);
            return new JsonObject { ["cleared"] = true };
        });

    public static InspectionMethodDefinition PreviewStateMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.preview_state",
        "Reads the current Edit Mode pose preview state (subscribable via since).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["since"] = JsonSchemaValidator.IntegerSchema(0),
        }),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var cur = PosePreview.GetCurrent(ctx.App.World);
            var cursor = PosePreview.GetCursor(ctx.App.World);
            var since = JsonSchemaValidator.TryGetInt64(p["since"], out var s) ? s : -1L;
            var changed = since < 0 || cursor > since;
            var events = new JsonArray();
            if (changed && cur?.Pose is { } pose)
            {
                events.Add((JsonNode?)new JsonObject
                {
                    ["entity"] = ValueCodec.EncodeEntityId(cur.Entity),
                    ["clip"] = pose.Clip,
                    ["time"] = (double)pose.Time,
                    ["duration"] = (double)pose.Duration,
                });
            }
            return new JsonObject
            {
                ["active"] = cur?.Pose is not null,
                ["entity"] = cur is not null ? ValueCodec.EncodeEntityId(cur.Entity) : null,
                ["clip"] = cur?.Pose is not null ? JsonValue.Create(cur.Pose.Clip) : null,
                ["time"] = cur?.Pose is not null ? JsonValue.Create((double)cur.Pose.Time) : null,
                ["duration"] = cur?.Pose is not null ? JsonValue.Create((double)cur.Pose.Duration) : null,
                ["changes"] = events,
                ["cursor"] = cursor,
            };
        });

    public static InspectionMethodDefinition ClipChannelsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.clip_channels",
        "Returns resolved channel metadata for a ready icicle.animationClip Asset.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["clip"] = JsonSchemaValidator.StringSchema() },
            required: ["clip"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var clipRef = p["clip"]!.GetValue<string>();
            var handle = ctx.App.Assets.Lookup(clipRef)
                ?? throw IcicleError.InvalidParams("clip", $"Asset \"{clipRef}\" is not loaded");
            var clip = ctx.App.Assets.GetData<AnimationClip>(handle)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, $"Animation Clip \"{clipRef}\" is not ready.");
            var arr = new JsonArray();
            foreach (var ch in clip.Channels)
            {
                var co = new JsonObject
                {
                    ["target"] = ch.Target,
                    ["path"] = ch.Path,
                    ["component"] = ch.Component,
                    ["field"] = ch.Field,
                    ["start"] = ch.Start,
                    ["stride"] = ch.Stride,
                    ["interpolation"] = ch.Interpolation.ToWireName(),
                    ["keys"] = ch.Times.Length,
                };
                if (clip.TargetPaths is not null && clip.TargetPaths.TryGetValue(ch.Target, out var tp))
                    co["targetPath"] = tp;
                arr.Add((JsonNode?)co);
            }
            var result = new JsonObject { ["duration"] = (double)clip.Duration, ["channels"] = arr };
            if (clip.Events.Count > 0)
            {
                var evArr = new JsonArray();
                foreach (var ev in clip.Events)
                {
                    evArr.Add((JsonNode?)new JsonObject
                    {
                        ["time"] = (double)ev.Time,
                        ["name"] = ev.Name,
                        ["payload"] = ev.Payload,
                        ["value"] = (double)ev.Value,
                    });
                }
                result["events"] = evArr;
            }
            return result;
        });

    public static InspectionMethodDefinition ClipKeysMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.clip_keys",
        "Returns sorted unique keyframe times of a ready icicle.animationClip Asset.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["clip"] = JsonSchemaValidator.StringSchema() },
            required: ["clip"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var clipRef = p["clip"]!.GetValue<string>();
            var handle = ctx.App.Assets.Lookup(clipRef)
                ?? throw IcicleError.InvalidParams("clip", $"Asset \"{clipRef}\" is not loaded");
            var clip = ctx.App.Assets.GetData<AnimationClip>(handle)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, $"Animation Clip \"{clipRef}\" is not ready.");
            var set = new SortedSet<float>();
            foreach (var ch in clip.Channels)
            {
                foreach (var t in ch.Times) set.Add(t);
            }
            var arr = new JsonArray();
            foreach (var t in set) arr.Add((JsonNode?)JsonValue.Create((double)t));
            return new JsonObject { ["duration"] = (double)clip.Duration, ["times"] = arr };
        });

    public static PluginDefinition Instance { get; } = new(
        "icicle.animation",
        requires: [TransformPlugin.Instance],
        register:
        [
            AnimationCodec.ClipKind,
            AnimationGraphCodec.GraphKind,
            AnimationComponents.Skeleton,
            AnimationComponents.Joint,
            AnimationComponents.SkinnedMesh,
            AnimationComponents.MorphWeights,
            AnimationComponents.AnimationTarget,
            AnimationComponents.AnimationPlayer,
            AnimationComponents.AnimationController,
            AnimationComponents.AnimationLayers,
            AnimationComponents.TwoBoneIk,
            AnimationComponents.FabrikIk,
            AnimationComponents.AnimationFinished,
            AnimationComponents.AnimationEvent,
            AnimationSet,
            EnsureLayersSystem,
            BindSystem,
            ControllerSystem,
            AdvanceSystem,
            TwoBoneIkSystem,
            FabrikIkSystem,
            EndInvalidPreviewSystem,
            PreviewMethod,
            PosePreviewMethod,
            ClearPreviewMethod,
            PreviewStateMethod,
            ClipChannelsMethod,
            ClipKeysMethod,
            AnimationGraphRuntime.ControllerSetParamMethod,
            AnimationGraphRuntime.ControllerStateMethod,
        ],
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
