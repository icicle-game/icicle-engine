using System.Numerics;
using Icicle.Core;

namespace Icicle.Audio;

public enum AudioBus : byte
{
    Master = 0,
    Music = 1,
    Sfx = 2,
    Voice = 3,
    Ui = 4,
}

public enum AudioPlayState : byte
{
    Stopped = 0,
    Playing = 1,
    Paused = 2,
}

public enum AudioListenerActive : byte
{
    Inactive = 0,
    Active = 1,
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

    public static string ToWireName(this AudioPlayState state) => state switch
    {
        AudioPlayState.Playing => "playing",
        AudioPlayState.Paused => "paused",
        _ => "stopped",
    };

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

[IcicleComponent("icicle.AudioSource", Track = true)]
public partial struct AudioSource
{
    [IcicleField(AssetKind = AudioAssets.AssetKindId)]
    public AssetHandle Clip;

    public AudioBus Bus = AudioBus.Sfx;
    public AudioPlayState State;

    [IcicleField(Min = 0, Unit = "s")]
    public float Time;

    [IcicleField(Min = 0, Slider = [0, 2], Animatable = true)]
    public float Gain = 1f;

    [IcicleField(Min = 0.01, Max = 16, Slider = [0.25, 4], Animatable = true)]
    public float Pitch = 1f;

    public AudioSourceFlags Flags;

    [IcicleField(Min = 0.001, Unit = "m")]
    public float RefDistance = 1f;

    [IcicleField(Min = 0.001, Unit = "m")]
    public float MaxDistance = 50f;

    [IcicleField(Min = 0, Slider = [0, 4])]
    public float Rolloff = 1f;
}

[IcicleComponent("icicle.AudioListener", Requires = [typeof(Transform)])]
public partial struct AudioListener
{
    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Gain = 1f;

    public AudioListenerActive Active = AudioListenerActive.Active;
    public int Priority;
}

[IcicleComponent("icicle.AudioVolume", Requires = [typeof(Volume)])]
public partial struct AudioVolume
{
    [IcicleField(Min = 0, Max = 4)]
    public float Master = 1f;

    [IcicleField(Min = 0, Max = 4)]
    public float Music = 1f;

    [IcicleField(Min = 0, Max = 4)]
    public float Sfx = 1f;

    [IcicleField(Min = 0, Max = 4)]
    public float Voice = 1f;

    [IcicleField(Min = 0, Max = 4)]
    public float Ui = 1f;
}

/// <summary>Audio ECS Component definitions (<c>icicle.AudioSource</c>, <c>icicle.AudioListener</c>, <c>icicle.AudioVolume</c>).</summary>
public static class AudioComponents
{
    public static ComponentDefinition<AudioSource> AudioSource => global::Icicle.Audio.AudioSource.Definition;

    public static ComponentDefinition<AudioListener> AudioListener => global::Icicle.Audio.AudioListener.Definition;

    public static ComponentDefinition<AudioVolume> AudioVolume => global::Icicle.Audio.AudioVolume.Definition;
}

[IcicleResource("icicle.AudioMixer")]
public partial struct AudioMixer
{
    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Master = 1f;

    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Music = 1f;

    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Sfx = 1f;

    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Voice = 1f;

    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Ui = 1f;

    public AudioBusMask Muted;

    public readonly float GainOf(AudioBus bus) => bus switch
    {
        AudioBus.Music => Music,
        AudioBus.Sfx => Sfx,
        AudioBus.Voice => Voice,
        AudioBus.Ui => Ui,
        _ => Master,
    };

    public readonly AudioMixer WithBusGain(AudioBus bus, float gain) => bus switch
    {
        AudioBus.Music => this with { Music = gain },
        AudioBus.Sfx => this with { Sfx = gain },
        AudioBus.Voice => this with { Voice = gain },
        AudioBus.Ui => this with { Ui = gain },
        _ => this with { Master = gain },
    };
}

/// <summary>Audio ECS Resource definitions (<c>icicle.AudioMixer</c>, <c>icicle.AudioRuntime</c>).</summary>
public static class AudioResources
{
    public static ResourceDefinition<AudioMixer> AudioMixer => global::Icicle.Audio.AudioMixer.Definition;

    internal static ConsoleOverrides Console { get; } = new(AudioMixer, static field => $"audio.{field}");

    public static ResourceDefinition<AudioRuntime> AudioRuntime { get; } =
        ResourceDefinition.DefineObject<AudioRuntime>("icicle.AudioRuntime", version: 1, state: false);
}

/// <summary>A non-looping <c>icicle.AudioSource</c> reached the end of its clip.</summary>
[IcicleMessage("icicle.AudioFinished")]
public partial struct AudioFinished
{
    public Entity Entity;

    [IcicleField(AssetKind = AudioAssets.AssetKindId)]
    public AssetHandle Clip;
}

/// <summary>Audio ECS Message definitions (<c>icicle.AudioFinished</c>).</summary>
public static class AudioMessages
{
    public static MessageDefinition<AudioFinished> AudioFinished => global::Icicle.Audio.AudioFinished.Definition;
}

/// <summary>Deterministic mixer bus gain evaluation and spatial inverse-distance math.</summary>
public static class AudioMath
{
    /// <summary>Effective gain for <paramref name="bus"/>, accounting for master and per-bus mute and gain.</summary>
    public static float BusGainOf(in AudioMixer mixer, AudioBus bus)
    {
        if ((mixer.Muted & AudioBusMask.Master) != 0) return 0f;
        if ((mixer.Muted & AudioBuses.MaskOf(bus)) != 0) return 0f;
        return bus == AudioBus.Master ? mixer.Master : mixer.Master * mixer.GainOf(bus);
    }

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
