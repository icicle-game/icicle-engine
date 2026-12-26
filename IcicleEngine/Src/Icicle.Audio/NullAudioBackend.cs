using Icicle.Core;

namespace Icicle.Audio;

/// <summary>
/// Headless deterministic <see cref="IHostAudio"/> fallback tracking bounded live state and call counts
/// without retaining unbounded per-frame history.
/// </summary>
public sealed class NullAudioBackend : IHostAudio
{
    private readonly Dictionary<int, (int ByteLength, AudioFormat Format)> _loadedClips = [];
    private readonly Dictionary<int, AudioVoiceParams> _activeVoices = [];

    public string Backend => "null";
    public AudioBackendState State => AudioBackendState.Headless;
    public int SampleRate => 0;

    public IReadOnlyDictionary<int, (int ByteLength, AudioFormat Format)> LoadedClips => _loadedClips;
    public IReadOnlyDictionary<int, AudioVoiceParams> ActiveVoices => _activeVoices;
    public AudioListenerPose Listener { get; private set; } = new((0f, 0f, 0f), (0f, 0f, -1f), (0f, 1f, 0f), 1f);
    public bool IsDisposed { get; private set; }

    public int LoadClipCount { get; private set; }
    public int UnloadClipCount { get; private set; }
    public int PlayVoiceCount { get; private set; }
    public int UpdateVoiceCount { get; private set; }
    public int StopVoiceCount { get; private set; }
    public int SetListenerCount { get; private set; }
    public int ResumeCount { get; private set; }

    public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format)
    {
        _loadedClips[clipId] = (bytes.Length, format);
        LoadClipCount++;
    }

    public void UnloadClip(int clipId)
    {
        _loadedClips.Remove(clipId);
        UnloadClipCount++;
    }

    public void PlayVoice(int voiceId, in AudioVoiceParams parameters)
    {
        if (!_loadedClips.ContainsKey(parameters.ClipId))
            throw new InvalidOperationException($"Cannot start audio voice {voiceId}: clip {parameters.ClipId} is not loaded.");
        _activeVoices[voiceId] = parameters;
        PlayVoiceCount++;
    }

    public void UpdateVoice(int voiceId, in AudioVoiceUpdate update)
    {
        if (_activeVoices.TryGetValue(voiceId, out var current))
        {
            _activeVoices[voiceId] = current with
            {
                Gain = update.Gain,
                Pitch = update.Pitch,
                Loop = update.Loop,
                Spatial = update.Spatial,
                Position = update.Position,
                RefDistance = update.RefDistance,
                MaxDistance = update.MaxDistance,
                Rolloff = update.Rolloff,
            };
        }
        UpdateVoiceCount++;
    }

    public void StopVoice(int voiceId)
    {
        _activeVoices.Remove(voiceId);
        StopVoiceCount++;
    }

    public void SetListener(in AudioListenerPose pose)
    {
        Listener = pose;
        SetListenerCount++;
    }

    public void Resume() => ResumeCount++;

    public void Dispose()
    {
        _activeVoices.Clear();
        _loadedClips.Clear();
        IsDisposed = true;
    }
}
