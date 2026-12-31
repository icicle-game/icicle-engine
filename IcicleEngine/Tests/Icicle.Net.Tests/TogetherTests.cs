using Icicle.Core;
using Icicle.Net;

namespace Icicle.Net.Tests;

/// <summary>Several machines that play one game.</summary>
public sealed class TogetherTests
{
    /// <summary>The same tick has the same World on every machine, and the one that the input alone gives without a network.</summary>
    internal static async Task AssertTheSameAsync(params Machine[] machines)
    {
        var alone = await machines[0].PlayAgainAsync();
        foreach (var machine in machines)
        {
            var hashes = machine.History.Select(static tick => tick.Hash).ToArray();
            var both = Math.Min(alone.Length, hashes.Length);
            Assert.Equal(alone[..both], hashes[..both]);
        }
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(20, 5, 0)]
    [InlineData(60, 30, 2)]
    public async Task AMinuteOfPlayIsTheSameForAllAsWithoutANetwork(double delay, double jitter, double loss)
    {
        await using var table = new Table(delay, jitter, loss);
        var players = table.SitTogether(2);
        var random = new Random(7);
        for (var i = 0; i < 3600; i++)
        {
            foreach (var player in players) player.Play(random);
            table.Frames(1);
        }
        Assert.All(players, static player => Assert.Equal((NetState.Playing, null), (player.Session.State, player.Session.ProblemText)));
        Assert.All(players, static player => Assert.InRange(player.Tick, 3500u, 3800u));
        Assert.All(players[0].Runners, static runner => Assert.NotEqual(0f, runner.Place));
        await AssertTheSameAsync(players);
    }

    [Fact]
    public async Task WhatOnePlayerDoesHappensAtBoth()
    {
        await using var table = new Table(delay: 20);
        var (one, two) = table.SitTogether(2) is [var a, var b] ? (a, b) : default;
        Assert.Equal((1u, 2u), (one.World.Resource<LocalPlayer>().Number, two.World.Resource<LocalPlayer>().Number));
        two.Press("KeyD");
        table.Frames(20);
        two.Release("KeyD");
        one.Press("Space");
        table.Frames(30);
        foreach (var machine in new[] { one, two })
        {
            Assert.Equal([1u, 2u], machine.Runners.Select(static runner => runner.Player));
            Assert.Equal([1u, 0u], machine.Runners.Select(static runner => runner.Jumps));
            Assert.Equal([0f, 2f], machine.Runners.Select(static runner => MathF.Round(runner.Place, 4)));
        }
    }

    [Theory]
    // One way in milliseconds, and the ticks after which what one does counts: there and back again, and a little in hand.
    [InlineData(0, 2, 3)]
    [InlineData(50, 6, 9)]
    [InlineData(100, 12, 15)]
    public async Task TheDelayFollowsTheConnection(double way, int least, int most)
    {
        await using var table = new Table(way);
        var players = table.SitTogether(2);
        for (var i = 0; i < 120; i++) table.Frames(30);
        Assert.All(players, player => Assert.InRange(player.Session.Delay, least, most));
        // A tap goes through.
        players[1].Press("Space");
        players[1].Release("Space");
        table.Frames(60);
        Assert.All(players, static player => Assert.Equal(1u, player.Runners[1].Jumps));
    }

    [Fact]
    public async Task EveryTapCountsOnceWhateverTheConnectionDoes()
    {
        await using var table = new Table(delay: 40, jitter: 15);
        var players = table.SitTogether(2);
        table.Frames(600);
        for (var i = 0; i < 100; i++)
        {
            players[i % 2].Press("Space");
            players[i % 2].Release("Space");
            table.Frames(12);
        }
        table.Frames(60);
        Assert.All(players, static player => Assert.Equal([50u, 50u], player.Runners.Select(static runner => runner.Jumps)));
    }

    [Fact]
    public async Task WorldsThatComeApartEndTheGameForBothAndAreNamed()
    {
        await using var table = new Table(delay: 20);
        var players = table.SitTogether(2);
        table.Frames(50);
        players[1].World.Spawn(new Runner { Player = 1, Place = 9 });
        table.Until(() => players.All(static player => player.Session.State == NetState.Alone));
        Assert.All(players, static player => Assert.Equal(NetProblem.WorldsDiffer, player.Session.Problem));
        Assert.All(players, static player => Assert.Matches("^The Worlds of the players [12] and [12] are not the same after tick \\d+, so the game cannot go on with both.$", player.Session.ProblemText));
    }

    [Fact]
    public async Task AClockThatOnePlayerStopsIsRefused()
    {
        await using var table = new Table(delay: 20);
        var players = table.SitTogether(2);
        players[1].World.Resource<GameClock>().Paused = true;
        table.Frames(2);
        Assert.Contains("The GameClock was stopped", Assert.Single(players[1].App.Log.Read(minLevel: LogLevel.Error).Records).Message);
    }
}
