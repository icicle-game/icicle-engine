using Icicle.Core;

namespace Icicle.Audio.Tests;

/// <summary>Keeps every call that it gets.</summary>
internal sealed class FakeAudioBackend : IHostAudio
{
    private AudioBackendState _state;

    public FakeAudioBackend(AudioBackendState initialState = AudioBackendState.Running, int sampleRate = 48_000)
    {
        _state = initialState;
        SampleRate = sampleRate;
    }

    public Dictionary<int, (int ByteLength, AudioFormat Format)> Clips { get; } = [];
    public List<int> LoadClipCalls { get; } = [];
    public List<int> UnloadClipCalls { get; } = [];
    public List<(int VoiceId, int ClipId, float Offset, AudioVoiceMix Mix)> Played { get; } = [];
    public List<(int VoiceId, AudioVoiceMix Mix)> Updated { get; } = [];
    public List<int> Stopped { get; } = [];
    /// <summary>The rooms it was given, by the length of what each ear hears.</summary>
    public List<(int Room, int Left, int Right)> Rooms { get; } = [];
    public List<AudioOutput> Outputs { get; } = [];
    public bool IsDisposed { get; private set; }
    public int ResumeCalls { get; private set; }

    public string Backend => "fake";
    public AudioBackendState State => _state;
    public int SampleRate { get; }

    public bool Heard { get; set; } = true;
    public bool FailLoad { get; set; }
    public bool FailPlay { get; set; }
    public Queue<AudioClipFailure> LateFailures { get; } = [];
    public AudioClipFailure? TakeClipFailure() => LateFailures.TryDequeue(out var failure) ? failure : null;

    public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format)
    {
        LoadClipCalls.Add(clipId);
        if (FailLoad) throw new InvalidOperationException($"cannot decode clip {clipId}");
        Clips[clipId] = (bytes.Length, format);
    }

    public void UnloadClip(int clipId)
    {
        Clips.Remove(clipId);
        UnloadClipCalls.Add(clipId);
    }

    public void PlayVoice(int voiceId, int clipId, float offset, in AudioVoiceMix mix)
    {
        if (FailPlay) throw new InvalidOperationException($"cannot start voice {voiceId}");
        Played.Add((voiceId, clipId, offset, mix));
    }
    public void UpdateVoices(ReadOnlySpan<AudioVoiceChange> changes)
    {
        foreach (var (voiceId, mix) in changes) Updated.Add((voiceId, mix));
    }
    public void StopVoice(int voiceId) => Stopped.Add(voiceId);
    public void SetRoom(int room, float[] left, float[] right) => Rooms.Add((room, left.Length, right.Length));
    public void SetOutput(in AudioOutput output) => Outputs.Add(output);

    public void Resume()
    {
        ResumeCalls++;
        if (_state == AudioBackendState.Suspended)
            _state = AudioBackendState.Running;
    }

    public void Dispose() => IsDisposed = true;
}
