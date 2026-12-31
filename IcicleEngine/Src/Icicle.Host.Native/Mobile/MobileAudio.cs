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
                throw new InvalidOperationException($"miniaudio cannot read these {bytes.Length} bytes of {format}.");
    }

    public void UnloadClip(int clipId) => Unload(_engine, (uint)clipId);

    public unsafe void PlayVoice(int voiceId, int clipId, float offset, in AudioVoiceMix mix)
    {
        if (_engine == 0) return;
        fixed (AudioVoiceMix* data = &mix)
            if (Play(_engine, (uint)voiceId, (uint)clipId, offset, data) == 0)
                throw new InvalidOperationException($"Cannot play clip {clipId}.");
    }

    public unsafe void UpdateVoices(ReadOnlySpan<AudioVoiceChange> changes)
    {
        fixed (AudioVoiceChange* data = changes) Update(_engine, data, (uint)changes.Length);
    }

    public void StopVoice(int voiceId) => Stop(_engine, (uint)voiceId);

    public unsafe void SetRoom(int room, float[] left, float[] right)
    {
        fixed (float* l = left, r = right) SetRoom(_engine, (uint)room, l, r, (uint)Math.Min(left.Length, right.Length));
    }

    public unsafe void SetOutput(in AudioOutput output)
    {
        fixed (AudioOutput* data = &output) SetOutput(_engine, data);
    }

    public void Dispose()
    {
        _owner.AudioChanged -= SetActive;
        var engine = Interlocked.Exchange(ref _engine, 0);
        if (engine != 0) Destroy(engine);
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
    private static unsafe partial int Play(ulong engine, uint id, uint clip, float offset, AudioVoiceMix* mix);
    [LibraryImport(Library, EntryPoint = "nativeAudioUpdateVoices")]
    private static unsafe partial void Update(ulong engine, AudioVoiceChange* changes, uint count);
    [LibraryImport(Library, EntryPoint = "nativeAudioStopVoice")]
    private static partial void Stop(ulong engine, uint id);
    [LibraryImport(Library, EntryPoint = "nativeAudioSetRoom")]
    private static unsafe partial int SetRoom(ulong engine, uint room, float* left, float* right, uint samples);
    [LibraryImport(Library, EntryPoint = "nativeAudioSetOutput")]
    private static unsafe partial void SetOutput(ulong engine, AudioOutput* output);
}
