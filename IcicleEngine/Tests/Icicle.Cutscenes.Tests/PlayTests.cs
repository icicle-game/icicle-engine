using Icicle.Animation;
using Icicle.Core;

namespace Icicle.Cutscenes.Tests;

/// <summary>Time, events, keys and who is meant by a name.</summary>
public sealed class PlayTests
{
    /// <summary>Four seconds: a lamp goes from 1 to 5 between the seconds 1 and 3.</summary>
    private const string Alarm = """
        duration = 4.0
        cast = ["thief"]

        [[texts]]
        at = 0.5
        length = 1.0
        speaker = "guard.name"
        text = "alarm.heard"

        [[events]]
        at = 3.5
        name = "door"
        payload = "north"
        value = 2.0

        [[events]]
        at = 0.0
        name = "begin"

        [[events]]
        at = 4.0
        name = "last"

        [[keys]]
        who = "lamp"
        path = "game.Lamp.power"
        times = [1.0, 3.0]
        values = [1.0, 5.0]
        """;

    private static void Lights(World world)
    {
        world.Spawn(Stage.Named("lamp", new Lamp { Power = 9f }));
        world.Spawn(Stage.Named("other", new Lamp { Power = 9f }));
    }

    private static float Power(Stage stage, string id = "lamp") => stage.World.Get<Lamp>(stage.Find(id)).Power;

    [Fact]
    public async Task ItPlaysFromBeginningToEnd()
    {
        await using var stage = await Stage.StartAsync(Alarm, Lights);
        stage.Steps(2);
        Assert.Equal((CutsceneState.Stopped, 0f, -1f, 9f), (stage.Now.State, stage.Now.Time, stage.Now.Told, Power(stage)));
        Assert.False(stage.World.Resource<CutsceneNow>().Playing);

        stage.Play();
        stage.Steps(1);
        Assert.Equal((CutsceneState.Playing, 0.125f, 1f), (stage.Now.State, stage.Now.Time, Power(stage)));
        Assert.Equal((true, "", "begin"), (stage.World.Resource<CutsceneNow>().Playing, $"{stage.World.Resource<CutsceneNow>().Text}", stage.Told));

        stage.Steps(3);
        Assert.Equal(("alarm.heard", "guard.name"), ($"{stage.World.Resource<CutsceneNow>().Text}", $"{stage.World.Resource<CutsceneNow>().Speaker}"));
        stage.Steps(8);
        Assert.Equal((1.5f, 2f, ""), (stage.Now.Time, Power(stage), $"{stage.World.Resource<CutsceneNow>().Text}"));

        stage.Steps(19);
        Assert.Equal((CutsceneState.Playing, 3.875f, "begin door"), (stage.Now.State, stage.Now.Time, stage.Told));
        stage.Steps(1);
        Assert.Equal((CutsceneState.Stopped, 4f, 5f, "begin door last end"), (stage.Now.State, stage.Now.Time, Power(stage), stage.Told));
        Assert.False(stage.World.Resource<CutsceneNow>().Playing);

        // What it changed stays, and is the game's again.
        stage.World.Set(stage.Find("lamp"), new Lamp { Power = 7f });
        stage.Steps(4);
        Assert.Equal((7f, 9f, "begin door last end"), (Power(stage), Power(stage, "other"), stage.Told));

        stage.Play();
        stage.Steps(1);
        Assert.Equal((1f, "begin door last end begin"), (Power(stage), stage.Told));
    }

    [Theory]
    [InlineData(0, "(begin) (door) (last) (end)")]
    [InlineData(1, "begin (door) (last) (end)")]
    [InlineData(12, "begin (door) (last) (end)")]
    [InlineData(28, "begin door (last) (end)")]
    [InlineData(31, "begin door (last) (end)")]
    public async Task SkippingAtAnySecondEndsAsPlayingDoes(int stepsBefore, string told)
    {
        await using var played = await Stage.StartAsync(Alarm, Lights);
        played.Play();
        played.Steps(40);

        await using var skipped = await Stage.StartAsync(Alarm, Lights);
        skipped.Play();
        skipped.Steps(stepsBefore);
        skipped.World.Send(new SkipCutscene());
        skipped.Steps(1);
        Assert.Equal(told, skipped.Told);
        Assert.Equal(played.Told, skipped.Told.Replace("(", "").Replace(")", ""));
        Assert.Equal((played.Now.State, played.Now.Time, played.Now.Told, Power(played)), (skipped.Now.State, skipped.Now.Time, skipped.Now.Told, Power(skipped)));

        skipped.World.Send(new SkipCutscene());
        skipped.Steps(4);
        Assert.Equal(told, skipped.Told);
    }

    [Fact]
    public async Task AJumpTellsWhatItPassed_AndAJumpBackTellsNothingTwice()
    {
        await using var stage = await Stage.StartAsync(Alarm, Lights);
        stage.Play();
        stage.Steps(1);
        stage.World.Set(stage.Alarm, stage.Now with { Time = 3.75f });
        stage.Steps(1);
        Assert.Equal(("begin (door)", 5f), (stage.Told, Power(stage)));

        stage.World.Set(stage.Alarm, stage.Now with { Time = 1.875f });
        stage.Steps(1);
        Assert.Equal(3f, Power(stage));
        stage.Steps(20);
        Assert.Equal("begin (door) last end", stage.Told);
    }

    [Fact]
    public async Task APauseHoldsIt_AndGivingUpKeepsWhatWasDone()
    {
        await using var stage = await Stage.StartAsync(Alarm, Lights);
        stage.Play();
        stage.Steps(16);
        stage.World.Set(stage.Alarm, stage.Now with { State = CutsceneState.Paused });
        stage.Steps(4);
        Assert.Equal((2f, 3f, true), (stage.Now.Time, Power(stage), stage.World.Resource<CutsceneNow>().Playing));

        stage.World.Set(stage.Alarm, stage.Now with { State = CutsceneState.Playing });
        stage.App.Clock.Paused = true;
        stage.Steps(4);
        Assert.Equal((2f, 3f), (stage.Now.Time, Power(stage)));
        stage.App.Clock.Paused = false;
        stage.Steps(1);
        Assert.Equal((2.125f, 3.25f), (stage.Now.Time, Power(stage)));

        stage.World.Set(stage.Alarm, stage.Now with { State = CutsceneState.Stopped });
        stage.Steps(20);
        Assert.Equal((2.125f, 3.25f, false, "begin"), (stage.Now.Time, Power(stage), stage.World.Resource<CutsceneNow>().Playing, stage.Told));
    }

    [Fact]
    public async Task SkippingOneLeavesTheOthers()
    {
        await using var stage = await Stage.StartAsync(Alarm, Lights);
        var second = stage.World.Spawn(new Cutscene { Asset = stage.Asset, State = CutsceneState.Playing });
        stage.Play();
        stage.Steps(2);
        stage.World.Send(new SkipCutscene { Cutscene = second });
        stage.Steps(1);
        Assert.Equal((CutsceneState.Playing, CutsceneState.Stopped), (stage.Now.State, stage.World.Get<Cutscene>(second).State));
    }

    [Fact]
    public async Task ACutsceneInTheMiddleGoesOnFromASave()
    {
        await using var stage = await Stage.StartAsync(Alarm, Lights);
        stage.Play();
        stage.Steps(12);
        var saved = SceneCodec.SaveScene(stage.World);
        stage.Steps(28);

        await using var later = await Stage.StartAsync(Alarm);
        later.World.Despawn(later.Alarm);
        SceneCodec.LoadScene(later.World, saved.Scene);
        var alarm = later.Find("alarm");
        Assert.Equal(CutsceneState.Playing, later.World.Get<Cutscene>(alarm).State);
        later.Steps(28);
        Assert.Equal("door last end", later.Told);
        Assert.Equal((stage.World.Get<Cutscene>(stage.Alarm).Time, Power(stage)), (later.World.Get<Cutscene>(alarm).Time, Power(later)));

        // Also when somebody of it had gone before the save was made.
        await using var alone = await Stage.StartAsync(Alarm);
        alone.World.Despawn(alone.Alarm);
        SceneCodec.LoadScene(alone.World, saved.Scene);
        alone.World.Despawn(alone.Find("lamp"));
        alone.Steps(28);
        Assert.Equal("door last end", alone.Told);
    }

    [Fact]
    public async Task ANameIsLookedForInTheCastThenBesideTheCutsceneThenInTheWorld()
    {
        const string text = """
            duration = 2.0
            cast = ["lamp"]
            [[keys]]
            who = "lamp"
            path = "game.Lamp.power"
            times = [0.0]
            values = [3.0]
            """;
        await using var stage = await Stage.StartAsync(text, static world =>
        {
            world.Spawn(Stage.Named("lamp", new Lamp()));
            world.Spawn(Stage.Named("hall/lamp", new Lamp()));
            world.Spawn(Stage.Named("cast", new Lamp()));
            world.Spawn(Stage.Named("yard/other", new Lamp()));
        });
        string Lit()
        {
            stage.Steps(1);
            var lit = string.Join(" ", new[] { "lamp", "hall/lamp", "cast" }.Where(id => Power(stage, id) == 3f));
            foreach (var id in new[] { "lamp", "hall/lamp", "cast" }) stage.World.Set(stage.Find(id), new Lamp());
            foreach (var (entity, _) in Query<Cutscene>.In(stage.World)) stage.World.Set(entity, new Cutscene { Asset = stage.Asset });
            stage.Steps(1);
            return lit;
        }

        var beside = stage.World.Spawn(Stage.Named("hall/alarm", new Cutscene { Asset = stage.Asset, State = CutsceneState.Playing }));
        Assert.Equal("hall/lamp", Lit());
        stage.World.Spawn(Stage.Named("yard/alarm", new Cutscene { Asset = stage.Asset, State = CutsceneState.Playing }));
        Assert.Equal("lamp", Lit());
        var cast = new Cutscene { Asset = stage.Asset, State = CutsceneState.Playing };
        cast.Cast[0] = stage.Find("cast");
        stage.World.Set(beside, cast);
        Assert.Equal("cast", Lit());
    }

    [Theory]
    [InlineData("who = \"lamp\"", "who = \"lantern\"", "The Cutscene of \"alarm\" cannot be played: nobody is called \"lantern\".")]
    [InlineData("who = \"lamp\"", "who = \"thief\"", "The Cutscene of \"alarm\" cannot be played: nobody is called \"thief\", and its Cast gives no Entity for it.")]
    [InlineData("who = \"lamp\"", "who = \"alarm\"", "The Cutscene of \"alarm\" cannot be played: keys 1 drive game.Lamp.power, and \"alarm\" has no game.Lamp.")]
    public async Task WhatIsNotThereWhenItStartsIsToldOnce(string good, string bad, string says)
    {
        await using var stage = await Stage.StartAsync(Alarm.Replace(good, bad, StringComparison.Ordinal), Lights);
        stage.Play();
        Assert.Equal(says, Assert.Throws<InvalidOperationException>(() => stage.Steps(1)).Message);
        stage.Steps(2);
        Assert.Equal((CutsceneState.Stopped, ""), (stage.Now.State, stage.Told));
    }

    [Fact]
    public async Task PlayingWhatIsNoCutsceneIsAnError()
    {
        await using var stage = await Stage.StartAsync(Alarm, Lights);
        stage.World.Send(new PlayCutscene { Cutscene = stage.Find("lamp") });
        Assert.Equal("PlayCutscene names \"lamp\", which has no icicle.Cutscene.", Assert.Throws<InvalidOperationException>(() => stage.Steps(1)).Message);
        stage.World.Spawn(Stage.Named("empty", new Cutscene { State = CutsceneState.Playing }));
        Assert.Equal("The Cutscene of \"empty\" cannot be played: it has no Asset.", Assert.Throws<InvalidOperationException>(() => stage.Steps(1)).Message);
    }

    [Fact]
    public async Task WhoGoesInTheMiddleIsNotMissed()
    {
        await using var stage = await Stage.StartAsync(Alarm, Lights);
        stage.Play();
        stage.Steps(12);
        stage.World.Despawn(stage.Find("lamp"));
        stage.Steps(28);
        Assert.Equal("begin door last end", stage.Told);
    }

    [Fact]
    public async Task AWorldThatWentBackStillMissesNobody()
    {
        await using var stage = await Stage.StartAsync(Alarm, Lights, new Dictionary<string, string> { ["Short.cutscene"] = Stage.Head + "duration = 5.0" });
        var other = stage.App.Assets.Load($"{CutsceneData.KindId}:Short.cutscene");
        await stage.App.Assets.SettledAsync();
        stage.Play();
        stage.Steps(12);
        stage.World.Despawn(stage.Find("lamp"));
        using var image = stage.App.Capture();
        stage.World.Set(stage.Alarm, stage.Now with { Asset = other });
        stage.Steps(4);

        stage.App.GoBack(image);
        stage.Steps(28);
        Assert.Equal("begin door last end", stage.Told);
    }

    [Fact]
    public async Task AChangedFileGoesOnAtTheSameSecond()
    {
        await using var stage = await Stage.StartAsync(Alarm, Lights);
        stage.Play();
        stage.Steps(16);
        await stage.RewriteAsync(Alarm.Replace("values = [1.0, 5.0]", "values = [1.0, 21.0]", StringComparison.Ordinal));
        stage.Steps(4);
        Assert.Equal((2.5f, 16f), (stage.Now.Time, Power(stage)));
        await stage.RewriteAsync(Alarm.Replace("who = \"lamp\"", "who = \"lantern\"", StringComparison.Ordinal));
        Assert.Contains("nobody is called \"lantern\"", Assert.Throws<InvalidOperationException>(() => stage.Steps(1)).Message);
    }

    [Fact]
    public async Task TwoRunsHaveTheSameHashInEveryStep()
    {
        static async Task<List<string>> HashesAsync()
        {
            await using var stage = await Stage.StartAsync(Alarm, Lights);
            stage.Play();
            var hashes = new List<string>();
            for (var i = 0; i < 40; i++)
            {
                stage.Steps(1);
                hashes.Add(WorldHasher.Compute(stage.World).Hash);
            }
            return hashes;
        }
        Assert.Equal(await HashesAsync(), await HashesAsync());
    }
}
