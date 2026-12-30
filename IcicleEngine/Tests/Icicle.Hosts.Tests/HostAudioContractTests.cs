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
public abstract class BrowserAudioContractTests : HostAudioContractTests, IDisposable
{
    private protected readonly NodeBridge _node;

    private protected BrowserAudioContractTests(bool threaded)
    {
        _node = new NodeBridge(threaded);
        Audio = new BrowserAudio(_node);
    }

    protected override IHostAudio Audio { get; }

    protected override void Settle() => _node.Page("return audio.settle()");

    public void Dispose()
    {
        Audio.Dispose();
        _node.Dispose();
    }

    /// <summary>The sources that are playing: their rate, the size of the file they were decoded from, and the nodes after them.</summary>
    private IReadOnlyList<(float Rate, int Bytes, string Path)> Playing() =>
        [.. _node.Page("return audio.playing()")!.AsArray().Select(static v => ((float)v!["rate"]!.GetValue<double>(), v["bytes"]!.GetValue<int>(), v["path"]!.GetValue<string>()))];

    private double[] Numbers(string code) => [.. _node.Page(code)!.AsArray().Select(static v => (double)v!)];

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
            Playing().Select(static v => (v.Rate, v.Bytes)).Order());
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
        Assert.Equal(3f, Assert.Single(Playing()).Rate);
    }

    // One second of sound that the game started at 0.25 s, half a second before its data was decoded.
    [Theory]
    [InlineData(1f, 1f, false, new[] { 0.75 })]
    [InlineData(3f, 3f, true, new[] { 0.75 })]
    [InlineData(2f, 2f, false, new double[0])]
    [InlineData(1f, 0.5f, false, new[] { 0.625 })]
    public void AVoiceWhoseClipWasStillDecodingStartsWhereTheGameHasGotTo(float pitch, float later, bool loop, double[] offsets)
    {
        Audio.LoadClip(1, Wav(48000), AudioFormat.Wav);
        Audio.PlayVoice(10, new AudioVoiceParams(1, 1f, pitch, loop, 0.25f, false));
        _node.Page("audio.pass(0.25)");
        Audio.UpdateVoice(10, new AudioVoiceUpdate(1f, later, loop, false));
        _node.Page("audio.pass(0.25)");
        Settle();
        Assert.Equal(offsets, Numbers("return audio.offsets()"));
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
        Assert.Equal(0.02f, Assert.Single(Playing()).Rate);
        Audio.UpdateVoice(10, new AudioVoiceUpdate(1f, 0f, true, false));
        Assert.Equal(0.01f, Assert.Single(Playing()).Rate);
    }

    [Fact]
    public void APlayingVoiceTurnsSpatialAndBack()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        Play(10, 1);
        Assert.Equal("gain,gain,destination", Assert.Single(Playing()).Path);

        Audio.UpdateVoice(10, new AudioVoiceUpdate(1f, 1f, true, true, (1f, 2f, 3f)));
        var spatial = Assert.Single(Playing());
        Assert.Equal("gain,panner(1,2,3),gain,destination", spatial.Path);

        Audio.UpdateVoice(10, new AudioVoiceUpdate(1f, 1f, true, false));
        Assert.Equal("gain,gain,destination", Assert.Single(Playing()).Path);
    }

    [Fact]
    public void ASpatialVoiceIsPlacedAndTheListenerHearsItFromItsOwnPlace()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        Audio.PlayVoice(10, new AudioVoiceParams(1, 1f, 1f, true, 0f, true, (1f, 2f, 3f), RefDistance: 4f, MaxDistance: 50f, Rolloff: 0.5f));
        Assert.Equal([4, 50, 0.5], Numbers("return audio.distances()"));

        Audio.SetListener(new AudioListenerPose((1f, 2f, 3f), (4f, 5f, 6f), (7f, 8f, 9f), 0.25f));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 0.25], Numbers("return audio.listener()"));
    }

    [Fact]
    public void WithoutWebAudioTheClipsLoadAndTheVoicesAreSilent()
    {
        _node.Page("delete globalThis.AudioContext");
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

    [Fact]
    public void TheStateFollowsThePageAndAKeyPressStartsTheSound()
    {
        Assert.Equal((AudioBackendState.Suspended, 48000), (Audio.State, Audio.SampleRate));
        _node.Page("audio.startsAs('suspended', 44100)");
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Assert.Equal((AudioBackendState.Suspended, 44100), (Audio.State, Audio.SampleRate));
        // A browser complains about a source that starts before the player has done anything on the page.
        PlayWith(10, 1, 1f);
        Settle();
        PlayWith(11, 1, 2f);
        PlayWith(12, 1, 3f);
        Audio.StopVoice(12);
        Assert.Empty(Playing());

        _node.Page("""fire(window, "keydown"); await audio.settle();""");
        Assert.Equal(AudioBackendState.Running, Audio.State);
        Assert.Equal([1f, 2f], Playing().Select(static v => v.Rate).Order());
        _node.Page("""document.hidden = true; fire(document, "visibilitychange"); await audio.settle();""");
        Assert.Equal(AudioBackendState.Suspended, Audio.State);
    }
}

public sealed class PageAudioContractTests() : BrowserAudioContractTests(threaded: false);

/// <summary>A worker has no Web Audio, so its page makes the sound.</summary>
public sealed class WorkerAudioContractTests() : BrowserAudioContractTests(threaded: true);
