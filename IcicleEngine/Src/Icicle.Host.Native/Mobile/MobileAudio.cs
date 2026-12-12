using System.Runtime.InteropServices;
using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>Optional miniaudio backend. The mobile OS owns focus, including interruption recovery.</summary>
public sealed partial class MobileAudio : IHostAudio
{
    private const string Library = "icicle_mobile_audio";
    private readonly MobileLifecycle _owner;
    private ulong _engine;
    private bool _playing;

    static MobileAudio()
    {
        if (OperatingSystem.IsIOS())
            NativeLibrary.SetDllImportResolver(typeof(MobileAudio).Assembly, static (name, _, _) =>
                name == Library ? NativeLibrary.GetMainProgramHandle() : 0);
    }

    public MobileAudio(MobileLifecycle owner, bool headless = false)
    {
        _engine = Create(headless ? 1 : 0);
        _owner = owner;
        _owner.AudioChanged += SetActive;
        SetActive(owner.Audible);
    }

    public string Backend => "miniaudio";
    public AudioBackendState State => _engine == 0 ? AudioBackendState.Closed :
        GetState(_engine) == 1 ? AudioBackendState.Headless : _playing ? AudioBackendState.Running : AudioBackendState.Suspended;
    public int SampleRate => (int)GetSampleRate(_engine);

    private void SetActive(bool active)
    {
        if (_engine == 0 || _playing == active) return;
        _playing = SetPlaying(_engine, active ? 1 : 0) != 0 && active;
    }

    public void Resume() => SetActive(_owner.Audible);

    public unsafe void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format)
    {
        if (_engine == 0) return;
        fixed (byte* data = bytes)
            if (Load(_engine, (uint)clipId, data, (nuint)bytes.Length) == 0)
                throw new InvalidOperationException($"Cannot decode {format} clip {clipId}.");
    }

    public void UnloadClip(int clipId) => Unload(_engine, (uint)clipId);

    public void PlayVoice(int voiceId, in AudioVoiceParams p)
    {
        var voice = new Voice(p.ClipId, p.Gain, p.Pitch, p.Loop, p.Offset, p.Spatial, p.Position, p.RefDistance, p.MaxDistance, p.Rolloff);
        if (_engine != 0 && Play(_engine, (uint)voiceId, in voice) == 0)
            throw new InvalidOperationException($"Cannot play clip {p.ClipId}.");
    }

    public void UpdateVoice(int voiceId, in AudioVoiceUpdate p)
    {
        var voice = new Voice(0, p.Gain, p.Pitch, p.Loop, 0, p.Spatial, p.Position, p.RefDistance, p.MaxDistance, p.Rolloff);
        Update(_engine, (uint)voiceId, in voice);
    }

    public void StopVoice(int voiceId) => Stop(_engine, (uint)voiceId);
    public void SetListener(in AudioListenerPose pose) => Listen(_engine, pose.Position.X, pose.Position.Y, pose.Position.Z,
        pose.Forward.X, pose.Forward.Y, pose.Forward.Z, pose.Up.X, pose.Up.Y, pose.Up.Z, pose.Gain);

    public void Dispose()
    {
        _owner.AudioChanged -= SetActive;
        var engine = Interlocked.Exchange(ref _engine, 0);
        if (engine != 0) Destroy(engine);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Voice(int clip, float gain, float pitch, bool loop, float offset, bool spatial,
        (float X, float Y, float Z)? pos, float? min, float? max, float? rolloff)
    {
        public readonly uint Clip = (uint)clip;
        public readonly float Gain = gain, Pitch = pitch;
        public readonly int Loop = loop ? 1 : 0;
        public readonly float Offset = offset;
        public readonly int Spatial = spatial ? 1 : 0;
        public readonly float X = pos?.X ?? 0, Y = pos?.Y ?? 0, Z = pos?.Z ?? 0;
        public readonly float Min = min ?? 1, Max = max ?? 100, Rolloff = rolloff ?? 1;
    }

    [LibraryImport(Library, EntryPoint = "createNativeAudioEngine")]
    private static partial ulong Create(int headless);
    [LibraryImport(Library, EntryPoint = "destroyNativeAudioEngine")]
    private static partial void Destroy(ulong engine);
    [LibraryImport(Library, EntryPoint = "nativeAudioSetPlaying")]
    private static partial int SetPlaying(ulong engine, int active);
    [LibraryImport(Library, EntryPoint = "nativeAudioGetState")]
    private static partial int GetState(ulong engine);
    [LibraryImport(Library, EntryPoint = "nativeAudioGetSampleRate")]
    private static partial uint GetSampleRate(ulong engine);
    [LibraryImport(Library, EntryPoint = "nativeAudioLoadClip")]
    private static unsafe partial int Load(ulong engine, uint clip, byte* data, nuint length);
    [LibraryImport(Library, EntryPoint = "nativeAudioUnloadClip")]
    private static partial void Unload(ulong engine, uint clip);
    [LibraryImport(Library, EntryPoint = "nativeAudioPlayVoice")]
    private static partial int Play(ulong engine, uint id, in Voice voice);
    [LibraryImport(Library, EntryPoint = "nativeAudioUpdateVoice")]
    private static partial void Update(ulong engine, uint id, in Voice voice);
    [LibraryImport(Library, EntryPoint = "nativeAudioStopVoice")]
    private static partial void Stop(ulong engine, uint id);
    [LibraryImport(Library, EntryPoint = "nativeAudioSetListener")]
    private static partial void Listen(ulong engine, float x, float y, float z,
        float fx, float fy, float fz, float ux, float uy, float uz, float gain);
}
