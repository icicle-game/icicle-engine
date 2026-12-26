using System.Numerics;
using Icicle.Core;

namespace Icicle.Audio;

/// <summary>Per-bus runtime gain multipliers applied non-destructively when the active listener overlaps.</summary>
public readonly record struct AudioVolumeData(
    float Master,
    float Music,
    float Sfx,
    float Voice,
    float Ui)
{
    public static AudioVolumeData FromRecord(IReadOnlyDictionary<string, object?> rec) => new(
        (float)rec["master"]!,
        (float)rec["music"]!,
        (float)rec["sfx"]!,
        (float)rec["voice"]!,
        (float)rec["ui"]!);
}

/// <summary>Blended non-destructive per-bus gain multipliers produced for one Step.</summary>
public readonly record struct AudioBusMultipliers(
    float Master,
    float Music,
    float Sfx,
    float Voice,
    float Ui)
{
    public static AudioBusMultipliers Identity => new(1f, 1f, 1f, 1f, 1f);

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
}

/// <summary>Evaluates smooth listener-relative <c>icicle.AudioVolume</c> multipliers without mutating <c>icicle.AudioMixer</c>.</summary>
public static class AudioVolumes
{
    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private static readonly QuerySpec Volumes = new([QueryTerm.Read(AudioComponents.AudioVolume), QueryTerm.Read(VolumeComponents.Volume)]);

    /// <summary>Evaluates blended per-bus runtime gain multipliers at <paramref name="listenerPosition"/> across <paramref name="world"/>, as it is now.</summary>
    public static AudioBusMultipliers EvaluateMultipliers(World world, Vector3 listenerPosition)
    {
        ArgumentNullException.ThrowIfNull(world);
        return EvaluateMultipliers(world.Query(Volumes), listenerPosition, now: true);
    }

    internal static AudioBusMultipliers EvaluateMultipliers(Query volumes, Vector3 listenerPosition, bool now = false)
    {
        var (master, music, sfx, voice, ui) = VolumeMath.Blend(
            VolumeMath.Collect<AudioVolumeData>(volumes, Read, now),
            listenerPosition,
            (Master: 1.0, Music: 1.0, Sfx: 1.0, Voice: 1.0, Ui: 1.0),
            static (gains, audio, weight) => (
                Lerp(gains.Master, Math.Max(0.0, audio.Master), weight),
                Lerp(gains.Music, Math.Max(0.0, audio.Music), weight),
                Lerp(gains.Sfx, Math.Max(0.0, audio.Sfx), weight),
                Lerp(gains.Voice, Math.Max(0.0, audio.Voice), weight),
                Lerp(gains.Ui, Math.Max(0.0, audio.Ui), weight)));
        return new AudioBusMultipliers((float)master, (float)music, (float)sfx, (float)voice, (float)ui);
    }

    private static bool Read(Chunk chunk, int row, out AudioVolumeData audio)
    {
        chunk.TryGetColumn(AudioComponents.AudioVolume, out var column);
        audio = AudioVolumeData.FromRecord(AudioComponents.AudioVolume.Schema.ReadRecord(column.Words, row * column.StrideWords));
        return true;
    }
}
