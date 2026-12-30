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

/// <summary>How a voice starts. A pitch below 0.01 plays as 0.01; the position and the distances count only when it is spatial.</summary>
public readonly record struct AudioVoiceParams(
    int ClipId,
    float Gain,
    float Pitch,
    bool Loop,
    float Offset,
    bool Spatial,
    (float X, float Y, float Z) Position = default,
    float RefDistance = 1f,
    float MaxDistance = 100f,
    float Rolloff = 1f);

/// <summary>The whole new state of a voice, by the rules of <see cref="AudioVoiceParams"/>.</summary>
public readonly record struct AudioVoiceUpdate(
    float Gain,
    float Pitch,
    bool Loop,
    bool Spatial,
    (float X, float Y, float Z) Position = default,
    float RefDistance = 1f,
    float MaxDistance = 100f,
    float Rolloff = 1f);

public readonly record struct AudioClipFailure(int ClipId, string Error);

/// <summary>
/// The Host's audio output. No call waits for sound or for decoding, and calls count in the order they are made: the last load
/// or unload of a clip wins. The caller picks the ids. After Dispose the state is <see cref="AudioBackendState.Closed"/> and
/// every call does nothing.
/// </summary>
public interface IHostAudio : IDisposable
{
    string Backend { get; }
    AudioBackendState State { get; }

    /// <summary>0 when nothing is mixed.</summary>
    int SampleRate { get; }

    /// <summary>Whether the App is to be heard. While it is not, no clip is loaded and no voice started; what still plays when it is starts where it has come to.</summary>
    bool Heard => true;

    /// <summary>
    /// Sets the data that later voices of the clip play; voices that already started keep theirs. When the data cannot be decoded
    /// the clip stays as it was, and this throws <see cref="InvalidOperationException"/>. A backend that decodes after the call
    /// has returned reports it through <see cref="TakeClipFailure"/> instead.
    /// </summary>
    void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format);

    /// <summary>
    /// Takes the next clip whose data turned out to be undecodable after <see cref="LoadClip"/> returned, or null. The voices
    /// started on that data stay silent. Data that was replaced or unloaded in the meantime is not reported.
    /// </summary>
    AudioClipFailure? TakeClipFailure() => null;

    /// <summary>Forgets a clip; voices that already started play on. An unknown clip is ignored.</summary>
    void UnloadClip(int clipId);

    /// <summary>Starts a voice in place of the one with the same id. Throws <see cref="InvalidOperationException"/> when the clip is not loaded.</summary>
    void PlayVoice(int voiceId, in AudioVoiceParams parameters);

    /// <summary>Changes a started voice, also from flat to spatial and back. An unknown voice is ignored.</summary>
    void UpdateVoice(int voiceId, in AudioVoiceUpdate update);

    /// <summary>Stops a voice. An unknown voice is ignored.</summary>
    void StopVoice(int voiceId);

    void SetListener(in AudioListenerPose pose);

    /// <summary>Asks a <see cref="AudioBackendState.Suspended"/> backend to run. A browser agrees only after the player has touched the page.</summary>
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
    /// <summary>Milliseconds of a clock that only runs forward, to measure how long something takes; null when the Host has none.</summary>
    double? Now() => null;
    double? TimeOrigin => null;
    IHostFiles? Files => null;
    bool AssignIds => false;
    IHostInput? Input => null;
    IHostAudio? Audio => null;
    HostStorage? Storage => null;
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
        HostStorage? storage = null,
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
    public HostStorage? Storage { get; }
    public IHostFiles? Files { get; }

    public double? Now() =>
        _clock is not null
            ? _clock()
            : Stopwatch.GetElapsedTime(_startTicks).TotalMilliseconds;
}
