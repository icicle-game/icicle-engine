using Icicle.Core;
using Xunit;

namespace Icicle.Audio.Tests;

/// <summary>What is heard of a game that goes back over its Steps and makes them again, as one for several players does.</summary>
public sealed class WentBackTests : IAsyncLifetime
{
    private readonly FakeAudioBackend _ears = new();
    private Action<World>? _act;
    private App _app = null!;
    private Retakes _retakes = null!;
    private uint _clip;

    public async Task InitializeAsync()
    {
        var game = new PluginDefinition("test", register:
        [
            new MemoryAssetSource("test.files", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) }),
            SystemDefinition.Define("test.act", on: CoreSchedules.Update, run: (World world) => _act?.Invoke(world)),
        ]);
        _app = App.Create(new AppOptions([game, TransformPlugin.Instance, AudioPlugin.Instance], Host: new MultithreadedHost("test", coreBudget: 1, audio: _ears)));
        await _app.StartAsync();
        _retakes = _app.GoOver(8, static system => system is "icicle.audio.hear" or "icicle.audio.syncClock", static _ => false);
        _clip = _app.Assets.Load("icicle.audio:a.wav");
        await _app.Assets.SettledAsync();
        Make(Take.Final);
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private StepImage Make(Take take, Action<World>? act = null)
    {
        var before = _retakes.Capture(null);
        _act = act;
        Assert.True(_retakes.Step(1.0 / 60, draw: true, take));
        return before;
    }

    private void Bang(World world) => world.Messages.Write(PlaySound.Definition, new PlaySound(_clip));

    private void SpawnSource(World world) => world.Spawn(AudioComponents.AudioSource.Init(("clip", _clip), ("flags", (uint)(AudioSourceFlags.Loop | AudioSourceFlags.Autoplay))));

    private float TimeOfSource()
    {
        foreach (AudioSource source in Query<AudioSource>.In(_app.World)) return source.Time;
        return float.NaN;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ASoundIsHeardOnceAlsoWhenItsStepIsMadeAgain(int later)
    {
        var before = Make(Take.Guess, Bang);
        for (var i = 0; i < 3; i++) Make(Take.Guess);
        Assert.Single(_ears.Played);

        _retakes.GoBack(before);
        for (var i = 0; i < 4; i++) Make(Take.Again, i == later ? Bang : null);
        Make(Take.Final);
        Assert.Single(_ears.Played);
        Make(Take.Final, Bang);
        Assert.Equal(2, _ears.Played.Count);
    }

    [Fact]
    public void ASoundThatOnlyHappenedAfterAllIsHeardInTheNextStep()
    {
        var before = Make(Take.Guess);
        for (var i = 0; i < 3; i++) Make(Take.Guess);
        _retakes.GoBack(before);
        for (var i = 0; i < 4; i++) Make(Take.Again, i == 1 ? Bang : null);
        Assert.Empty(_ears.Played);
        Make(Take.Final);
        Make(Take.Final);
        Assert.Single(_ears.Played);
    }

    [Fact]
    public void ASourceThatStartsALittleLaterThanWasGuessedPlaysOn()
    {
        var before = Make(Take.Guess, SpawnSource);
        for (var i = 0; i < 3; i++) Make(Take.Guess);
        _retakes.GoBack(before);
        for (var i = 0; i < 4; i++) Make(Take.Again, i == 2 ? SpawnSource : null);
        for (var i = 0; i < 20; i++) Make(Take.Final);
        Assert.Equal(22f / 60f, TimeOfSource(), 0.0001f);
        Assert.Single(_ears.Played);
        Assert.Empty(_ears.Stopped);

        // One that the game has set to another place is still followed.
        Make(Take.Final, static world =>
        {
            foreach (Mut<AudioSource> source in Query<Mut<AudioSource>>.In(world)) source.Value = source.Value with { Time = 0.3f };
        });
        Assert.Equal((2, 1), (_ears.Played.Count, _ears.Stopped.Count));
        Assert.Equal(0.3f, _ears.Played[^1].Offset, 0.0001f);
    }

    [Fact]
    public void ASourceThatNeverWasFallsSilent()
    {
        var before = Make(Take.Guess, SpawnSource);
        for (var i = 0; i < 3; i++) Make(Take.Guess);
        _retakes.GoBack(before);
        for (var i = 0; i < 4; i++) Make(Take.Again);
        Assert.Empty(_ears.Stopped);
        Make(Take.Final);
        Assert.Equal([_ears.Played[0].VoiceId], _ears.Stopped);
    }
}
