using Icicle.Core;
using Icicle.Net;

namespace Icicle.Net.Tests;

/// <summary>Several Apps of one process in one game, as the Editor and <c>icicle run</c> have them.</summary>
public sealed class LocalRoomTests
{
    private static (Table, Machine[]) Open(int players, double delay, params IRegistrable[] more) => Open(players, delay, 0, more);

    private static (Table, Machine[]) Open(int players, double delay, int ahead, params IRegistrable[] more) =>
        Open(new PlayTogether(players, new StartData(9, new byte[] { 1 }), delay), ahead, more);

    private static (Table, Machine[]) Open(PlayTogether game, int ahead, params IRegistrable[] more)
    {
        var table = new Table { Ahead = ahead };
        var starts = NetPlugin.Instance.Together(game);
        return (table, [.. starts.Select(start => table.Sit(more.Length == 0 ? RunnerGame.Plugin : new PluginDefinition("fault", register: more, requires: [RunnerGame.Plugin]), start))]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task TheyAreInOneGameFromTheFirstTickAndHaveTheSameWorld(int ahead)
    {
        var (table, players) = Open(3, delay: 40, ahead);
        await using var _ = table;
        Assert.Equal([1u, 2u, 3u], players.Select(static player => player.World.Resource<LocalPlayer>().Number));
        var random = new Random(2);
        for (var i = 0; i < 600; i++)
        {
            foreach (var player in players) player.Play(random);
            table.Frames(1);
        }
        Assert.All(players, static player => Assert.Equal((null, 3), (player.FailureCode, player.Runners.Length)));
        Assert.All(players, static player => Assert.InRange(player.Tick, 590u, 608u));
        Assert.All(players, static player => Assert.Equal(new Tick(7, 0, default).Here, player.History[0].Input!.Data.Span[0]));
        Assert.Equal((9u, 1), (players[2].World.Resource<StartData>().Seed, players[2].World.Resource<StartData>().Data.Length));
        await TogetherTests.AssertTheSameAsync(players);
    }

    /// <summary>In ticks from the key to what it does, there and back again.</summary>
    [Theory]
    [InlineData(0, 0, 0, 1, 4)]
    [InlineData(100, 0, 0, 12, 18)]
    [InlineData(0, 200, 0, 8, 60)]
    // Each packet is lost and comes 50 ms later, when it is sent again.
    [InlineData(0, 0, 100, 6, 12)]
    public async Task ABadNetworkMakesWhatOneDoesComeLater(double delay, double jitter, double loss, int least, int most)
    {
        var (table, players) = Open(new PlayTogether(2, new StartData(9), delay, jitter, loss), ahead: 0);
        await using var _ = table;
        table.Frames(300);
        var began = players[0].Tick;
        players[0].Press("KeyD");
        table.Until(() => players[0].Runners[0].Place > 0);
        Assert.InRange((int)(players[0].Tick - began), least, most);
    }

    [Fact]
    public async Task ItsTimeStandsStillWhileTheyArePausedAndGoesOnByHand()
    {
        var (table, players) = Open(2, delay: 0);
        await using var _ = table;
        table.Frames(30);
        foreach (var player in players) AppDriver.TryGet(player.App)!.Pause();
        table.Frames(1200);
        foreach (var player in players) AppDriver.TryGet(player.App)!.ManualStep();
        // The first frame has no time before it.
        Assert.Equal([30u, 30u], players.Select(static player => player.Tick));
        foreach (var player in players) AppDriver.TryGet(player.App)!.Resume();
        table.Frames(30);
        Assert.All(players, static player => Assert.Equal((2, NetState.Playing), (player.Runners.Length, player.Session.State)));
        Assert.All(players, static player => Assert.InRange(player.Tick, 59u, 60u));
    }

    [Fact]
    public async Task TheFirstDifferenceStopsAllAndIsNamedWithTheSystemThatWroteIt()
    {
        var calls = 0;
        var (table, players) = Open(2, delay: 0, SystemDefinition.Define("fault.drift", on: CoreSchedules.Update, after: ["game.run"], before: ["game.come"],
            run: (TimeData time, Query<Mut<Runner>> runners) =>
            {
                // The second App of the process that comes by finds another number.
                if (time.Frame + 1 != 41 || ++calls != 2) return;
                foreach (Mut<Runner> runner in runners) if (runner.Value.Player == 2) runner.Value = runner.Value with { Place = 5 };
            }));
        await using var _ = table;
        table.Frames(60);
        // The first one had gone on by a tick before the second made the one that differs.
        Assert.Equal(["ICICLE-STEP-42", "ICICLE-STEP-41"], players.Select(static player => player.FailureCode));
        var text = Assert.Single(players[0].App.Log.Read(minLevel: LogLevel.Error).Records).Message;
        Assert.Matches("^The Driver paused: a Step failed: After tick 41 game.Runner.place of \"#\\d+\" is 0 for player 1 and 5 for player 2. The System \"fault.drift\" wrote it last.$", text);
    }

    [Fact]
    public async Task ADifferenceIsNamedAlsoWhenBothHavePlayedOnBeforeItWasCertain()
    {
        var (table, players) = Open(2, delay: 40, ahead: 8, SystemDefinition.Define("fault.leak", on: CoreSchedules.Update, after: ["game.run"], before: ["game.come"],
            run: static (World world) =>
            {
                if (world.Resource<TimeData>().Frame + 1 != 100 || world.Resource<LocalPlayer>().Number != 2) return;
                foreach (Mut<Runner> runner in Query<Mut<Runner>>.In(world)) if (runner.Value.Player == 1) runner.Value = runner.Value with { Place = 5 };
            }));
        await using var _ = table;
        table.Frames(200);
        Assert.All(players, static player => Assert.NotNull(player.FailureCode));
        var texts = players.Select(static player => Assert.Single(player.App.Log.Read(minLevel: LogLevel.Error).Records).Message).ToArray();
        // One finds it, which has the World of that tick once more, and the other hears of it.
        Assert.Contains(texts, static text => text.Contains("After tick 100 game.Runner.place of \"#", StringComparison.Ordinal) && text.Contains("The System \"fault.leak\" wrote it last.", StringComparison.Ordinal));
    }
}
