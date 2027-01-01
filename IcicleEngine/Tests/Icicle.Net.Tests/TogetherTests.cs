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

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task WhatOnePlayerDoesHappensAtBoth(int ahead)
    {
        await using var table = new Table(delay: 20) { Ahead = ahead };
        var (one, two) = table.SitTogether(2) is [var a, var b] ? (a, b) : default;
        Assert.Equal((1u, 2u), (one.World.Resource<LocalPlayer>().Number, two.World.Resource<LocalPlayer>().Number));
        table.Frames(120);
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

    /// <summary>To count for an earlier tick than the last one did, something would have to be left out.</summary>
    [Fact]
    public async Task TheDelayGetsShorterOnlyWhenThatSkipsNothing()
    {
        await using var table = new Table(delay: 20);
        var players = table.SitTogether(2);
        var two = players[1];
        table.Frames(60);
        two.Hangs = true;
        table.Frames(15);
        two.Hangs = false;
        table.Frames(60);
        var (longer, jumps) = (two.Session.Delay, two.Runners[1].Jumps);
        for (var i = 0; i < 60 * 15; i++)
        {
            two.Press("Space");
            two.Release("Space");
            table.Frames(2);
        }
        Assert.Equal(longer, two.Session.Delay);
        table.Frames(60 * 15);
        Assert.Equal(jumps + 60 * 15, two.Runners[1].Jumps);
        Assert.InRange(two.Session.Delay, 0, longer - 1);
    }

    /// <summary>It gets shorter by several ticks at once, and what is pressed in the next of them is not left out either.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ATapRightAfterTheDelayGotShorterCounts(int after)
    {
        await using var table = new Table(delay: 20);
        var players = table.SitTogether(2);
        var two = players[1];
        table.Frames(60);
        two.Hangs = true;
        table.Frames(15);
        two.Hangs = false;
        table.Frames(60);
        var longer = two.Session.Delay;
        table.Until(() => two.Session.Delay < longer);
        Assert.InRange(two.Session.Delay, 2, longer - 4);
        table.Frames(after);
        two.Press("Space");
        two.Release("Space");
        table.Frames(60);
        Assert.Equal((1u, 1u), (players[0].Runners[1].Jumps, two.Runners[1].Jumps));
    }

    /// <summary>It is there for all in the same tick, whoever has read it first.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task OneWhoReadsAnAssetForLongerHasTheSameWorld(int ahead)
    {
        const string Big = "big.text:a.big";
        static PluginDefinition Game(Task read) => new("big", requires: [RunnerGame.Plugin], register:
        [
            AssetKindDefinition.DefineAsync<string>("big.text", async (bytes, _) =>
            {
                await read;
                return $"{bytes.Length}";
            }),
            MemoryAssetSource.FromText("big.files", new Dictionary<string, string> { ["a.big"] = "big" }),
            SystemDefinition.Define("big.read", on: CoreSchedules.Update, run: static (Players<Pad> players, AssetStore assets, Query<Mut<Runner>> runners) =>
            {
                if (assets.Lookup(Big) is { } big)
                {
                    if (assets.GetState(big) == AssetState.Ready) foreach (Mut<Runner> runner in runners) runner.Value = runner.Value with { Place = runner.Value.Place + 1 };
                }
                else if (players[1].Held.HasFlag(PadKeys.Jump)) assets.Load(Big);
            }),
        ]);
        await using var table = new Table(delay: 20) { Ahead = ahead, ReadsTakeTime = true };
        var read = new TaskCompletionSource();
        Machine[] players = [table.Sit(Game(Task.CompletedTask)), table.Sit(Game(read.Task))];
        players[0].Session.Create("ws://relay", "sea", 2);
        table.Until(() => players[0].Session.State == NetState.Playing);
        players[1].Session.Join("ws://relay", "sea");
        table.Until(() => players[1].Session.State == NetState.Playing);
        players[0].Press("Space");
        table.Frames(60);
        read.SetResult();
        await players[1].App.Assets.SettledAsync();
        table.Frames(120);
        Assert.InRange(players[1].Runners[1].Place, 60f, 200f);
        await AssertTheSameAsync(players);
    }

    /// <summary>One of them has looked at it, at what holds it or at what it holds, on his own machine before the game asks for it, and goes on looking.</summary>
    [Theory]
    [InlineData(0, "big.text:a.big", "KeyA")]
    [InlineData(8, "big.text:a.big", "KeyA")]
    [InlineData(0, "big.text:a.big", "Space", "KeyA")]
    [InlineData(8, "big.text:a.big", "Space", "KeyA")]
    [InlineData(0, "big.box:b.box", "KeyA")]
    [InlineData(8, "big.box:b.box", "KeyA")]
    [InlineData(0, "big.box:b.box", "Space", "KeyA")]
    [InlineData(8, "big.box:b.box", "Space", "KeyA")]
    public async Task AnAssetThatOneMachineHadBeforeIsThereInTheSameTickForAll(int ahead, string looked, params string[] keys)
    {
        List<AssetState?> here = [];
        var game = new PluginDefinition("big", requires: [RunnerGame.Plugin], register:
        [
            AssetKindDefinition.DefineSync<string>("big.text", static (bytes, _) => $"{bytes.Length}"),
            AssetKindDefinition.DefineSync<string>("big.box", static (_, ctx) => $"{ctx.Load("big.text:a.big")}"),
            MemoryAssetSource.FromText("big.files", new Dictionary<string, string> { ["a.big"] = "big", ["b.box"] = "box" }),
            SystemDefinition.Define("big.look", on: CoreSchedules.Update, run: (InputStateStore own, AssetStore assets) =>
            {
                if (own.IsKeyDown("KeyL")) here.Add(assets.GetState(assets.Load(looked)));
            }),
            SystemDefinition.Define("big.read", on: CoreSchedules.Update, run: static (Players<Pad> players, AssetStore assets, Query<Mut<Runner>> runners) =>
            {
                foreach (var (key, asset) in new[] { (PadKeys.Jump, "big.box:b.box"), (PadKeys.Left, "big.text:a.big") })
                {
                    if (!players[1].Held.HasFlag(key) || assets.GetState(assets.Load(asset)) != AssetState.Ready) continue;
                    foreach (Mut<Runner> runner in runners) runner.Value = runner.Value with { Place = runner.Value.Place + 1 };
                }
            }),
        ]);
        await using var table = new Table(delay: 20) { Ahead = ahead };
        var players = table.SitTogether(2, game: game);
        players[0].Press("KeyL");
        table.Frames(60);
        Assert.Equal((AssetState.Ready, null), (players[0].App.Assets.GetEntries().Single(entry => entry.Ref == looked).State, players[1].App.Assets.Lookup(looked)));
        foreach (var key in keys)
        {
            players[0].Press(key);
            table.Frames(60);
        }
        Assert.All(players, static player => Assert.Equal(NetState.Playing, player.Session.State));
        Assert.True(players[1].Runners[1].Place > 30);
        Assert.All(here.SkipWhile(static state => state != AssetState.Ready), static state => Assert.Equal(AssetState.Ready, state));
        await AssertTheSameAsync(players);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task EveryTapCountsOnceWhateverTheConnectionDoes(int ahead)
    {
        await using var table = new Table(delay: 40, jitter: 15) { Ahead = ahead };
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

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task WorldsThatComeApartEndTheGameForBothAndAreNamed(int ahead)
    {
        await using var table = new Table(delay: 20) { Ahead = ahead };
        var players = table.SitTogether(2);
        table.Frames(50);
        players[1].World.Spawn(new Runner { Player = 1, Place = 9 });
        table.Until(() => players.All(static player => player.Session.State == NetState.Alone));
        Assert.All(players, static player => Assert.Equal(NetProblem.WorldsDiffer, player.Session.Problem));
        Assert.All(players, static player => Assert.Matches("^The Worlds of the players [12] and [12] are not the same after tick \\d+, so the game cannot go on with both.$", player.Session.ProblemText));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task AClockThatOnePlayerStopsIsRefused(int ahead)
    {
        await using var table = new Table(delay: 20) { Ahead = ahead };
        var players = table.SitTogether(2);
        players[1].World.Resource<GameClock>().Paused = true;
        table.Frames(2);
        Assert.Contains("The GameClock was stopped", Assert.Single(players[1].App.Log.Read(minLevel: LogLevel.Error).Records).Message);
    }
}
