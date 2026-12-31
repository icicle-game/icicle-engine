using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;

namespace Icicle.Audio;

// Sound for the Editor. In Edit Mode no Step moves the sounds on, so they go by a clock of their own, and what they do stays
// out of the World.
public sealed partial class AudioRuntime
{
    private static readonly QuerySpec Sources = new([QueryTerm.Read(AudioComponents.AudioSource)]);

    private readonly HashSet<ulong> _listenedTo = [];
    /// <summary>When the Editor last said where its ears are; null while it does not listen.</summary>
    private long? _listenedAt;
    /// <summary>The Assets of the clips that are played by hand, from the first one on.</summary>
    private AssetStore? _previewed;
    private long _previewedAt;

    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    private float SecondsSince(long then, out long now)
    {
        now = Clock.GetTimestamp();
        return (float)Clock.GetElapsedTime(then, now).TotalSeconds;
    }

    /// <summary>
    /// Lets the World be heard from here: every source that plays, or would start by itself, from its beginning. The ears of the
    /// Editor count instead of those of the game. Null ends it.
    /// </summary>
    internal void Listen(World world, AssetStore store, in AudioMixer mixer, AudioEars? from)
    {
        if (from is not { } ears)
        {
            if (_listenedAt is null) return;
            _listenedAt = null;
            foreach (var voice in _entityVoices.Values) Silence(voice);
            _entityVoices.Clear();
            // The next World that plays puts its own rooms there.
            Array.Clear(_rooms);
            _output = default;
            _volumesAroundEars = null;
            return;
        }

        var dt = SecondsSince(_listenedAt ?? Clock.GetTimestamp(), out var now);
        _listenedAt = now;
        var buses = HearFrom(new ListenerCandidate(Entity.None, 0, 1f, ears), AudioVolumes.Collect(world), in mixer, out _);
        _listenedTo.Clear();
        world.Query(Sources).ForEach((entity, row) =>
        {
            var source = row.Get(AudioComponents.AudioSource);
            var starts = source.State == AudioPlayState.Playing || (source.State == AudioPlayState.Stopped && (source.Flags & AudioSourceFlags.Autoplay) != 0);
            if (!starts || store.GetData<AudioClip>(source.Clip) is not { } clip) return;
            var matrix = TransformMath.CurrentGlobalMatrix(world, entity);
            var position = new Vector3(matrix[3], matrix[7], matrix[11]);
            if (NotFiniteIn(in source, position) is not null) return;

            _listenedTo.Add(entity.Raw);
            var voice = EnsureEntityVoice(entity);
            var passed = dt;
            if (voice.Clip != source.Clip)
            {
                Silence(voice);
                (voice.Clip, voice.Time, passed) = (source.Clip, 0f, 0f);
            }
            var time = voice.Time + (double)passed * MathF.Max(0.01f, source.Pitch);
            if (clip.Duration > 0.0)
            {
                if ((source.Flags & AudioSourceFlags.Loop) != 0)
                {
                    time %= clip.Duration;
                }
                else if (time >= clip.Duration)
                {
                    Silence(voice);
                    voice.Time = (float)clip.Duration;
                    return;
                }
            }
            SoundSource(voice, entity, source with { Time = voice.Time }, position, clip, GenerationOf(store, source.Clip), passed, time, in buses);
            voice.Time = (float)time;
        });
        foreach (var (entity, voice) in _entityVoices)
        {
            if (!_listenedTo.Contains(entity)) Silence(voice);
        }
        TellChanges();
    }

    /// <summary>Plays a clip by hand, as it was recorded, once it is loaded.</summary>
    internal TransientPlayResult Preview(in TransientPlayOptions options)
    {
        StepPreviews();
        _previewed = options.Store;
        _previewedAt = Clock.GetTimestamp();
        var voice = NewTransient(in options);
        _transientVoices[voice.Id] = voice;
        StepPreviews();
        return new TransientPlayResult(voice.Id, voice.ClipRef);
    }

    /// <summary>Goes on with what <see cref="Preview"/> plays: starts the clips that have loaded, and forgets those that have ended.</summary>
    internal void StepPreviews()
    {
        if (_previewed is not { } store) return;
        var dt = SecondsSince(_previewedAt, out _previewedAt);
        foreach (var voice in _transientVoices.Values.ToArray())
        {
            var clip = store.GetData<AudioClip>(voice.Clip);
            var ended = clip is null && UnplayableClip(store, voice.Clip) is not null;
            if (clip is not null && !voice.OnBackend)
            {
                try
                {
                    UploadClip(voice.Clip, clip, GenerationOf(store, voice.Clip));
                    Sound(voice, voice.Time, Flat(voice.Gain, voice.Pitch, voice.Loop));
                }
                catch
                {
                    // Whoever asked for it is told once; tried again, it would fail for ever and keep others from being played.
                    _transientVoices.Remove(voice.Id);
                    throw;
                }
            }
            else if (clip is not null)
            {
                var time = voice.Time + (double)dt * voice.Pitch;
                ended = !voice.Loop && time >= clip.Duration;
                voice.Time = (float)(voice.Loop && clip.Duration > 0.0 ? time % clip.Duration : time);
            }
            if (!ended) continue;
            Silence(voice);
            _transientVoices.Remove(voice.Id);
        }
    }

    private void TellChanges()
    {
        if (_changes.Count > 0) _backend.UpdateVoices(CollectionsMarshal.AsSpan(_changes));
        _changes.Clear();
    }
}
