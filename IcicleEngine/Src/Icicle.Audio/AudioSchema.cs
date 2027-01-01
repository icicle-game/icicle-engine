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
[IcicleComponent("icicle.AudioSource", Icon = "audio", IconRank = 50, Track = true)]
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

    /// <summary><see cref="AudioSourceFlags.Loop"/> starts over at the end, <see cref="AudioSourceFlags.Spatial"/> is heard from the position of the Entity, <see cref="AudioSourceFlags.Autoplay"/> starts by itself, and <see cref="AudioSourceFlags.Muted"/> goes on in silence.</summary>
    public AudioSourceFlags Flags;

    /// <summary>Up to this distance from the listener a Spatial source is at full gain; beyond it, the source fades by Rolloff.</summary>
    [IcicleField(Min = 0.001, Unit = "m")]
    public float RefDistance = 1f;

    /// <summary>From this distance on a Spatial source is silent.</summary>
    [IcicleField(Min = 0.001, Unit = "m")]
    public float MaxDistance = 50f;

    /// <summary>How fast a Spatial source fades beyond RefDistance: at 1 it is about half as loud at twice the distance, and 0 keeps full gain up to MaxDistance.</summary>
    [IcicleField(Min = 0, Slider = [0, 4])]
    public float Rolloff = 1f;

    /// <summary>How far movement bends the pitch of a Spatial source, higher as it comes closer and lower as it goes away: 1 as in air, 0 not at all.</summary>
    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Doppler;
}

/// <summary>The ears of the game: Spatial sources are heard from its position, facing its -Z axis. One listener is used at a time; without any, the ears are at the Camera of the window.</summary>
[IcicleComponent("icicle.AudioListener", Icon = "audio", IconRank = 50, Requires = [typeof(Transform)])]
public partial struct AudioListener
{
    /// <summary>Loudness factor of everything heard, Spatial or not, while this listener is the one in use.</summary>
    [IcicleField(Min = 0, Slider = [0, 2])]
    public float Gain = 1f;

    /// <summary>An Inactive listener is never used.</summary>
    public AudioListenerActive Active = AudioListenerActive.Active;
    /// <summary>The Active listener with the highest Priority is used; on a tie, the one with the lowest Entity id.</summary>
    public int Priority;
    /// <summary>In a game for several, the number of the player who hears with it, from 1; 0 is for all.</summary>
    public uint Player;
}

/// <summary>Gives the <see cref="Volume"/> of its Entity a sound of its own while the ears are in it: an echo, walls that keep other sounds out, and other gains of the buses. Where Volumes overlap, the one with the higher Priority goes over the others.</summary>
[IcicleComponent("icicle.AudioVolume", Icon = "audio", IconRank = 50, Requires = [typeof(Volume)])]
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

    /// <summary>Loudness of the echo of Spatial sounds: at 1 it is as loud as the source from its RefDistance, and 0 is none.</summary>
    [IcicleField(Min = 0, Slider = [0, 1])]
    public float Echo;

    /// <summary>Time in which the echo loses 60 dB, which is until nobody hears it any more. 0 takes it from the size of the Volume.</summary>
    [IcicleField(Min = 0, Max = 10, Unit = "s")]
    public float EchoTime;

    /// <summary>How long high tones ring compared with low ones: little in a room with carpets, 1 for as long.</summary>
    [IcicleField(Min = 0, Max = 1, Slider = [0, 1])]
    public float EchoBrightness = 0.5f;

    /// <summary>How much of a Spatial sound the surface of the Volume keeps out, and in: 0 nothing, 1 as much as a closed wall.</summary>
    [IcicleField(Min = 0, Max = 1, Slider = [0, 1])]
    public float Walls;

    internal readonly bool HasFiniteRoom => float.IsFinite(Echo) && float.IsFinite(EchoTime) && float.IsFinite(EchoBrightness) && float.IsFinite(Walls);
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

    /// <summary>Whether the player wears headphones: Spatial sounds then come from ahead, behind, above and below as well, as the shape of a head tells. On loudspeakers that sounds wrong.</summary>
    public bool Headphones;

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
/// Send it to play a sound once: a click, a coin, a hit. With a Position it is heard from there, and without one it is as loud
/// everywhere. Nothing is left to stop. An Entity with an <see cref="AudioSource"/> plays a sound that moves with it, in a loop, or
/// until it is told to stop.
/// </summary>
[IcicleMessage("icicle.PlaySound", Local = true)]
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

    /// <summary>Whether it is heard from Position: panned, and quieter with distance.</summary>
    public bool Spatial;

    /// <summary>Where a Spatial sound is. It stays there.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 Position;

    /// <summary>Up to this distance from the ears a Spatial sound is at full loudness.</summary>
    [IcicleField(Min = 0.001, Unit = "m")]
    public float RefDistance = 1f;

    /// <summary>From this distance on a Spatial sound is silent.</summary>
    [IcicleField(Min = 0.001, Unit = "m")]
    public float MaxDistance = 50f;

    /// <summary>The same loudness everywhere.</summary>
    public PlaySound(AssetHandle clip) => Clip = clip;

    /// <summary>Heard from <paramref name="position"/>, where it stays.</summary>
    public PlaySound(AssetHandle clip, Vector3 position) => (Clip, Spatial, Position) = (clip, true, position);
}

/// <summary>Audio ECS Message definitions.</summary>
public static class AudioMessages
{
    public static MessageDefinition<PlaySound> PlaySound => global::Icicle.Audio.PlaySound.Definition;
    public static MessageDefinition<AudioFinished> AudioFinished => global::Icicle.Audio.AudioFinished.Definition;
}

/// <summary>Deterministic mixer bus gain evaluation.</summary>
public static class AudioMath
{
    /// <summary>Effective gain for <paramref name="bus"/>, accounting for master and per-bus mute and gain.</summary>
    public static float BusGainOf(in AudioMixer mixer, AudioBus bus)
    {
        if ((mixer.Muted & AudioBusMask.Master) != 0) return 0f;
        if ((mixer.Muted & AudioBuses.MaskOf(bus)) != 0) return 0f;
        return bus == AudioBus.Master ? mixer.Master : mixer.Master * mixer.GainOf(bus);
    }
}
