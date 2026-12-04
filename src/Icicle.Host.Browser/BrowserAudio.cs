using System.Buffers;
using System.Text;
using System.Text.Json;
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
        _bridge.AudioLoadClip(_audioId, clipId, bytes.ToArray());
    }

    public void UnloadClip(int clipId)
    {
        if (_disposed) return;
        _bridge.AudioUnloadClip(_audioId, clipId);
    }

    public void PlayVoice(int voiceId, in AudioVoiceParams parameters)
    {
        if (_disposed) return;
        _bridge.AudioPlayVoice(_audioId, voiceId, SerializeVoiceParams(parameters));
    }

    public void UpdateVoice(int voiceId, in AudioVoiceUpdate update)
    {
        if (_disposed) return;
        _bridge.AudioUpdateVoice(_audioId, voiceId, SerializeVoiceUpdate(update));
    }

    public void StopVoice(int voiceId)
    {
        if (_disposed) return;
        _bridge.AudioStopVoice(_audioId, voiceId);
    }

    public void SetListener(in AudioListenerPose pose)
    {
        if (_disposed) return;
        _bridge.AudioSetListener(_audioId, SerializeListener(pose));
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

    internal static string SerializeVoiceParams(in AudioVoiceParams p)
    {
        var buf = new ArrayBufferWriter<byte>(256);
        using var w = new Utf8JsonWriter(buf);
        w.WriteStartObject();
        w.WriteNumber("clipId", p.ClipId);
        w.WriteNumber("gain", p.Gain);
        w.WriteNumber("pitch", p.Pitch);
        w.WriteBoolean("loop", p.Loop);
        w.WriteNumber("offset", p.Offset);
        w.WriteBoolean("spatial", p.Spatial);
        WriteSpatialFields(w, p.Position, p.RefDistance, p.MaxDistance, p.Rolloff);
        w.WriteEndObject();
        w.Flush();
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    internal static string SerializeVoiceUpdate(in AudioVoiceUpdate u)
    {
        var buf = new ArrayBufferWriter<byte>(256);
        using var w = new Utf8JsonWriter(buf);
        w.WriteStartObject();
        w.WriteNumber("gain", u.Gain);
        w.WriteNumber("pitch", u.Pitch);
        w.WriteBoolean("loop", u.Loop);
        w.WriteBoolean("spatial", u.Spatial);
        WriteSpatialFields(w, u.Position, u.RefDistance, u.MaxDistance, u.Rolloff);
        w.WriteEndObject();
        w.Flush();
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    internal static string SerializeListener(in AudioListenerPose pose)
    {
        var buf = new ArrayBufferWriter<byte>(256);
        using var w = new Utf8JsonWriter(buf);
        w.WriteStartObject();
        WriteVec3(w, "position", pose.Position);
        WriteVec3(w, "forward", pose.Forward);
        WriteVec3(w, "up", pose.Up);
        w.WriteNumber("gain", pose.Gain);
        w.WriteEndObject();
        w.Flush();
        return Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    private static void WriteSpatialFields(
        Utf8JsonWriter w,
        (float X, float Y, float Z)? position,
        float? refDistance,
        float? maxDistance,
        float? rolloff)
    {
        if (position is { } pos) WriteVec3(w, "position", pos);
        if (refDistance is { } rd) w.WriteNumber("refDistance", rd);
        if (maxDistance is { } md) w.WriteNumber("maxDistance", md);
        if (rolloff is { } ro) w.WriteNumber("rolloff", ro);
    }

    private static void WriteVec3(Utf8JsonWriter w, string name, (float X, float Y, float Z) v)
    {
        w.WritePropertyName(name);
        w.WriteStartArray();
        w.WriteNumberValue(v.X);
        w.WriteNumberValue(v.Y);
        w.WriteNumberValue(v.Z);
        w.WriteEndArray();
    }
}
