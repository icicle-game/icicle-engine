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

    [Fact]
    public async Task OneWhoComesAfterFiftySecondsHasTheSameWorldAndPlays()
    {
        await using var table = new Table(delay: 30);
        var one = table.SitTogether(1)[0];
        var other = table.Sit();
        one.Session.Leave();
        table.Frames(1);
        one.Session.Create("ws://relay", "sea", 2);
        table.Until(() => one.Session.State == NetState.Playing);
        Play(table, 3000, one);

        other.Session.Join("ws://relay", "SEA ");
        table.Until(() => other.Session.State == NetState.Playing);
        Assert.InRange((int)one.Tick - (int)other.Tick, -5, 5);
        Play(table, 300, one, other);
        Assert.Equal(2, one.Runners.Length);
        await TogetherTests.AssertTheSameAsync(one, other);
    }

    [Fact]
    public async Task OneWhoLeavesIsGoneForTheOthersAndPlaysOnAlone()
    {
        await using var table = new Table(delay: 30);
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

    [Fact]
    public async Task OneWhoStandsStillHoldsNobodyUpAndIsInAgainWhenItGoesOn()
    {
        await using var table = new Table(delay: 30);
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

    [Fact]
    public async Task AConnectionThatBreaksIsMadeAgainWithoutBeginningAnew()
    {
        await using var table = new Table(delay: 30);
        var players = table.SitTogether(2);
        Play(table, 100, players);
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

    [Fact]
    public async Task WhenTheRelayIsGoneForGoodTheGameGoesOnAlone()
    {
        await using var table = new Table(delay: 30);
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
