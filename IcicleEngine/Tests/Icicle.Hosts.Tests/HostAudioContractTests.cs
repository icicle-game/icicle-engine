using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Browser;
using Icicle.Host.Desktop;

namespace Icicle.Hosts.Tests;

/// <summary>What <see cref="IHostAudio"/> promises, checked on every backend that decodes.</summary>
public abstract class HostAudioContractTests
{
    protected static readonly byte[] Broken = [1, 2, 3, 4];

    protected abstract IHostAudio Audio { get; }

    /// <summary>Lets decodes that are still running finish.</summary>
    protected abstract void Settle();

    /// <summary>A silent 48 kHz mono 16-bit WAV.</summary>
    protected static byte[] Wav(int frames = 480)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write("RIFF"u8);
        w.Write(36 + frames * 2);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(48000);
        w.Write(96000);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(frames * 2);
        w.Write(new byte[frames * 2]);
        return stream.ToArray();
    }

    protected void Play(int voice, int clip) => Audio.PlayVoice(voice, new AudioVoiceParams(clip, 1f, 1f, true, 0f, false));

    protected void AssertNotLoaded(int clip) => Assert.Throws<InvalidOperationException>(() => Play(99, clip));

    private string? FailureOfLoading(int clip, byte[] bytes)
    {
        try
        {
            Audio.LoadClip(clip, bytes, AudioFormat.Wav);
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
        Settle();
        if (Audio.TakeClipFailure() is not { } failure) return null;
        Assert.Equal(clip, failure.ClipId);
        return failure.Error;
    }

    [Fact]
    public void AClipCanBePlayedAsSoonAsItIsLoaded()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Play(10, 1);
        Settle();
        Assert.Null(Audio.TakeClipFailure());
        Play(10, 1);
        Play(11, 1);
    }

    [Fact]
    public void PlayingAClipThatIsNotLoadedFails()
    {
        AssertNotLoaded(1);
        Assert.Null(FailureOfLoading(1, Wav()));
        Play(10, 1);
        Audio.UnloadClip(1);
        AssertNotLoaded(1);
    }

    [Fact]
    public void DataThatCannotBeDecodedIsReportedOnceAndLeavesTheClipAsItWas()
    {
        Assert.False(string.IsNullOrEmpty(FailureOfLoading(1, Broken)));
        Assert.Null(Audio.TakeClipFailure());
        AssertNotLoaded(1);

        Assert.Null(FailureOfLoading(2, Wav()));
        Assert.NotNull(FailureOfLoading(2, Broken));
        Play(10, 2);
    }

    [Fact]
    public void TheLastLoadOrUnloadOfAClipWins()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Audio.UnloadClip(1);
        AssertNotLoaded(1);
        Settle();
        AssertNotLoaded(1);

        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Audio.UnloadClip(1);
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        Play(10, 1);
    }

    [Fact]
    public void UnknownClipsAndVoicesAreIgnored()
    {
        Audio.UnloadClip(5);
        Audio.StopVoice(5);
        Audio.UpdateVoice(5, new AudioVoiceUpdate(1f, 1f, false, true));
    }

    [Fact]
    public void ADisposedBackendIsClosedAndIgnoresEveryCall()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Audio.Dispose();
        Settle();

        Assert.Equal(AudioBackendState.Closed, Audio.State);
        Assert.Equal(0, Audio.SampleRate);
        Audio.LoadClip(2, Broken, AudioFormat.Wav);
        Play(10, 2);
        Audio.UpdateVoice(10, new AudioVoiceUpdate(1f, 1f, false, false));
        Audio.StopVoice(10);
        Audio.UnloadClip(1);
        Audio.SetListener(new AudioListenerPose(default, (0, 0, -1), (0, 1, 0), 1f));
        Audio.Resume();
        Assert.Null(Audio.TakeClipFailure());
        Audio.Dispose();
    }
}

public sealed class DesktopAudioContractTests : HostAudioContractTests, IDisposable
{
    protected override IHostAudio Audio { get; } = DesktopAudio.Create(headlessNull: true)!;

    protected override void Settle() { }

    public void Dispose() => Audio.Dispose();
}

/// <summary>Runs <see cref="BrowserAudio"/> on the shipped <c>icicle-browser.js</c> in Node, over a stand-in for the browser's Web Audio.</summary>
public sealed class BrowserAudioContractTests : HostAudioContractTests, IDisposable
{
    private readonly NodeAudioBridge _node = new();

    public BrowserAudioContractTests() => Audio = new BrowserAudio(_node);

    protected override IHostAudio Audio { get; }

    protected override void Settle() => _node.Settle();

    public void Dispose()
    {
        Audio.Dispose();
        _node.Dispose();
    }

    private void PlayWith(int voice, int clip, float pitch) => Audio.PlayVoice(voice, new AudioVoiceParams(clip, 1f, pitch, true, 0f, false));

    [Fact]
    public void AVoicePlaysTheDataThatWasLoadedWhenItStarted()
    {
        byte[] first = Wav(100), second = Wav(200);
        Audio.LoadClip(1, first, AudioFormat.Wav);
        PlayWith(10, 1, 1f);
        Audio.LoadClip(1, second, AudioFormat.Wav);
        PlayWith(11, 1, 2f);
        Settle();
        Audio.UnloadClip(1);

        Assert.Equal(
            [(1f, first.Length), (2f, second.Length)],
            _node.Playing().Select(static v => (v.Rate, v.Bytes)).Order());
    }

    [Fact]
    public void AVoiceStoppedOrUpdatedWhileItsClipDecodesStartsAccordingly()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        PlayWith(10, 1, 1f);
        PlayWith(11, 1, 1f);
        Audio.StopVoice(10);
        Audio.UpdateVoice(11, new AudioVoiceUpdate(1f, 3f, true, false));
        Settle();
        Assert.Equal(3f, Assert.Single(_node.Playing()).Rate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BrokenDataThatWasReplacedOrUnloadedInTheMeantimeIsNotReported(bool afterItsDecode)
    {
        Audio.LoadClip(1, Broken, AudioFormat.Wav);
        Audio.LoadClip(2, Broken, AudioFormat.Wav);
        if (afterItsDecode) Settle();
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Audio.UnloadClip(2);
        Settle();
        Assert.Null(Audio.TakeClipFailure());
        Play(10, 1);
    }

    [Fact]
    public void TheLowestPitchIsTheOneTheRuntimeCountsWith()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        PlayWith(10, 1, 0.02f);
        Assert.Equal(0.02f, Assert.Single(_node.Playing()).Rate);
        Audio.UpdateVoice(10, new AudioVoiceUpdate(1f, 0f, true, false));
        Assert.Equal(0.01f, Assert.Single(_node.Playing()).Rate);
    }

    [Fact]
    public void APlayingVoiceTurnsSpatialAndBack()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        Play(10, 1);
        Assert.Equal("gain,gain,destination", Assert.Single(_node.Playing()).Path);

        Audio.UpdateVoice(10, new AudioVoiceUpdate(1f, 1f, true, true, (1f, 2f, 3f)));
        var spatial = Assert.Single(_node.Playing());
        Assert.Equal("gain,panner(1,2,3),gain,destination", spatial.Path);

        Audio.UpdateVoice(10, new AudioVoiceUpdate(1f, 1f, true, false));
        Assert.Equal("gain,gain,destination", Assert.Single(_node.Playing()).Path);
    }

    [Fact]
    public void ASpatialVoiceIsPlacedAndTheListenerHearsItFromItsOwnPlace()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        Audio.PlayVoice(10, new AudioVoiceParams(1, 1f, 1f, true, 0f, true, (1f, 2f, 3f), RefDistance: 4f, MaxDistance: 50f, Rolloff: 0.5f));
        Assert.Equal((4, 50, 0.5), _node.Distances());

        Audio.SetListener(new AudioListenerPose((1f, 2f, 3f), (4f, 5f, 6f), (7f, 8f, 9f), 0.25f));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 0.25], _node.Listener());
    }

    [Fact]
    public void WithoutWebAudioTheClipsLoadAndTheVoicesAreSilent()
    {
        _node.RemoveWebAudio();
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        Play(10, 1);
        Audio.UpdateVoice(10, new AudioVoiceUpdate(1f, 1f, true, true));
        Audio.StopVoice(10);
        Audio.Resume();
        Assert.Equal(AudioBackendState.Headless, Audio.State);
        Assert.Null(Audio.TakeClipFailure());
        AssertNotLoaded(2);
    }
}

/// <summary>The audio part of the browser bridge, answered by <c>icicle-browser.js</c> in a Node process.</summary>
internal sealed class NodeAudioBridge : BrowserHostTests.FakeBrowserBridge, IBrowserBridge, IDisposable
{
    // Decodes finish only when asked to, the latest first: a browser promises no order between two of them.
    private const string Rig = """
        import { createInterface } from "node:readline";
        class Param {
          #v = 0;
          get value() { return this.#v; }
          set value(v) { if (!Number.isFinite(v)) throw new TypeError("The provided float value is non-finite."); this.#v = Math.fround(v); }
        }
        const live = new Set(), decodes = [], gains = [];
        const listener = Object.fromEntries(["position", "forward", "up"].flatMap((v) => ["X", "Y", "Z"].map((axis) => [v + axis, new Param()])));
        class AudioNode {
          constructor(kind) { this.kind = kind; this.out = undefined; }
          connect(node) { this.out = node; return node; }
          disconnect() { this.out = undefined; }
        }
        class Source extends AudioNode {
          constructor() { super("source"); this.playbackRate = new Param(); }
          start() { live.add(this); }
          stop() { live.delete(this); }
        }
        globalThis.AudioContext = class {
          state = "running"; sampleRate = 48000; listener = listener; destination = new AudioNode("destination");
          createGain() { const node = Object.assign(new AudioNode("gain"), { gain: new Param() }); gains.push(node); return node; }
          createPanner() { return Object.assign(new AudioNode("panner"), { positionX: new Param(), positionY: new Param(), positionZ: new Param() }); }
          createBufferSource() { return new Source(); }
          decodeAudioData(data) {
            const isAudio = Buffer.from(data).toString("latin1", 0, 4) === "RIFF";
            return new Promise((resolve, reject) => decodes.push(() =>
              isAudio ? resolve({ bytes: data.byteLength }) : reject(new DOMException("Unable to decode audio data", "EncodingError"))));
          }
          async suspend() {} async resume() {} async close() { this.state = "closed"; }
        };
        const js = await import(process.argv[1]);
        const pathOf = (node) => !node ? [] : [
          node.kind === "panner" ? `panner(${node.positionX.value},${node.positionY.value},${node.positionZ.value})` : node.kind, ...pathOf(node.out)];
        const rig = {
          async settle() { while (decodes.length) decodes.pop()(); await new Promise(setImmediate); },
          removeWebAudio() { delete globalThis.AudioContext; },
          distances: () => [...live].map((s) => s.out.out).map((p) => [p.refDistance, p.maxDistance, p.rolloffFactor])[0],
          // The first gain is the master, which every voice goes through.
          listener: () => [...Object.values(listener), gains[0].gain].map((p) => p.value),
          playing: () => [...live].map((s) => ({ rate: s.playbackRate.value, bytes: s.buffer.bytes, path: pathOf(s.out).join(",") })),
        };
        for await (const line of createInterface({ input: process.stdin })) {
          const [name, ...args] = JSON.parse(line);
          if (name === "audioLoadClip") args[2] = Uint8Array.from(Buffer.from(args[2], "base64"));
          console.log(JSON.stringify({ result: await (rig[name] ?? js[name])(...args) ?? null }));
        }
        """;

    private readonly Process _process;

    public NodeAudioBridge()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "IcicleEngine.slnx"))) root = Path.GetDirectoryName(root)!;
        var module = new Uri(Path.Combine(root, "Src", "Icicle.Host.Browser", "wwwroot", "icicle-browser.js")).AbsoluteUri;
        try
        {
            _process = Process.Start(new ProcessStartInfo("node", ["--input-type=module", "--eval", Rig, module])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            })!;
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("These tests run icicle-browser.js in Node: install Node.js 22 or later and put \"node\" on the PATH.", ex);
        }
    }

    private JsonNode? Call(string function, params JsonNode?[] args)
    {
        _process.StandardInput.WriteLine(new JsonArray([function, .. args]).ToJsonString());
        var answer = _process.StandardOutput.ReadLine() ?? throw new InvalidOperationException($"Node ended in {function}; its error is in the test output.");
        return JsonNode.Parse(answer)!["result"];
    }

    public void Settle() => Call("settle");

    /// <summary>The sources that are playing: their rate, the size of the file they were decoded from, and the nodes after them.</summary>
    public IReadOnlyList<(float Rate, int Bytes, string Path)> Playing() =>
        [.. Call("playing")!.AsArray().Select(static v => ((float)v!["rate"]!.GetValue<double>(), v["bytes"]!.GetValue<int>(), v["path"]!.GetValue<string>()))];

    public void RemoveWebAudio() => Call("removeWebAudio");

    /// <summary>The nearest and farthest distance and the rolloff of the one spatial voice.</summary>
    public (double Ref, double Max, double Rolloff) Distances() =>
        Call("distances")!.AsArray() is [var near, var far, var rolloff] ? ((double)near!, (double)far!, (double)rolloff!) : default;

    /// <summary>Position, forward and up of the listener, then the gain of everything it hears.</summary>
    public double[] Listener() => [.. Call("listener")!.AsArray().Select(static v => (double)v!)];

    int IBrowserBridge.AudioCreate() => Call("audioCreate")!.GetValue<int>();
    string IBrowserBridge.AudioGetState(int audioId) => Call("audioGetState", audioId)!.GetValue<string>();
    int IBrowserBridge.AudioGetSampleRate(int audioId) => Call("audioGetSampleRate", audioId)!.GetValue<int>();
    void IBrowserBridge.AudioLoadClip(int audioId, int clipId, ReadOnlySpan<byte> bytes) =>
        Call("audioLoadClip", audioId, clipId, Convert.ToBase64String(bytes));
    string? IBrowserBridge.AudioTakeClipFailure(int audioId) => Call("audioTakeClipFailure", audioId)?.GetValue<string>();
    void IBrowserBridge.AudioUnloadClip(int audioId, int clipId) => Call("audioUnloadClip", audioId, clipId);
    bool IBrowserBridge.AudioPlayVoice(
        int audioId, int voiceId, int clipId, float gain, float pitch, bool loop, float offset, bool spatial,
        float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) =>
        Call("audioPlayVoice", audioId, voiceId, clipId, gain, pitch, loop, offset, spatial, posX, posY, posZ, refDistance, maxDistance, rolloff)!.GetValue<bool>();
    void IBrowserBridge.AudioUpdateVoice(
        int audioId, int voiceId, float gain, float pitch, bool loop, bool spatial,
        float posX, float posY, float posZ, float refDistance, float maxDistance, float rolloff) =>
        Call("audioUpdateVoice", audioId, voiceId, gain, pitch, loop, spatial, posX, posY, posZ, refDistance, maxDistance, rolloff);
    void IBrowserBridge.AudioStopVoice(int audioId, int voiceId) => Call("audioStopVoice", audioId, voiceId);
    void IBrowserBridge.AudioSetListener(
        int audioId, float px, float py, float pz, float fx, float fy, float fz, float ux, float uy, float uz, float gain) =>
        Call("audioSetListener", audioId, px, py, pz, fx, fy, fz, ux, uy, uz, gain);
    void IBrowserBridge.AudioResume(int audioId) => Call("audioResume", audioId);
    void IBrowserBridge.AudioDispose(int audioId) => Call("audioDispose", audioId);

    public void Dispose()
    {
        _process.StandardInput.Close();
        _process.WaitForExit();
        _process.Dispose();
    }
}
