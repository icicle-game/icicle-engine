using System.Numerics;
using Icicle.Core;

namespace Icicle.Audio;

public readonly record struct AudioAssetEvent(string Event, uint Asset);

public delegate void AudioListenerVisitor(in AudioListenerData listener, ReadOnlySpan<float> matrix, Entity entity);

public delegate void AudioSourceStepVisitor(
    in AudioSourceData source,
    (float X, float Y, float Z)? worldPosition,
    Entity entity,
    Action<string> setState,
    Action<float> setTime);

public sealed record AudioStepInputs(
    float Dt,
    AudioMixerData Mixer,
    AssetStore Store,
    IEnumerable<AudioAssetEvent> AssetEvents,
    IEnumerable<Entity> AddedSources,
    IEnumerable<Entity> RemovedSources,
    Action<AudioListenerVisitor> ForEachListener,
    Action<AudioSourceStepVisitor> ForEachSource,
    Action<AudioFinishedEvent> OnFinished,
    Func<Vector3, AudioBusMultipliers>? ResolveBusMultipliers = null);

public readonly record struct TransientPlayOptions(
    AssetStore Store,
    AudioMixerData Mixer,
    uint ClipHandle,
    string Bus,
    float Gain,
    float Pitch,
    bool Loop,
    float Offset);

public readonly record struct TransientPlayResult(int VoiceId, string ClipRef);

public readonly record struct AudioStopFilter(
    Entity? Entity = null,
    int? VoiceId = null,
    string? Bus = null);

/// <summary>
/// Deep audio runtime encapsulating <see cref="IHostAudio"/> clip residency, entity and transient
/// voice lifecycles, deterministic listener selection, and single-application gain mixing.
/// </summary>
public sealed class AudioRuntime : IDisposable
{
    private sealed class EntityVoiceRecord(int voiceId)
    {
        public int VoiceId { get; } = voiceId;
        public uint ClipHandle { get; set; }
        public bool PlayingOnBackend { get; set; }
    }

    private sealed class TransientVoiceRecord(
        int voiceId,
        uint clipHandle,
        string clipRef,
        string bus,
        float gain,
        float pitch,
        bool loop,
        float time,
        bool startedOnBackend)
    {
        public int VoiceId { get; } = voiceId;
        public uint ClipHandle { get; } = clipHandle;
        public string ClipRef { get; } = clipRef;
        public string Bus { get; } = bus;
        public float Gain { get; } = gain;
        public float Pitch { get; } = pitch;
        public bool Loop { get; } = loop;
        public float Time { get; set; } = time;
        public bool StartedOnBackend { get; set; } = startedOnBackend;
    }

    private readonly record struct ListenerCandidate(
        Entity Entity,
        int Priority,
        float Gain,
        (float X, float Y, float Z) Position,
        (float X, float Y, float Z) Forward,
        (float X, float Y, float Z) Up);

    private static readonly (float X, float Y, float Z) DefaultForward = (0f, 0f, -1f);
    private static readonly (float X, float Y, float Z) DefaultUp = (0f, 1f, 0f);
    private static readonly AudioListenerPose DefaultPose = new((0f, 0f, 0f), DefaultForward, DefaultUp, 1f);

    private readonly IHostAudio _backend;
    private readonly Dictionary<uint, int> _uploadedClips = [];
    private readonly Dictionary<ulong, EntityVoiceRecord> _entityVoices = [];
    private readonly Dictionary<int, TransientVoiceRecord> _transientVoices = [];
    private int _nextVoiceId = 1;
    private bool _hadListener;

    public AudioRuntime(IHostAudio? backend = null)
    {
        _backend = backend ?? new NullAudioBackend();
    }

    public IHostAudio Backend => _backend;

    private EntityVoiceRecord EnsureEntityVoice(Entity e)
    {
        if (!_entityVoices.TryGetValue(e.Raw, out var rec))
        {
            rec = new EntityVoiceRecord(_nextVoiceId++);
            _entityVoices[e.Raw] = rec;
        }
        return rec;
    }

    private void UploadClip(uint handle, AudioClip clip, int generation)
    {
        if (_uploadedClips.TryGetValue(handle, out var existing) && existing == generation)
            return;
        _backend.LoadClip(unchecked((int)handle), clip.Bytes, clip.Format);
        _uploadedClips[handle] = generation;
    }

    private void UnloadClip(uint handle)
    {
        if (!_uploadedClips.Remove(handle)) return;
        _backend.UnloadClip(unchecked((int)handle));
    }

    /// <summary>Allocates or returns the backend voice id associated with <paramref name="entity"/>.</summary>
    public int VoiceIdForEntity(Entity entity) => EnsureEntityVoice(entity).VoiceId;

    private static ListenerCandidate? PickActiveListener(Action<AudioListenerVisitor> iter)
    {
        ListenerCandidate? best = null;
        iter((in listener, mat, e) =>
        {
            if (listener.Active != "active") return;
            if (best is not { } cur ||
                listener.Priority > cur.Priority ||
                (listener.Priority == cur.Priority && e.Raw < cur.Entity.Raw))
            {
                var pos = mat.Length >= 12 ? (mat[3], mat[7], mat[11]) : (0f, 0f, 0f);
                var fwd = mat.Length >= 11
                    ? AudioMath.Normalize3(-mat[2], -mat[6], -mat[10], DefaultForward)
                    : DefaultForward;
                var up = mat.Length >= 10
                    ? AudioMath.Normalize3(mat[1], mat[5], mat[9], DefaultUp)
                    : DefaultUp;
                best = new ListenerCandidate(e, listener.Priority, listener.Gain, pos, fwd, up);
            }
        });
        return best;
    }

    /// <summary>Advances clip residency, active listener pose, Entity AudioSources, and transient voices by one Step.</summary>
    public void SyncStep(AudioStepInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var dt = inputs.Dt;
        var mixer = inputs.Mixer;
        var store = inputs.Store;

        foreach (var ev in inputs.AssetEvents)
        {
            if (ev.Event == "released")
            {
                UnloadClip(ev.Asset);
            }
            else if (ev.Event == "reloaded")
            {
                var clip = store.GetData<AudioClip>(ev.Asset);
                if (clip is not null)
                    UploadClip(ev.Asset, clip, store.GetInfo(ev.Asset)?.Generation ?? 1);
            }
        }

        foreach (var e in inputs.RemovedSources)
        {
            if (_entityVoices.Remove(e.Raw, out var voice) && voice.PlayingOnBackend)
                _backend.StopVoice(voice.VoiceId);
        }

        HashSet<ulong>? newlyAdded = null;
        foreach (var e in inputs.AddedSources)
        {
            newlyAdded ??= [];
            newlyAdded.Add(e.Raw);
        }

        // Deterministic listener selection; IHostAudio applies listener.Gain once at master output.
        var listener = PickActiveListener(inputs.ForEachListener);
        if (listener is { } active)
        {
            _hadListener = true;
            _backend.SetListener(new AudioListenerPose(active.Position, active.Forward, active.Up, active.Gain));
        }
        else if (_hadListener)
        {
            _hadListener = false;
            _backend.SetListener(in DefaultPose);
        }

        var listenerPos = listener is { } l
            ? new Vector3(l.Position.X, l.Position.Y, l.Position.Z)
            : Vector3.Zero;
        var busMult = inputs.ResolveBusMultipliers?.Invoke(listenerPos);

        float EffectiveBusGain(string bus)
        {
            var baseGain = (double)AudioMath.BusGainOf(in mixer, bus);
            if (busMult is not { } m) return (float)baseGain;
            var factor = (double)m.Master * (bus == AudioBuses.Master ? 1.0 : m.GainOf(bus));
            return (float)(baseGain * factor);
        }

        inputs.ForEachSource((in src, worldPos, e, setState, setTime) =>
        {
            var state = src.State;
            if (newlyAdded is not null &&
                newlyAdded.Contains(e.Raw) &&
                (src.Flags & (uint)AudioSourceFlags.Autoplay) != 0u &&
                state == "stopped" &&
                src.Clip != 0u)
            {
                state = "playing";
                setState(state);
            }

            _entityVoices.TryGetValue(e.Raw, out var voice);
            if (state != "playing" || src.Clip == 0u)
            {
                if (voice is { PlayingOnBackend: true })
                {
                    _backend.StopVoice(voice.VoiceId);
                    voice.PlayingOnBackend = false;
                }
                return;
            }

            var clip = store.GetData<AudioClip>(src.Clip);
            var pitch = MathF.Max(0.01f, src.Pitch);
            var loop = (src.Flags & (uint)AudioSourceFlags.Loop) != 0u;
            var spatial = (src.Flags & (uint)AudioSourceFlags.Spatial) != 0u;
            var muted = (src.Flags & (uint)AudioSourceFlags.Muted) != 0u;

            var time = (double)src.Time + (double)dt * pitch;
            if (clip is not null && clip.Duration > 0.0)
            {
                if (loop)
                {
                    time %= clip.Duration;
                }
                else if (time >= clip.Duration)
                {
                    setState("stopped");
                    setTime(0f);
                    inputs.OnFinished(new AudioFinishedEvent(e, src.Clip));
                    if (voice is { PlayingOnBackend: true })
                    {
                        _backend.StopVoice(voice.VoiceId);
                        voice.PlayingOnBackend = false;
                    }
                    return;
                }
            }
            var timeF = (float)time;
            setTime(timeF);

            if (clip is null) return;
            UploadClip(src.Clip, clip, store.GetInfo(src.Clip)?.Generation ?? 1);
            var voiceGain = muted ? 0f : src.Gain * EffectiveBusGain(src.Bus);
            var pos = spatial ? worldPos : null;

            var rec = EnsureEntityVoice(e);
            if (!rec.PlayingOnBackend || rec.ClipHandle != src.Clip)
            {
                if (rec.PlayingOnBackend) _backend.StopVoice(rec.VoiceId);
                rec.ClipHandle = src.Clip;
                rec.PlayingOnBackend = true;
                var voiceParams = new AudioVoiceParams(
                    unchecked((int)src.Clip),
                    voiceGain,
                    pitch,
                    loop,
                    MathF.Max(0f, (float)(time - (double)dt * pitch)),
                    spatial,
                    pos,
                    src.RefDistance,
                    src.MaxDistance,
                    src.Rolloff);
                _backend.PlayVoice(rec.VoiceId, in voiceParams);
            }
            else
            {
                var voiceUpdate = new AudioVoiceUpdate(
                    voiceGain,
                    pitch,
                    loop,
                    spatial,
                    pos,
                    src.RefDistance,
                    src.MaxDistance,
                    src.Rolloff);
                _backend.UpdateVoice(rec.VoiceId, in voiceUpdate);
            }
        });

        if (_transientVoices.Count == 0) return;

        foreach (var (id, v) in _transientVoices.ToArray())
        {
            var clip = store.GetData<AudioClip>(v.ClipHandle);
            var time = (double)v.Time + (double)dt * v.Pitch;
            v.Time = (float)time;
            if (clip is null) continue;

            UploadClip(v.ClipHandle, clip, store.GetInfo(v.ClipHandle)?.Generation ?? 1);
            var voiceGain = v.Gain * EffectiveBusGain(v.Bus);
            if (!v.StartedOnBackend)
            {
                v.StartedOnBackend = true;
                var voiceParams = new AudioVoiceParams(
                    unchecked((int)v.ClipHandle),
                    voiceGain,
                    v.Pitch,
                    v.Loop,
                    MathF.Max(0f, (float)(time - (double)dt * v.Pitch)),
                    Spatial: false);
                _backend.PlayVoice(id, in voiceParams);
            }
            else
            {
                var voiceUpdate = new AudioVoiceUpdate(voiceGain, v.Pitch, v.Loop, Spatial: false);
                _backend.UpdateVoice(id, in voiceUpdate);
            }

            if (clip.Duration > 0.0)
            {
                if (v.Loop)
                {
                    v.Time = (float)(time % clip.Duration);
                }
                else if (time >= clip.Duration)
                {
                    _backend.StopVoice(id);
                    _transientVoices.Remove(id);
                }
            }
        }
    }

    /// <summary>Starts a transient one-shot audition voice on the Host backend.</summary>
    public TransientPlayResult PlayTransient(in TransientPlayOptions options)
    {
        var store = options.Store;
        var mixer = options.Mixer;
        var voiceId = _nextVoiceId++;
        var clipInfo = store.GetInfo(options.ClipHandle);
        var clipRef = clipInfo?.Ref ?? string.Empty;
        var clipData = store.GetData<AudioClip>(options.ClipHandle);

        if (clipData is not null)
        {
            UploadClip(options.ClipHandle, clipData, clipInfo?.Generation ?? 1);
            var voiceParams = new AudioVoiceParams(
                unchecked((int)options.ClipHandle),
                options.Gain * AudioMath.BusGainOf(in mixer, options.Bus),
                options.Pitch,
                options.Loop,
                options.Offset,
                Spatial: false);
            _backend.PlayVoice(voiceId, in voiceParams);
        }

        _transientVoices[voiceId] = new TransientVoiceRecord(
            voiceId,
            options.ClipHandle,
            clipRef,
            options.Bus,
            options.Gain,
            options.Pitch,
            options.Loop,
            options.Offset,
            clipData is not null);

        return new TransientPlayResult(voiceId, clipRef);
    }

    /// <summary>Stops Entity AudioSources and/or transient voices matching <paramref name="filter"/> (Entity 0 never matches transients).</summary>
    public int StopMatching(World world, in AudioStopFilter filter)
    {
        ArgumentNullException.ThrowIfNull(world);
        var stopped = 0;
        var toStop = new List<(Entity Entity, AudioSourceData Source)>();
        var entityFilter = filter.Entity;
        var voiceIdFilter = filter.VoiceId;
        var busFilter = filter.Bus;

        world.Query(new QuerySpec([QueryTerm.Read(AudioComponents.AudioSource)])).ForEach((e, row) =>
        {
            var src = AudioSourceData.FromRecord(row.Read(AudioComponents.AudioSource)!);
            if (src.State == "stopped") return;
            if (entityFilter.HasValue && e != entityFilter.Value) return;
            _entityVoices.TryGetValue(e.Raw, out var existing);
            if (voiceIdFilter.HasValue && existing?.VoiceId != voiceIdFilter.Value) return;
            if (busFilter is not null && !string.Equals(src.Bus, busFilter, StringComparison.Ordinal)) return;
            toStop.Add((e, src));
        });

        foreach (var (e, src) in toStop)
        {
            world.Insert(e, AudioComponents.AudioSource, (src with { State = "stopped", Time = 0f }).ToRecord());
            if (_entityVoices.Remove(e.Raw, out var existing) && existing.PlayingOnBackend)
                _backend.StopVoice(existing.VoiceId);
            stopped++;
        }

        if (!entityFilter.HasValue)
        {
            foreach (var (id, v) in _transientVoices.ToArray())
            {
                if (voiceIdFilter.HasValue && id != voiceIdFilter.Value) continue;
                if (busFilter is not null && !string.Equals(v.Bus, busFilter, StringComparison.Ordinal)) continue;
                if (v.StartedOnBackend) _backend.StopVoice(id);
                _transientVoices.Remove(id);
                stopped++;
            }
        }

        return stopped;
    }

    /// <summary>Resumes the underlying Host audio backend and returns its current state.</summary>
    public AudioBackendState ResumeBackend()
    {
        _backend.Resume();
        return _backend.State;
    }

    /// <summary>Stops the backend voice for <paramref name="entity"/> immediately when paused via Inspection Protocol.</summary>
    public void PauseEntityVoice(Entity entity)
    {
        if (_entityVoices.TryGetValue(entity.Raw, out var existing) && existing.PlayingOnBackend)
        {
            _backend.StopVoice(existing.VoiceId);
            existing.PlayingOnBackend = false;
        }
    }

    /// <summary>Produces the deterministic <c>audio.status</c> snapshot for Inspection Protocol clients.</summary>
    public AudioStatusResult Status(World world, AssetStore store, in AudioMixerData mixer)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(store);

        var buses = new AudioBusStatus[AudioBuses.AllNames.Length];
        for (var i = 0; i < AudioBuses.AllNames.Length; i++)
        {
            var bus = AudioBuses.AllNames[i];
            var gain = mixer.GainOf(bus);
            var muted = (mixer.Muted & (uint)AudioBuses.MaskOf(bus)) != 0u;
            buses[i] = new AudioBusStatus(bus, gain, muted, AudioMath.BusGainOf(in mixer, bus));
        }

        var picked = PickActiveListener(visit =>
        {
            world.Query(new QuerySpec([QueryTerm.Read(AudioComponents.AudioListener), QueryTerm.Read(CoreComponents.GlobalTransform)]))
                .ForEach((e, row) =>
                {
                    var l = AudioListenerData.FromRecord(row.Read(AudioComponents.AudioListener)!);
                    var m = row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
                    visit(in l, m, e);
                });
        });

        AudioListenerStatus? listener = picked is { } p
            ? new AudioListenerStatus(p.Entity.Raw, p.Position, p.Forward, p.Up, p.Priority, p.Gain)
            : null;

        var activeVoices = new List<AudioVoiceInfo>();
        world.Query(new QuerySpec([QueryTerm.Read(AudioComponents.AudioSource)])).ForEach((e, row) =>
        {
            var src = AudioSourceData.FromRecord(row.Read(AudioComponents.AudioSource)!);
            if (src.State == "stopped") return;
            _entityVoices.TryGetValue(e.Raw, out var voice);
            var clipRef = src.Clip == 0u ? string.Empty : (store.GetInfo(src.Clip)?.Ref ?? string.Empty);
            activeVoices.Add(new AudioVoiceInfo(
                voice?.VoiceId ?? 0,
                e.Raw,
                clipRef,
                src.Bus,
                src.State,
                src.Time,
                src.Gain,
                src.Pitch,
                (src.Flags & (uint)AudioSourceFlags.Loop) != 0u,
                (src.Flags & (uint)AudioSourceFlags.Spatial) != 0u));
        });

        foreach (var v in _transientVoices.Values)
        {
            activeVoices.Add(new AudioVoiceInfo(
                v.VoiceId,
                null,
                v.ClipRef,
                v.Bus,
                "playing",
                v.Time,
                v.Gain,
                v.Pitch,
                v.Loop,
                false));
        }

        return new AudioStatusResult(
            _backend.Backend,
            _backend.State,
            _backend.SampleRate,
            buses,
            listener,
            activeVoices,
            _uploadedClips.Count);
    }

    public void Dispose()
    {
        foreach (var v in _entityVoices.Values)
        {
            if (v.PlayingOnBackend) _backend.StopVoice(v.VoiceId);
        }
        foreach (var v in _transientVoices.Values)
        {
            if (v.StartedOnBackend) _backend.StopVoice(v.VoiceId);
        }
        _entityVoices.Clear();
        _transientVoices.Clear();
        _uploadedClips.Clear();
        _backend.Dispose();
    }
}
