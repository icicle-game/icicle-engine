using System.Numerics;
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

    /// <summary>A flat voice in a loop.</summary>
    protected static AudioVoiceMix Flat(float gain = 1f, float pitch = 1f, bool loop = true) => new(gain, gain, 0f, 20_000f, pitch, loop, Spatial: false);

    protected void Play(int voice, int clip, float pitch = 1f) => Audio.PlayVoice(voice, clip, 0f, Flat(pitch: pitch));

    protected void Update(int voice, AudioVoiceMix mix) => Audio.UpdateVoices([new AudioVoiceChange(voice, mix)]);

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
        Update(5, Flat());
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
        Update(10, Flat());
        Audio.StopVoice(10);
        Audio.UnloadClip(1);
        Audio.SetRoom(0, [1f], [1f]);
        Audio.SetOutput(new AudioOutput(1f, 1f));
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

    /// <summary>The sources that are playing: their rate and the size of the file they were decoded from.</summary>
    private IReadOnlyList<(float Rate, int Bytes)> Playing() =>
        [.. _node.Page("return audio.playing()")!.AsArray().Select(static v => ((float)v!["rate"]!.GetValue<double>(), v["bytes"]!.GetValue<int>()))];

    /// <summary>What the one voice makes of a sound with 1 in its left channel and 0.5 in its right one.</summary>
    private (float Left, float Right, float? Cutoff, bool Glides) Heard()
    {
        var heard = _node.Page("return audio.heard()")!;
        return ((float)heard["ears"]![0]!.GetValue<double>(), (float)heard["ears"]![1]!.GetValue<double>(), (float?)heard["cutoff"]?.GetValue<double>(), (bool)heard["glides"]!);
    }

    private double[] Numbers(string code) => [.. _node.Page(code)!.AsArray().Select(static v => (double)v!)];

    [Fact]
    public void AVoicePlaysTheDataThatWasLoadedWhenItStarted()
    {
        byte[] first = Wav(100), second = Wav(200);
        Audio.LoadClip(1, first, AudioFormat.Wav);
        Play(10, 1, 1f);
        Audio.LoadClip(1, second, AudioFormat.Wav);
        Play(11, 1, 2f);
        Settle();
        Audio.UnloadClip(1);

        Assert.Equal(
            [(1f, first.Length), (2f, second.Length)],
            Playing().Order());
    }

    [Fact]
    public void AVoiceStoppedOrUpdatedWhileItsClipDecodesStartsAccordingly()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Play(10, 1, 1f);
        Play(11, 1, 1f);
        Audio.StopVoice(10);
        Update(11, Flat(pitch: 3f));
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
        Audio.PlayVoice(10, 1, 0.25f, Flat(pitch: pitch, loop: loop));
        _node.Page("audio.pass(0.25)");
        Update(10, Flat(pitch: later, loop: loop));
        _node.Page("audio.pass(0.25)");
        Settle();
        Assert.Equal(offsets, Numbers("return audio.offsets()"));
    }

    // The clock of a context stands still until the browser lets it sound, and the game goes on.
    [Fact]
    public void AVoiceAskedForBeforeThePlayerTouchedThePageStartsWhereTheGameHasGotTo()
    {
        _node.Page("audio.startsAs('suspended')");
        Audio.LoadClip(1, Wav(48000), AudioFormat.Wav);
        Settle();
        Audio.PlayVoice(10, 1, 0.25f, Flat(loop: false));
        Audio.PlayVoice(11, 1, 0.75f, Flat(loop: false));
        _node.Page("""audio.pass(0.5); fire(window, "keydown"); await audio.settle();""");
        Assert.Equal([0.75], Numbers("return audio.offsets()"));
    }

    // Out of sight a page gets no frames, so its game stands still.
    [Fact]
    public void AVoiceThatWaitsDoesNotGoOnWhileThePageIsOutOfSight()
    {
        Audio.LoadClip(1, Wav(48000), AudioFormat.Wav);
        Audio.PlayVoice(10, 1, 0.25f, Flat(loop: false));
        _node.Page("""
            audio.pass(0.25);
            document.hidden = true; fire(document, "visibilitychange");
            audio.pass(10);
            document.hidden = false; fire(document, "visibilitychange");
            audio.pass(0.25);
            """);
        Settle();
        Assert.Equal([0.75], Numbers("return audio.offsets()"));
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
        Play(10, 1, 0.02f);
        Assert.Equal(0.02f, Assert.Single(Playing()).Rate);
        Update(10, Flat(pitch: 0f));
        Assert.Equal(0.01f, Assert.Single(Playing()).Rate);
    }

    // A sound with 1 on its left and 0.5 on its right is 0.75 once it is mixed down.
    [Fact]
    public void APlayingVoiceTurnsSpatialAndBack()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        Audio.PlayVoice(10, 1, 0f, Flat(0.5f));
        Assert.Equal((0.5f, 0.25f, null, false), Heard());

        Update(10, new AudioVoiceMix(0.5f, 0.25f, 0f, 3000f, 1f, Loop: true, Spatial: true));
        Assert.Equal((0.375f, 0.1875f, 3000f, false), Heard());

        Update(10, Flat());
        Assert.Equal((1f, 0.5f, null, false), Heard());
    }

    [Fact]
    public void AChangedLoudnessGlidesInsteadOfJumping()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        Audio.PlayVoice(10, 1, 0f, new AudioVoiceMix(1f, 0f, 0f, 20_000f, 1f, Loop: true, Spatial: true));
        Assert.Equal((0.75f, 0f, 20_000f, false), Heard());

        Update(10, new AudioVoiceMix(0f, 1f, 0f, 1000f, 1f, Loop: true, Spatial: true));
        Assert.Equal((0f, 0.75f, 1000f, true), Heard());
    }

    [Fact]
    public void ForHeadphonesTheBrowserPlacesTheVoiceAroundTheHead()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        var ahead = new AudioVoiceMix(0.8f, 0.8f, 0f, 3000f, 1f, Loop: true, Spatial: true, Headphones: true, Direction: new Vector3(0f, 0f, -1f));
        Audio.PlayVoice(10, 1, 0f, ahead);
        Assert.Equal((0.6f, 0.6f, 3000f, false), Heard());
        Assert.Equal([0f, 0f, -1f], Place()!);

        Update(10, ahead with { Left = 0.4f, Right = 0.4f, Direction = new Vector3(1f, 0.5f, 0.25f) });
        Assert.Equal((0.3f, 0.3f, 3000f, true), Heard());
        Assert.Equal([1f, 0.5f, 0.25f], Place()!);

        // The player takes them off.
        Update(10, new AudioVoiceMix(0f, 1f, 0f, 1000f, 1f, Loop: true, Spatial: true));
        Assert.Equal((0f, 0.75f, 1000f, false), Heard());
        Assert.Null(Place());

        float[]? Place() => _node.Page("return audio.heard().place") is { } place ? Samples(place) : null;
    }

    /// <summary>What goes into each room, and what each ear hears of a click there.</summary>
    private (float Sent, float[] Left, float[] Right)[] Rooms() =>
        [.. _node.Page("return audio.heard().rooms")!.AsArray().Select(static room => (
            (float)room!["sent"]!.GetValue<double>(), Samples(room["click"]![0]!), Samples(room["click"]![1]!)))];

    private static float[] Samples(JsonNode of) => [.. of.AsArray().Select(static v => (float)v!.GetValue<double>())];

    private static AudioVoiceMix InRoom(float echo) => new(0.5f, 0.25f, echo, 20_000f, 1f, Loop: true, Spatial: true);

    [Fact]
    public void AVoiceIsHeardInBothRoomsAsLoudAsItIsSentThere()
    {
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        Audio.PlayVoice(10, 1, 0f, InRoom(0f));
        Audio.SetRoom(0, [1f, 0.5f], [2f, 0.25f]);
        Audio.SetRoom(1, [3f], [4f]);
        Audio.SetOutput(new AudioOutput(0.5f, 0.25f));
        Assert.Empty(Rooms());

        // A sound of 1 on the left and 0.5 on the right is 0.75 mixed down.
        Update(10, InRoom(0.5f));
        var rooms = Rooms();
        Assert.Equal([0.1875f, 0.09375f], rooms.Select(static room => room.Sent));
        // 512 samples late, as the mixer of the desktop has to be.
        Assert.Equal([.. new float[512], 1f, 0.5f], rooms[0].Left);
        Assert.Equal([.. new float[512], 2f, 0.25f], rooms[0].Right);
        Assert.Equal([.. new float[512], 4f], rooms[1].Right);

        // Another sound for a room keeps how much goes into it.
        Audio.SetRoom(0, [5f], [6f]);
        Assert.Equal((0.1875f, 5f), Rooms().Where(static room => room.Sent > 0.1f).Select(static room => (room.Sent, room.Left[^1])).Single());

        Update(10, Flat());
        Assert.Empty(Rooms());
    }

    [Fact]
    public void WithoutWebAudioTheClipsLoadAndTheVoicesAreSilent()
    {
        _node.Page("delete globalThis.AudioContext");
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        Settle();
        Play(10, 1);
        Update(10, new AudioVoiceMix(1f, 1f, 0f, 20_000f, 1f, Loop: true, Spatial: true));
        Audio.StopVoice(10);
        Audio.SetRoom(0, [1f], [1f]);
        Audio.SetOutput(new AudioOutput(1f, 1f));
        Audio.Resume();
        Assert.Equal(AudioBackendState.Headless, Audio.State);
        Assert.Null(Audio.TakeClipFailure());
        AssertNotLoaded(2);
    }

    [Fact]
    public void ComingBackToAPageThatNobodyHasTouchedDoesNotAskForSound()
    {
        _node.Page("audio.startsAs('suspended')");
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        _node.Page("""
            document.hidden = true; fire(document, "visibilitychange"); await audio.settle();
            document.hidden = false; fire(document, "visibilitychange"); await audio.settle();
            """);
        Assert.Equal(AudioBackendState.Suspended, Audio.State);
    }

    [Fact]
    public void TheStateFollowsThePageAndAKeyPressStartsTheSound()
    {
        Assert.Equal((AudioBackendState.Suspended, 48000), (Audio.State, Audio.SampleRate));
        _node.Page("audio.startsAs('suspended')");
        Audio.LoadClip(1, Wav(), AudioFormat.Wav);
        // Not the rate a browser would pick by itself.
        Assert.Equal((AudioBackendState.Suspended, 48000), (Audio.State, Audio.SampleRate));
        // A browser complains about a source that starts before the player has done anything on the page.
        Play(10, 1, 1f);
        Settle();
        Play(11, 1, 2f);
        Play(12, 1, 3f);
        Audio.StopVoice(12);
        Assert.Empty(Playing());

        _node.Page("""fire(window, "keydown"); await audio.settle();""");
        Assert.Equal(AudioBackendState.Running, Audio.State);
        Assert.Equal([1f, 2f], Playing().Select(static v => v.Rate).Order());
        _node.Page("""document.hidden = true; fire(document, "visibilitychange"); await audio.settle();""");
        Assert.Equal(AudioBackendState.Suspended, Audio.State);
        // With a gamepad in hand nobody would press a key for it.
        _node.Page("""document.hidden = false; fire(document, "visibilitychange"); await audio.settle();""");
        Assert.Equal(AudioBackendState.Running, Audio.State);
    }
}

public sealed class PageAudioContractTests() : BrowserAudioContractTests(threaded: false);

/// <summary>A worker has no Web Audio, so its page makes the sound.</summary>
public sealed class WorkerAudioContractTests() : BrowserAudioContractTests(threaded: true);
