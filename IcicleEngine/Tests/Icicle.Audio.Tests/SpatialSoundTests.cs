using System.Numerics;
using Icicle.Core;

namespace Icicle.Audio.Tests;

/// <summary>What a Game that places its sounds and its ears makes the player hear.</summary>
public sealed class SpatialSoundTests : IAsyncDisposable
{
    private const AudioSourceFlags Playing = AudioSourceFlags.Spatial | AudioSourceFlags.Autoplay;

    /// <summary>A Camera as the renderer defines it, as far as whoever looks for one by name needs it.</summary>
    private static readonly ComponentDefinition Camera = ComponentDefinition.Define(
        "icicle.Camera",
        ComponentSchema.Create(("order", FieldSchema.I32), ("target", FieldSchema.EnumOf("window", "image")), ("player", FieldSchema.U32)),
        requires: [CoreComponents.Transform]);

    private readonly FakeAudioBackend _heard = new();
    private App _app = null!;
    private AssetHandle _clip;
    private int _finished;

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    /// <summary>A World with a clip of <paramref name="seconds"/>.</summary>
    private async Task StartAsync(double seconds = 10, IHostAudio? audio = null)
    {
        var files = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, (int)(48_000 * seconds)) });
        var count = SystemDefinition.Define("test.countFinished", on: CoreSchedules.PostUpdate, after: [AudioPlugin.AudioSetId], run: (MessageReader<AudioFinished> finished) =>
        {
            foreach (var _ in finished) _finished++;
        });
        _app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [files, count]), new PluginDefinition("icicle.testCamera", requires: [TransformPlugin.Instance], register: [Camera]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: audio ?? _heard)));
        await _app.StartAsync();
        _clip = _app.Assets.Load("icicle.audio:a.wav");
        await _app.Assets.SettledAsync();
    }

    private Entity Source(Vector3 at, float maxDistance = 50f, float doppler = 0f) =>
        _app.World.Spawn(new Transform(at), new AudioSource { Clip = _clip, Flags = Playing, MaxDistance = maxDistance, Doppler = doppler });

    private void Move(Entity entity, Vector3 to) => _app.World.Set(entity, new Transform(to));

    [Fact]
    public async Task ASourceBeyondItsMaxDistanceHasNoVoiceAndEndsOnTime()
    {
        await StartAsync(seconds: 0.5);
        var source = Source(new Vector3(0f, 0f, -50f));
        _app.Step(0.25);
        Assert.Equal((AudioPlayState.Playing, 0.25f), (_app.World.Get<AudioSource>(source).State, _app.World.Get<AudioSource>(source).Time));
        _app.Step(0.26);
        Assert.Equal(AudioPlayState.Stopped, _app.World.Get<AudioSource>(source).State);
        Assert.Equal(1, _finished);
        Assert.Empty(_heard.Played);
        Assert.Empty(_heard.LoadClipCalls);
    }

    [Fact]
    public async Task ASourceThatComesWithinItsMaxDistanceIsHeardWhereItHasGotToAndFallsSilentWhenItLeaves()
    {
        await StartAsync();
        var source = Source(new Vector3(0f, 0f, -60f));
        _app.Step(0.5);
        Move(source, new Vector3(0f, 0f, -10f));
        _app.Step(0.5);
        Assert.Equal(0.5f, Assert.Single(_heard.Played).Offset, 5);
        Move(source, new Vector3(0f, 0f, -60f));
        _app.Step(0.5);
        Assert.Equal(_heard.Played[0].VoiceId, Assert.Single(_heard.Stopped));
        Move(source, new Vector3(0f, 0f, -10f));
        _app.Step(0.5);
        Assert.Equal(1.5f, _heard.Played[1].Offset, 5);
    }

    // At 30 m the air has taken half of the power at 8 kHz, and that frequency falls with the square root of the distance.
    [Theory]
    [InlineData(1f, 20_000f)]
    [InlineData(30f, 8_000f)]
    [InlineData(120f, 4_000f)]
    public async Task TheAirMakesWhatIsFarDull(float distance, float cutoff)
    {
        await StartAsync();
        Source(new Vector3(0f, 0f, -distance), maxDistance: 1000f);
        _app.Step(0.1);
        Assert.Equal(cutoff, Assert.Single(_heard.Played).Mix.Cutoff, 1f);
    }

    [Fact]
    public async Task ASoundSentWithAPlaceComesFromThereAndStaysThere()
    {
        await StartAsync();
        var ears = _app.World.Spawn(new Transform(), new AudioListener());
        _app.World.Send(new PlaySound(_clip, new Vector3(3f, 0f, 0f)));
        _app.Step(0.1);
        // By hand: (1/3 - 1/50) / (1 - 1/50) at 3 m.
        var there = Assert.Single(_heard.Played).Mix;
        Assert.Equal((0f, 0.319728f), (MathF.Round(there.Left, 5), MathF.Round(there.Right, 6)));

        Move(ears, new Vector3(6f, 0f, 0f));
        _app.Step(0.1);
        var passed = Assert.Single(_heard.Updated).Mix;
        Assert.Equal((0.319728f, 0f), (MathF.Round(passed.Left, 6), MathF.Round(passed.Right, 5)));
    }

    [Fact]
    public async Task ASoundSentFromTooFarAwayIsNotPlayed()
    {
        await StartAsync(seconds: 0.5);
        _app.World.Send(new PlaySound(_clip, new Vector3(20f, 0f, 0f)) { MaxDistance = 20f });
        _app.Step(0.1);
        _app.Step(0.5);
        Assert.Empty(_heard.Played);
        Assert.Empty(_app.World.Resource<AudioRuntime>().Status(_app.World, _app.Assets, new AudioMixer()).ActiveVoices);
    }

    [Fact]
    public async Task WithoutAListenerTheEarsAreAtTheCameraOfTheWindow()
    {
        await StartAsync();
        ComponentInit Place(float x) => CoreComponents.Transform.Init(("translation", new[] { x, 0f, 0f }));
        _app.World.Spawn(Place(-8f), Camera.Init(("order", 0), ("target", "image")));
        _app.World.Spawn(Place(-4f), Camera.Init(("order", 5), ("target", "window")));
        _app.World.Spawn(Place(4f), Camera.Init(("order", 1), ("target", "window")));
        Source(new Vector3(2f, 0f, 0f));
        _app.Step(0.1);
        Assert.Equal(0f, Assert.Single(_heard.Played).Mix.Right, 4);

        _app.World.Spawn(new Transform(), new AudioListener());
        _app.Step(0.1);
        Assert.Equal(0f, Assert.Single(_heard.Updated).Mix.Left, 4);
    }

    // A tenth of the speed of sound away is a tenth lower, and the same towards the ears is a tenth higher.
    [Theory]
    [InlineData(1f, 3.43f, 0.9f)]
    [InlineData(1f, -3.43f, 1.1f)]
    [InlineData(0.5f, 3.43f, 0.95f)]
    [InlineData(0f, 3.43f, 1f)]
    [InlineData(1f, 20f, 1f)] // 200 m/s: it was put there
    public async Task WhatComesCloserSoundsHigherAndWhatGoesAwayLower(float doppler, float moves, float pitch)
    {
        await StartAsync();
        var source = Source(new Vector3(0f, 0f, -20f), maxDistance: 1000f, doppler: doppler);
        _app.Step(0.1);
        Move(source, new Vector3(0f, 0f, -20f - moves));
        _app.Step(0.1);
        Assert.Equal(1f, Assert.Single(_heard.Played).Mix.Pitch);
        Assert.Equal(pitch, Assert.Single(_heard.Updated).Mix.Pitch, 4);
        // The Time of the World is not that of the ears.
        Assert.Equal(0.2f, _app.World.Get<AudioSource>(source).Time, 5);
    }

    [Fact]
    public async Task ASoundThatPlayedLowerIsHeardToItsEnd()
    {
        await EndWhileTheEarsAreBehindAsync();
        _app.Step(0.05);
        Assert.Empty(_heard.Stopped);
        _app.Step(0.2);
        Assert.Single(_heard.Stopped);
    }

    /// <summary>A sound goes away and ends in the World, while the ears are about 0.09 s of its clip behind.</summary>
    private async Task EndWhileTheEarsAreBehindAsync()
    {
        await StartAsync(seconds: 1);
        var source = Source(new Vector3(0f, 0f, -20f), maxDistance: 1000f, doppler: 1f);
        for (var i = 0; i < 9; i++)
        {
            _app.Step(0.1);
            Move(source, new Vector3(0f, 0f, -20f - 3.43f * (i + 1)));
        }
        _app.Step(0.11);
        Assert.Equal(1, _finished);
        Assert.Empty(_heard.Stopped);
    }

    [Fact]
    public async Task APausedGameIsSilentAlsoInTheRestOfASound()
    {
        await EndWhileTheEarsAreBehindAsync();
        _app.Clock.Paused = true;
        _app.Step(0.01);
        Assert.Single(_heard.Stopped);
    }

    [Fact]
    public async Task WhatWasSilentInBetweenEndsOnTime()
    {
        await StartAsync(seconds: 1);
        var source = Source(new Vector3(0f, 0f, -20f), maxDistance: 100f, doppler: 1f);
        foreach (var z in new[] { -20f, -30f, -40f, -200f, -40f })
        {
            Move(source, new Vector3(0f, 0f, z));
            _app.Step(0.1);
        }
        Assert.Equal((2, 1), (_heard.Played.Count, _heard.Stopped.Count));
        _app.Step(0.6);
        Assert.Equal((1, 2), (_finished, _heard.Stopped.Count));
    }

    /// <summary>Nothing is in the way, and it counts how often it is asked.</summary>
    private sealed class Asked : ISoundObstacles
    {
        public int Times { get; set; }

        public bool Blocks(Vector3 from, Vector3 to, Entity ears, Entity source)
        {
            Times++;
            return false;
        }
    }

    [Fact]
    public async Task ASoundThatPlaysLooksForObstaclesOnOneWayInAStep()
    {
        await StartAsync();
        var asked = new Asked();
        _app.World.Resource<AudioRuntime>().Obstacles = asked;
        Source(new Vector3(0f, 0f, -20f));
        _app.Step(0.1);
        asked.Times = 0;
        for (var i = 0; i < 4; i++) _app.Step(0.1);
        // To the source itself, and to three points around it that it has to reach as well.
        Assert.Equal(7, asked.Times);
    }

    [Fact]
    public async Task WhereTheEarsAreAndWhoListensLeavesTheWorldAsItIs()
    {
        async Task<List<string>> HashesAsync(IHostAudio audio)
        {
            await StartAsync(seconds: 0.4, audio);
            var ears = _app.World.Spawn(new Transform(), new AudioListener());
            var source = Source(new Vector3(0f, 0f, -45f), doppler: 1f);
            var hashes = new List<string>();
            for (var i = 0; i < 12; i++)
            {
                Move(source, new Vector3(i * 2f, 0f, -45f - i));
                _app.World.Send(new PlaySound(_clip, new Vector3(i, 0f, 0f)));
                _app.Step(0.05);
                hashes.Add(WorldHasher.Compute(_app.World, handle => _app.Assets.GetInfo(handle)?.Ref ?? string.Empty).Hash);
            }
            await _app.DisposeAsync();
            return hashes;
        }

        var alone = await HashesAsync(new NullAudioBackend());
        Assert.True(alone.Distinct().Count() > 1);
        Assert.Equal(alone, await HashesAsync(new FakeAudioBackend()));
        Assert.Equal(alone, await HashesAsync(new FakeAudioBackend { Heard = false }));
    }

    // Ears that face -Z, and a source that is right, up or behind them.
    [Theory]
    [InlineData(4f, 0f, 0f, 1f, 0f, 0f)]
    [InlineData(0f, 4f, 0f, 0f, 1f, 0f)]
    [InlineData(0f, 0f, 4f, 0f, 0f, 1f)]
    // Closer than RefDistance it goes over the top instead of through the head.
    [InlineData(0.5f, 0f, 0f, 0.707107f, 0.707107f, 0f)]
    [InlineData(0f, 0f, 0f, 0f, 1f, 0f)]
    [InlineData(0f, -0.5f, 0f, 0f, 1f, 0f)]
    public async Task ForHeadphonesTheHostIsToldTheDirection(float x, float y, float z, float right, float up, float back)
    {
        await StartAsync();
        _app.World.InsertResource(AudioResources.AudioMixer, ("headphones", 1u));
        _app.World.Spawn(new Transform(), new AudioListener());
        Source(new Vector3(x, y, z), maxDistance: 1e6f);
        _app.Step(0.1);
        var mix = Assert.Single(_heard.Played).Mix;
        Assert.True(mix.Headphones);
        Assert.Equal(new Vector3(right, up, back), mix.Direction, (a, b) => Vector3.Distance(a, b) < 1e-5f);
        // Measured heads are 2 dB louder than panning, straight ahead.
        Assert.Equal((new Vector3(x, y, z).Length() > 1f ? 0.25f : 1f) * 0.8f, mix.Left, 4);
        Assert.Equal(mix.Left, mix.Right);
    }

    [Fact]
    public async Task WithoutHeadphonesAndForFlatSoundsThereIsNoDirection()
    {
        await StartAsync();
        Source(new Vector3(4f, 0f, 0f));
        _app.Step(0.1);
        Assert.Equal((false, Vector3.Zero), (_heard.Played[0].Mix.Headphones, _heard.Played[0].Mix.Direction));

        _app.World.InsertResource(AudioResources.AudioMixer, ("headphones", 1u));
        _app.World.Send(new PlaySound(_clip));
        _app.Step(0.1);
        Assert.Equal((false, Vector3.Zero), (_heard.Played[1].Mix.Headphones, _heard.Played[1].Mix.Direction));
        Assert.True(Assert.Single(_heard.Updated).Mix.Headphones);
    }
}
