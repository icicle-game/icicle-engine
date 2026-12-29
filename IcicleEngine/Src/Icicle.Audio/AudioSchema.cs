using System.Numerics;
using Icicle.Core;

namespace Icicle.Audio;

/// <summary>Compact mixer bus identifier matching <see cref="AudioBuses.AllNames"/> schema indices.</summary>
public enum AudioBus : byte
{
    Master = 0,
    Music = 1,
    Sfx = 2,
    Voice = 3,
    Ui = 4,
}

/// <summary>Compact playback state matching <c>icicle.AudioSource.state</c> schema enum indices.</summary>
public enum AudioPlayState : byte
{
    Stopped = 0,
    Playing = 1,
    Paused = 2,
}

/// <summary>Compact listener state matching <c>icicle.AudioListener.active</c> schema enum indices.</summary>
public enum AudioListenerActive : byte
{
    Inactive = 0,
    Active = 1,
}

/// <summary>Compact asset event identifier matching <c>icicle.AssetEvent.event</c> schema enum indices.</summary>
public enum AudioAssetEventKind : byte
{
    Loaded = 0,
    Failed = 1,
    Reloaded = 2,
    Released = 3,
}

/// <summary>Built-in mixer bus names and bitmask mapping.</summary>
public static class AudioBuses
{
    public const string Master = "master";
    public const string Music = "music";
    public const string Sfx = "sfx";
    public const string Voice = "voice";
    public const string Ui = "ui";

    internal static readonly string[] AllNames = [Master, Music, Sfx, Voice, Ui];

    public static IReadOnlyList<string> All => AllNames;

    public static AudioBusMask MaskOf(AudioBus bus) => bus switch
    {
        AudioBus.Master => AudioBusMask.Master,
        AudioBus.Music => AudioBusMask.Music,
        AudioBus.Sfx => AudioBusMask.Sfx,
        AudioBus.Voice => AudioBusMask.Voice,
        AudioBus.Ui => AudioBusMask.Ui,
        _ => AudioBusMask.Master,
    };

    public static AudioBus Parse(string bus) => bus switch
    {
        Master => AudioBus.Master,
        Music => AudioBus.Music,
        Sfx => AudioBus.Sfx,
        Voice => AudioBus.Voice,
        Ui => AudioBus.Ui,
        _ => throw new ArgumentOutOfRangeException(nameof(bus), bus, "Unknown audio bus."),
    };

    public static string ToWireName(this AudioBus bus) =>
        (uint)bus < (uint)AllNames.Length ? AllNames[(int)bus] : Master;

    public static AudioBusMask MaskOf(string bus) => MaskOf(Parse(bus));

    public static bool IsValid(string bus) =>
        bus is Master or Music or Sfx or Voice or Ui;
}

[Flags]
public enum AudioSourceFlags : uint
{
    None = 0,
    Loop = 1,
    Spatial = 2,
    Autoplay = 4,
    Muted = 8,
}

[Flags]
public enum AudioBusMask : uint
{
    None = 0,
    Master = 1,
    Music = 2,
    Sfx = 4,
    Voice = 8,
    Ui = 16,
}

/// <summary>Typed snapshot of an <c>icicle.AudioSource</c> component.</summary>
public readonly record struct AudioSourceData(
    uint Clip,
    string Bus,
    string State,
    float Time,
    float Gain,
    float Pitch,
    uint Flags,
    float RefDistance,
    float MaxDistance,
    float Rolloff)
{
    public static AudioSourceData FromRecord(IReadOnlyDictionary<string, object?> rec) => new(
        (uint)rec["clip"]!,
        (string)rec["bus"]!,
        (string)rec["state"]!,
        (float)rec["time"]!,
        (float)rec["gain"]!,
        (float)rec["pitch"]!,
        (uint)rec["flags"]!,
        (float)rec["refDistance"]!,
        (float)rec["maxDistance"]!,
        (float)rec["rolloff"]!);

    public Dictionary<string, object?> ToRecord() => new(10, StringComparer.Ordinal)
    {
        ["clip"] = Clip,
        ["bus"] = Bus,
        ["state"] = State,
        ["time"] = Time,
        ["gain"] = Gain,
        ["pitch"] = Pitch,
        ["flags"] = Flags,
        ["refDistance"] = RefDistance,
        ["maxDistance"] = MaxDistance,
        ["rolloff"] = Rolloff,
    };
}

/// <summary>Typed snapshot of an <c>icicle.AudioListener</c> component.</summary>
public readonly record struct AudioListenerData(
    float Gain,
    string Active,
    int Priority)
{
    public static AudioListenerData FromRecord(IReadOnlyDictionary<string, object?> rec) => new(
        (float)rec["gain"]!,
        (string)rec["active"]!,
        (int)rec["priority"]!);
}

/// <summary>Typed snapshot of the <c>icicle.AudioMixer</c> state resource.</summary>
public readonly record struct AudioMixerData(
    float Master,
    float Music,
    float Sfx,
    float Voice,
    float Ui,
    uint Muted)
{
    public static AudioMixerData Default => new(1f, 1f, 1f, 1f, 1f, 0u);

    public float GainOf(AudioBus bus) => bus switch
    {
        AudioBus.Master => Master,
        AudioBus.Music => Music,
        AudioBus.Sfx => Sfx,
        AudioBus.Voice => Voice,
        AudioBus.Ui => Ui,
        _ => Master,
    };

    public float GainOf(string bus) => GainOf(AudioBuses.Parse(bus));

    public AudioMixerData WithBusGain(string bus, float gain) => bus switch
    {
        AudioBuses.Master => this with { Master = gain },
        AudioBuses.Music => this with { Music = gain },
        AudioBuses.Sfx => this with { Sfx = gain },
        AudioBuses.Voice => this with { Voice = gain },
        AudioBuses.Ui => this with { Ui = gain },
        _ => throw new ArgumentOutOfRangeException(nameof(bus), bus, "Unknown audio bus."),
    };

    public static AudioMixerData FromRecord(IReadOnlyDictionary<string, object?> rec) => new(
        (float)rec["master"]!,
        (float)rec["music"]!,
        (float)rec["sfx"]!,
        (float)rec["voice"]!,
        (float)rec["ui"]!,
        (uint)rec["muted"]!);

    public Dictionary<string, object?> ToRecord() => new(6, StringComparer.Ordinal)
    {
        ["master"] = Master,
        ["music"] = Music,
        ["sfx"] = Sfx,
        ["voice"] = Voice,
        ["ui"] = Ui,
        ["muted"] = Muted,
    };
}

/// <summary>Message payload emitted when a non-looping <c>icicle.AudioSource</c> finishes playback.</summary>
public readonly record struct AudioFinishedEvent(Entity Entity, uint Clip);

/// <summary>Audio ECS Component definitions (<c>icicle.AudioSource</c>, <c>icicle.AudioListener</c>, <c>icicle.AudioVolume</c>).</summary>
public static class AudioComponents
{
    public static ComponentDefinition AudioSource { get; } = ComponentDefinition.Define(
        "icicle.AudioSource",
        ComponentSchema.Create(
            ("clip", FieldSchema.AssetRef(AudioAssets.AssetKindId)),
            ("bus", FieldSchema.EnumOf(AudioBuses.AllNames).Default(AudioBuses.Sfx)),
            ("state", FieldSchema.EnumOf("stopped", "playing", "paused")),
            ("time", FieldSchema.F32.Bounds(min: 0).Unit("s")),
            ("gain", FieldSchema.F32.Default(1f).Bounds(min: 0).Slider(0, 2).Animatable()),
            ("pitch", FieldSchema.F32.Default(1f).Bounds(min: 0.01, max: 16).Slider(0.25, 4).Animatable()),
            ("flags", FieldSchema.U32),
            ("refDistance", FieldSchema.F32.Default(1f).Bounds(min: 0.001).Unit("m")),
            ("maxDistance", FieldSchema.F32.Default(50f).Bounds(min: 0.001).Unit("m")),
            ("rolloff", FieldSchema.F32.Default(1f).Bounds(min: 0).Slider(0, 4))),
        version: 1,
        track: true);

    public static ComponentDefinition AudioListener { get; } = ComponentDefinition.Define(
        "icicle.AudioListener",
        ComponentSchema.Create(
            ("gain", FieldSchema.F32.Default(1f).Bounds(min: 0).Slider(0, 2)),
            ("active", FieldSchema.EnumOf("inactive", "active").Default("active")),
            ("priority", FieldSchema.I32)),
        version: 1,
        requires: [CoreComponents.Transform]);

    public static ComponentDefinition AudioVolume { get; } = ComponentDefinition.Define(
        "icicle.AudioVolume",
        ComponentSchema.Create(
            ("master", FieldSchema.F32.Default(1f).Bounds(min: 0, max: 4)),
            ("music", FieldSchema.F32.Default(1f).Bounds(min: 0, max: 4)),
            ("sfx", FieldSchema.F32.Default(1f).Bounds(min: 0, max: 4)),
            ("voice", FieldSchema.F32.Default(1f).Bounds(min: 0, max: 4)),
            ("ui", FieldSchema.F32.Default(1f).Bounds(min: 0, max: 4))),
        version: 1,
        requires: [VolumeComponents.Volume]);
}

/// <summary>Audio ECS Resource definitions (<c>icicle.AudioMixer</c>, <c>icicle.AudioRuntime</c>).</summary>
public static class AudioResources
{
    public static ResourceDefinition AudioMixer { get; } = ResourceDefinition.Define(
        "icicle.AudioMixer",
        ComponentSchema.Create(
            ("master", FieldSchema.F32.Default(1f).Bounds(min: 0).Slider(0, 2)),
            ("music", FieldSchema.F32.Default(1f).Bounds(min: 0).Slider(0, 2)),
            ("sfx", FieldSchema.F32.Default(1f).Bounds(min: 0).Slider(0, 2)),
            ("voice", FieldSchema.F32.Default(1f).Bounds(min: 0).Slider(0, 2)),
            ("ui", FieldSchema.F32.Default(1f).Bounds(min: 0).Slider(0, 2)),
            ("muted", FieldSchema.U32)),
        version: 1,
        state: true);

    internal static ConsoleOverrides Console { get; } = new(AudioMixer, static field => $"audio.{field}");

    public static ResourceDefinition AudioRuntime { get; } =
        ResourceDefinition.DefineObject<AudioRuntime>("icicle.AudioRuntime", version: 1, state: false);
}

/// <summary>Audio ECS Message definitions (<c>icicle.AudioFinished</c>).</summary>
public static class AudioMessages
{
    public static MessageDefinition AudioFinished { get; } = MessageDefinition.Define(
        "icicle.AudioFinished",
        ComponentSchema.Create(
            ("entity", FieldSchema.EntityRef),
            ("clip", FieldSchema.AssetRef(AudioAssets.AssetKindId))));
}

/// <summary>Deterministic mixer bus gain evaluation and spatial inverse-distance math.</summary>
public static class AudioMath
{
    /// <summary>Effective gain for <paramref name="bus"/>, accounting for master and per-bus mute and gain.</summary>
    public static float BusGainOf(in AudioMixerData mixer, AudioBus bus)
    {
        if ((mixer.Muted & (uint)AudioBusMask.Master) != 0u) return 0f;
        if ((mixer.Muted & (uint)AudioBuses.MaskOf(bus)) != 0u) return 0f;
        return bus == AudioBus.Master ? mixer.Master : mixer.Master * mixer.GainOf(bus);
    }

    /// <summary>Effective gain for <paramref name="bus"/>, accounting for master and per-bus mute and gain.</summary>
    public static float BusGainOf(in AudioMixerData mixer, string bus) =>
        BusGainOf(in mixer, AudioBuses.Parse(bus));

    /// <summary>
    /// Clamped inverse-distance attenuation matching Web Audio <c>inverse</c> and miniaudio inverse models.
    /// Backends apply this themselves; do not pre-multiply into <see cref="AudioVoiceParams.Gain"/>.
    /// </summary>
    public static float ComputeInverseAttenuation(
        float distance,
        float refDistance = 1f,
        float maxDistance = 50f,
        float rolloff = 1f)
    {
        var refDist = MathF.Max(0.001f, refDistance);
        var maxDist = MathF.Max(refDist, maxDistance);
        var r = MathF.Max(0f, rolloff);
        var d = Math.Clamp(distance, refDist, maxDist);
        return refDist / (refDist + r * (d - refDist));
    }

    public static float ComputeInverseAttenuation(
        Vector3 listenerPosition,
        Vector3 sourcePosition,
        float refDistance = 1f,
        float maxDistance = 50f,
        float rolloff = 1f) =>
        ComputeInverseAttenuation(Vector3.Distance(listenerPosition, sourcePosition), refDistance, maxDistance, rolloff);

    internal static (float X, float Y, float Z) Normalize3(
        float x,
        float y,
        float z,
        (float X, float Y, float Z) fallback)
    {
        var len = Math.Sqrt((double)x * x + (double)y * y + (double)z * z);
        return len > 1e-6
            ? ((float)(x / len), (float)(y / len), (float)(z / len))
            : fallback;
    }
}
