using System.Buffers.Binary;
using System.Numerics;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Host.Desktop;

namespace Icicle.Hosts.Tests;

/// <summary>What comes out of the mixer that the desktop and phones share, sample by sample.</summary>
public sealed class DesktopAudioMixTests : IDisposable
{
    private const int Rate = 48_000;

    private readonly DesktopAudio _audio = DesktopAudio.Create(headlessNull: true)!;

    public void Dispose() => _audio.Dispose();

    /// <summary>A WAV file of 32-bit floats: 16 bits would hide what the mixer does below -96 dB.</summary>
    private static byte[] Wav(int channels, float[] samples)
    {
        var bytes = new byte[44 + samples.Length * 4];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 36 + samples.Length * 4);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 3);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), Rate);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), Rate * channels * 4);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), (short)(channels * 4));
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 32);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), samples.Length * 4);
        for (var i = 0; i < samples.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(44 + i * 4), samples[i]);
        return bytes;
    }

    private static float[] Tone(double hertz, int frames = Rate) => [.. Enumerable.Range(0, frames).Select(i => (float)Math.Sin(2 * Math.PI * hertz * i / Rate))];

    private (float[] Left, float[] Right) Read(int frames)
    {
        var both = new float[frames * 2];
        Assert.True(_audio.Read(both));
        return ([.. both.Where(static (_, i) => i % 2 == 0)], [.. both.Where(static (_, i) => i % 2 == 1)]);
    }

    /// <summary>The loudness of a sound in decibels, where 0 is a tone that swings from -1 to 1.</summary>
    private static double Decibels(ReadOnlySpan<float> samples)
    {
        var sum = 0.0;
        foreach (var s in samples) sum += (double)s * s;
        return 10 * Math.Log10(2 * sum / samples.Length);
    }

    private static AudioVoiceMix At(float left, float right, float cutoff = 20_000f, float echo = 0f, bool loop = true) =>
        new(left, right, echo, cutoff, 1f, loop, Spatial: true);

    private static float[] Noise(int frames, int seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, frames).Select(_ => random.NextSingle() * 2f - 1f)];
    }

    [Fact]
    public void ASpatialVoiceIsAsLoudInEachEarAsItWasTold()
    {
        _audio.LoadClip(1, Wav(1, Tone(1000)), AudioFormat.Wav);
        _audio.PlayVoice(1, 1, 0f, At(0.5f, 0.1f));
        var (left, right) = Read(9600);
        Assert.Equal(-6.02, Decibels(left.AsSpan(4800)), 0.05);
        Assert.Equal(-20.0, Decibels(right.AsSpan(4800)), 0.05);
    }

    // The two channels of the clip are one second of a tone and one of silence: mixed down, each is half as loud.
    [Fact]
    public void ASpatialVoiceOfAStereoClipComesFromOnePlaceAndAFlatOneKeepsItsChannels()
    {
        var tone = Tone(1000);
        var clip = new float[tone.Length * 2];
        for (var i = 0; i < tone.Length; i++) clip[i * 2] = tone[i];
        _audio.LoadClip(1, Wav(2, clip), AudioFormat.Wav);

        _audio.PlayVoice(1, 1, 0f, At(1f, 1f));
        var spatial = Read(9600);
        Assert.Equal(-6.02, Decibels(spatial.Left.AsSpan(4800)), 0.05);
        Assert.Equal(-6.02, Decibels(spatial.Right.AsSpan(4800)), 0.05);

        _audio.UpdateVoices([new AudioVoiceChange(1, new AudioVoiceMix(1f, 1f, 0f, 200f, 1f, Loop: true, Spatial: false))]);
        Read(4800);
        var flat = Read(4800);
        Assert.Equal(0.0, Decibels(flat.Left), 0.05);
        Assert.All(flat.Right, static sample => Assert.Equal(0f, sample));
    }

    // A second-order Butterworth filter, warped by the bilinear transform: |H|^2 = 1 / (1 + (tan(pi f / rate) / tan(pi cutoff / rate))^4).
    [Theory]
    [InlineData(1000, 1000, -3.01)]
    [InlineData(4000, 1000, -24.4)]
    [InlineData(250, 1000, -0.02)]
    [InlineData(8000, 20000, -0.03)]
    public void ASpatialVoiceIsDullAboveItsCutoff(double hertz, float cutoff, double decibels)
    {
        _audio.LoadClip(1, Wav(1, Tone(hertz)), AudioFormat.Wav);
        _audio.PlayVoice(1, 1, 0f, At(1f, 1f, cutoff));
        Assert.Equal(decibels, Decibels(Read(9600).Left.AsSpan(4800)), 0.1);
    }

    [Fact]
    public void ALoudnessThatChangesGlidesThereWithinAStep()
    {
        _audio.LoadClip(1, Wav(1, [.. Enumerable.Repeat(1f, Rate)]), AudioFormat.Wav);
        _audio.PlayVoice(1, 1, 0f, At(1f, 1f));
        Read(4800);
        _audio.UpdateVoices([new AudioVoiceChange(1, At(0f, 0.5f))]);
        var (left, right) = Read(800);

        // Written at once, the first sample would already be 0.
        for (var i = 1; i < left.Length; i++) Assert.InRange(left[i - 1] - left[i], -0.0001f, 0.01f);
        Assert.Equal(0f, left[^1], 4);
        Assert.Equal(0.5f, right[^1], 3);
    }

    [Fact]
    public void AVoiceStartsAtItsOffsetAndPlaysAtItsPitch()
    {
        _audio.LoadClip(1, Wav(1, Tone(500)), AudioFormat.Wav);
        _audio.PlayVoice(1, 1, 0.5f, new AudioVoiceMix(1f, 1f, 0f, 20_000f, 2f, Loop: false, Spatial: false));
        // Half a second is left, which plays in a quarter of one, an octave up.
        var (left, _) = Read(Rate);
        Assert.Equal(-0.0, Decibels(left.AsSpan(0, 11_000)), 0.3);
        Assert.Equal(250, left.Take(12_000).Zip(left.Skip(1)).Count(static pair => pair.First < 0f && pair.Second >= 0f), 3.0);
        Assert.All(left.Skip(12_100), static sample => Assert.Equal(0f, sample));
    }

    /// <summary>What each ear hears of <paramref name="sound"/> in a room, by the plain sum over the room.</summary>
    private static double InRoom(float[] sound, float[] room, int frame)
    {
        var sum = 0.0;
        for (var k = Math.Max(0, frame - sound.Length + 1); k < room.Length && k <= frame; k++) sum += (double)room[k] * sound[frame - k];
        return sum;
    }

    // The room is longer than one block and no multiple of it.
    [Fact]
    public void AVoiceIsHeardInARoomAsIfItRangInIt()
    {
        float[] left = Noise(1500, 1), right = Noise(1500, 2);
        _audio.LoadClip(1, Wav(1, Noise(2000, 3)), AudioFormat.Wav);
        _audio.PlayVoice(1, 1, 0f, At(1f, 1f, loop: false));
        var dry = Read(5760).Left;

        _audio.SetRoom(0, left, right);
        _audio.SetOutput(new AudioOutput(0.5f, 0f));
        Read(480); // The rooms open within one block.
        _audio.PlayVoice(1, 1, 0f, At(0f, 0f, echo: 0.25f, loop: false));
        var wet = Read(5760);
        for (var frame = 0; frame < 5000; frame += 7)
        {
            var at = frame - 512;
            Assert.Equal(at < 0 ? 0.0 : 0.125 * InRoom(dry, left, at), wet.Left[frame], 0.0002);
            Assert.Equal(at < 0 ? 0.0 : 0.125 * InRoom(dry, right, at), wet.Right[frame], 0.0002);
        }
    }

    [Fact]
    public void ARoomRingsOnAfterItsVoiceStoppedAndThenFallsSilent()
    {
        float[] room = [.. Enumerable.Repeat(0.01f, 4800)];
        _audio.SetRoom(1, room, room);
        _audio.SetOutput(new AudioOutput(0f, 1f));
        _audio.LoadClip(1, Wav(1, [.. Enumerable.Repeat(1f, Rate)]), AudioFormat.Wav);
        _audio.PlayVoice(1, 1, 0f, At(0f, 0f, echo: 1f));
        Read(9600);
        _audio.StopVoice(1);
        var (left, _) = Read(9600);
        Assert.Equal(48f, left[0], 1f);
        Assert.Equal(24f, left[2400 + 512], 1f);
        Assert.All(left.Skip(4800 + 1024), static sample => Assert.Equal(0f, sample, 4));
    }

    [Fact]
    public void TwoRoomsSoundAtOnceAndAReplacedRoomIsGone()
    {
        static float[] Click(float loudness) => [loudness, .. new float[99]];
        _audio.LoadClip(1, Wav(1, [.. Enumerable.Repeat(1f, Rate)]), AudioFormat.Wav);
        _audio.SetRoom(0, Click(1f), Click(0f));
        _audio.SetRoom(1, Click(0f), Click(1f));
        _audio.SetOutput(new AudioOutput(0.75f, 0.25f));
        _audio.PlayVoice(1, 1, 0f, At(0f, 0f, echo: 1f));
        var both = Read(4800);
        Assert.Equal((0.75f, 0.25f), (MathF.Round(both.Left[^1], 4), MathF.Round(both.Right[^1], 4)));

        _audio.SetRoom(0, Click(0f), Click(1f));
        var replaced = Read(4800);
        Assert.Equal((0f, 1f), (MathF.Round(replaced.Left[^1], 4), MathF.Round(replaced.Right[^1], 4)));
    }

    [Fact]
    public void WhatNobodyHearsIsNotMixed()
    {
        Assert.All(Read(480).Left, static sample => Assert.Equal(0f, sample));
        _audio.Dispose();
        Assert.False(_audio.Read(new float[960]));
    }

    private static AudioVoiceMix Around(float gain, Vector3 direction) =>
        new(gain, gain, 0f, 20_000f, 1f, Loop: true, Spatial: true, Headphones: true, Direction: direction);

    /// <summary>How loud the tones of each third of an octave are, from 250 Hz to 16 kHz, in decibels.</summary>
    private static double[] Thirds(float[] click) => [.. Enumerable.Range(0, 19).Select(third =>
    {
        const int tones = 24;
        var power = 0.0;
        for (var tone = 0; tone < tones; tone++)
        {
            var from = 250 * Math.Pow(2, (third - 0.5) / 3);
            var hertz = from + from * (Math.Pow(2, 1.0 / 3) - 1) * (tone + 0.5) / tones;
            double re = 0, im = 0;
            for (var i = 0; i < click.Length; i++)
            {
                if (click[i] == 0f) continue;
                var (sin, cos) = Math.SinCos(2 * Math.PI * hertz * i / Rate);
                re += click[i] * cos;
                im += click[i] * sin;
            }
            power += (re * re + im * im) / tones;
        }
        return 10 * Math.Log10(power);
    })];

    // The measured heads that browsers play, all 256 samples of them, put into thirds of an octave outside of the engine: what
    // the left and the right ear hear of a click from each direction.
    [Theory]
    [InlineData("ahead", 0, 0,
        new[] { 3.5, 2.6, 1.1, -1.1, -1.4, -0.6, -4, -6.2, -3.5, -0.4, -1.6, -1.5, -0.8, -2.6, -8.6, -10.7, -9, 1.3, 0.5 },
        new[] { 3.5, 2.6, 1.1, -1.1, -1.4, -0.6, -4, -6.2, -3.5, -0.4, -1.6, -1.5, -0.8, -2.6, -8.6, -10.7, -9, 1.3, 0.5 })]
    [InlineData("right", 90, 0,
        new[] { 1.3, 0.5, -0.2, -1.6, -1.3, -3.4, -4.9, -6.1, -7.2, -9.1, -10.8, -13.9, -18.7, -23.8, -23.1, -23.2, -27.2, -27.5, -31.7 },
        new[] { 4.2, 3.6, 3.6, 4, 3.8, 2.5, 1.6, 0, -1, -2, -1.2, -0.6, -1, 1.7, 2.6, -2.1, 1, 0.2, 0.6 })]
    [InlineData("behind on the left", 225, 0,
        new[] { 2.9, 2.4, 2.6, 3, 2.3, 2, 1, 0.5, -0.6, -2.8, -4.6, -4.4, -6, -6.5, -2.9, -6.3, 0.2, -2, -4.3 },
        new[] { 0.6, -0.6, -1.8, -3, -4.4, -7.4, -8.7, -11, -9.8, -8.7, -10.3, -12.4, -13.5, -16.7, -24.6, -23.6, -17.5, -23.8, -24.1 })]
    [InlineData("ahead on the right and above", 30, 30,
        new[] { 2.2, 0.3, 0.1, -0.2, -3.4, -10.9, -11.3, -6, -5.2, -7.2, -8.2, -6.5, -6.7, -7.9, -10, -16.2, -18.6, -13.5, -11.8 },
        new[] { 2.8, 1.5, 2.1, 1.3, -1.2, -1.8, -3.7, -1.1, 0.2, -1.2, -1.5, 1.2, 2, 2.4, 2.1, -1.5, -6.6, -2.1, 2.7 })]
    [InlineData("above", 0, 90,
        new[] { 2.5, 1.5, 0.1, -1.8, -4.3, -5.1, -4.5, -3.5, -5.2, -6.3, -5.7, -5.1, -5.4, -5.5, -3.8, -3.4, -6.7, -12.6, -15.9 },
        new[] { 2.5, 1.5, 0.1, -1.8, -4.3, -5.1, -4.5, -3.5, -5.2, -6.3, -5.7, -5.1, -5.4, -5.5, -3.8, -3.4, -6.7, -12.6, -15.9 })]
    public void OnHeadphonesASoundIsHeardAsHeadsHearItFromThere(string from, double clockwise, double up, double[] left, double[] right)
    {
        var (sinA, cosA) = Math.SinCos(clockwise * Math.PI / 180);
        var (sinE, cosE) = Math.SinCos(up * Math.PI / 180);
        _audio.LoadClip(1, Wav(1, [1f, .. new float[4799]]), AudioFormat.Wav);
        _audio.PlayVoice(1, 1, 0f, Around(1f, new Vector3((float)(sinA * cosE), (float)sinE, (float)(-cosA * cosE))));
        var heard = Read(960);
        double[] missed = [.. Thirds(heard.Left).Zip(left, static (a, b) => a - b), .. Thirds(heard.Right).Zip(right, static (a, b) => a - b)];
        var miss = Math.Sqrt(missed.Average(static decibels => decibels * decibels));
        Assert.True(miss < 1.5, $"{from}: {miss:0.00} dB");
    }

    [Fact]
    public void ASoundFromTheSideIsHeardByTheFarEarLater()
    {
        _audio.LoadClip(1, Wav(1, [1f, .. new float[4799]]), AudioFormat.Wav);
        _audio.PlayVoice(1, 1, 0f, Around(1f, Vector3.UnitX));
        var (left, right) = Read(960);
        // Around a head it is 0.6 to 0.7 ms.
        Assert.InRange((First(left) - First(right)) / 48.0, 0.55, 0.75);

        static int First(float[] ear) => Array.FindIndex(ear, sample => MathF.Abs(sample) > 0.5f * ear.Max(MathF.Abs));
    }

    [Fact]
    public void ASoundThatWalksAroundTheHeadDoesNotClick()
    {
        const double hertz = 500;
        _audio.LoadClip(1, Wav(1, Tone(hertz)), AudioFormat.Wav);
        _audio.PlayVoice(1, 1, 0f, Around(1f, new Vector3(0f, 0f, -1f)));
        var ear = new List<float>();
        for (var step = 0; step < 90; step++)
        {
            var (sin, cos) = MathF.SinCos(step * 4f * MathF.PI / 180f);
            _audio.UpdateVoices([new AudioVoiceChange(1, Around(1f, new Vector3(sin, 0f, -cos)))]);
            ear.AddRange(Read(480).Left);
        }
        // How sharply the wave bends: for this tone at its loudest (3 dB) this much, and at a click far more.
        var bend = Math.Pow(2 * Math.PI * hertz / Rate, 2) * 1.5;
        for (var i = 1000; i < ear.Count; i++) Assert.InRange(Math.Abs(ear[i] - 2 * ear[i - 1] + ear[i - 2]), 0, 1.5 * bend);
    }

    [Fact]
    public void PuttingOnHeadphonesWhileASoundPlaysKeepsItPlaying()
    {
        _audio.LoadClip(1, Wav(1, Tone(1000)), AudioFormat.Wav);
        _audio.PlayVoice(1, 1, 0f, At(0f, 1f));
        Read(480);
        _audio.UpdateVoices([new AudioVoiceChange(1, Around(1f, -Vector3.UnitX))]);
        Read(960);
        var (left, right) = Read(4800);
        Assert.InRange(Decibels(left) - Decibels(right), 5, 12);
        _audio.UpdateVoices([new AudioVoiceChange(1, At(0f, 1f))]);
        Read(480);
        Assert.Equal((-300.0, 0.0), (Math.Max(-300, Decibels(Read(4800).Left)), Math.Round(Decibels(Read(4800).Right), 1)));
    }

    /// <summary>Two seconds of a noise that has as much power in every octave, as most sounds of a game have.</summary>
    private static float[] Pink()
    {
        var pink = new float[2 * Rate];
        var (low, mid, high) = (0f, 0f, 0f);
        var white = Noise(pink.Length, seed: 5);
        for (var i = 0; i < pink.Length; i++)
        {
            (low, mid, high) = (0.99765f * low + white[i] * 0.0990460f, 0.96300f * mid + white[i] * 0.2965164f, 0.57000f * high + white[i] * 1.0526913f);
            pink[i] = 0.05f * (low + mid + high + white[i] * 0.1848f);
        }
        return pink;
    }

    /// <summary>What a game with one source and ears at the origin lets the player hear, and the World Hash after its last Step.</summary>
    private static async Task<(float[] Left, float[] Right, string Hash)> PlayAsync(Vector3 source, bool headphones, bool aloud = true)
    {
        using var output = DesktopAudio.Create(headlessNull: true)!;
        var files = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = Wav(1, Pink()) });
        await using var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [files]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: aloud ? output : new NullAudioBackend())));
        await app.StartAsync();
        app.World.SetResource(new AudioMixer { Headphones = headphones });
        app.World.Spawn(new Transform(), new AudioListener());
        app.World.Spawn(new Transform(source), new AudioSource
        {
            Clip = app.Assets.Load("icicle.audio:a.wav"), State = AudioPlayState.Playing, Flags = AudioSourceFlags.Spatial | AudioSourceFlags.Loop, MaxDistance = 1e6f,
        });
        await app.Assets.SettledAsync();
        var both = new List<float>();
        for (var step = 0; step < 150; step++)
        {
            app.Step(0.02);
            var mixed = new float[960 * 2];
            if (aloud) Assert.True(output.Read(mixed));
            // The first Steps load the clip and fade in.
            if (step >= 50) both.AddRange(mixed);
        }
        return ([.. both.Where(static (_, i) => i % 2 == 0)], [.. both.Where(static (_, i) => i % 2 == 1)], WorldHasher.Compute(app.World, handle => app.Assets.GetInfo(handle)?.Ref ?? string.Empty).Hash);
    }

    [Fact]
    public async Task AGameIsHeardFromWhereItsSoundsAreAndItsWorldStaysAsItIs()
    {
        var (left, right, hash) = await PlayAsync(new Vector3(2f, 0f, -2f * MathF.Sqrt(3f)), headphones: false);

        // Of the length 1 the way goes 0.5 to the right, which an equal-power panner turns into 60 of 90 degrees.
        Assert.Equal(20 * Math.Log10(Math.Tan(Math.PI / 3)), Decibels(right) - Decibels(left), 0.1);
        Assert.Equal((await PlayAsync(new Vector3(2f, 0f, -2f * MathF.Sqrt(3f)), headphones: false, aloud: false)).Hash, hash);
    }

    [Fact]
    public async Task PuttingOnHeadphonesDoesNotMakeAGameLouder()
    {
        static double Loudness((float[] Left, float[] Right, string) heard) => Decibels([.. heard.Left, .. heard.Right]);
        var ahead = new Vector3(0f, 0f, -4f);
        Assert.Equal(Loudness(await PlayAsync(ahead, headphones: false)), Loudness(await PlayAsync(ahead, headphones: true)), 1.0);
    }
}
