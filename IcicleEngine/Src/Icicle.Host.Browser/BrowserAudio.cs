using System.Globalization;
using Icicle.Core;

namespace Icicle.Host.Browser;

/// <summary>Web Audio <see cref="IHostAudio"/> backend with a context created on first use and HRTF panning. It decodes after <see cref="LoadClip"/> has returned.</summary>
public sealed class BrowserAudio : IHostAudio
{
    private readonly IBrowserBridge _bridge;
    private int _audioId;
    private bool _disposed;

    public BrowserAudio(IBrowserBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        _bridge = bridge;
        _audioId = _bridge.AudioCreate();
    }

    public string Backend => "webaudio";

    public AudioBackendState State
    {
        get
        {
            if (_disposed) return AudioBackendState.Closed;
            return _bridge.AudioGetState(_audioId) switch
            {
                "running" => AudioBackendState.Running,
                "suspended" => AudioBackendState.Suspended,
                "closed" => AudioBackendState.Closed,
                _ => AudioBackendState.Headless,
            };
        }
    }

    public int SampleRate => _disposed ? 0 : _bridge.AudioGetSampleRate(_audioId);

    public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format)
    {
        if (_disposed) return;
        _bridge.AudioLoadClip(_audioId, clipId, bytes);
    }

    public AudioClipFailure? TakeClipFailure()
    {
        if (_disposed || _bridge.AudioTakeClipFailure(_audioId) is not { } failure) return null;
        var parts = failure.Split(' ', 2);
        return new AudioClipFailure(int.Parse(parts[0], CultureInfo.InvariantCulture), parts[1]);
    }

    public void UnloadClip(int clipId)
    {
        if (_disposed) return;
        _bridge.AudioUnloadClip(_audioId, clipId);
    }

    public void PlayVoice(int voiceId, in AudioVoiceParams p)
    {
        if (_disposed) return;
        if (!_bridge.AudioPlayVoice(
                _audioId, voiceId, p.ClipId, p.Gain, p.Pitch, p.Loop, p.Offset, p.Spatial,
                p.Position.X, p.Position.Y, p.Position.Z, p.RefDistance, p.MaxDistance, p.Rolloff))
        {
            throw new InvalidOperationException($"Web Audio could not start audio voice {voiceId}: clip {p.ClipId} is not loaded.");
        }
    }

    public void UpdateVoice(int voiceId, in AudioVoiceUpdate p)
    {
        if (_disposed) return;
        _bridge.AudioUpdateVoice(
            _audioId, voiceId, p.Gain, p.Pitch, p.Loop, p.Spatial,
            p.Position.X, p.Position.Y, p.Position.Z, p.RefDistance, p.MaxDistance, p.Rolloff);
    }

    public void StopVoice(int voiceId)
    {
        if (_disposed) return;
        _bridge.AudioStopVoice(_audioId, voiceId);
    }

    public void SetListener(in AudioListenerPose pose)
    {
        if (_disposed) return;
        _bridge.AudioSetListener(
            _audioId,
            pose.Position.X, pose.Position.Y, pose.Position.Z,
            pose.Forward.X, pose.Forward.Y, pose.Forward.Z,
            pose.Up.X, pose.Up.Y, pose.Up.Z,
            pose.Gain);
    }

    public void Resume()
    {
        if (_disposed) return;
        _bridge.AudioResume(_audioId);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var id = _audioId;
        _audioId = 0;
        if (id != 0) _bridge.AudioDispose(id);
    }
}
