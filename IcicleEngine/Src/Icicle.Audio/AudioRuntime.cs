using System.Numerics;
using Icicle.Core;

namespace Icicle.Audio;

public delegate void AudioListenerVisitor(in AudioListenerData listener, ReadOnlySpan<float> matrix, Entity entity);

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
    private readonly HashSet<ulong> _newlyAddedScratch = [];
    private readonly List<int> _transientIdsScratch = [];
    private int _nextVoiceId = 1;
    private bool _hadListener;

    private static readonly int SrcClipOff = AudioComponents.AudioSource.Schema.GetField("clip").WordOffset;
    private static readonly int SrcBusOff = AudioComponents.AudioSource.Schema.GetField("bus").WordOffset;
    private static readonly uint SrcBusMask = AudioComponents.AudioSource.Schema.GetField("bus").Field.Mask![0];
    private static readonly int SrcStateOff = AudioComponents.AudioSource.Schema.GetField("state").WordOffset;
    private static readonly int SrcTimeOff = AudioComponents.AudioSource.Schema.GetField("time").WordOffset;
    private static readonly int SrcGainOff = AudioComponents.AudioSource.Schema.GetField("gain").WordOffset;
    private static readonly uint SrcGainMask = AudioComponents.AudioSource.Schema.GetField("gain").Field.Mask![0];
    private static readonly int SrcPitchOff = AudioComponents.AudioSource.Schema.GetField("pitch").WordOffset;
    private static readonly uint SrcPitchMask = AudioComponents.AudioSource.Schema.GetField("pitch").Field.Mask![0];
    private static readonly int SrcFlagsOff = AudioComponents.AudioSource.Schema.GetField("flags").WordOffset;
    private static readonly int SrcRefDistOff = AudioComponents.AudioSource.Schema.GetField("refDistance").WordOffset;
    private static readonly uint SrcRefDistMask = AudioComponents.AudioSource.Schema.GetField("refDistance").Field.Mask![0];
    private static readonly int SrcMaxDistOff = AudioComponents.AudioSource.Schema.GetField("maxDistance").WordOffset;
    private static readonly uint SrcMaxDistMask = AudioComponents.AudioSource.Schema.GetField("maxDistance").Field.Mask![0];
    private static readonly int SrcRolloffOff = AudioComponents.AudioSource.Schema.GetField("rolloff").WordOffset;
    private static readonly uint SrcRolloffMask = AudioComponents.AudioSource.Schema.GetField("rolloff").Field.Mask![0];

    private static readonly int LstGainOff = AudioComponents.AudioListener.Schema.GetField("gain").WordOffset;
    private static readonly uint LstGainMask = AudioComponents.AudioListener.Schema.GetField("gain").Field.Mask![0];
    private static readonly int LstActiveOff = AudioComponents.AudioListener.Schema.GetField("active").WordOffset;
    private static readonly uint LstActiveMask = AudioComponents.AudioListener.Schema.GetField("active").Field.Mask![0];
    private static readonly int LstPriorityOff = AudioComponents.AudioListener.Schema.GetField("priority").WordOffset;

    private static readonly int MixMasterOff = AudioResources.AudioMixer.Schema.GetField("master").WordOffset;
    private static readonly uint MixMasterMask = AudioResources.AudioMixer.Schema.GetField("master").Field.Mask![0];
    private static readonly int MixMusicOff = AudioResources.AudioMixer.Schema.GetField("music").WordOffset;
    private static readonly uint MixMusicMask = AudioResources.AudioMixer.Schema.GetField("music").Field.Mask![0];
    private static readonly int MixSfxOff = AudioResources.AudioMixer.Schema.GetField("sfx").WordOffset;
    private static readonly uint MixSfxMask = AudioResources.AudioMixer.Schema.GetField("sfx").Field.Mask![0];
    private static readonly int MixVoiceOff = AudioResources.AudioMixer.Schema.GetField("voice").WordOffset;
    private static readonly uint MixVoiceMask = AudioResources.AudioMixer.Schema.GetField("voice").Field.Mask![0];
    private static readonly int MixUiOff = AudioResources.AudioMixer.Schema.GetField("ui").WordOffset;
    private static readonly uint MixUiMask = AudioResources.AudioMixer.Schema.GetField("ui").Field.Mask![0];
    private static readonly int MixMutedOff = AudioResources.AudioMixer.Schema.GetField("muted").WordOffset;

    internal static AudioMixerData ReadMixer(ReadOnlySpan<uint> words) => new(
        BitConverter.UInt32BitsToSingle(words[MixMasterOff] ^ MixMasterMask),
        BitConverter.UInt32BitsToSingle(words[MixMusicOff] ^ MixMusicMask),
        BitConverter.UInt32BitsToSingle(words[MixSfxOff] ^ MixSfxMask),
        BitConverter.UInt32BitsToSingle(words[MixVoiceOff] ^ MixVoiceMask),
        BitConverter.UInt32BitsToSingle(words[MixUiOff] ^ MixUiMask),
        words[MixMutedOff]);

    private static int GenerationOf(AssetStore store, uint handle) =>
        store.TryGetGeneration(handle, out var gen) ? gen : 1;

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
        var reupload = _uploadedClips.TryGetValue(handle, out var existing);
        if (reupload && existing == generation)
            return;
        _backend.LoadClip(unchecked((int)handle), clip.Bytes, clip.Format);
        _uploadedClips[handle] = generation;
        if (reupload) StopVoicesPlaying(handle);
    }

    private bool _paused;
    internal void SetGamePaused(bool paused)
    {
        if (paused == _paused) return;
        _paused = paused;
        if (paused) StopVoicesPlaying(null);
    }

    // Backend voices keep the clip data they started with, so a re-uploaded clip stops them and the Step restarts them at their current time.
    private void StopVoicesPlaying(uint? handle)
    {
        foreach (var v in _entityVoices.Values)
        {
            if (!v.PlayingOnBackend || (handle.HasValue && v.ClipHandle != handle.Value)) continue;
            _backend.StopVoice(v.VoiceId);
            v.PlayingOnBackend = false;
        }
        foreach (var v in _transientVoices.Values)
        {
            if (!v.StartedOnBackend || (handle.HasValue && v.ClipHandle != handle.Value)) continue;
            _backend.StopVoice(v.VoiceId);
            v.StartedOnBackend = false;
        }
    }

    // A backend that decodes later could not say so when the clip was uploaded: fail this Step like the upload would have, and upload again in the next one.
    private void ThrowOnClipFailure(AssetStore store)
    {
        if (_backend.TakeClipFailure() is not { } failure) return;
        var handle = unchecked((uint)failure.ClipId);
        StopVoicesPlaying(handle);
        UnloadClip(handle);
        throw new IcicleError(IcicleErrorCodes.BadState, $"Audio clip '{store.GetInfo(handle)?.Ref}' could not be decoded: {failure.Error}");
    }

    // A clip with no data that is not still loading failed or was released, so a voice on it can never play.
    private static string? UnplayableClip(AssetStore store, uint handle, string? clipRef = null)
    {
        var info = store.GetInfo(handle);
        if (info?.State == AssetState.Loading) return null;
        return $"clip '{clipRef ?? info?.Ref}' is {info?.State.ToWireName() ?? "unknown"}{(info?.Error is { } err ? $" ({err})" : "")}";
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

    /// <summary>Zero-closure, zero-yield direct ECS Step synchronization using compact byte enums and <see cref="AssetStore.TryGetGeneration"/>.</summary>
    internal void SyncStepDirect(
        float dt,
        in AudioMixerData mixer,
        AssetStore store,
        MessageReader assetEvents,
        MessageReader addedSources,
        MessageReader removedSources,
        Query listeners,
        Query sources,
        Query audioVolumes,
        MessageWriter finished)
    {
        var (aeFrom, aeTo) = assetEvents.Window;
        if (aeFrom < aeTo)
        {
            foreach (var m in assetEvents.Read())
            {
                var evName = (string)m["event"]!;
                var asset = (uint)m["asset"]!;
                var kind = evName switch
                {
                    "released" => AudioAssetEventKind.Released,
                    "reloaded" => AudioAssetEventKind.Reloaded,
                    "failed" => AudioAssetEventKind.Failed,
                    _ => AudioAssetEventKind.Loaded,
                };
                if (kind == AudioAssetEventKind.Released)
                {
                    UnloadClip(asset);
                }
                else if (kind == AudioAssetEventKind.Reloaded)
                {
                    var clip = store.GetData<AudioClip>(asset);
                    if (clip is not null) UploadClip(asset, clip, GenerationOf(store, asset));
                }
            }
        }
        else
        {
            assetEvents.MarkIteratedElsewhere();
        }

        var (rmFrom, rmTo) = removedSources.Window;
        if (rmFrom < rmTo)
        {
            foreach (var m in removedSources.Read())
            {
                var e = (Entity)m["entity"]!;
                if (_entityVoices.Remove(e.Raw, out var voice) && voice.PlayingOnBackend)
                    _backend.StopVoice(voice.VoiceId);
            }
        }
        else
        {
            removedSources.MarkIteratedElsewhere();
        }

        var newlyAdded = _newlyAddedScratch;
        newlyAdded.Clear();
        var (adFrom, adTo) = addedSources.Window;
        if (adFrom < adTo)
        {
            foreach (var m in addedSources.Read())
            {
                newlyAdded.Add(((Entity)m["entity"]!).Raw);
            }
        }
        else
        {
            addedSources.MarkIteratedElsewhere();
        }

        ListenerCandidate? bestListener = null;
        if (listeners.Any())
        {
            listeners.ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AudioComponents.AudioListener, out var lCol) ||
                    !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol))
                    return;
                var lWords = lCol.Words; var lStride = lCol.StrideWords;
                var gtFloats = gtCol.Floats; var gtStride = gtCol.StrideWords;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var lb = row * lStride;
                    var activeFlag = (AudioListenerActive)(lWords[lb + LstActiveOff] ^ LstActiveMask);
                    if (activeFlag != AudioListenerActive.Active) continue;
                    var priority = unchecked((int)lWords[lb + LstPriorityOff]);
                    var e = entities[row];
                    if (bestListener is not { } cur ||
                        priority > cur.Priority ||
                        (priority == cur.Priority && e.Raw < cur.Entity.Raw))
                    {
                        var gain = BitConverter.UInt32BitsToSingle(lWords[lb + LstGainOff] ^ LstGainMask);
                        var mat = gtFloats.Slice(row * gtStride, 12);
                        var pos = (mat[3], mat[7], mat[11]);
                        var fwd = AudioMath.Normalize3(-mat[2], -mat[6], -mat[10], DefaultForward);
                        var up = AudioMath.Normalize3(mat[1], mat[5], mat[9], DefaultUp);
                        bestListener = new ListenerCandidate(e, priority, gain, pos, fwd, up);
                    }
                }
            });
        }

        string? unusedListener = null;
        if (bestListener is { } chosen && !(float.IsFinite(chosen.Gain) && IsFinite(chosen.Position)))
        {
            unusedListener = $"AudioListener on entity {chosen.Entity} is not used: its {(float.IsFinite(chosen.Gain) ? "position" : "gain")} is not a finite number.";
            bestListener = null;
        }

        if (bestListener is { } active)
        {
            _hadListener = true;
            _backend.SetListener(new AudioListenerPose(active.Position, active.Forward, active.Up, active.Gain));
        }
        else if (_hadListener)
        {
            _hadListener = false;
            _backend.SetListener(in DefaultPose);
        }

        AudioBusMultipliers? busMult = null;
        if (audioVolumes.Any())
        {
            var listenerPos = bestListener is { } l
                ? new Vector3(l.Position.X, l.Position.Y, l.Position.Z)
                : Vector3.Zero;
            busMult = AudioVolumes.EvaluateMultipliers(audioVolumes, listenerPos);
        }

        var mixerCopy = mixer;
        string? silentBus = null;
        foreach (var name in AudioBuses.AllNames)
        {
            var checkedBus = AudioBuses.Parse(name);
            if (float.IsFinite(ComputeEffectiveBusGain(in mixerCopy, in busMult, checkedBus))) continue;
            mixerCopy = mixerCopy with { Muted = mixerCopy.Muted | (uint)AudioBuses.MaskOf(checkedBus) };
            silentBus ??= $"Audio bus \"{name}\" is silent: its gain, from icicle.AudioMixer and every icicle.AudioVolume around the listener, is not a finite number.";
        }

        var hasNewlyAdded = newlyAdded.Count > 0;
        string? stoppedSource = null;
        if (sources.Any())
        {
            sources.ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AudioComponents.AudioSource, out var sCol)) return;
                ColumnView gtCol = default;
                var hasGt = chunk.TryGetColumn(CoreComponents.GlobalTransform, out gtCol);
                var sWords = sCol.Words; var sFloats = sCol.Floats; var sStride = sCol.StrideWords;
                var gtFloats = hasGt ? gtCol.Floats : Span<float>.Empty;
                var gtStride = hasGt ? gtCol.StrideWords : 0;
                var entities = chunk.Entities;

                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    var sb = row * sStride;
                    var clipHandle = sWords[sb + SrcClipOff];
                    var state = (AudioPlayState)sWords[sb + SrcStateOff];
                    var flags = sWords[sb + SrcFlagsOff];

                    if (hasNewlyAdded &&
                        newlyAdded.Contains(e.Raw) &&
                        (flags & (uint)AudioSourceFlags.Autoplay) != 0u &&
                        state == AudioPlayState.Stopped &&
                        clipHandle != 0u)
                    {
                        state = AudioPlayState.Playing;
                        sWords[sb + SrcStateOff] = (uint)AudioPlayState.Playing;
                    }

                    _entityVoices.TryGetValue(e.Raw, out var voice);
                    if (state != AudioPlayState.Playing || clipHandle == 0u)
                    {
                        if (voice is { PlayingOnBackend: true })
                        {
                            _backend.StopVoice(voice.VoiceId);
                            voice.PlayingOnBackend = false;
                        }
                        continue;
                    }

                    var loop = (flags & (uint)AudioSourceFlags.Loop) != 0u;
                    var spatial = (flags & (uint)AudioSourceFlags.Spatial) != 0u;
                    var muted = (flags & (uint)AudioSourceFlags.Muted) != 0u;
                    var rawPitch = BitConverter.UInt32BitsToSingle(sWords[sb + SrcPitchOff] ^ SrcPitchMask);
                    var gain = BitConverter.UInt32BitsToSingle(sWords[sb + SrcGainOff] ^ SrcGainMask);
                    var refDist = BitConverter.UInt32BitsToSingle(sWords[sb + SrcRefDistOff] ^ SrcRefDistMask);
                    var maxDist = BitConverter.UInt32BitsToSingle(sWords[sb + SrcMaxDistOff] ^ SrcMaxDistMask);
                    var rolloff = BitConverter.UInt32BitsToSingle(sWords[sb + SrcRolloffOff] ^ SrcRolloffMask);
                    var curTime = sFloats[sb + SrcTimeOff];
                    (float X, float Y, float Z) pos = default;
                    if (spatial && hasGt)
                    {
                        var gb = row * gtStride;
                        pos = (gtFloats[gb + 3], gtFloats[gb + 7], gtFloats[gb + 11]);
                    }

                    // Backends disagree on such a number, and Web Audio throws in the middle of a call.
                    var notFinite =
                        !float.IsFinite(gain) ? "gain" :
                        !float.IsFinite(rawPitch) ? "pitch" :
                        !float.IsFinite(curTime) ? "time" :
                        !spatial ? null :
                        !IsFinite(pos) ? "position" :
                        !float.IsFinite(refDist) ? "refDistance" :
                        !float.IsFinite(maxDist) ? "maxDistance" :
                        !float.IsFinite(rolloff) ? "rolloff" : null;

                    var clip = store.GetData<AudioClip>(clipHandle);
                    var reason = notFinite is null
                        ? clip is null ? UnplayableClip(store, clipHandle) : null
                        : $"its {notFinite} is not a finite number";
                    if (reason is not null)
                    {
                        sWords[sb + SrcStateOff] = (uint)AudioPlayState.Stopped;
                        sWords[sb + SrcTimeOff] = 0u;
                        if (voice is { PlayingOnBackend: true })
                        {
                            _backend.StopVoice(voice.VoiceId);
                            voice.PlayingOnBackend = false;
                        }
                        stoppedSource ??= $"AudioSource on entity {e} was stopped: {reason}.";
                        continue;
                    }
                    var pitch = MathF.Max(0.01f, rawPitch);
                    var time = (double)curTime + (double)dt * pitch;
                    if (clip is not null && clip.Duration > 0.0)
                    {
                        if (loop)
                        {
                            time %= clip.Duration;
                        }
                        else if (time >= clip.Duration)
                        {
                            sWords[sb + SrcStateOff] = (uint)AudioPlayState.Stopped;
                            sWords[sb + SrcTimeOff] = 0u;
                            finished.Write(("entity", e), ("clip", clipHandle));
                            if (voice is { PlayingOnBackend: true })
                            {
                                _backend.StopVoice(voice.VoiceId);
                                voice.PlayingOnBackend = false;
                            }
                            continue;
                        }
                    }
                    sWords[sb + SrcTimeOff] = FieldSchema.FloatToCanonicalBits((float)time);

                    if (clip is null) continue;
                    UploadClip(clipHandle, clip, GenerationOf(store, clipHandle));
                    var bus = (AudioBus)(sWords[sb + SrcBusOff] ^ SrcBusMask);
                    var voiceGain = muted ? 0f : gain * ComputeEffectiveBusGain(in mixerCopy, in busMult, bus);

                    var rec = EnsureEntityVoice(e);
                    if (!rec.PlayingOnBackend || rec.ClipHandle != clipHandle)
                    {
                        if (rec.PlayingOnBackend) _backend.StopVoice(rec.VoiceId);
                        rec.ClipHandle = clipHandle;
                        rec.PlayingOnBackend = false;
                        var voiceParams = new AudioVoiceParams(
                            unchecked((int)clipHandle),
                            voiceGain,
                            pitch,
                            loop,
                            MathF.Max(0f, (float)(time - (double)dt * pitch)),
                            spatial,
                            pos,
                            refDist,
                            maxDist,
                            rolloff);
                        _backend.PlayVoice(rec.VoiceId, in voiceParams);
                        rec.PlayingOnBackend = true;
                    }
                    else
                    {
                        var voiceUpdate = new AudioVoiceUpdate(
                            voiceGain,
                            pitch,
                            loop,
                            spatial,
                            pos,
                            refDist,
                            maxDist,
                            rolloff);
                        _backend.UpdateVoice(rec.VoiceId, in voiceUpdate);
                    }
                }
            });
        }

        if (stoppedSource is not null) throw new IcicleError(IcicleErrorCodes.BadState, stoppedSource);
        ThrowOnClipFailure(store);
        StepTransients(dt, in mixerCopy, in busMult, store);
        // In every Step until it is corrected, so it comes after everything else.
        if ((unusedListener ?? silentBus) is { } uncorrected) throw new IcicleError(IcicleErrorCodes.BadState, uncorrected);
    }

    private static bool IsFinite((float X, float Y, float Z) v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static float ComputeEffectiveBusGain(in AudioMixerData mixer, in AudioBusMultipliers? busMult, AudioBus bus)
    {
        var baseGain = (double)AudioMath.BusGainOf(in mixer, bus);
        if (busMult is not { } m || baseGain == 0.0) return (float)baseGain;
        var factor = (double)m.Master * (bus == AudioBus.Master ? 1.0 : m.GainOf(bus));
        return (float)(baseGain * factor);
    }

    private void StepTransients(float dt, in AudioMixerData mixer, in AudioBusMultipliers? busMult, AssetStore store)
    {
        if (_transientVoices.Count == 0) return;
        _transientIdsScratch.Clear();
        foreach (var id in _transientVoices.Keys) _transientIdsScratch.Add(id);

        for (var i = 0; i < _transientIdsScratch.Count; i++)
        {
            var id = _transientIdsScratch[i];
            if (!_transientVoices.TryGetValue(id, out var v)) continue;
            var clip = store.GetData<AudioClip>(v.ClipHandle);
            var time = (double)v.Time + (double)dt * v.Pitch;
            v.Time = (float)time;
            if (clip is null)
            {
                if (UnplayableClip(store, v.ClipHandle, v.ClipRef) is not { } reason) continue;
                _transientVoices.Remove(id);
                throw new IcicleError(IcicleErrorCodes.BadState, $"Transient audio voice {id} was removed: {reason}.");
            }

            UploadClip(v.ClipHandle, clip, GenerationOf(store, v.ClipHandle));
            var voiceGain = v.Gain * ComputeEffectiveBusGain(in mixer, in busMult, AudioBuses.Parse(v.Bus));
            if (!v.StartedOnBackend)
            {
                var voiceParams = new AudioVoiceParams(
                    unchecked((int)v.ClipHandle),
                    voiceGain,
                    v.Pitch,
                    v.Loop,
                    MathF.Max(0f, (float)(time - (double)dt * v.Pitch)),
                    Spatial: false);
                _backend.PlayVoice(id, in voiceParams);
                v.StartedOnBackend = true;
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

        bool startNow = false;
        if (!_paused && clipData is not null)
        {
            startNow = true;
            // The next Step reports a bus whose gain is not finite.
            var busGain = AudioMath.BusGainOf(in mixer, options.Bus);
            UploadClip(options.ClipHandle, clipData, clipInfo?.Generation ?? 1);
            var voiceParams = new AudioVoiceParams(
                unchecked((int)options.ClipHandle),
                float.IsFinite(busGain) ? options.Gain * busGain : 0f,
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
            startNow);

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
                    visit(in l, TransformMath.CurrentGlobalMatrix(world, e), e);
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
