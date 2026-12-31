using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;

namespace Icicle.Audio;

public delegate void AudioListenerVisitor(in AudioListener listener, ReadOnlySpan<float> matrix, Entity entity);

/// <summary>What <see cref="AudioRuntime.PlayTransient"/> plays: a sound without an Entity.</summary>
/// <param name="Store">The Assets of the game, which hold the clip.</param>
/// <param name="Mixer">How loud the groups of sounds are when it starts.</param>
/// <param name="ClipHandle">The clip.</param>
/// <param name="Bus">The group it belongs to.</param>
/// <param name="Gain">How loud it is: 1 as recorded, 0 silent.</param>
/// <param name="Pitch">How fast it plays, and with that how high: 1 as recorded.</param>
/// <param name="Loop">Whether it starts over at its end.</param>
/// <param name="Offset">Seconds of the clip that are skipped.</param>
/// <param name="Position">Where it is heard from, or null for the same loudness everywhere.</param>
/// <param name="RefDistance">Meters up to which it is at full loudness.</param>
/// <param name="MaxDistance">Meters from which on it is silent.</param>
public readonly record struct TransientPlayOptions(
    AssetStore Store,
    AudioMixer Mixer,
    AssetHandle ClipHandle,
    AudioBus Bus,
    float Gain,
    float Pitch,
    bool Loop,
    float Offset,
    Vector3? Position = null,
    float RefDistance = 1f,
    float MaxDistance = 50f);

public readonly record struct TransientPlayResult(int VoiceId, string ClipRef);

public readonly record struct AudioStopFilter(
    Entity? Entity = null,
    int? VoiceId = null,
    AudioBus? Bus = null);

/// <summary>What stops a sound on its way, as far as something in the game knows of it. The Plugin <c>icicle.soundOcclusion</c> knows of Colliders.</summary>
public interface ISoundObstacles
{
    /// <summary>Whether something is on the straight way between two places. The ears and the source themselves, and what carries them, are not.</summary>
    bool Blocks(Vector3 from, Vector3 to, Entity ears, Entity source);
}

/// <summary>
/// Decides which clips and voices the <see cref="IHostAudio"/> has, and works out what each voice sounds like to the ears.
/// </summary>
public sealed partial class AudioRuntime : IDisposable, IResource<AudioRuntime>
{
    static ResourceDefinition<AudioRuntime> IResource<AudioRuntime>.Definition => AudioResources.AudioRuntime;

    /// <summary>One voice of the backend, and what the backend knows about it.</summary>
    private class Voice(int id, uint clip)
    {
        public int Id { get; } = id;
        public uint Clip { get; set; } = clip;
        public bool OnBackend { get; set; }
        /// <summary>What the voice that plays was last told. The same again is not sent: on the web that is work for the page.</summary>
        public AudioVoiceMix Told { get; set; }
        /// <summary>One bit for each of the ways to the ears that an obstacle blocks.</summary>
        public uint BlockedWays { get; set; }
        /// <summary>The way that the next Step looks at.</summary>
        public int NextWay { get; set; }
        /// <summary>How much of the sound obstacles keep from the ears, from 0 to 1. It follows the ways step by step.</summary>
        public float Blocked { get; set; }
        /// <summary>How much obstacles and walls together kept from the ears when it was last heard, from 0 to 1.</summary>
        public float Muffled { get; set; }
    }

    private sealed class SourceVoice(int id) : Voice(id, 0)
    {
        /// <summary>The Time that the source had in the last Step.</summary>
        public float Time { get; set; }
        public float Pitch { get; set; }
        /// <summary>Meters from the ears in the last Step.</summary>
        public float Distance { get; set; }
        /// <summary>Seconds of the clip that the ears are behind Time, because the source went away from them.</summary>
        public float Behind { get; set; }
    }

    private sealed class TransientVoice(int id, in TransientPlayOptions play, string clipRef) : Voice(id, play.ClipHandle)
    {
        public string ClipRef { get; } = clipRef;
        public AudioBus Bus { get; } = play.Bus;
        public float Gain { get; } = play.Gain;
        public float Pitch { get; } = MathF.Max(0.01f, play.Pitch);
        public bool Loop { get; } = play.Loop;
        public float Time { get; set; } = play.Offset;
        public Placing? At { get; } = play.Position is { } position ? new Placing(position, play.RefDistance, play.MaxDistance, Rolloff: 1f) : null;
    }

    /// <summary>Where a sound is and how it fades.</summary>
    private readonly record struct Placing(Vector3 Position, float RefDistance, float MaxDistance, float Rolloff);

    private readonly record struct ListenerCandidate(Entity Entity, int Priority, float Gain, AudioEars Ears);

    /// <summary>How loud the buses are for the ears.</summary>
    private readonly record struct Buses(AudioMixer Mixer, AudioBusMultipliers? Volumes, float Ears)
    {
        public float GainOf(AudioBus bus)
        {
            var gain = AudioMath.BusGainOf(Mixer, bus);
            if (Volumes is { } volumes && gain != 0f) gain *= volumes.Master * (bus == AudioBus.Master ? 1f : volumes.GainOf(bus));
            return gain * Ears;
        }
    }

    private readonly IHostAudio _backend;
    private readonly Dictionary<uint, int> _uploadedClips = [];
    private readonly Dictionary<ulong, SourceVoice> _entityVoices = [];
    private readonly Dictionary<int, TransientVoice> _transientVoices = [];
    private readonly List<AudioVoiceChange> _changes = [];
    /// <summary>Voices whose source has ended in the World, with the seconds in which the ears still hear them.</summary>
    private readonly List<(Voice Voice, float Seconds)> _ending = [];
    private readonly List<int> _transientIdsScratch = [];
    private string? _stoppedSource;
    private int _nextVoiceId = 1;
    private AudioEars _ears = NoEars;
    private Entity _listener = Entity.None;
    private float _earsGain = 1f;
    private bool _headphones;
    private AudioBusMultipliers? _volumesAroundEars;

    /// <summary>What a room sounds like, rounded so that rooms nobody could tell apart are one.</summary>
    private readonly record struct RoomSound(float Seconds, float Brightness)
    {
        public static RoomSound Of(in PlacedVolume<AudioVolume> room) => new(
            Rounded(room.Data.EchoTime > 0f ? room.Data.EchoTime : AudioRoom.SecondsOf(room.Volume, room.Matrix), 10f),
            Rounded(room.Data.EchoBrightness, 1f));

        private static float Rounded(float value, float most) => Math.Clamp(MathF.Round(value * 20f) / 20f, 0.05f, most);
    }

    private static readonly List<PlacedVolume<AudioVolume>> NoVolumes = [];

    private readonly List<(RoomSound Sound, float Loudness)> _echoes = [];
    /// <summary>The rooms that the backend has.</summary>
    private readonly RoomSound?[] _rooms = new RoomSound?[2];
    private AudioOutput _output;
    /// <summary>The Volumes with walls, and how far the ears are inside each.</summary>
    private readonly List<(PlacedVolume<AudioVolume> Room, float Ears)> _walls = [];

    /// <summary>At the origin, for a World without a listener and a Camera.</summary>
    private static readonly AudioEars NoEars = new(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);

    private static readonly ColumnField<uint> SrcClip = AudioComponents.AudioSource.Schema.Column<uint>("clip");
    private static readonly ColumnField<uint> SrcState = AudioComponents.AudioSource.Schema.Column<uint>("state");
    private static readonly ColumnField<float> SrcTime = AudioComponents.AudioSource.Schema.Column<float>("time");
    private static readonly ColumnField<uint> SrcFlags = AudioComponents.AudioSource.Schema.Column<uint>("flags");

    private static readonly int GtMatrixOff = CoreComponents.GlobalTransform.Schema.UnmaskedOffset("matrix");

    public AudioRuntime(IHostAudio? backend = null)
    {
        _backend = backend ?? new NullAudioBackend();
    }

    public IHostAudio Backend => _backend;

    /// <summary>Asked for each Spatial voice in every Step; without any, only the walls of Volumes muffle.</summary>
    public ISoundObstacles? Obstacles { get; set; }

    private SourceVoice EnsureEntityVoice(Entity e)
    {
        if (!_entityVoices.TryGetValue(e.Raw, out var voice))
        {
            voice = new SourceVoice(_nextVoiceId++);
            _entityVoices[e.Raw] = voice;
        }
        return voice;
    }

    /// <summary>Starts the voice at <paramref name="offset"/> seconds of its clip, or changes the one that plays.</summary>
    private void Sound(Voice voice, float offset, in AudioVoiceMix mix)
    {
        if (!voice.OnBackend)
        {
            _backend.PlayVoice(voice.Id, unchecked((int)voice.Clip), MathF.Max(0f, offset), in mix);
            voice.OnBackend = true;
        }
        else if (voice.Told != mix)
        {
            _changes.Add(new AudioVoiceChange(voice.Id, mix));
        }
        voice.Told = mix;
    }

    private void Silence(Voice? voice)
    {
        if (voice is not { OnBackend: true }) return;
        _backend.StopVoice(voice.Id);
        voice.OnBackend = false;
    }

    /// <summary>What a sound that is the same everywhere is told.</summary>
    private static AudioVoiceMix Flat(float gain, float pitch, bool loop) => new(gain, gain, 0f, AudioTuning.OpenCutoff, pitch, loop, Spatial: false);

    /// <summary>What a sound at a place is told, or null when it is too far away to be heard.</summary>
    private AudioVoiceMix? SpatialMix(Voice voice, Entity source, in Placing at, float gain, float pitch, bool loop, float dt, out float distance)
    {
        var direction = AudioSpace.Direction(_ears, at.Position, at.RefDistance, out distance);
        if (distance >= at.MaxDistance) return null;
        var near = AudioSpace.Attenuation(distance, at.RefDistance, at.MaxDistance, at.Rolloff);
        var blocked = 1f - (1f - BlockedByWalls(at.Position)) * (1f - BlockedByObstacles(voice, source, at.Position, dt));
        voice.Muffled = blocked;
        gain *= AudioSpace.Through(blocked);
        // The echo fades half as fast, so that what is far away drowns in it.
        var echo = _echoes.Count > 0 ? gain * MathF.Sqrt(near) : 0f;
        var cutoff = AudioSpace.Cutoff(distance, blocked);
        if (_headphones)
        {
            var loudness = gain * near * AudioTuning.HeadsGain;
            return new AudioVoiceMix(loudness, loudness, echo, cutoff, pitch, loop, Spatial: true, Headphones: true, AudioSpace.AroundHead(direction));
        }
        var (left, right) = AudioSpace.Pan(direction);
        return new AudioVoiceMix(gain * near * left, gain * near * right, echo, cutoff, pitch, loop, Spatial: true);
    }

    /// <summary>How much the walls of all Volumes keep a sound at this place from the ears: 0 nothing, 1 like a closed wall.</summary>
    private float BlockedByWalls(Vector3 position)
    {
        var open = 1f;
        // Only a wall between the two counts: with both inside or both outside, their weights are the same.
        foreach (var (room, ears) in _walls) open *= 1f - Math.Clamp(room.Data.Walls, 0f, 1f) * MathF.Abs((float)room.WeightAt(position) - ears);
        return 1f - open;
    }

    /// <summary>
    /// How much obstacles keep a sound at this place from the ears. It is heard from the place and from three points around it, so
    /// that it is half as dull at the edge of a wall. A Step looks at one of these ways, and at all when the voice starts.
    /// </summary>
    private float BlockedByObstacles(Voice voice, Entity source, Vector3 position, float dt)
    {
        const int Ways = 4;
        if (Obstacles is not { } obstacles) return 0f;
        var aside = Vector3.Cross(position - _ears.Position, Vector3.UnitY);
        aside = aside.LengthSquared() > 1e-6f ? Vector3.Normalize(aside) : Vector3.UnitX;
        for (var i = voice.OnBackend ? 1 : Ways; i > 0; i--)
        {
            var way = voice.NextWay;
            voice.NextWay = (way + 1) % Ways;
            var around = position + AudioTuning.SourceRadius * way switch { 1 => aside, 2 => -aside, 3 => Vector3.UnitY, _ => Vector3.Zero };
            // A point in the wall behind the source, or beyond it, does not count: the sound does not get there itself.
            if (way != 0 && obstacles.Blocks(position, around, _listener, source)) around = position;
            var bit = 1u << way;
            voice.BlockedWays = obstacles.Blocks(_ears.Position, around, _listener, source) ? voice.BlockedWays | bit : voice.BlockedWays & ~bit;
        }
        var share = BitOperations.PopCount(voice.BlockedWays) / (float)Ways;
        // At the end it arrives, so that a voice that changes no more is not told anything.
        voice.Blocked = voice.OnBackend && MathF.Abs(share - voice.Blocked) > 0.01f ? voice.Blocked + (share - voice.Blocked) * MathF.Min(1f, dt / AudioTuning.ObstacleTime) : share;
        return voice.Blocked;
    }

    /// <summary>
    /// Finds the rooms that the ears are in, and lets the two loudest sound. A Volume covers the ones before it by its weight, as
    /// everywhere, and one that only has walls covers them with silence. Notes the walls on the way.
    /// </summary>
    private void HearRooms(List<PlacedVolume<AudioVolume>> volumes)
    {
        _echoes.Clear();
        _walls.Clear();
        var uncovered = 1f;
        for (var i = volumes.Count - 1; i >= 0; i--)
        {
            var room = volumes[i];
            if (room.Data is { Echo: <= 0f, Walls: <= 0f }) continue;
            var weight = (float)room.WeightAt(_ears.Position);
            if (room.Data.Walls > 0f) _walls.Add((room, weight));
            var loudness = room.Data.Echo * weight * uncovered;
            if (loudness > 0f)
            {
                var sound = RoomSound.Of(room);
                var alike = _echoes.FindIndex(echo => echo.Sound == sound);
                if (alike >= 0) _echoes[alike] = (sound, _echoes[alike].Loudness + loudness);
                else _echoes.Add((sound, loudness));
            }
            uncovered *= 1f - weight;
        }
        if (!_backend.Heard || (_echoes.Count == 0 && _output == default)) return;

        _echoes.Sort(static (a, b) => b.Loudness.CompareTo(a.Loudness));
        Span<float> loud = [0f, 0f];
        var heard = CollectionsMarshal.AsSpan(_echoes)[..Math.Min(2, _echoes.Count)];
        foreach (var (sound, loudness) in heard)
        {
            if (Array.IndexOf(_rooms, sound) is >= 0 and var slot) loud[slot] = loudness;
        }
        foreach (var (sound, loudness) in heard)
        {
            if (Array.IndexOf(_rooms, sound) >= 0) continue;
            var slot = loud[1] > 0f || (loud[0] == 0f && _output.RoomA <= _output.RoomB) ? 0 : 1;
            var (left, right) = AudioRoom.Click(sound.Seconds, sound.Brightness);
            _backend.SetRoom(slot, left, right);
            _rooms[slot] = sound;
            loud[slot] = loudness;
        }
        var output = new AudioOutput(loud[0], loud[1]);
        if (output != _output) _backend.SetOutput(in output);
        _output = output;
    }

    private void UploadClip(AssetStore store, uint handle, AudioClip clip)
    {
        if (!_backend.Heard) return;
        var generation = store.TryGetGeneration(handle, out var gen) ? gen : 1;
        var reupload = _uploadedClips.TryGetValue(handle, out var existing);
        if (reupload && existing == generation)
            return;
        try
        {
            _backend.LoadClip(unchecked((int)handle), clip.Bytes, clip.Format);
        }
        catch (InvalidOperationException ex)
        {
            throw Undecodable(store, handle, ex.Message);
        }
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
        foreach (var voice in _entityVoices.Values.Concat<Voice>(_transientVoices.Values))
        {
            if (handle is null || voice.Clip == handle) Silence(voice);
        }
        if (handle is not null) return;
        foreach (var (voice, _) in _ending) Silence(voice);
        _ending.Clear();
    }

    private void StepEnding(float dt)
    {
        for (var i = _ending.Count - 1; i >= 0; i--)
        {
            var (voice, seconds) = _ending[i];
            if (seconds > dt)
            {
                _ending[i] = (voice, seconds - dt);
                continue;
            }
            Silence(voice);
            _ending.RemoveAt(i);
        }
    }

    // A backend that decodes later could not say so when the clip was uploaded: fail this Step like the upload would have, and upload again in the next one.
    private void ThrowOnClipFailure(AssetStore store)
    {
        if (_backend.TakeClipFailure() is not { } failure) return;
        var handle = unchecked((uint)failure.ClipId);
        StopVoicesPlaying(handle);
        UnloadClip(handle);
        throw Undecodable(store, handle, failure.Error);
    }

    // The backend knows the clip only by a number.
    private static IcicleError Undecodable(AssetStore store, uint handle, string why) =>
        new(IcicleErrorCodes.BadState, $"Audio clip '{store.GetInfo(handle)?.Ref}' could not be decoded: {why}");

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
    public int VoiceIdForEntity(Entity entity) => EnsureEntityVoice(entity).Id;

    /// <summary>The highest Priority hears, and on a tie the lowest Entity.</summary>
    private static bool Wins(in AudioListener listener, Entity entity, in ListenerCandidate? over) =>
        over is not { } best || listener.Priority > best.Priority || (listener.Priority == best.Priority && entity.Raw < best.Entity.Raw);

    private static ListenerCandidate? PickActiveListener(Action<AudioListenerVisitor> iter)
    {
        ListenerCandidate? best = null;
        iter((in listener, mat, e) =>
        {
            if (listener.Active == AudioListenerActive.Active && Wins(in listener, e, in best))
                best = new ListenerCandidate(e, listener.Priority, listener.Gain, AudioEars.At(mat));
        });
        return best;
    }

    /// <summary>
    /// What every Step does to the sources, wherever they are heard: starts those that play from the beginning, moves each on, and ends
    /// it with its clip.
    /// </summary>
    internal void StepSources(float dt, AssetStore store, MessageReader addedSources, Query sources, MessageWriter finished)
    {
        HashSet<ulong>? newlyAdded = null;
        foreach (var e in addedSources.ReadEntities()) (newlyAdded ??= []).Add(e.Raw);
        if (!sources.Any()) return;

        string? stoppedSource = null;
        sources.ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(AudioComponents.AudioSource, out var sCol)) return;
            var hasGt = chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol);
            var entities = chunk.Entities;
            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                var clipHandle = sCol.Get(SrcClip, row);
                var state = (AudioPlayState)sCol.Get(SrcState, row);
                if (newlyAdded?.Contains(e.Raw) == true &&
                    (sCol.Get(SrcFlags, row) & (uint)AudioSourceFlags.Autoplay) != 0u &&
                    state == AudioPlayState.Stopped &&
                    clipHandle != 0u)
                {
                    state = AudioPlayState.Playing;
                    sCol.Set(SrcState, row, (uint)AudioPlayState.Playing);
                }
                if (state != AudioPlayState.Playing || clipHandle == 0u)
                {
                    if (state == AudioPlayState.Stopped && sCol.Get(SrcTime, row) != 0f) sCol.Set(SrcTime, row, 0f);
                    continue;
                }

                var source = sCol.Get<AudioSource>(row);
                var notFinite = NotFiniteIn(in source, hasGt ? PositionOf(in source, gtCol, row) : Vector3.Zero);
                var clip = store.GetData<AudioClip>(clipHandle);
                var reason = notFinite is null
                    ? clip is null ? UnplayableClip(store, clipHandle) : null
                    : $"its {notFinite} is not a finite number";
                if (reason is not null)
                {
                    sCol.Set(SrcState, row, (uint)AudioPlayState.Stopped);
                    sCol.Set(SrcTime, row, 0f);
                    stoppedSource ??= $"AudioSource on entity {e} was stopped: {reason}.";
                    continue;
                }
                var time = After(source.Time, dt, source.Pitch);
                if (clip is not null && clip.Duration > 0.0 && time >= clip.Duration)
                {
                    if ((source.Flags & AudioSourceFlags.Loop) != 0)
                    {
                        time %= clip.Duration;
                    }
                    else
                    {
                        sCol.Set(SrcState, row, (uint)AudioPlayState.Stopped);
                        sCol.Set(SrcTime, row, 0f);
                        finished.Write(AudioMessages.AudioFinished, new AudioFinished { Entity = e, Clip = clipHandle });
                        continue;
                    }
                }
                sCol.Set(SrcTime, row, (float)time);
            }
        });
        if (stoppedSource is null) return;
        Retakes.RefuseGuess();
        // It is reported once the others have been heard.
        _stoppedSource ??= stoppedSource;
    }

    private static double After(float time, float dt, float pitch) => (double)time + (double)dt * MathF.Max(0.01f, pitch);

    private static Vector3 PositionOf(in AudioSource source, ColumnView globalTransforms, int row)
    {
        if ((source.Flags & AudioSourceFlags.Spatial) == 0) return Vector3.Zero;
        var matrix = globalTransforms.Floats.Slice(row * globalTransforms.StrideWords + GtMatrixOff, 12);
        return new(matrix[3], matrix[7], matrix[11]);
    }

    /// <summary>What every Step does for the ears: starts, changes and stops the voices. The World stays as it is.</summary>
    /// <param name="wentBack"><inheritdoc cref="SystemContext.WentBack" path="/summary"/></param>
    internal void HearStep(
        float dt,
        bool wentBack,
        in AudioMixer mixer,
        AssetStore store,
        MessageReader assetEvents,
        MessageReader removedSources,
        MessageReader finished,
        Query listeners,
        Query sources,
        Query audioVolumes,
        Hierarchy hierarchy,
        LocalPlayer player)
    {
        try
        {
            StepVoices(dt, wentBack, in mixer, store, assetEvents, removedSources, finished, listeners, sources, audioVolumes, hierarchy, player);
        }
        finally
        {
            // Also when the Step reports an error: the voices count as told.
            TellChanges();
        }
    }

    private void StepVoices(
        float dt,
        bool wentBack,
        in AudioMixer mixer,
        AssetStore store,
        MessageReader assetEvents,
        MessageReader removedSources,
        MessageReader finished,
        Query listeners,
        Query sources,
        Query audioVolumes,
        Hierarchy hierarchy,
        LocalPlayer player)
    {
        foreach (var m in assetEvents.Read<AssetEvent>())
        {
            var asset = m.Asset;
            if (m.Event == AssetEventKind.Released)
            {
                UnloadClip(asset);
            }
            else if (m.Event == AssetEventKind.Reloaded)
            {
                var clip = store.GetData<AudioClip>(asset);
                if (clip is not null) UploadClip(store, asset, clip);
            }
        }
        foreach (var e in removedSources.ReadEntities())
        {
            if (_entityVoices.Remove(e.Raw, out var voice)) Silence(voice);
        }

        ListenerCandidate? bestListener = null;
        if (listeners.Any())
        {
            listeners.ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AudioComponents.AudioListener, out var lCol) ||
                    !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol))
                    return;
                var gtFloats = gtCol.Floats; var gtStride = gtCol.StrideWords;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var listener = lCol.Get<AudioListener>(row);
                    if (listener.Active != AudioListenerActive.Active || !player.Sees(listener.Player) || !Wins(in listener, entities[row], in bestListener)) continue;
                    bestListener = new ListenerCandidate(entities[row], listener.Priority, listener.Gain, AudioEars.At(gtFloats.Slice(row * gtStride + GtMatrixOff, 12)));
                }
            });
        }

        var name = "AudioListener";
        if (bestListener is null && WindowCamera.TryFind(hierarchy, player, out var camera, out var at))
            (name, bestListener) = ("Camera", new ListenerCandidate(camera, 0, 1f, AudioEars.At(at)));
        string? unusedListener = null;
        if (bestListener is { } chosen && !(float.IsFinite(chosen.Gain) && IsFinite(chosen.Ears.Position)))
        {
            unusedListener = $"{name} on entity {chosen.Entity} is not used to hear: its {(float.IsFinite(chosen.Gain) ? "position" : "gain")} is not a finite number.";
            bestListener = null;
        }

        var buses = HearFrom(bestListener ?? new ListenerCandidate(Entity.None, 0, 1f, NoEars), audioVolumes.Any() ? AudioVolumes.Collect(audioVolumes) : NoVolumes, in mixer, out var notHeard);

        StepEnding(dt);
        foreach (var end in finished.Read<AudioFinished>())
        {
            if (!_entityVoices.TryGetValue(end.Entity.Raw, out var voice) || voice is not { OnBackend: true, Behind: > 0f }) continue;
            // Twice, because it plays the rest at half its speed at the slowest.
            _ending.Add((voice, 2f * voice.Behind / voice.Pitch));
            _entityVoices.Remove(end.Entity.Raw);
        }
        if (sources.Any())
        {
            sources.ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AudioComponents.AudioSource, out var sCol)) return;
                var hasGt = chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol);
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var e = entities[row];
                    var clipHandle = sCol.Get(SrcClip, row);
                    _entityVoices.TryGetValue(e.Raw, out var voice);
                    if ((AudioPlayState)sCol.Get(SrcState, row) != AudioPlayState.Playing || clipHandle == 0u)
                    {
                        Silence(voice);
                        continue;
                    }
                    if (!_backend.Heard || store.GetData<AudioClip>(clipHandle) is not { } clip) continue;
                    var source = sCol.Get<AudioSource>(row);
                    SoundSource(voice ?? EnsureEntityVoice(e), e, in source, hasGt ? PositionOf(in source, gtCol, row) : Vector3.Zero, store, clip, dt, wentBack, in buses);
                }
            });
        }

        if (_stoppedSource is { } stopped)
        {
            _stoppedSource = null;
            throw new IcicleError(IcicleErrorCodes.BadState, stopped);
        }
        ThrowOnClipFailure(store);
        StepTransients(dt, in buses, store);
        // In every Step until it is corrected, so it comes after everything else.
        if ((unusedListener ?? notHeard) is { } uncorrected) throw new IcicleError(IcicleErrorCodes.BadState, uncorrected);
    }

    /// <summary>
    /// Puts the ears somewhere: finds the rooms and walls around them, and how loud the buses are there. What is not a finite
    /// number counts for nothing, and <paramref name="error"/> says so.
    /// </summary>
    private Buses HearFrom(in ListenerCandidate listener, List<PlacedVolume<AudioVolume>> volumes, in AudioMixer mixer, out string? error)
    {
        (_listener, _ears, _earsGain, _headphones) = (listener.Entity, listener.Ears, listener.Gain, mixer.Headphones);
        var broken = volumes.FirstOrDefault(static volume => !volume.Data.HasFiniteRoom);
        if (broken is not null) volumes.RemoveAll(static volume => !volume.Data.HasFiniteRoom);
        _volumesAroundEars = volumes.Count > 0 ? AudioVolumes.EvaluateMultipliers(volumes, _ears.Position) : null;
        HearRooms(volumes);

        error = null;
        var buses = new Buses(mixer, _volumesAroundEars, _earsGain);
        for (var bus = AudioBus.Master; bus <= AudioBus.Ui; bus++)
        {
            if (float.IsFinite(buses.GainOf(bus))) continue;
            buses = buses with { Mixer = buses.Mixer with { Muted = buses.Mixer.Muted | AudioBuses.MaskOf(bus) } };
            error ??= $"Audio bus \"{bus.ToWireName()}\" is silent: its gain, from icicle.AudioMixer and every icicle.AudioVolume around the listener, is not a finite number.";
        }
        if (broken is not null) error ??= $"AudioVolume on entity {broken.Entity} does nothing: its echo, echoTime, echoBrightness or walls is not a finite number.";
        return buses;
    }

    /// <summary>The field of a source that is not a finite number. Backends disagree on such a number, and Web Audio throws in the middle of a call.</summary>
    private static string? NotFiniteIn(in AudioSource source, Vector3 position) =>
        !float.IsFinite(source.Gain) ? "gain" :
        !float.IsFinite(source.Pitch) ? "pitch" :
        !float.IsFinite(source.Time) ? "time" :
        (source.Flags & AudioSourceFlags.Spatial) == 0 ? null :
        !IsFinite(position) ? "position" :
        !float.IsFinite(source.RefDistance) ? "refDistance" :
        !float.IsFinite(source.MaxDistance) ? "maxDistance" :
        !float.IsFinite(source.Rolloff) ? "rolloff" :
        !float.IsFinite(source.Doppler) ? "doppler" : null;

    /// <summary>Has the ears hear a source that has gone on to its Time within <paramref name="dt"/> seconds.</summary>
    private void SoundSource(SourceVoice voice, Entity entity, in AudioSource source, Vector3 position, AssetStore store, AudioClip clip, float dt, bool wentBack, in Buses buses)
    {
        var (spatial, loop) = ((source.Flags & AudioSourceFlags.Spatial) != 0, (source.Flags & AudioSourceFlags.Loop) != 0);
        var pitch = MathF.Max(0.01f, source.Pitch);
        var gain = (source.Flags & AudioSourceFlags.Muted) != 0 ? 0f : source.Gain * buses.GainOf(source.Bus);
        var distance = float.NaN;
        if ((spatial ? SpatialMix(voice, entity, new Placing(position, source.RefDistance, source.MaxDistance, source.Rolloff), gain, pitch, loop, dt, out distance) : Flat(gain, pitch, loop)) is not { } mix)
        {
            Silence(voice);
            return;
        }

        UploadClip(store, source.Clip, clip);
        var expected = After(voice.Time, dt, source.Pitch);
        if (loop && clip.Duration > 0.0) expected %= clip.Duration;
        // Another Time than that was written by the game, and the sound follows it. One that began a little earlier or later than was guessed goes on.
        var isAnother = (float)expected != source.Time && !(wentBack && MathF.Abs((float)expected - source.Time) < AudioTuning.Unnoticed);
        if (voice.Clip != source.Clip || isAnother) Silence(voice);
        (voice.Clip, voice.Time, voice.Pitch) = (source.Clip, source.Time, pitch);
        if (!voice.OnBackend)
        {
            voice.Behind = 0f;
        }
        else if (spatial && source.Doppler > 0f)
        {
            // Only the ears hear it: the Time of the World goes on as it does without them.
            var rate = AudioSpace.Doppler(source.Doppler, voice.Distance, distance, dt);
            mix = mix with { Pitch = Math.Clamp(pitch * rate, 0.01f, 16f) };
            voice.Behind += dt * pitch * (1f - rate);
        }
        voice.Distance = distance;
        Sound(voice, (float)(source.Time - (double)dt * pitch), in mix);
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private void StepTransients(float dt, in Buses buses, AssetStore store)
    {
        if (_transientVoices.Count == 0) return;
        _transientIdsScratch.Clear();
        foreach (var id in _transientVoices.Keys) _transientIdsScratch.Add(id);

        for (var i = 0; i < _transientIdsScratch.Count; i++)
        {
            var id = _transientIdsScratch[i];
            if (!_transientVoices.TryGetValue(id, out var v)) continue;
            var clip = store.GetData<AudioClip>(v.Clip);
            var time = (double)v.Time + (double)dt * v.Pitch;
            v.Time = (float)time;
            if (clip is null)
            {
                if (UnplayableClip(store, v.Clip, v.ClipRef) is not { } reason) continue;
                _transientVoices.Remove(id);
                throw new IcicleError(IcicleErrorCodes.BadState, $"Transient audio voice {id} was removed: {reason}.");
            }

            if (!_backend.Heard) continue;
            SoundTransient(v, store, clip, (float)(time - (double)dt * v.Pitch), v.Gain * buses.GainOf(v.Bus), dt);

            if (clip.Duration > 0.0)
            {
                if (v.Loop)
                {
                    v.Time = (float)(time % clip.Duration);
                }
                else if (time >= clip.Duration)
                {
                    Silence(v);
                    _transientVoices.Remove(id);
                }
            }
        }
    }

    private void SoundTransient(TransientVoice voice, AssetStore store, AudioClip clip, float offset, float gain, float dt)
    {
        if ((voice.At is { } at ? SpatialMix(voice, Entity.None, in at, gain, voice.Pitch, voice.Loop, dt, out _) : Flat(gain, voice.Pitch, voice.Loop)) is not { } mix)
        {
            Silence(voice);
            return;
        }
        UploadClip(store, voice.Clip, clip);
        Sound(voice, offset, in mix);
    }

    private TransientVoice NewTransient(in TransientPlayOptions options)
    {
        // Backends disagree on such a number, and Web Audio throws in the middle of a call.
        var notFinite = !float.IsFinite(options.Gain) ? "gain" : !float.IsFinite(options.Pitch) ? "pitch" : !IsFinite(options.Position ?? default) ? "position" : null;
        var clip = options.Store.GetInfo(options.ClipHandle)?.Ref ?? string.Empty;
        if (notFinite is not null) throw new IcicleError(IcicleErrorCodes.BadState, $"The sound \"{clip}\" was not played: its {notFinite} is not a finite number.");
        return new TransientVoice(_nextVoiceId++, in options, clip);
    }

    /// <summary>Starts a sound without an Entity: at once when its clip is loaded, and otherwise in the Step that finds it loaded.</summary>
    public TransientPlayResult PlayTransient(in TransientPlayOptions options)
    {
        var voice = NewTransient(in options);
        if (!_paused && _backend.Heard && options.Store.GetData<AudioClip>(options.ClipHandle) is { } clip)
        {
            // The next Step reports a bus whose gain is not finite.
            var gain = options.Gain * new Buses(options.Mixer, _volumesAroundEars, _earsGain).GainOf(options.Bus);
            SoundTransient(voice, options.Store, clip, voice.Time, float.IsFinite(gain) ? gain : 0f, dt: 0f);
        }
        _transientVoices[voice.Id] = voice;
        return new TransientPlayResult(voice.Id, voice.ClipRef);
    }

    /// <summary>Stops Entity AudioSources and/or transient voices matching <paramref name="filter"/> (Entity 0 never matches transients).</summary>
    public int StopMatching(World world, in AudioStopFilter filter)
    {
        ArgumentNullException.ThrowIfNull(world);
        var stopped = 0;
        var toStop = new List<(Entity Entity, AudioSource Source)>();
        var entityFilter = filter.Entity;
        var voiceIdFilter = filter.VoiceId;
        var busFilter = filter.Bus;

        world.Query(new QuerySpec([QueryTerm.Read(AudioComponents.AudioSource)])).ForEach((e, row) =>
        {
            var src = row.Get(AudioComponents.AudioSource);
            if (src.State == AudioPlayState.Stopped) return;
            if (entityFilter.HasValue && e != entityFilter.Value) return;
            _entityVoices.TryGetValue(e.Raw, out var existing);
            if (voiceIdFilter.HasValue && existing?.Id != voiceIdFilter.Value) return;
            if (busFilter is not null && src.Bus != busFilter) return;
            toStop.Add((e, src));
        });

        foreach (var (e, src) in toStop)
        {
            world.Set(e, src with { State = AudioPlayState.Stopped, Time = 0f });
            if (_entityVoices.Remove(e.Raw, out var existing)) Silence(existing);
            stopped++;
        }

        if (!entityFilter.HasValue)
        {
            foreach (var (id, v) in _transientVoices.ToArray())
            {
                if (voiceIdFilter.HasValue && id != voiceIdFilter.Value) continue;
                if (busFilter is not null && v.Bus != busFilter) continue;
                Silence(v);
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
        if (_entityVoices.TryGetValue(entity.Raw, out var existing)) Silence(existing);
    }

    /// <summary>Produces the deterministic <c>audio.status</c> snapshot for Inspection Protocol clients.</summary>
    public AudioStatusResult Status(World world, AssetStore store, in AudioMixer mixer)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(store);

        var buses = new AudioBusStatus[AudioBuses.AllNames.Length];
        for (var i = 0; i < AudioBuses.AllNames.Length; i++)
        {
            var bus = (AudioBus)i;
            var gain = mixer.GainOf(bus);
            var muted = (mixer.Muted & AudioBuses.MaskOf(bus)) != 0;
            buses[i] = new AudioBusStatus(bus.ToWireName(), gain, muted, AudioMath.BusGainOf(in mixer, bus));
        }

        StepPreviews();
        var player = world.Resource<LocalPlayer>();
        var picked = _listenedAt is not null ? new ListenerCandidate(Entity.None, 0, _earsGain, _ears) : PickActiveListener(visit =>
        {
            world.Query(new QuerySpec([QueryTerm.Read(AudioComponents.AudioListener), QueryTerm.Read(CoreComponents.GlobalTransform)]))
                .ForEach((e, row) =>
                {
                    var l = row.Get(AudioComponents.AudioListener);
                    if (player.Sees(l.Player)) visit(in l, TransformMath.CurrentGlobalMatrix(world, e), e);
                });
        });

        if (picked is null && WindowCamera.TryFind(world, player, out var camera, out var at)) picked = new ListenerCandidate(camera, 0, 1f, AudioEars.At(at));
        AudioListenerStatus? listener = picked is { } p
            ? new AudioListenerStatus(p.Entity.IsNone ? null : p.Entity.Raw, p.Ears.Position, -p.Ears.Back, p.Ears.Up, p.Priority, p.Gain)
            : null;

        var activeVoices = new List<AudioVoiceInfo>();
        world.Query(new QuerySpec([QueryTerm.Read(AudioComponents.AudioSource)])).ForEach((e, row) =>
        {
            var src = row.Get(AudioComponents.AudioSource);
            _entityVoices.TryGetValue(e.Raw, out var voice);
            if (src.State == AudioPlayState.Stopped && voice is not { OnBackend: true }) return;
            var clipRef = src.Clip == 0u ? string.Empty : (store.GetInfo(src.Clip)?.Ref ?? string.Empty);
            activeVoices.Add(new AudioVoiceInfo(
                voice?.Id ?? 0,
                e.Raw,
                clipRef,
                src.Bus.ToWireName(),
                (voice is { OnBackend: true } ? AudioPlayState.Playing : src.State).ToWireName(),
                voice is { OnBackend: true } ? voice.Time : src.Time,
                src.Gain,
                src.Pitch,
                (src.Flags & AudioSourceFlags.Loop) != 0,
                (src.Flags & AudioSourceFlags.Spatial) != 0,
                HeardOf(voice)));
        });

        foreach (var v in _transientVoices.Values)
        {
            activeVoices.Add(new AudioVoiceInfo(
                v.Id,
                null,
                v.ClipRef,
                v.Bus.ToWireName(),
                "playing",
                v.Time,
                v.Gain,
                v.Pitch,
                v.Loop,
                v.At is not null,
                HeardOf(v)));
        }

        return new AudioStatusResult(
            _backend.Backend,
            _backend.State,
            _backend.SampleRate,
            buses,
            listener,
            [.. _echoes.OrderByDescending(static echo => echo.Loudness).Take(2).Select(static echo => new AudioRoomStatus(echo.Sound.Seconds, echo.Sound.Brightness, echo.Loudness))],
            activeVoices,
            _uploadedClips.Count);

        static AudioHeardStatus? HeardOf(Voice? voice) => voice is { OnBackend: true, Told: var told }
            ? new AudioHeardStatus(told.Left, told.Spatial ? told.Right : told.Left, told.Echo, told.Cutoff, voice.Muffled)
            : null;
    }

    public void Dispose()
    {
        StopVoicesPlaying(null);
        _entityVoices.Clear();
        _transientVoices.Clear();
        _uploadedClips.Clear();
        _backend.Dispose();
    }
}
