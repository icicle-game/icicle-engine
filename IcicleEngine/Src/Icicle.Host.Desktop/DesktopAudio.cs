using Icicle.Core;

namespace Icicle.Host.Desktop;

/// <summary>Native miniaudio 48 kHz stereo <see cref="IHostAudio"/> backed by <c>icicle_desktop_audio_*</c>.</summary>
public sealed class DesktopAudio : IHostAudio
{
    private readonly IDesktopNativeAddon _addon;
    private readonly DesktopWindowThread? _thread;
    private ulong _handle;

    private DesktopAudio(IDesktopNativeAddon addon, ulong handle, DesktopWindowThread? thread)
    {
        _addon = addon;
        _handle = handle;
        _thread = thread;
    }

    public static DesktopAudio? Create(IDesktopNativeAddon? addon = null, bool headlessNull = false) =>
        Create(addon, headlessNull, thread: null);

    internal static DesktopAudio? Create(IDesktopNativeAddon? addon, bool headlessNull, DesktopWindowThread? thread)
    {
        (IDesktopNativeAddon Native, ulong Handle) open()
        {
            var native = addon ?? DesktopNativeAddon.Load();
            return (native, native.AudioCreate(headlessNull));
        }

        var (native, handle) = thread is not null ? thread.Invoke(open) : open();
        return handle == 0UL ? null : new DesktopAudio(native, handle, thread);
    }

    public string Backend => "miniaudio";

    public AudioBackendState State
    {
        get
        {
            if (Volatile.Read(ref _handle) == 0UL) return AudioBackendState.Closed;
            return RunOnThread(() =>
            {
                var h = Volatile.Read(ref _handle);
                if (h == 0UL) return AudioBackendState.Closed;
                return _addon.AudioGetState(h) switch
                {
                    2 => AudioBackendState.Running,
                    1 => AudioBackendState.Headless,
                    _ => AudioBackendState.Closed,
                };
            });
        }
    }

    public int SampleRate
    {
        get
        {
            if (Volatile.Read(ref _handle) == 0UL) return 0;
            return RunOnThread(() =>
            {
                var h = Volatile.Read(ref _handle);
                return h == 0UL ? 0 : (int)_addon.AudioGetSampleRate(h);
            });
        }
    }

    /// <summary>Decodes an audio clip; throws when miniaudio cannot decode it (a closed backend ignores the call).</summary>
    public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format)
    {
        if (!TryLoadClip(clipId, bytes, format) && Volatile.Read(ref _handle) != 0UL)
            throw new InvalidOperationException($"miniaudio could not decode audio clip {clipId} ({format}, {bytes.Length} bytes).");
    }

    /// <summary>Loads an audio clip and returns whether miniaudio decoded it successfully.</summary>
    public bool TryLoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format)
    {
        var h = Volatile.Read(ref _handle);
        if (h == 0UL) return false;
        if (_thread is null || _thread.IsCurrentThread)
            return _addon.AudioLoadClip(h, (uint)clipId, bytes);
        var copy = bytes.ToArray();
        return _thread.Invoke(() =>
        {
            var cur = Volatile.Read(ref _handle);
            return cur != 0UL && _addon.AudioLoadClip(cur, (uint)clipId, copy);
        });
    }

    public void UnloadClip(int clipId)
    {
        if (Volatile.Read(ref _handle) == 0UL) return;
        RunOnThread(() =>
        {
            var h = Volatile.Read(ref _handle);
            if (h != 0UL) _addon.AudioUnloadClip(h, (uint)clipId);
        });
    }

    /// <summary>Starts a voice; throws when miniaudio cannot start it (a closed backend ignores the call).</summary>
    public void PlayVoice(int voiceId, in AudioVoiceParams parameters)
    {
        if (!TryPlayVoice(voiceId, in parameters) && Volatile.Read(ref _handle) != 0UL)
            throw new InvalidOperationException($"miniaudio could not start audio voice {voiceId}: clip {parameters.ClipId} is not loaded.");
    }

    /// <summary>Starts a voice and returns whether playback succeeded (false if clip id is unknown).</summary>
    public bool TryPlayVoice(int voiceId, in AudioVoiceParams parameters)
    {
        if (Volatile.Read(ref _handle) == 0UL) return false;
        var p = parameters;
        return RunOnThread(() =>
        {
            var h = Volatile.Read(ref _handle);
            if (h == 0UL) return false;
            var pos = p.Position ?? (0f, 0f, 0f);
            return _addon.AudioPlayVoice(
                h,
                (uint)voiceId,
                (uint)p.ClipId,
                p.Gain,
                p.Pitch,
                p.Loop,
                p.Offset,
                p.Spatial,
                pos.X, pos.Y, pos.Z,
                p.RefDistance ?? 1f,
                p.MaxDistance ?? 100f,
                p.Rolloff ?? 1f);
        });
    }

    public void UpdateVoice(int voiceId, in AudioVoiceUpdate update)
    {
        if (Volatile.Read(ref _handle) == 0UL) return;
        var u = update;
        RunOnThread(() =>
        {
            var h = Volatile.Read(ref _handle);
            if (h == 0UL) return;
            var pos = u.Position ?? (0f, 0f, 0f);
            _addon.AudioUpdateVoice(
                h,
                (uint)voiceId,
                u.Gain,
                u.Pitch,
                u.Loop,
                u.Spatial,
                pos.X, pos.Y, pos.Z,
                u.RefDistance ?? 1f,
                u.MaxDistance ?? 100f,
                u.Rolloff ?? 1f);
        });
    }

    public void StopVoice(int voiceId)
    {
        if (Volatile.Read(ref _handle) == 0UL) return;
        RunOnThread(() =>
        {
            var h = Volatile.Read(ref _handle);
            if (h != 0UL) _addon.AudioStopVoice(h, (uint)voiceId);
        });
    }

    public void SetListener(in AudioListenerPose pose)
    {
        if (Volatile.Read(ref _handle) == 0UL) return;
        var p = pose;
        RunOnThread(() =>
        {
            var h = Volatile.Read(ref _handle);
            if (h == 0UL) return;
            _addon.AudioSetListener(
                h,
                p.Position.X, p.Position.Y, p.Position.Z,
                p.Forward.X, p.Forward.Y, p.Forward.Z,
                p.Up.X, p.Up.Y, p.Up.Z,
                p.Gain);
        });
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0UL);
        if (h == 0UL) return;
        try
        {
            RunOnThread(() => _addon.AudioDestroy(h));
        }
        catch (ObjectDisposedException)
        {
            // Window thread already stopped during shutdown.
        }
    }

    private void RunOnThread(Action action)
    {
        if (_thread is not null) _thread.Invoke(action);
        else action();
    }

    private T RunOnThread<T>(Func<T> func) =>
        _thread is not null ? _thread.Invoke(func) : func();
}
