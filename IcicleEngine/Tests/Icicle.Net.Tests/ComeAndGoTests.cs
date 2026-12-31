using Icicle.Core;
using Icicle.Net;

namespace Icicle.Net.Tests;

/// <summary>Players who come late, go, stand still for a while or lose their connection.</summary>
public sealed class ComeAndGoTests
{
    private static void Play(Table table, int frames, params Machine[] machines)
    {
        var random = new Random(frames);
        for (var i = 0; i < frames; i++)
        {
            foreach (var machine in machines) machine.Play(random);
            table.Frames(1);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task OneWhoComesAfterFiftySecondsHasTheSameWorldAndPlays(int ahead)
    {
        await using var table = new Table(delay: 30) { Ahead = ahead };
        var one = table.SitTogether(1)[0];
        var other = table.Sit();
        one.Session.Leave();
        table.Frames(1);
        one.Session.Create("ws://relay", "sea", 2);
        table.Until(() => one.Session.State == NetState.Playing);
        Play(table, 3000, one);

        other.Session.Join("ws://relay", "SEA ");
        table.Until(() => other.Session.State == NetState.Playing);
        Assert.InRange((int)one.Tick - (int)other.Tick, -9, 9);
        Play(table, 300, one, other);
        Assert.Equal(2, one.Runners.Length);
        await TogetherTests.AssertTheSameAsync(one, other);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task OneWhoLeavesIsGoneForTheOthersAndPlaysOnAlone(int ahead)
    {
        await using var table = new Table(delay: 30) { Ahead = ahead };
        var players = table.SitTogether(2);
        Play(table, 100, players);
        players[1].Session.Leave();
        table.Frames(30);
        Assert.Equal(1u, Assert.Single(players[0].Runners).Player);
        Assert.Equal((NetState.Playing, 1), (players[0].Session.State, table.Relay.Relay.Guests));
        Assert.Equal((NetState.Alone, 1u), (players[1].Session.State, Assert.Single(players[1].Runners).Player));
        Assert.InRange(players[1].Tick, 25u, 31u);

        var third = table.Sit();
        third.Session.Join("ws://relay", "sea");
        table.Until(() => third.Session.State == NetState.Playing);
        Assert.Equal(2u, third.World.Resource<LocalPlayer>().Number);
        table.Frames(10);
        await TogetherTests.AssertTheSameAsync(players[0], third);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task OneWhoStandsStillHoldsNobodyUpAndIsInAgainWhenItGoesOn(int ahead)
    {
        await using var table = new Table(delay: 30) { Ahead = ahead };
        var players = table.SitTogether(2);
        players[1].Press("KeyD");
        table.Frames(60);
        players[1].Hangs = true;
        var before = players[0].Tick;
        table.Frames(300);
        Assert.InRange(players[0].Tick - before, 298u, 302u);
        // Its last input is repeated, until it counts as gone.
        Assert.InRange(players[0].Runners[1].Place, 30f, 37f);
        table.Frames(600);
        Assert.Single(players[0].Runners);

        players[1].Hangs = false;
        table.Until(() => players[1].Session.State == NetState.Playing);
        Play(table, 60, players);
        Assert.Equal(2, players[0].Runners.Length);
        await TogetherTests.AssertTheSameAsync(players);
    }

    [Theory]
    [InlineData(100, 0)]
    [InlineData(100, 8)]
    [InlineData(2500, 0)]
    [InlineData(2500, 8)]
    public async Task AConnectionThatBreaksIsMadeAgainWithoutBeginningAnew(int after, int ahead)
    {
        await using var table = new Table(delay: 30) { Ahead = ahead };
        var players = table.SitTogether(2);
        Play(table, after, players);
        var (app, tick) = (players[1].App, players[1].Tick);
        players[1].Lines[^1].Cut();
        table.Frames(2);
        Assert.Equal(NetState.Returning, players[1].Session.State);
        table.Until(() => players[1].Session.State == NetState.Playing);
        Play(table, 100, players);
        Assert.Same(app, players[1].App);
        Assert.True(players[1].Tick > tick + 100);
        Assert.Equal(2, players[0].Runners.Length);
        await TogetherTests.AssertTheSameAsync(players);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task AMachineThatCannotKeepUpIsLetGoAndTheOtherPlaysOn(int ahead)
    {
        var slow = new PluginDefinition("slow", requires: [RunnerGame.Plugin], register:
            [SystemDefinition.Define("slow.work", on: CoreSchedules.Update, run: static (TimeData _) => Thread.Sleep(10))]);
        await using var table = new Table { Ahead = ahead };
        var (one, two) = (table.Sit(), table.Sit(slow));
        one.Session.Create("ws://relay", "sea", 2);
        table.Until(() => one.Session.State == NetState.Playing);
        two.Session.Join("ws://relay", "sea");
        table.Until(() => two.Session.State == NetState.Playing);
        // Fifteen ticks for each picture, in which it makes about five.
        for (var i = 0; i < 80 && two.Session.Problem == NetProblem.None; i++) table.Wait(0.25);
        Assert.Equal((NetState.Alone, NetProblem.TooSlow, "This machine is too slow to keep up with the others."), (two.Session.State, two.Session.Problem, two.Session.ProblemText));
        Assert.Equal(NetState.Playing, one.Session.State);
    }

    /// <summary>In the Editor the mouse over one of the pictures has that one drawn again, and the others not.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task AGamePausedForAllIsDrawnAgainWithoutAChangeOfItsWorld(int ahead)
    {
        var follows = new PluginDefinition("follow", requires: [RunnerGame.Plugin], register:
        [
            SystemDefinition.Define("follow.move", on: CoreSchedules.PostUpdate, run: static (Query<Mut<Runner>> runners) =>
            {
                foreach (Mut<Runner> runner in runners) runner.Value = runner.Value with { Place = runner.Value.Place + 1 };
            }),
        ]);
        await using var table = new Table { Ahead = ahead };
        var one = table.Sit(follows);
        one.Session.Create("ws://relay", "sea", 2);
        table.Until(() => one.Session.State == NetState.Playing && one.Runners.Length == 1);
        var driver = (AppDriver)one.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)!;
        driver.Pause();
        var (hash, drawn) = (one.Hash, 0);
        one.App.OnStep(() => drawn++);
        for (var i = 0; i < 5; i++)
        {
            driver.Request();
            table.Frames(2);
        }
        Assert.Equal((5, hash), (drawn, one.Hash));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task WhileTheGameStandsStillItCanSayWhy(int ahead)
    {
        List<NetState> shown = [];
        var game = new PluginDefinition("menu", requires: [RunnerGame.Plugin], register:
            [SystemDefinition.Define("menu.show", on: CoreSchedules.Extract, edit: EditPolicy.Skip, run: (NetSession session) => shown.Add(session.State))]);
        await using var table = new Table(delay: 30) { Ahead = ahead };
        var one = table.Sit(game);
        one.Session.Create("ws://relay", "sea", 2);
        table.Until(() => one.Session.State == NetState.Playing);
        table.Relay.IsDown = true;
        one.Lines[^1].Cut();
        // It plays on as far as it may.
        table.Frames(2 + ahead);
        var (tick, hash) = (one.Tick, one.Hash);
        shown.Clear();
        table.Frames(60);
        Assert.Equal(Enumerable.Repeat(NetState.Returning, 60), shown);
        Assert.Equal((tick, hash), (one.Tick, one.Hash));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task OneWhosePlaceIsGivenAwayMeanwhileIsToldSo(int ahead)
    {
        await using var table = new Table(delay: 30) { Ahead = ahead };
        var players = table.SitTogether(2);
        players[1].IsCutOff = true;
        table.Frames(60 * 15);
        var third = table.Sit();
        third.Session.Join("ws://relay", "sea");
        table.Until(() => third.Session.State == NetState.Playing);
        players[1].IsCutOff = false;
        table.Until(() => players[1].Session.State != NetState.Returning);
        Assert.Equal((NetState.Alone, NetProblem.ConnectionLost, "The connection to the others is lost: the room has ended meanwhile, or somebody else has taken the place."),
            (players[1].Session.State, players[1].Session.Problem, players[1].Session.ProblemText));
        Play(table, 60, [players[0], third]);
        await TogetherTests.AssertTheSameAsync([players[0], third]);
    }

    /// <summary>A cable that is pulled or a Wi-Fi that is left ends no connection: the system would find out after a quarter of an hour.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task AConnectionOnWhichNothingComesAnyMoreIsMadeAgain(int ahead)
    {
        await using var table = new Table(delay: 30) { Ahead = ahead };
        var players = table.SitTogether(2);
        Play(table, 100, players);
        players[1].IsCutOff = true;
        table.Frames(60 * 6);
        Assert.Equal(NetState.Returning, players[1].Session.State);
        players[1].IsCutOff = false;
        table.Until(() => players[1].Session.State == NetState.Playing);
        Play(table, 100, players);
        await TogetherTests.AssertTheSameAsync(players);

        players[1].IsCutOff = true;
        table.Frames(60 * 45);
        Assert.Equal((NetState.Alone, NetProblem.ConnectionLost), (players[1].Session.State, players[1].Session.Problem));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task WhenTheRelayIsGoneForGoodTheGameGoesOnAlone(int ahead)
    {
        await using var table = new Table(delay: 30) { Ahead = ahead };
        var players = table.SitTogether(2);
        Play(table, 100, players);
        table.Relay.IsDown = true;
        foreach (var player in players) player.Lines[^1].Cut();
        table.Until(() => players[0].Session.State == NetState.Alone);
        Assert.Equal(NetProblem.ConnectionLost, players[0].Session.Problem);
        Assert.Equal("The connection to the others is lost: the relay is down.", players[0].Session.ProblemText);
        table.Frames(10);
        Assert.Equal(1u, Assert.Single(players[0].Runners).Player);
        Assert.Equal(2u, Assert.Single(players[1].Runners).Player);
    }
}
