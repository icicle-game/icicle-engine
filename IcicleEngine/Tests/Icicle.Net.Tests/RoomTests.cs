using Icicle.Core;
using Icicle.Net;

namespace Icicle.Net.Tests;

/// <summary>Why one does not get into a room, in words for the player.</summary>
public sealed class RoomTests
{
    private static async Task<(NetProblem, string?)> AskAsync(Action<Table, Machine> ask, int places = 2, string build = "build 1")
    {
        await using var table = new Table(delay: 10);
        var one = table.Sit();
        one.Session.Create("ws://relay", "sea", places);
        table.Until(() => one.Session.State == NetState.Playing);
        var two = table.Sit();
        two.Build = build;
        ask(table, two);
        table.Until(() => two.Session.State != NetState.Connecting);
        table.Frames(5);
        Assert.Equal(NetState.Playing, one.Session.State);
        return (two.Session.Problem, two.Session.ProblemText);
    }

    [Fact]
    public async Task ARoomThatNobodyMadeIsNotThere() =>
        Assert.Equal((NetProblem.NoSuchRoom, "There is no such room."), await AskAsync(static (_, two) => two.Session.Join("ws://relay", "see")));

    [Fact]
    public async Task ARoomThatIsThereIsNotMadeAgain() =>
        Assert.Equal((NetProblem.RoomTaken, "There is a room of this name already."), await AskAsync(static (_, two) => two.Session.Create("ws://relay", "Sea", 2)));

    [Fact]
    public async Task ARoomCanHaveAChineseName() =>
        Assert.Equal((NetProblem.RoomTaken, "There is a room of this name already."), await AskAsync(static (table, two) =>
        {
            var third = table.Sit();
            third.Session.Create("ws://relay", "湖边那棵老松树下见面", 2);
            table.Until(() => third.Session.State == NetState.Playing);
            two.Session.Create("ws://relay", " 湖边那棵老松树下见面", 2);
        }));

    [Fact]
    public async Task ARoomTakesNoMoreThanItsPlaces() =>
        Assert.Equal((NetProblem.RoomFull, "The room is full."), await AskAsync(static (_, two) => two.Session.Join("ws://relay", "sea"), places: 1));

    [Fact]
    public async Task AnotherVersionOfTheGameIsRefusedAndBothAreNamed() =>
        Assert.Equal((NetProblem.OtherBuild, "The others play another version of the game: theirs is build 1, and this is build 2."),
            await AskAsync(static (_, two) => two.Session.Join("ws://relay", "sea"), build: "build 2"));

    [Fact]
    public async Task ARelayThatIsNotThereIsSaid() =>
        Assert.Equal((NetProblem.NoRelay, "The relay did not answer: the relay is down."), await AskAsync(static (table, two) =>
        {
            table.Relay.IsDown = true;
            two.Session.Join("ws://relay", "sea");
        }));

    [Theory]
    [InlineData("play.example.org", "sea", "\"play.example.org\" is no address of a relay, which begins with ws:// or wss://.")]
    [InlineData("http://example.org", "sea", "\"http://example.org\" is no address of a relay, which begins with ws:// or wss://.")]
    [InlineData("ws://relay", " ", "The room has no name.")]
    [InlineData("ws://relay", "湖边的那棵老松树下见面", "The name of the room is too long: 32 Latin letters are the most, or 10 Chinese ones.")]
    public async Task AWrongAddressIsSaidAtOnce(string address, string room, string text) =>
        Assert.Equal((NetProblem.WrongAddress, text), await AskAsync((_, two) => two.Session.Join(address, room)));

    [Fact]
    public async Task WhatTheGameBeginsWithIsTheSameForAll()
    {
        await using var table = new Table();
        var (one, two) = (table.Sit(), table.Sit());
        one.Session.Create("ws://relay", "sea", 2, new byte[] { 7, 8 });
        table.Until(() => one.Session.State == NetState.Playing);
        two.Session.Join("ws://relay", "sea");
        table.Until(() => two.Session.State == NetState.Playing);
        var (a, b) = (one.World.Resource<StartData>(), two.World.Resource<StartData>());
        Assert.Equal(new byte[] { 7, 8 }, b.Data.ToArray());
        Assert.Equal(a.Seed, b.Seed);
        Assert.NotEqual(0u, a.Seed);
    }

    [Fact]
    public async Task AGameThatDoesNotBeginAnewGivesItsPlaceBackAndSaysWhy()
    {
        await using var table = new Table();
        var (one, other) = (table.Sit(), table.Sit());
        other.Session.Create("ws://relay", "lake", 2);
        table.Until(() => other.Session.State == NetState.Playing);
        one.DoesNotBegin = "The Scene is gone.";
        one.Session.Create("ws://relay", "sea", 2);
        table.Until(() => one.Session.Problem != NetProblem.None);
        Assert.Equal((NetState.Alone, NetProblem.NotStarted, "The game did not begin anew: The Scene is gone."), (one.Session.State, one.Session.Problem, one.Session.ProblemText));
        table.Frames(5);
        Assert.Equal((1, 1), (table.Relay.Relay.Rooms, table.Relay.Relay.Guests));
        // And another try is as good as the first.
        one.DoesNotBegin = null;
        one.Session.Create("ws://relay", "sea", 2);
        table.Until(() => one.Session.State == NetState.Playing);
    }

    [Fact]
    public async Task ARoomEndsWithItsLastPlayer()
    {
        await using var table = new Table();
        var players = table.SitTogether(2);
        Assert.Equal((1, 2), (table.Relay.Relay.Rooms, table.Relay.Relay.Guests));
        foreach (var player in players) player.Session.Leave();
        table.Frames(5);
        var third = table.Sit();
        third.Session.Join("ws://relay", "sea");
        table.Until(() => third.Session.State != NetState.Connecting);
        Assert.Equal(NetProblem.NoSuchRoom, third.Session.Problem);
        Assert.Equal(0, table.Relay.Relay.Rooms);
    }
}
