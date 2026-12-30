using System.Numerics;
using Icicle.Core;

namespace Icicle.Audio;

/// <summary>The group a sound belongs to; <see cref="AudioMixer"/> sets how loud each group is.</summary>
public enum AudioBus : byte
{
    /// <summary>The bus all others pass through: a source on it takes the Master gain alone.</summary>
    Master = 0,
    Music = 1,
    Sfx = 2,
    Voice = 3,
    Ui = 4,
}

/// <summary>What an <see cref="AudioSource"/> does now.</summary>
public enum AudioPlayState : byte
{
    /// <summary>Silent, and Time goes back to 0: the clip starts over the next time it plays.</summary>
    Stopped = 0,
    /// <summary>Heard, and Time advances.</summary>
    Playing = 1,
    /// <summary>Silent, and Time stays where it is: the clip goes on from there.</summary>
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

/// <summary>How an <see cref="AudioSource"/> plays; several can be combined.</summary>
[Flags]
public enum AudioSourceFlags : uint
{
    None = 0,
    /// <summary>Starts over at the end of the clip, so it never sends AudioFinished.</summary>
    Loop = 1,
    /// <summary>Heard from the position of its Entity: panned, and quieter with distance. Without it the source sounds the same everywhere.</summary>
    Spatial = 2,
    /// <summary>Starts to play when the Component is added, if State is Stopped and Clip is set.</summary>
    Autoplay = 4,
    /// <summary>Silent, but Time advances and the clip ends as usual.</summary>
    Muted = 8,
}

[Flags]
public enum AudioBusMask : uint
{
    None = 0,
    /// <summary>Silences every bus.</summary>
    Master = 1,
    Music = 2,
    Sfx = 4,
    Voice = 8,
    Ui = 16,
}

/// <summary>Plays one audio clip, either the same everywhere or from the position of its Entity.</summary>
[IcicleComponent("icicle.AudioSource", Track = true)]
public partial struct AudioSource
{
    /// <summary>The audio clip to play. Without one nothing plays.</summary>
    [IcicleField(AssetKind = AudioAssets.AssetKindId)]
    public AssetHandle Clip;

    /// <summary>The bus whose gain in <see cref="AudioMixer"/> and <see cref="AudioVolume"/> applies to this source.</summary>
    public AudioBus Bus = AudioBus.Sfx;
    /// <summary>Set Playing to start the sound, and Paused or Stopped to silence it. The engine sets Stopped at the end of a clip that does not loop.</summary>
    public AudioPlayState State;

    /// <summary>Position in the clip. The engine advances it while the source plays and sets it to 0 when it stops; write it while the source plays to move the sound there.</summary>
    [IcicleField(Min = 0, Unit = "s")]
    public float Time;

    /// <summary>Loudness factor, multiplied by the gain of the bus: 0 is silent, 1 leaves the clip as it is.</summary>
    [IcicleField(Min = 0, Slider = [0, 2], Animatable = true)]
    public float Gain = 1f;

    /// <summary>Playback rate: 2 plays twice as fast and an octave higher, 0.5 half as fast and an octave lower.</summary>
    [IcicleField(Min = 0.01, Max = 16, Slider = [0.25, 4], Animatable = true)]
    public float Pitch = 1f;

    /// <summary>Options: Loop, Spatial, Autoplay and Muted.</summary>
    public AudioSourceFlags Flags;

    /// <summary>Up to this distance from the listener a Spatial source is at full gain; beyond it, the source fades by Rolloff.</summary>
    [IcicleField(Min = 0.001, Unit = "m")]
    public float RefDistance = 1f;

    /// <summary>Beyond this distance from the listener a Spatial source gets no quieter. It does not fall silent there.</summary>
    [IcicleField(Min = 0.001, Unit = "m")]
    public float MaxDistance = 50f;

    /// <summary>How fast a Spatial source fades beyond RefDistance: its gain is RefDistance / (RefDistance + Rolloff * (distance - RefDistance)). 0 keeps full gain at any distance.</summary>
    [IcicleField(Min = 0, Slider = [0, 4])]
    public float Rolloff = 1f;
}

/// <summary>The ears of the game: Spatial sources are heard from its position, facing its -Z axis. One listener is used at a time; without any, the ears are at the world origin.</summary>
[IcicleComponent("icicle.AudioListener", Requires = [typeof(Transform)])]
public partial struct AudioListener
{
    /// <summary>Loudness factor of everything heard, Spatial or not, while this listener is the one in use.</summary>
    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Gain = 1f;

    /// <summary>An Inactive listener is never used.</summary>
    public AudioListenerActive Active = AudioListenerActive.Active;
    /// <summary>The Active listener with the highest Priority is used; on a tie, the one with the lowest Entity id.</summary>
    public int Priority;
}

/// <summary>Changes the gain of the buses while the listener is in the <see cref="Volume"/> of its Entity, by the weight of that Volume. Where Volumes overlap, the one with the higher Priority goes over the others.</summary>
[IcicleComponent("icicle.AudioVolume", Requires = [typeof(Volume)])]
public partial struct AudioVolume
{
    /// <summary>Factor on the Master gain of <see cref="AudioMixer"/>, and so on every bus: 0 silences, 1 changes nothing.</summary>
    [IcicleField(Min = 0, Max = 4)]
    public float Master = 1f;

    /// <summary>Factor on the Music gain: 0 silences, 1 changes nothing.</summary>
    [IcicleField(Min = 0, Max = 4)]
    public float Music = 1f;

    /// <summary>Factor on the Sfx gain: 0 silences, 1 changes nothing.</summary>
    [IcicleField(Min = 0, Max = 4)]
    public float Sfx = 1f;

    /// <summary>Factor on the Voice gain: 0 silences, 1 changes nothing.</summary>
    [IcicleField(Min = 0, Max = 4)]
    public float Voice = 1f;

    /// <summary>Factor on the Ui gain: 0 silences, 1 changes nothing.</summary>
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

/// <summary>How loud each audio bus is, for the whole game.</summary>
[IcicleResource("icicle.AudioMixer")]
public partial struct AudioMixer
{
    /// <summary>Gain of all sound, multiplied into every other bus: 0 is silent, 1 changes nothing.</summary>
    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Master = 1f;

    /// <summary>Gain of the sources on the Music bus, multiplied by Master.</summary>
    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Music = 1f;

    /// <summary>Gain of the sources on the Sfx bus, multiplied by Master.</summary>
    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Sfx = 1f;

    /// <summary>Gain of the sources on the Voice bus, multiplied by Master.</summary>
    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Voice = 1f;

    /// <summary>Gain of the sources on the Ui bus, multiplied by Master.</summary>
    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Ui = 1f;

    /// <summary>The buses that are silent whatever their gain; Master silences all of them.</summary>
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
    /// <summary>The Entity whose AudioSource ended.</summary>
    public Entity Entity;

    /// <summary>The audio clip that ended.</summary>
    [IcicleField(AssetKind = AudioAssets.AssetKindId)]
    public AssetHandle Clip;
}

/// <summary>
/// Send it to play a sound once: a click, a coin, a hit. It is heard at the same loudness everywhere, and nothing is left to stop.
/// An Entity with an <see cref="AudioSource"/> plays one from a place, in a loop, or until it is told to stop.
/// </summary>
[IcicleMessage("icicle.PlaySound")]
public partial struct PlaySound
{
    /// <summary>The sound.</summary>
    [IcicleField(AssetKind = AudioAssets.AssetKindId, Required = true)]
    public AssetHandle Clip;

    /// <summary>The bus of the mixer it goes through.</summary>
    public AudioBus Bus = AudioBus.Sfx;

    /// <summary>How loud: 1 is as recorded.</summary>
    [IcicleField(Min = 0)]
    public float Gain = 1f;

    /// <summary>How fast and how high: 2 is an octave up.</summary>
    [IcicleField(Min = 0.01, Max = 16)]
    public float Pitch = 1f;

    public PlaySound(AssetHandle clip) => Clip = clip;
}

/// <summary>Audio ECS Message definitions.</summary>
public static class AudioMessages
{
    public static MessageDefinition<PlaySound> PlaySound => global::Icicle.Audio.PlaySound.Definition;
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
