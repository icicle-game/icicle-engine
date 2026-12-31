using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Audio.Tests;

/// <summary>What the Editor makes heard of a World that does not play.</summary>
public sealed class EditModeSoundTests : IAsyncDisposable
{
    private sealed class Clock : TimeProvider
    {
        public double Seconds { get; set; }
        public override long TimestampFrequency => 1_000_000;
        public override long GetTimestamp() => (long)Math.Round(Seconds * 1_000_000);
    }

    private readonly Clock _clock = new();
    private readonly FakeAudioBackend _heard = new();
    private App _app = null!;
    private ProtocolClient _client = null!;
    private AssetHandle _clip;

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    /// <summary>A World in Edit Mode with a clip of two seconds.</summary>
    private async Task StartAsync()
    {
        var files = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(8000, 1, 16_000), ["b.wav"] = AudioTestFixtures.MakeWav(8000, 1, 16_000), ["bad.wav"] = [1, 2, 3] });
        _app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, new PluginDefinition("test.files", register: [files]), AudioPlugin.Instance],
            Mode: AppMode.Edit,
            Host: new MultithreadedHost("test", coreBudget: 1, audio: _heard)));
        await _app.StartAsync();
        _app.World.Resource<AudioRuntime>().Clock = _clock;
        _client = new ProtocolClient(new InspectionServer(_app).CreateHandler());
        _clip = await LoadAsync("a.wav");
    }

    private async Task<AssetHandle> LoadAsync(string file)
    {
        var clip = _app.Assets.Load($"icicle.audio:{file}");
        await _app.Assets.SettledAsync();
        _app.Step(0);
        return clip;
    }

    private Entity Source(Vector3 at, AudioSourceFlags flags, AudioPlayState state = AudioPlayState.Stopped) =>
        _app.World.Spawn(new Transform(at), new AudioSource { Clip = _clip, Flags = flags, State = state, MaxDistance = 1e6f });

    /// <summary>Goes on by some seconds and listens from there, facing -Z unless it is turned.</summary>
    private Task ListenAsync(double seconds, Vector3 from = default, Quaternion? turned = null)
    {
        _clock.Seconds += seconds;
        var q = turned ?? Quaternion.Identity;
        return _client.CallAsync("audio.listen", new JsonObject
        {
            ["position"] = new JsonArray(from.X, from.Y, from.Z),
            ["rotation"] = new JsonArray(q.X, q.Y, q.Z, q.W),
        });
    }

    private Task<JsonNode?> SilenceAsync() => _client.CallAsync("audio.listen", new JsonObject());

    [Fact]
    public async Task SourcesThatPlayOrWouldStartAreHeardFromTheEditorAndTheWorldStaysAsItIs()
    {
        await StartAsync();
        var starts = Source(new Vector3(4f, 0f, 0f), AudioSourceFlags.Spatial | AudioSourceFlags.Autoplay);
        Source(new Vector3(0f, 0f, 0f), AudioSourceFlags.None);
        Source(new Vector3(0f, 0f, 0f), AudioSourceFlags.Autoplay, AudioPlayState.Paused);
        // Ears of the game do not count here.
        _app.World.Spawn(new Transform(new Vector3(100f, 0f, 0f)), new AudioListener { Gain = 0f });
        _app.Step(0);
        var before = WorldHasher.Compute(_app.World).Hash;

        await ListenAsync(0);
        var played = Assert.Single(_heard.Played);
        Assert.Equal((0f, 0.25f), (MathF.Round(played.Mix.Left, 4), MathF.Round(played.Mix.Right, 4)));

        // Turned to the left, it is behind: as loud in both ears.
        await ListenAsync(0.1, turned: Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2));
        var mix = Assert.Single(_heard.Updated).Mix;
        Assert.Equal(mix.Left, mix.Right, 4);
        Assert.Equal(before, WorldHasher.Compute(_app.World).Hash);
        Assert.Equal(AudioPlayState.Stopped, _app.World.Get<AudioSource>(starts).State);

        await SilenceAsync();
        Assert.Equal(played.VoiceId, Assert.Single(_heard.Stopped));
        await SilenceAsync();
        Assert.Single(_heard.Stopped);
    }

    [Fact]
    public async Task ASourceThatDoesNotLoopIsHeardOnceEachTimeSomeoneListens()
    {
        await StartAsync();
        Source(default, AudioSourceFlags.Autoplay);
        await ListenAsync(0);
        await ListenAsync(1);
        Assert.Empty(_heard.Stopped);
        await ListenAsync(1.5);
        Assert.Single(_heard.Stopped);
        await ListenAsync(1);
        Assert.Single(_heard.Played);

        await SilenceAsync();
        await ListenAsync(1);
        Assert.Equal([0f, 0f], _heard.Played.Select(static p => p.Offset));
    }

    [Fact]
    public async Task ChangesInTheEditorAreHeardAtOnce()
    {
        await StartAsync();
        var other = await LoadAsync("b.wav");
        var source = Source(default, AudioSourceFlags.Autoplay | AudioSourceFlags.Loop);
        await ListenAsync(0);
        _app.World.Set(source, _app.World.Get<AudioSource>(source) with { Gain = 0.5f });
        await ListenAsync(0.5);
        Assert.Equal(0.5f, Assert.Single(_heard.Updated).Mix.Left);

        // Another clip starts from its beginning.
        _app.World.Set(source, _app.World.Get<AudioSource>(source) with { Clip = other });
        await ListenAsync(0.5);
        Assert.Equal((unchecked((int)(uint)other), 0f), (_heard.Played[1].ClipId, _heard.Played[1].Offset));

        _app.World.Despawn(source);
        await ListenAsync(0.5);
        Assert.Equal(2, _heard.Stopped.Count);
    }

    [Fact]
    public async Task RoomsAreHeardToo()
    {
        await StartAsync();
        Source(default, AudioSourceFlags.Autoplay | AudioSourceFlags.Spatial);
        _app.World.Spawn(new Transform(), new Volume { HalfExtents = new Vector3(5f) }, new AudioVolume { Echo = 0.4f, EchoTime = 1f });
        await ListenAsync(0);
        Assert.Equal(new AudioOutput(0.4f, 0f), Assert.Single(_heard.Outputs));

        // Whoever used the same output meanwhile may have put other rooms there.
        await SilenceAsync();
        await ListenAsync(0);
        Assert.Equal(2, _heard.Rooms.Count);
        Assert.Equal(2, _heard.Outputs.Count);
    }

    [Fact]
    public async Task AClipPlaysFromItsBeginningWhenItHasLoadedAndIsGoneAtItsEnd()
    {
        await StartAsync();
        var voice = (int)(await _client.CallAsync("audio.play", new JsonObject { ["clip"] = "b.wav" }))!["voiceId"]!;
        Assert.Empty(_heard.Played);
        _clock.Seconds += 3;
        await _app.Assets.SettledAsync();
        _app.Step(0);
        Assert.Equal((voice, 0f), (_heard.Played[0].VoiceId, _heard.Played[0].Offset));

        _clock.Seconds += 1.5;
        Assert.Equal(1.5, (double)Assert.Single(await VoicesAsync())!["time"]!, 3);
        _clock.Seconds += 1;
        Assert.Empty(await VoicesAsync());
        Assert.Equal(voice, Assert.Single(_heard.Stopped));

        await _client.CallAsync("audio.play", new JsonObject { ["clip"] = "bad.wav" });
        await _app.Assets.SettledAsync();
        _app.Step(0);
        Assert.Empty(await VoicesAsync());

        async Task<JsonArray> VoicesAsync() => (await _client.CallAsync("audio.status", new JsonObject()))!["activeVoices"]!.AsArray();
    }

    [Fact]
    public async Task AClipThatTheHostCannotDecodeIsReportedOnceAndOthersCanBePlayed()
    {
        await StartAsync();
        _heard.FailLoad = true;
        var refused = await Assert.ThrowsAsync<IcicleError>(() => _client.CallAsync("audio.play", new JsonObject { ["clip"] = "a.wav" }));
        Assert.Contains("'icicle.audio:a.wav' could not be decoded", refused.Message, StringComparison.Ordinal);
        _app.Step(0);
        Assert.Empty((await _client.CallAsync("audio.status", new JsonObject()))!["activeVoices"]!.AsArray());

        _heard.FailLoad = false;
        await _client.CallAsync("audio.play", new JsonObject { ["clip"] = "a.wav" });
        Assert.Single(_heard.Played);
    }

    [Fact]
    public async Task ListeningThatFailsLeavesNothingPlaying()
    {
        await StartAsync();
        Source(default, AudioSourceFlags.Autoplay | AudioSourceFlags.Loop);
        await ListenAsync(0);
        _clip = await LoadAsync("b.wav");
        Source(default, AudioSourceFlags.Autoplay | AudioSourceFlags.Loop);
        _heard.FailLoad = true;
        await Assert.ThrowsAsync<IcicleError>(() => ListenAsync(0.1));
        Assert.Equal(Assert.Single(_heard.Played).VoiceId, Assert.Single(_heard.Stopped));
    }

    [Fact]
    public async Task ListeningIsOnlyForAWorldThatDoesNotPlay()
    {
        await StartAsync();
        await using var plays = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, AudioPlugin.Instance]));
        await plays.StartAsync();
        var refused = await Assert.ThrowsAsync<IcicleError>(() => new ProtocolClient(new InspectionServer(plays).CreateHandler()).CallAsync("audio.listen", new JsonObject()));
        Assert.Equal(IcicleErrorCodes.BadState, refused.Code);
    }
}
