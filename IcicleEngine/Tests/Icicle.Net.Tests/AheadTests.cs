using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Net;

namespace Icicle.Net.Tests;

[IcicleComponent("builder.Tower")]
public partial struct Tower
{
    public uint Height;
    public uint Plan;
}

/// <summary>Several machines that do not wait for each other: each guesses what the others do, and goes back when they did something else.</summary>
public sealed class AheadTests
{
    [Fact]
    public async Task WhatOneDoesHappensHereAtOnceAndThereWhenItHasComeThere()
    {
        await using var table = new Table(delay: 40) { Ahead = 12 };
        var players = table.SitTogether(2);
        table.Frames(3600);
        // There and back again takes 5 ticks, and a little is in hand.
        Assert.All(players, static player => Assert.InRange(player.Session.Ahead, 5, 8));
        Assert.All(players, static player => Assert.Equal((0, 0), (player.Session.Delay, player.Session.Behind)));
        int[] before = [.. players.Select(static player => player.Session.Corrections)];
        players[0].Press("KeyD");
        table.Frames(1);
        Assert.Equal([0.1f, 0f], players.Select(static player => player.Runners[0].Place));
        table.Frames(3);
        Assert.Equal([0.4f, 0f], players.Select(static player => MathF.Round(player.Runners[0].Place, 4)));
        table.Frames(6);
        // It is where it is here, as if it had been known at once.
        Assert.All(players, static player => Assert.InRange(player.Runners[0].Place, 0.85f, 1.15f));
        Assert.Equal([before[0], before[1] + 1], players.Select(static player => player.Session.Corrections));
    }

    [Fact]
    public async Task HowTheGameGoesCanBeRead()
    {
        await using var table = new Table(delay: 40) { Ahead = 8 };
        var alone = table.Sit();
        Assert.Equal("""{"state":"alone","player":1,"tick":0,"ahead":0,"delay":3,"behind":0,"corrections":0,"problem":null}""", (await new ProtocolClient(alone.App.Inspection.CreateHandler()).CallAsync("net.state"))!.ToJsonString());
        var players = table.SitTogether(2);
        table.Frames(120);
        players[0].Press("KeyD");
        table.Frames(30);
        var read = (await new ProtocolClient(players[1].App.Inspection.CreateHandler()).CallAsync("net.state"))!;
        Assert.Equal(("playing", 2, players[1].Session.Ahead, 1), ((string)read["state"]!, (int)read["player"]!, (int)read["ahead"]!, (int)read["corrections"]!));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(0)]
    public async Task WhoJoinsIsSoonNoFurtherAheadThanTheWayIsLong(int ahead)
    {
        await using var table = new Table(delay: 75) { Ahead = ahead };
        var players = table.SitTogether(2);
        table.Frames(180);
        // There and back again takes 9 ticks, and some are in hand. What a game is not ahead, its player has to wait.
        Assert.All(players, player => Assert.InRange(player.Session.Ahead + player.Session.Delay, 9, 14));
        Assert.All(players, player => Assert.InRange(player.Session.Ahead, Math.Max(0, ahead - 2), ahead));
    }

    [Fact]
    public async Task AfterAPauseOfTheConnectionThePlayerIsSoonAnsweredAtOnceAgain()
    {
        await using var table = new Table(delay: 40) { Ahead = 8 };
        var players = table.SitTogether(2);
        table.Frames(300);
        // Nothing comes from there for a while, so that it has far more in hand after that than it needs.
        players[1].Hangs = true;
        table.Frames(12);
        players[1].Hangs = false;
        table.Frames(120);
        Assert.InRange(players[1].Session.Delay, 3, 15);
        table.Frames(1200);
        Assert.Equal(0, players[1].Session.Delay);
    }

    [Fact]
    public async Task AComputerThatIsTooSlowToPlayMuchAgainIsLessAheadAndItsPlayerWaitsInstead()
    {
        await using var table = new Table(delay: 40) { Ahead = 8 };
        var players = table.SitTogether(2);
        table.Frames(300);
        var slow = players[1];
        void Play(int seconds)
        {
            for (var i = 0; i < seconds * 60; i++)
            {
                // Something else in every tick, so that the other one goes back in each picture.
                if (i % 2 == 0) players[0].Press("KeyD");
                else players[0].Release("KeyD");
                table.Frames(1);
            }
        }

        // Seven Steps in each picture would take 28 ms.
        slow.StepSeconds = 0.004;
        Play(10);
        Assert.InRange(slow.Session.Ahead, 1, 2);
        // Its pictures were late at first, so it keeps a little more in hand.
        Assert.InRange(slow.Session.Ahead + slow.Session.Delay, 6, 14);
        var shown = slow.Pictures;
        Play(5);
        Assert.InRange(slow.Pictures - shown, 280, 300);
        // The other computer is none the worse for it.
        Assert.InRange(players[0].Session.Ahead, 5, 8);

        slow.StepSeconds = 0;
        Play(20);
        Assert.InRange(slow.Session.Ahead, 5, 8);
        Assert.InRange(slow.Session.Delay, 0, 4);
        await TogetherTests.AssertTheSameAsync(players);
    }

    [Fact]
    public async Task AComputerThatCannotKeepUpForAWhileCatchesUpAgain()
    {
        await using var table = new Table(delay: 40) { Ahead = 8 };
        var players = table.SitTogether(3);
        var random = new Random(7);
        void Play(int seconds)
        {
            for (var i = 0; i < seconds * 60; i++)
            {
                foreach (var player in players) player.Play(random);
                table.Frames(1);
            }
        }

        Play(5);
        // Not even one Step for each tick.
        players[2].StepSeconds = 0.025;
        Play(4);
        Assert.InRange(players[2].Tick, 0u, players[0].Tick - 25);
        players[2].StepSeconds = 0.001;
        Play(2);
        Assert.All(players, static player => Assert.Equal(NetState.Playing, player.Session.State));
        Assert.InRange(players[2].Tick, players[0].Tick - 10, players[0].Tick + 10);
        Play(20);
        Assert.InRange(players[2].Session.Ahead, 5, 8);
        await TogetherTests.AssertTheSameAsync(players);
    }

    [Theory]
    [InlineData(2, 0, 0, 0)]
    [InlineData(2, 20, 5, 0)]
    [InlineData(2, 60, 30, 2)]
    [InlineData(4, 40, 20, 1)]
    public async Task AMinuteOfPlayIsTheSameForAllAsWithoutANetwork(int count, double delay, double jitter, double loss)
    {
        await using var table = new Table(delay, jitter, loss) { Ahead = 8 };
        var players = table.SitTogether(count);
        var random = new Random(7);
        for (var i = 0; i < 3600; i++)
        {
            foreach (var player in players) player.Play(random);
            table.Frames(1);
        }
        Assert.All(players, static player => Assert.Equal((NetState.Playing, null), (player.Session.State, player.Session.ProblemText)));
        Assert.All(players, static player => Assert.InRange(player.Tick, 3500u, 3900u));
        Assert.All(players[0].Runners, static runner => Assert.NotEqual(0f, runner.Place));
        if (delay > 0) Assert.All(players, static player => Assert.InRange(player.Session.Corrections, 100, 4000));
        await TogetherTests.AssertTheSameAsync(players);
        Assert.All(players, static player => Assert.InRange(player.History.Count, 3500, 3900));
    }

    private static readonly PluginDefinition Builder = new("builder", requires: [RunnerGame.Plugin], register:
    [
        MemoryAssetSource.FromText("builder.files", new Dictionary<string, string>
        {
            ["assets/tower.scene"] = """
                id = "tower12345"
                format = "icicle.scene@1"

                [components]
                "builder.Tower" = 1

                [[entities]]
                id = "top"

                [entities.components."builder.Tower"]
                """,
        }),
        Tower.Definition,
        SystemDefinition.Define("builder.build", on: CoreSchedules.Update, run: static (Players<Pad> players, AssetStore assets, TimeData time, Commands commands) =>
        {
            // It is asked for only when somebody wants it.
            foreach (var player in players.Here)
            {
                var pressed = players[player].Held & ~players.Before(player).Held;
                if (pressed.HasFlag(PadKeys.Jump)) commands.Spawn(SceneComponents.SceneInstance.Init(("scene", assets.Load("icicle.scene:assets/tower.scene"))));
                if (pressed.HasFlag(PadKeys.Left)) commands.Spawn(new Tower { Plan = assets.Create($"builder.plan:#{time.Frame}", "a plan") });
            }
        }),
        SystemDefinition.Define("builder.grow", on: CoreSchedules.Update, run: static (Query<Mut<Tower>> towers, AssetStore assets) =>
        {
            foreach (Mut<Tower> tower in towers)
                if (tower.Value.Plan == 0 || assets.GetState(tower.Value.Plan) == AssetState.Ready) tower.Value = tower.Value with { Height = tower.Value.Height + 1 };
        }),
    ]);

    [Fact]
    public async Task ASceneThatIsLoadedInTheMiddleOfTheGameIsThereInTheSameTickForAll()
    {
        await using var table = new Table(delay: 40) { Ahead = 10 };
        var players = table.SitTogether(2, game: Builder);
        table.Frames(600);
        for (var i = 0; i < 3; i++)
        {
            var before = players.Select(static player => (player.Session.Corrections, player.Tick)).ToArray();
            players[0].Press("Space");
            table.Frames(6);
            // Nobody knows the Asset before the tick is sealed, so this one waits for that and the other goes back.
            Assert.Equal(i == 0 ? 0u : 6u, players[0].Tick - before[0].Tick);
            table.Frames(20);
            Assert.Equal((before[0].Corrections, before[1].Corrections + 1), (players[0].Session.Corrections, players[1].Session.Corrections));
            players[0].Release("Space");
            table.Frames(30);
            Assert.All(players, player => Assert.Equal(i + 1, player.World.Archetypes.Where(static a => a.Has(Tower.Definition)).Sum(static a => a.Chunks.Sum(static c => c.Length))));
            Assert.All(players, static player => Assert.InRange(player.Session.Ahead, 5, 10));
        }
        await TogetherTests.AssertTheSameAsync(players);
    }

    [Fact]
    public async Task AnAssetThatTheGameMakesIsThereInTheSameTickForAll()
    {
        await using var table = new Table(delay: 40) { Ahead = 10 };
        var players = table.SitTogether(2, game: Builder);
        var random = new Random(3);
        for (var i = 0; i < 1200; i++)
        {
            foreach (var player in players) player.Play(random);
            table.Frames(1);
        }
        await TogetherTests.AssertTheSameAsync(players);
        Assert.All(players, static player => Assert.InRange(player.Session.Ahead, 5, 10));
    }

    [Fact]
    public async Task WhatCannotBeGuessedIsTriedOnceAndThenWaitedFor()
    {
        var tries = 0;
        PluginDefinition painter = new("painter", requires: [RunnerGame.Plugin], register:
        [
            SystemDefinition.Define("painter.paint", on: CoreSchedules.Update, run: (AssetStore assets, TimeData time) =>
            {
                if (time.Frame != 900) return;
                tries++;
                assets.Create("painter.wall:#one", "a wall");
            }),
        ]);
        await using var table = new Table(delay: 40) { Ahead = 10 };
        var players = table.SitTogether(2, game: painter);
        table.Frames(1000);
        Assert.All(players, static player => Assert.InRange(player.Tick, 901u, 1100u));
        // Each has guessed it, and has made it when it was certain.
        Assert.Equal(4, tries);
    }

    [Fact]
    public async Task WhatFailsInAGuessIsNoErrorUnlessItHappens()
    {
        // Both run at about the same time, and each sees itself alone at first.
        PluginDefinition strict = new("strict", requires: [RunnerGame.Plugin], register:
        [
            SystemDefinition.Define("strict.check", on: CoreSchedules.Update, after: ["game.run"], run: static (Query<Runner> runners) =>
            {
                float least = float.MaxValue, most = float.MinValue;
                foreach (Runner runner in runners) (least, most) = (MathF.Min(least, runner.Place), MathF.Max(most, runner.Place));
                if (most - least > 0.45f) throw new InvalidOperationException("They came apart.");
            }),
        ]);
        await using var table = new Table(delay: 40) { Ahead = 10, Records = true };
        var players = table.SitTogether(2, game: strict);
        table.Frames(3000);
        foreach (var player in players) player.Press("KeyD");
        table.Frames(60);
        Assert.All(players, static player => Assert.Equal((null, NetState.Playing), (player.FailureCode, player.Session.State)));
        Assert.Empty(players[0].App.Log.Read(minLevel: LogLevel.Error).Records);
        players[1].Release("KeyD");
        table.Frames(60);
        Assert.All(players, static player => Assert.NotNull(player.FailureCode));

        // The recording ends with the Step that failed, though the game had been further.
        foreach (var player in players)
        {
            var script = player.Recorder!.Snapshot();
            Assert.Equal(player.FailureCode, $"ICICLE-STEP-{script.Recording!.Deltas.Count - 1}");
            await using var again = App.Create(new AppOptions([InspectionPlugin.Instance, strict], ExecutorMode: ExecutorMode.Single, Start: script.Recording.Start));
            await again.StartAsync();
            var recorded = new RecordingPlayer(again, script);
            while (recorded.Done < recorded.Count - 1) await recorded.StepAsync();
            Assert.Null(recorded.Differs);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await recorded.StepAsync());
        }
    }
}
