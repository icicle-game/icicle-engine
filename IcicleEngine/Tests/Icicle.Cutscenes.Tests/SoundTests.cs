using System.Numerics;
using Icicle.Audio;
using Icicle.Core;

namespace Icicle.Cutscenes.Tests;

/// <summary>Sounds of a Cutscene. None of them is heard once it is not on.</summary>
public sealed class SoundTests
{
    private const string Bell = """
        duration = 6.0

        [[sounds]]
        at = 1.0
        sound = "icicle.audio:Bell.wav"
        who = "guard"
        bus = "voice"
        gain = 0.5
        """;

    private static void Guard(World world) => world.Spawn(Stage.Named("guard", new Transform(new(3f, 0f, 4f))));

    private static (AudioSource Source, Entity Entity)[] Sources(Stage stage)
    {
        var found = new List<(AudioSource, Entity)>();
        foreach (var (entity, source) in Query<AudioSource>.In(stage.World)) found.Add((source, entity));
        return [.. found];
    }

    [Fact]
    public async Task ASoundIsHeardFromWhomItBelongsToWhileItLasts()
    {
        await using var stage = await Stage.StartAsync(Bell, Guard);
        stage.Play();
        stage.Steps(7);
        Assert.Empty(stage.Voices);
        stage.Steps(1);
        var voice = Assert.Single(stage.Voices);
        Assert.Equal((true, false), (voice.Mix.Spatial, voice.Mix.Loop));
        var (source, entity) = Assert.Single(Sources(stage));
        Assert.Equal((0.5f, AudioBus.Voice, AudioPlayState.Playing), (source.Gain, source.Bus, source.State));
        Assert.Equal((stage.Find("guard"), new Vector3(3f, 0f, 4f)), (stage.World.Get<ChildOf>(entity).Parent, stage.World.Get<GlobalTransform>(entity).Translation));

        stage.Steps(8);
        Assert.InRange(Assert.Single(Sources(stage)).Source.Time, 1f, 1.126f);
        stage.Steps(8);
        Assert.Empty(stage.Voices);
        stage.Steps(1);
        Assert.Empty(Sources(stage));
        Assert.Equal(CutsceneState.Playing, stage.Now.State);
    }

    [Theory]
    [InlineData("skip")]
    [InlineData("stop")]
    [InlineData("despawn")]
    [InlineData("guard")]
    public async Task NothingIsHeardAnyMoreHoweverItEnds(string how)
    {
        await using var stage = await Stage.StartAsync(Bell, Guard);
        stage.Play();
        stage.Steps(10);
        Assert.Single(stage.Voices);
        if (how == "skip") stage.World.Send(new SkipCutscene());
        if (how == "stop") stage.World.Set(stage.Alarm, stage.Now with { State = CutsceneState.Stopped });
        if (how == "despawn") stage.World.Despawn(stage.Alarm);
        if (how == "guard") stage.World.Despawn(stage.Find("guard"));
        stage.Steps(1);
        Assert.Empty(stage.Voices);
        Assert.Empty(Sources(stage));
        stage.Steps(3);
        Assert.Empty(stage.Voices);
    }

    [Fact]
    public async Task APauseHoldsTheSoundAndItGoesOnFromThere()
    {
        await using var stage = await Stage.StartAsync(Bell, Guard);
        stage.Play();
        stage.Steps(12);
        stage.World.Set(stage.Alarm, stage.Now with { State = CutsceneState.Paused });
        stage.Steps(1);
        var held = Assert.Single(Sources(stage)).Source;
        stage.Steps(20);
        Assert.Empty(stage.Voices);
        Assert.Equal((AudioPlayState.Paused, held.Time), (Assert.Single(Sources(stage)).Source.State, Assert.Single(Sources(stage)).Source.Time));

        stage.World.Set(stage.Alarm, stage.Now with { State = CutsceneState.Playing });
        stage.Steps(1);
        Assert.InRange(Assert.Single(stage.Voices).Offset, held.Time - 0.001f, held.Time + 0.001f);

        // The pause menu of the game holds all sound by itself.
        stage.App.Clock.Paused = true;
        stage.Steps(3);
        Assert.Empty(stage.Voices);
        stage.App.Clock.Paused = false;
        stage.Steps(1);
        Assert.Single(stage.Voices);
    }

    [Fact]
    public async Task AJumpMovesTheSoundAndLoadingInTheMiddleStartsItThere()
    {
        await using var stage = await Stage.StartAsync(Bell, Guard);
        stage.Play();
        stage.Steps(10);
        stage.World.Set(stage.Alarm, stage.Now with { Time = 2.375f });
        stage.Steps(1);
        Assert.InRange(Assert.Single(stage.Voices).Offset, 1.374f, 1.376f);
        stage.Steps(8);
        Assert.Empty(stage.Voices);
        stage.World.Set(stage.Alarm, stage.Now with { Time = 1f });
        stage.Steps(1);
        Assert.InRange(Assert.Single(stage.Voices).Offset, 0f, 0.001f);

        var saved = SceneCodec.SaveScene(stage.World);
        await using var later = await Stage.StartAsync(Bell);
        later.World.Despawn(later.Alarm);
        SceneCodec.LoadScene(later.World, saved.Scene);
        Assert.Empty(Sources(later));
        later.Steps(1);
        Assert.InRange(Assert.Single(later.Voices).Offset, 0.124f, 0.126f);
    }

    [Fact]
    public async Task ASoundWithoutAPlaceIsTheSameEverywhere_AndFadesAndLoops()
    {
        await using var stage = await Stage.StartAsync("""
            duration = 9.0

            [[sounds]]
            at = 0.0
            sound = "icicle.audio:Bell.wav"
            length = 6.0
            loop = true
            fadeIn = 1.0
            fadeOut = 2.0
            """);
        stage.Play();
        stage.Steps(4);
        var (source, entity) = Assert.Single(Sources(stage));
        Assert.Equal((0.5f, AudioSourceFlags.Loop, stage.Alarm), (source.Gain, source.Flags, stage.World.Get<ChildOf>(entity).Parent));
        stage.Steps(24);
        Assert.Equal(1f, Assert.Single(Sources(stage)).Source.Gain);
        Assert.Equal(1, stage.VoicesBegun);
        stage.Steps(12);
        Assert.Equal(0.5f, Assert.Single(Sources(stage)).Source.Gain);
        stage.Steps(8);
        Assert.Empty(stage.Voices);
    }

    [Fact]
    public async Task EveryBusCanBeNamed()
    {
        foreach (var bus in AudioBuses.All)
        {
            await using var stage = await Stage.StartAsync(Bell.Replace("\"voice\"", $"\"{bus}\""), Guard);
            stage.Play();
            stage.Steps(9);
            Assert.Equal(bus, Assert.Single(Sources(stage)).Source.Bus.ToWireName());
        }
        var error = Assert.Throws<FormatException>(() => Icicle.Animation.CutsceneData.Parse(TomlCodec.Parse(Stage.Head + Bell.Replace("\"voice\"", "\"horn\""))));
        Assert.Contains($"bus is one of {string.Join(", ", AudioBuses.All)},", error.Message);
    }
}
