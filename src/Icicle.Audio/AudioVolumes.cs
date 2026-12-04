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

    public float GainOf(string bus) => bus switch
    {
        AudioBuses.Master => Master,
        AudioBuses.Music => Music,
        AudioBuses.Sfx => Sfx,
        AudioBuses.Voice => Voice,
        AudioBuses.Ui => Ui,
        _ => throw new ArgumentOutOfRangeException(nameof(bus), bus, "Unknown audio bus."),
    };
}

public delegate void AudioVolumeVisitor(
    in AudioVolumeData audioVolume,
    in VolumeData volume,
    ReadOnlySpan<float> matrix,
    Entity entity);

/// <summary>Evaluates smooth listener-relative <c>icicle.AudioVolume</c> multipliers without mutating <c>icicle.AudioMixer</c>.</summary>
public static class AudioVolumes
{
    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    /// <summary>Evaluates blended per-bus runtime multipliers from an arbitrary entry iterator in ascending <c>(priority, entity)</c> order.</summary>
    public static AudioBusMultipliers EvaluateEntries(
        Vector3 listenerPosition,
        Action<AudioVolumeVisitor> forEach)
    {
        ArgumentNullException.ThrowIfNull(forEach);
        var active = new List<(Entity Entity, int Priority, double Weight, AudioVolumeData Audio)>();

        forEach((in av, in vol, mat, e) =>
        {
            if (!vol.IsEnabled) return;
            var weight = VolumeMath.EvaluateVolumeWeight(listenerPosition, mat, vol);
            if (weight > 0.0)
                active.Add((e, vol.Priority, weight, av));
        });

        if (active.Count == 0) return AudioBusMultipliers.Identity;

        active.Sort(static (a, b) =>
        {
            var cmp = a.Priority.CompareTo(b.Priority);
            return cmp != 0 ? cmp : a.Entity.Raw.CompareTo(b.Entity.Raw);
        });

        double master = 1.0, music = 1.0, sfx = 1.0, voice = 1.0, ui = 1.0;
        foreach (var item in active)
        {
            var w = item.Weight;
            master = Lerp(master, Math.Max(0.0, item.Audio.Master), w);
            music = Lerp(music, Math.Max(0.0, item.Audio.Music), w);
            sfx = Lerp(sfx, Math.Max(0.0, item.Audio.Sfx), w);
            voice = Lerp(voice, Math.Max(0.0, item.Audio.Voice), w);
            ui = Lerp(ui, Math.Max(0.0, item.Audio.Ui), w);
        }

        return new AudioBusMultipliers((float)master, (float)music, (float)sfx, (float)voice, (float)ui);
    }

    /// <summary>Evaluates blended per-bus runtime gain multipliers at <paramref name="listenerPosition"/> across <paramref name="world"/>.</summary>
    public static AudioBusMultipliers EvaluateMultipliers(World world, Vector3 listenerPosition)
    {
        ArgumentNullException.ThrowIfNull(world);
        return EvaluateEntries(listenerPosition, visit =>
        {
            foreach (var arch in world.Archetypes)
            {
                if (!arch.Has(AudioComponents.AudioVolume) || !arch.Has(VolumeComponents.Volume))
                    continue;
                foreach (var chunk in arch.Chunks)
                {
                    foreach (var e in chunk.Entities)
                    {
                        var vRec = world.Get(e, VolumeComponents.Volume);
                        var avRec = world.Get(e, AudioComponents.AudioVolume);
                        if (vRec is null || avRec is null) continue;
                        var av = AudioVolumeData.FromRecord(avRec);
                        var vol = VolumeData.FromRecord(vRec);
                        var mat = VolumeMath.MatrixOf(world, e);
                        visit(in av, in vol, mat, e);
                    }
                }
            }
        });
    }
}
