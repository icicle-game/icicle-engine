using Icicle.Core;

namespace Icicle.Host.Desktop;

/// <summary>Native miniaudio 48 kHz stereo <see cref="IHostAudio"/> backed by <c>icicle_desktop_audio_*</c>.</summary>
public sealed class DesktopAudio : IHostAudio
{
    private readonly IDesktopNativeAddon _addon;
    private ulong _handle;

    private DesktopAudio(IDesktopNativeAddon addon, ulong handle)
    {
        _addon = addon;
        _handle = handle;
    }

    public static DesktopAudio? Create(IDesktopNativeAddon? addon = null, bool headlessNull = false)
    {
        var native = addon ?? DesktopNativeAddon.Load();
        var handle = native.AudioCreate(headlessNull);
        return handle == 0UL ? null : new DesktopAudio(native, handle);
    }

    public string Backend => "miniaudio";

    public AudioBackendState State
    {
        get
        {
            var h = Volatile.Read(ref _handle);
            if (h == 0UL) return AudioBackendState.Closed;
            return _addon.AudioGetState(h) switch
            {
                2 => AudioBackendState.Running,
                1 => AudioBackendState.Headless,
                _ => AudioBackendState.Closed,
            };
        }
    }

    public int SampleRate
    {
        get
        {
            var h = Volatile.Read(ref _handle);
            return h == 0UL ? 0 : (int)_addon.AudioGetSampleRate(h);
        }
    }

    public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0UL) return;
        _addon.AudioLoadClip(h, (uint)clipId, bytes);
    }

    /// <summary>Loads an audio clip and returns whether miniaudio decoded it successfully.</summary>
    public bool TryLoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format)
    {
        var h = Volatile.Read(ref _handle);
        return h != 0UL && _addon.AudioLoadClip(h, (uint)clipId, bytes);
    }

    public void UnloadClip(int clipId)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0UL) return;
        _addon.AudioUnloadClip(h, (uint)clipId);
    }

    public void PlayVoice(int voiceId, in AudioVoiceParams parameters)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0UL) return;
        var pos = parameters.Position ?? (0f, 0f, 0f);
        _addon.AudioPlayVoice(
            h,
            (uint)voiceId,
            (uint)parameters.ClipId,
            parameters.Gain,
            parameters.Pitch,
            parameters.Loop,
            parameters.Offset,
            parameters.Spatial,
            pos.X, pos.Y, pos.Z,
            parameters.RefDistance ?? 1f,
            parameters.MaxDistance ?? 100f,
            parameters.Rolloff ?? 1f);
    }

    /// <summary>Starts a voice and returns whether playback succeeded (false if clip id is unknown).</summary>
    public bool TryPlayVoice(int voiceId, in AudioVoiceParams parameters)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0UL) return false;
        var pos = parameters.Position ?? (0f, 0f, 0f);
        return _addon.AudioPlayVoice(
            h,
            (uint)voiceId,
            (uint)parameters.ClipId,
            parameters.Gain,
            parameters.Pitch,
            parameters.Loop,
            parameters.Offset,
            parameters.Spatial,
            pos.X, pos.Y, pos.Z,
            parameters.RefDistance ?? 1f,
            parameters.MaxDistance ?? 100f,
            parameters.Rolloff ?? 1f);
    }

    public void UpdateVoice(int voiceId, in AudioVoiceUpdate update)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0UL) return;
        var pos = update.Position ?? (0f, 0f, 0f);
        _addon.AudioUpdateVoice(
            h,
            (uint)voiceId,
            update.Gain,
            update.Pitch,
            update.Loop,
            update.Spatial,
            pos.X, pos.Y, pos.Z,
            update.RefDistance ?? 1f,
            update.MaxDistance ?? 100f,
            update.Rolloff ?? 1f);
    }

    public void StopVoice(int voiceId)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0UL) return;
        _addon.AudioStopVoice(h, (uint)voiceId);
    }

    public void SetListener(in AudioListenerPose pose)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0UL) return;
        _addon.AudioSetListener(
            h,
            pose.Position.X, pose.Position.Y, pose.Position.Z,
            pose.Forward.X, pose.Forward.Y, pose.Forward.Z,
            pose.Up.X, pose.Up.Y, pose.Up.Z,
            pose.Gain);
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0UL);
        if (h != 0UL)
            _addon.AudioDestroy(h);
    }
}
