using System.Numerics;
using Icicle.Core;

namespace Icicle.Audio.Tests;

/// <summary>The sound that a room gets from its size, which rooms the ears hear, and what the walls of a room keep out.</summary>
public sealed class AudioRoomTests : IAsyncDisposable
{
    private const int Rate = 48_000;

    /// <summary>Seconds in which the tones around <paramref name="hertz"/> lose 60 dB, from where they have lost 5 dB to where they have lost 25.</summary>
    private static double DecayOf(float[] room, double hertz)
    {
        // A band of an octave: the band-pass filter of the Audio EQ Cookbook, run twice.
        var (w, q) = (2 * Math.PI * hertz / Rate, Math.Sqrt(2));
        var alpha = Math.Sin(w) / (2 * q);
        double[] band = [.. room.Select(static s => (double)s)];
        for (var pass = 0; pass < 2; pass++)
        {
            double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
            for (var i = 0; i < band.Length; i++)
            {
                var y = (alpha * (band[i] - x2) + 2 * Math.Cos(w) * y1 - (1 - alpha) * y2) / (1 + alpha);
                (x2, x1, y2, y1, band[i]) = (x1, band[i], y1, y, y);
            }
        }
        // How much is still to come at each moment.
        var left = new double[band.Length + 1];
        for (var i = band.Length - 1; i >= 0; i--) left[i] = left[i + 1] + band[i] * band[i];
        int Lost(double decibels) => Array.FindIndex(left, at => at <= left[0] * Math.Pow(10, -decibels / 10));
        return (Lost(25) - Lost(5)) * 3.0 / Rate;
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(1.5f)]
    [InlineData(4f)]
    public void ARoomDiesAwayInItsEchoTime(float seconds)
    {
        var (left, right) = AudioRoom.Click(seconds, brightness: 0.5f);
        Assert.InRange(DecayOf(left, 1000), 0.9 * seconds, 1.1 * seconds);
        Assert.InRange(DecayOf(right, 1000), 0.9 * seconds, 1.1 * seconds);
    }

    [Fact]
    public void HighTonesDieAwaySoonerInARoomThatIsNotBright()
    {
        Assert.InRange(DecayOf(AudioRoom.Click(2f, brightness: 1f).Left, 8000), 1.8, 2.2);
        Assert.InRange(DecayOf(AudioRoom.Click(2f, brightness: 0.25f).Left, 8000), 0.4, 0.8);
    }

    [Theory]
    [InlineData(0.2f)]
    [InlineData(3f)]
    public void EveryRoomIsAsLoudAsASourceAheadAndDifferentInEachEar(float seconds)
    {
        var (left, right) = AudioRoom.Click(seconds, 0.5f);
        double l = left.Sum(static s => (double)s * s), r = right.Sum(static s => (double)s * s), both = left.Zip(right, static (a, b) => (double)a * b).Sum();
        Assert.Equal(1.0, l + r, 0.001);
        Assert.Equal(0.5, l, 0.05);
        Assert.InRange(Math.Abs(both), 0.0, 0.05);
    }

    // Sabine: 0.161 s/m * volume / (0.15 * surface).
    [Theory]
    [InlineData(VolumeShape.Box, 5f, 1.5f, 5f, 1.00625f)] // 300 m3 and 320 m2
    [InlineData(VolumeShape.Box, 1f, 1f, 1f, 0.35778f)] // 8 m3 and 24 m2
    [InlineData(VolumeShape.Box, 0.2f, 0.2f, 0.2f, 0.2f)] // a box to sit in: no shorter than this
    [InlineData(VolumeShape.Box, 100f, 100f, 100f, 4f)] // and no longer than this
    [InlineData(VolumeShape.Sphere, 6f, 0f, 0f, 2.14667f)] // radius / 3 is volume / surface
    [InlineData(VolumeShape.Capsule, 2f, 0f, 0f, 0.71556f)] // no straight part: a sphere of 2 m
    public void AnEchoWithoutATimeTakesItFromTheSizeOfItsVolume(VolumeShape shape, float x, float y, float z, float seconds)
    {
        var volume = new Volume { Shape = shape, HalfExtents = new Vector3(x, y, z), Radius = x, HalfHeight = y };
        Assert.Equal(seconds, AudioRoom.SecondsOf(volume, TransformMath.GlobalMatrix(new Transform())), 4);
    }

    [Fact]
    public void TheSizeOfAVolumeIsThatInTheWorld()
    {
        var matrix = TransformMath.GlobalMatrix(new Transform(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 1f), new Vector3(5f, 1.5f, 5f)));
        Assert.Equal(1.00625f, AudioRoom.SecondsOf(new Volume(), matrix), 4);
        Assert.Equal(1.5f, AudioRoom.SecondsOf(new Volume { Flags = VolumeFlags.Enabled | VolumeFlags.Unbound }, matrix));
    }

    private readonly FakeAudioBackend _heard = new();
    private App _app = null!;
    private Entity _ears;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }

    /// <summary>Ears at the origin and a source 4 m ahead of them, a quarter as loud as from 1 m if it did not fade to silence.</summary>
    private async Task StartAsync(AudioSourceFlags flags = AudioSourceFlags.Spatial)
    {
        var files = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(Rate, 1, Rate) });
        _app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [files]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: _heard)));
        await _app.StartAsync();
        var clip = _app.Assets.Load("icicle.audio:a.wav");
        await _app.Assets.SettledAsync();
        _ears = _app.World.Spawn(new Transform(), new AudioListener());
        _app.World.Spawn(new Transform(new Vector3(0f, 0f, -4f)), new AudioSource { Clip = clip, MaxDistance = 1e6f, Flags = flags | AudioSourceFlags.Autoplay | AudioSourceFlags.Loop });
    }

    private Entity Room(float x, float halfSize, AudioVolume audio, float blend = 0f, int priority = 0, float weight = 1f) => _app.World.Spawn(
        new Transform(new Vector3(x, 0f, 0f)), audio, new Volume { HalfExtents = new Vector3(halfSize), BlendRadius = blend, Priority = priority, Weight = weight });

    private void HearFrom(float x)
    {
        _app.World.Set(_ears, new Transform(new Vector3(x, 0f, 0f)));
        _app.Step(0.01);
    }

    [Fact]
    public async Task InARoomTheEchoFadesSlowerThanTheSourceItself()
    {
        await StartAsync();
        Room(0f, 10f, new AudioVolume { Echo = 0.3f, EchoTime = 1f });
        _app.Step(0.01);

        Assert.Equal((0, Rate, Rate), Assert.Single(_heard.Rooms));
        Assert.Equal(new AudioOutput(0.3f, 0f), Assert.Single(_heard.Outputs));
        var mix = Assert.Single(_heard.Played).Mix;
        // 12 dB less for the source itself, and 6 dB less for what it leaves in the room.
        Assert.Equal(0.25f, MathF.Sqrt(mix.Left * mix.Left + mix.Right * mix.Right), 4);
        Assert.Equal(0.5f, mix.Echo, 4);

        for (var i = 0; i < 3; i++) _app.Step(0.01);
        Assert.Single(_heard.Rooms);
        Assert.Single(_heard.Outputs);
    }

    [Fact]
    public async Task WithoutARoomNothingIsSentIntoOne()
    {
        await StartAsync();
        Room(0f, 10f, new AudioVolume { Sfx = 0.5f });
        _app.Step(0.01);
        Assert.Equal(0f, Assert.Single(_heard.Played).Mix.Echo);
        Assert.Empty(_heard.Rooms);
        Assert.Empty(_heard.Outputs);
    }

    [Fact]
    public async Task AFlatSoundHasNoEcho()
    {
        await StartAsync(AudioSourceFlags.None);
        Room(0f, 10f, new AudioVolume { Echo = 0.3f });
        _app.Step(0.01);
        Assert.Equal(0f, Assert.Single(_heard.Played).Mix.Echo);
    }

    // A hall from -10 to 0 m and a corridor from 1 m on, whose surfaces blend over the meter between them.
    [Fact]
    public async Task HalfwayThroughADoorwayBothRoomsSound()
    {
        await StartAsync();
        Room(-5f, 5f, new AudioVolume { Echo = 0.4f, EchoTime = 2f }, blend: 1f);
        Room(6f, 5f, new AudioVolume { Echo = 0.2f, EchoTime = 0.5f }, blend: 1f, priority: 1);

        HearFrom(-1f);
        Assert.Equal((0, 2 * Rate, 2 * Rate), Assert.Single(_heard.Rooms));
        Assert.Equal(new AudioOutput(0.4f, 0f), _heard.Outputs[^1]);

        HearFrom(0.5f);
        Assert.Equal([(0, 2 * Rate, 2 * Rate), (1, Rate / 2, Rate / 2)], _heard.Rooms);
        // Both weigh a half, and the corridor, which is higher, covers half of the hall.
        Assert.Equal(0.4f * 0.5f * 0.5f, _heard.Outputs[^1].RoomA, 5);
        Assert.Equal(0.2f * 0.5f, _heard.Outputs[^1].RoomB, 5);

        HearFrom(2f);
        Assert.Equal(new AudioOutput(0f, 0.2f), _heard.Outputs[^1]);

        // Back again: each still has its place.
        HearFrom(-1f);
        Assert.Equal(2, _heard.Rooms.Count);
        Assert.Equal(new AudioOutput(0.4f, 0f), _heard.Outputs[^1]);
    }

    [Fact]
    public async Task RoomsThatSoundAlikeAreOne()
    {
        await StartAsync();
        Room(-5f, 5f, new AudioVolume { Echo = 0.4f, EchoTime = 1f }, blend: 1f);
        Room(6f, 5f, new AudioVolume { Echo = 0.2f, EchoTime = 1.01f }, blend: 1f);
        HearFrom(0.5f);
        Assert.Single(_heard.Rooms);
        Assert.Equal(0.2f, _heard.Outputs[^1].RoomA, 5);
        Assert.Equal(0f, _heard.Outputs[^1].RoomB);
    }

    [Fact]
    public async Task OfThreeRoomsTheTwoLoudestAreHeard()
    {
        await StartAsync();
        Room(0f, 10f, new AudioVolume { Echo = 0.9f, EchoTime = 1f });
        Room(0f, 10f, new AudioVolume { Echo = 0.4f, EchoTime = 2f }, priority: 1, weight: 0.5f);
        Room(0f, 10f, new AudioVolume { Echo = 0.8f, EchoTime = 3f }, priority: 2, weight: 0.5f);
        _app.Step(0.01);
        // 0.9 / 4, 0.4 / 4 and 0.8 / 2.
        Assert.Equal([3 * Rate, Rate], _heard.Rooms.OrderBy(static room => room.Room).Select(static room => room.Left));
        Assert.Equal(new AudioOutput(0.4f, 0.225f), _heard.Outputs[^1]);
    }

    [Fact]
    public async Task ARoomThatOnlyKeepsSoundOutHasNoEchoAndCoversWhatIsUnderIt()
    {
        await StartAsync();
        Room(0f, 50f, new AudioVolume { Echo = 0.4f, EchoTime = 2f });
        var hut = Room(0f, 1f, new AudioVolume { Walls = 1f }, priority: 1);
        _app.Step(0.01);
        Assert.Empty(_heard.Outputs);
        _app.World.Despawn(hut);
        _app.Step(0.01);
        Assert.Equal(new AudioOutput(0.4f, 0f), _heard.Outputs[^1]);
    }

    [Fact]
    public async Task RoomsThatOthersCoverWhollyAreNotMade()
    {
        await StartAsync();
        Room(0f, 50f, new AudioVolume { Echo = 0.4f, EchoTime = 2f });
        Room(0f, 20f, new AudioVolume { Echo = 0.4f, EchoTime = 1f }, priority: 1);
        var hut = Room(0f, 1f, new AudioVolume { Walls = 1f }, priority: 2);
        for (var i = 0; i < 3; i++) _app.Step(0.01);
        Assert.Empty(_heard.Rooms);

        _app.World.Despawn(hut);
        for (var i = 0; i < 3; i++) _app.Step(0.01);
        Assert.Equal((0, Rate, Rate), Assert.Single(_heard.Rooms));
    }

    private AudioVoiceMix Told => _heard.Updated.Count > 0 ? _heard.Updated[^1].Mix : _heard.Played[^1].Mix;

    /// <summary>What the source is told when the ears have come to <paramref name="x"/>: its loudness with what the way there takes from it given back, and its cutoff.</summary>
    private (float Loudness, float Cutoff) HeardFrom(float x)
    {
        HearFrom(x);
        var mix = Told;
        return (MathF.Sqrt(mix.Left * mix.Left + mix.Right * mix.Right) * MathF.Sqrt(x * x + 16f), mix.Cutoff);
    }

    // The source is 4 m ahead of the origin, in a hall from -10 to 10 m.
    [Fact]
    public async Task OnTheOtherSideOfAWallASoundIsQuieterAndDull()
    {
        await StartAsync();
        Room(0f, 10f, new AudioVolume { Walls = 1f });
        var (inside, open) = HeardFrom(9f);
        var (outside, dull) = HeardFrom(11f);
        Assert.Equal(1f, inside, 3);
        Assert.Equal(13_962.3f, open, 1f); // The air of 9.85 m.
        Assert.Equal(0.251189f, outside, 3); // 12 dB.
        Assert.Equal(1000f, dull, 1f);
    }

    [Fact]
    public async Task ADoorwayLetsASoundThroughStepByStep()
    {
        await StartAsync();
        Room(0f, 10f, new AudioVolume { Walls = 1f }, blend: 2f);
        var (halfway, dull) = HeardFrom(11f);
        Assert.Equal(0.501187f, halfway, 3); // 6 dB.
        Assert.Equal(4472.14f, dull, 1f); // Between 1000 and 20 000 Hz as the ear counts, by octaves.

        var before = HeardFrom(9.9f).Loudness;
        for (var x = 10f; x <= 12.1f; x += 0.1f)
        {
            var next = HeardFrom(x).Loudness;
            Assert.InRange(next, before * 0.9f, before * 1.001f);
            before = next;
        }
    }

    [Fact]
    public async Task EveryWallOnTheWayTakesItsShare()
    {
        await StartAsync();
        Room(0f, 10f, new AudioVolume { Walls = 0.5f, Echo = 1f });
        Room(20f, 9f, new AudioVolume { Walls = 0.5f, Echo = 1f });
        // Each lets half through, so three quarters are kept: 9 dB.
        Assert.Equal(0.354813f, HeardFrom(20f).Loudness, 3);
        // What gets into the room of the ears is less too: 9 dB, and the half of the 26 dB that 20.4 m take.
        Assert.Equal(0.354813f * 0.221391f, Told.Echo, 4);
    }
}
