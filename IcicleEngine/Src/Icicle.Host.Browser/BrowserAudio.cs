using Icicle.Core;

namespace Icicle.Host.Browser;

/// <summary>Web Audio <see cref="IHostAudio"/> backend with lazy context creation, pending play coalescing, and HRTF panning.</summary>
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

    public void UnloadClip(int clipId)
    {
        if (_disposed) return;
        _bridge.AudioUnloadClip(_audioId, clipId);
    }

    public void PlayVoice(int voiceId, in AudioVoiceParams parameters)
    {
        if (_disposed) return;
        var hasPos = parameters.Position.HasValue;
        var pos = parameters.Position.GetValueOrDefault();
        _bridge.AudioPlayVoice(
            _audioId,
            voiceId,
            parameters.ClipId,
            parameters.Gain,
            parameters.Pitch,
            parameters.Loop,
            parameters.Offset,
            parameters.Spatial,
            hasPos ? pos.X : float.NaN,
            hasPos ? pos.Y : float.NaN,
            hasPos ? pos.Z : float.NaN,
            parameters.RefDistance ?? float.NaN,
            parameters.MaxDistance ?? float.NaN,
            parameters.Rolloff ?? float.NaN);
    }

    public void UpdateVoice(int voiceId, in AudioVoiceUpdate update)
    {
        if (_disposed) return;
        var hasPos = update.Position.HasValue;
        var pos = update.Position.GetValueOrDefault();
        _bridge.AudioUpdateVoice(
            _audioId,
            voiceId,
            update.Gain,
            update.Pitch,
            update.Loop,
            update.Spatial,
            hasPos ? pos.X : float.NaN,
            hasPos ? pos.Y : float.NaN,
            hasPos ? pos.Z : float.NaN,
            update.RefDistance ?? float.NaN,
            update.MaxDistance ?? float.NaN,
            update.Rolloff ?? float.NaN);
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
