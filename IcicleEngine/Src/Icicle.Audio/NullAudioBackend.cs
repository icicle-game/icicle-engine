using Icicle.Core;

namespace Icicle.Audio;

/// <summary>The output of a World that nobody hears: it keeps what is loaded and what plays, and makes no sound.</summary>
public sealed class NullAudioBackend : IHostAudio
{
    private readonly Dictionary<int, (int ByteLength, AudioFormat Format)> _loadedClips = [];
    private readonly Dictionary<int, (int ClipId, AudioVoiceMix Mix)> _activeVoices = [];

    public string Backend => "null";
    public AudioBackendState State => AudioBackendState.Headless;
    public int SampleRate => 0;

    public IReadOnlyDictionary<int, (int ByteLength, AudioFormat Format)> LoadedClips => _loadedClips;
    public IReadOnlyDictionary<int, (int ClipId, AudioVoiceMix Mix)> ActiveVoices => _activeVoices;

    public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format) => _loadedClips[clipId] = (bytes.Length, format);

    public void UnloadClip(int clipId) => _loadedClips.Remove(clipId);

    public void PlayVoice(int voiceId, int clipId, float offset, in AudioVoiceMix mix)
    {
        if (!_loadedClips.ContainsKey(clipId))
            throw new InvalidOperationException($"Cannot start audio voice {voiceId}: clip {clipId} is not loaded.");
        _activeVoices[voiceId] = (clipId, mix);
    }

    public void UpdateVoices(ReadOnlySpan<AudioVoiceChange> changes)
    {
        foreach (var (voiceId, mix) in changes)
        {
            if (_activeVoices.TryGetValue(voiceId, out var voice)) _activeVoices[voiceId] = voice with { Mix = mix };
        }
    }

    public void StopVoice(int voiceId) => _activeVoices.Remove(voiceId);

    public void SetRoom(int room, float[] left, float[] right) { }

    public void SetOutput(in AudioOutput output) { }

    public void Dispose()
    {
        _activeVoices.Clear();
        _loadedClips.Clear();
    }
}
