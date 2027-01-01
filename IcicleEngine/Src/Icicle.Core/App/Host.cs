using System.Diagnostics;
using System.Numerics;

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

/// <summary>What a voice sounds like from now on. The memory layout is that of the native libraries.</summary>
/// <param name="Left">Loudness in the left ear, or in both when it is not Spatial: 1 is as recorded.</param>
/// <param name="Right">Loudness in the right ear.</param>
/// <param name="Echo">How loud a Spatial voice goes into the rooms.</param>
/// <param name="Cutoff">The frequency in Hz above which a Spatial voice is dull, also in the rooms.</param>
/// <param name="Pitch">How fast it plays, from 0.01 to 16: 1 is as recorded.</param>
/// <param name="Loop">Whether it starts over at its end.</param>
/// <param name="Spatial">Whether it is mixed down to one channel that comes from somewhere. Otherwise it keeps its channels, and Right, Echo and Cutoff do not count.</param>
/// <param name="Headphones">Whether a Spatial voice is heard as a head hears it from Direction, as loud as Left, instead of as Left and Right say.</param>
/// <param name="Direction">Where a voice for headphones comes from, as the ears see it: right, up and back, of length 1.</param>
public readonly record struct AudioVoiceMix(
    float Left,
    float Right,
    float Echo,
    float Cutoff,
    float Pitch,
    bool Loop,
    bool Spatial,
    bool Headphones = false,
    Vector3 Direction = default);

public readonly record struct AudioVoiceChange(int VoiceId, AudioVoiceMix Mix);

/// <summary>What holds for all voices together.</summary>
/// <param name="RoomA">How much of what the voices send goes into the first room; what is in it already rings on.</param>
/// <param name="RoomB">The same for the second room.</param>
public readonly record struct AudioOutput(float RoomA, float RoomB);

public readonly record struct AudioClipFailure(int ClipId, string Error);

/// <summary>
/// The Host's audio output. No call waits for sound or for decoding, and calls count in the order they are made: the last load
/// or unload of a clip wins. The caller picks the ids. After Dispose the state is <see cref="AudioBackendState.Closed"/> and
/// every call does nothing. It carries out what the engine has worked out: where the ears are and what is between them and a
/// source is not its business.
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

    /// <summary>
    /// Starts a voice <paramref name="offset"/> seconds into its clip, in place of the one with the same id. Throws
    /// <see cref="InvalidOperationException"/> when the clip is not loaded.
    /// </summary>
    void PlayVoice(int voiceId, int clipId, float offset, in AudioVoiceMix mix);

    /// <summary>Changes started voices, also from flat to spatial and back; the loudness glides there. An unknown voice is ignored.</summary>
    void UpdateVoices(ReadOnlySpan<AudioVoiceChange> changes);

    /// <summary>Stops a voice. An unknown voice is ignored.</summary>
    void StopVoice(int voiceId);

    /// <summary>
    /// Gives room 0 or 1 another sound: what each ear hears of a click in it, at 48 kHz and equally long for both. The voices are
    /// heard in it 512 samples late. Until <see cref="SetOutput"/> lets something in, the room is silent.
    /// </summary>
    void SetRoom(int room, float[] left, float[] right);

    void SetOutput(in AudioOutput output);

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

public enum ConnectionState
{
    Opening,
    Open,
    /// <summary>For good, and all that had come is received.</summary>
    Closed,
}

/// <summary>A connection that brings whole messages, all of them and in order, or closes. No call waits.</summary>
public interface IHostConnection : IDisposable
{
    ConnectionState State { get; }

    /// <summary>Why it is closed, for a person to read; null while it is not, or when the other side ended it.</summary>
    string? Problem { get; }

    /// <summary>Does nothing unless it is open.</summary>
    void Send(ReadOnlySpan<byte> message);

    bool TryReceive(out ReadOnlyMemory<byte> message);
}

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

    /// <summary>Names the code and the content of the game: the same for the desktop and the browser, and another after any change; null when the Host does not know.</summary>
    string? Build => null;

    /// <summary>Begins to connect to a server at a <c>ws</c> or <c>wss</c> address. It does not wait, and what goes wrong is said by the connection.</summary>
    IHostConnection Connect(Uri address) => throw new IcicleError(IcicleErrorCodes.BadState, "This Host has no network.");

    /// <summary>
    /// Builds this App afresh, with the start Scene and <paramref name="start"/>, and puts it in the place of this one, which is
    /// then disposed. This one goes on until the other is ready, and for good when that fails; only in a browser and on a
    /// phone, which have room for one, it ends first.
    /// </summary>
    Task StartAgainAsync(StartData start) =>
        Task.FromException(new IcicleError(IcicleErrorCodes.BadState, "This Host runs an App only once."));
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
