using System.Diagnostics;

namespace Icicle.Core;

public enum AudioFormat
{
    Wav,
    Ogg,
    Mp3,
}

public enum AudioBackendState
{
    Headless,
    Suspended,
    Running,
    Closed,
}

public readonly record struct AudioListenerPose(
    (float X, float Y, float Z) Position,
    (float X, float Y, float Z) Forward,
    (float X, float Y, float Z) Up,
    float Gain);

public readonly record struct AudioVoiceParams(
    int ClipId,
    float Gain,
    float Pitch,
    bool Loop,
    float Offset,
    bool Spatial,
    (float X, float Y, float Z)? Position = null,
    float? RefDistance = null,
    float? MaxDistance = null,
    float? Rolloff = null);

public readonly record struct AudioVoiceUpdate(
    float Gain,
    float Pitch,
    bool Loop,
    bool Spatial,
    (float X, float Y, float Z)? Position = null,
    float? RefDistance = null,
    float? MaxDistance = null,
    float? Rolloff = null);

/// <summary>Synchronous fire-and-forget Host audio backend.</summary>
public interface IHostAudio : IDisposable
{
    string Backend { get; }
    AudioBackendState State { get; }
    int SampleRate { get; }
    void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format);
    void UnloadClip(int clipId);
    void PlayVoice(int voiceId, in AudioVoiceParams parameters);
    void UpdateVoice(int voiceId, in AudioVoiceUpdate update);
    void StopVoice(int voiceId);
    void SetListener(in AudioListenerPose pose);
    void Resume() { }
}

/// <summary>Project-relative file access provided by the Host.</summary>
public interface IHostFiles
{
    Task<byte[]> ReadAsync(string path, CancellationToken cancellationToken = default);
    Task WriteAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListAsync(string directory, CancellationToken cancellationToken = default);
}

public sealed record HostFontFile(byte[] Bytes, int Index, string Name, string Path);

/// <summary>Host capability surface queried by engine code instead of probing globals.</summary>
public interface IHost
{
    string? Name => null;
    bool SharedMemory { get; }
    bool Threads { get; }
    bool CanBlock { get; }
    int CoreBudget { get; }
    double? Now() => null;
    double? TimeOrigin => null;
    IHostFiles? Files => null;
    bool AssignIds => false;
    IHostInput? Input => null;
    IHostAudio? Audio => null;
    IHostStorage? Storage => null;
}

/// <summary>Default headless single-threaded Host with no clock, IO, input, or audio.</summary>
public sealed class NoHost : IHost
{
    public static NoHost Instance { get; } = new();

    private NoHost() { }

    public bool SharedMemory => false;
    public bool Threads => false;
    public bool CanBlock => true;
    public int CoreBudget => 1;
}

/// <summary>Shared-memory multithreaded .NET Host backed by <see cref="Stopwatch"/>.</summary>
public sealed class MultithreadedHost : IHost
{
    private readonly long _startTicks = Stopwatch.GetTimestamp();

    public MultithreadedHost(
        string name = "dotnet",
        int? coreBudget = null,
        IHostInput? input = null,
        IHostAudio? audio = null,
        IHostStorage? storage = null,
        IHostFiles? files = null,
        Func<double>? clock = null)
    {
        Name = name;
        CoreBudget = coreBudget ?? Math.Max(1, Environment.ProcessorCount);
        Input = input;
        Audio = audio;
        Storage = storage;
        Files = files;
        _clock = clock;
    }

    private readonly Func<double>? _clock;

    public string Name { get; }
    public bool SharedMemory => true;
    public bool Threads => true;
    public bool CanBlock => true;
    public int CoreBudget { get; }
    public IHostInput? Input { get; }
    public IHostAudio? Audio { get; }
    public IHostStorage? Storage { get; }
    public IHostFiles? Files { get; }

    public double? Now() =>
        _clock is not null
            ? _clock()
            : Stopwatch.GetElapsedTime(_startTicks).TotalMilliseconds;
}
