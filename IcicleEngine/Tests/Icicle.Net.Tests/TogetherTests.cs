using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Net;

namespace Icicle.Net.Tests;

[IcicleComponent("big.Sign")]
public partial struct Sign
{
    [IcicleField(AssetKind = "big.text")]
    public AssetHandle Text;
}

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

    /// <summary>
    /// A game with one Asset: the jump of player 1 loads it for all, his step to the left releases it for all, and the runners go by what the
    /// game sees of it. Each machine for itself loads it while L is down, releases it while K is and puts something in its place while R is,
    /// and hears in <paramref name="heard"/> what happens to it.
    /// </summary>
    private static PluginDefinition OneAsset(List<AssetEventKind> heard) => new("big", requires: [RunnerGame.Plugin], register:
    [
        AssetKindDefinition.DefineSync<string>("big.text", static (bytes, _) => $"{bytes.Length}"),
        MemoryAssetSource.FromText("big.files", new Dictionary<string, string> { ["a.big"] = "big", ["b.big"] = "another" }),
        SystemDefinition.Define("big.read", on: CoreSchedules.Update, run: static (Players<Pad> players, AssetStore assets, MessageReader<AssetEvent> events, Query<Mut<Runner>> runners) =>
        {
            if (players[1].Held.HasFlag(PadKeys.Jump)) assets.Load(Big);
            if (players[1].Held.HasFlag(PadKeys.Left)) assets.Release(Big);
            var seen = assets.GetEntries("big.text").Count;
            if (assets.Lookup(Big) is { } big)
            {
                seen += 10 * (1 + (int)assets.GetState(big)!.Value);
                seen += 100 * ((assets.GetData<string>(big)?.Length ?? 0) + assets.DependsOn(big).Count);
            }
            foreach (var one in events) seen += 1000 * (1 + (int)one.Event);
            foreach (Mut<Runner> runner in runners) runner.Value = runner.Value with { Place = runner.Value.Place + seen };
        }),
        SystemDefinition.Define("big.look", on: CoreSchedules.Update, after: ["big.read"], run: (InputStateStore own, AssetStore assets, MessageReader<AssetEvent> events) =>
        {
            if (own.IsKeyDown("KeyL")) assets.Load(Big);
            if (own.IsKeyDown("KeyK")) assets.Release(Big);
            if (own.IsKeyDown("KeyR")) assets.Replace(Big, "its own", [assets.Load("big.text:b.big")]);
            foreach (var one in events) heard.Add(one.Event);
        }),
    ]);

    private const string Big = "big.text:a.big";

    private static AssetState? StateOf(Machine machine) => machine.App.Assets.GetInfo(Big)?.State;

    private static string? TextOf(Machine machine) => machine.App.Assets.Lookup(Big) is { } big ? machine.App.Assets.GetData<string>(big) : null;

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task WhatOnlyOneMachineHasLoadedIsNotThereForTheGame(int ahead)
    {
        await using var table = new Table(delay: 20) { Ahead = ahead };
        List<AssetEventKind> heard = [];
        var players = table.SitTogether(2, game: OneAsset(heard));
        players[0].Press("KeyL");
        table.Frames(60);
        Assert.Equal((AssetState.Ready, null), (StateOf(players[0]), StateOf(players[1])));
        Assert.All(players, static player => Assert.Equal([0f, 0f], player.Runners.Select(static runner => runner.Place)));
        Assert.Equal([AssetEventKind.Loaded], heard);

        // The game can release only what it has itself.
        players[0].Press("KeyA");
        table.Frames(60);
        players[0].Release("KeyA");
        Assert.Equal((AssetState.Ready, null), (StateOf(players[0]), StateOf(players[1])));
        Assert.Equal([AssetEventKind.Loaded], heard);

        players[0].Press("Space");
        table.Frames(60);
        Assert.Equal((AssetState.Ready, AssetState.Ready), (StateOf(players[0]), StateOf(players[1])));
        Assert.Equal([AssetEventKind.Loaded, AssetEventKind.Loaded, AssetEventKind.Loaded], heard);
        Assert.All(players, static player => Assert.Equal(NetState.Playing, player.Session.State));
        Assert.True(players[1].Runners[1].Place > 1000);
        await AssertTheSameAsync(players);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task OneMachineReleasesOnlyWhatTheGameDoesNotUse(int ahead)
    {
        await using var table = new Table(delay: 20) { Ahead = ahead };
        List<AssetEventKind> heard = [];
        var players = table.SitTogether(2, game: OneAsset(heard));
        void Tap(string key)
        {
            players[0].Press(key);
            table.Frames(30);
            players[0].Release(key);
            table.Frames(30);
        }
        Tap("KeyL");
        Tap("KeyK");
        Assert.Equal((AssetState.Released, null), (StateOf(players[0]), StateOf(players[1])));
        Assert.Equal([AssetEventKind.Loaded, AssetEventKind.Released], heard);

        Tap("Space");
        Tap("KeyK");
        Assert.Equal((AssetState.Ready, AssetState.Ready), (StateOf(players[0]), StateOf(players[1])));
        Assert.Equal(4, heard.Count);
        Assert.All(players, static player => Assert.Equal(NetState.Playing, player.Session.State));
        await AssertTheSameAsync(players);
    }

    /// <summary>It asks for it in the very tick in which the game releases it, and in all that follow.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task WhatTheGameReleasesIsGoneForAllThoughOneMachineGoesOnUsingIt(int ahead)
    {
        await using var table = new Table(delay: 20) { Ahead = ahead };
        var players = table.SitTogether(2, game: OneAsset([]));
        players[0].Press("KeyL");
        foreach (var key in new[] { "Space", "KeyA", "Space" })
        {
            players[0].Press(key);
            table.Frames(30);
            players[0].Release(key);
            table.Frames(30);
            Assert.Equal((AssetState.Ready, key == "KeyA" ? AssetState.Released : AssetState.Ready), (StateOf(players[0]), StateOf(players[1])));
        }
        Assert.All(players, static player => Assert.Equal(NetState.Playing, player.Session.State));
        await AssertTheSameAsync(players);
    }

    /// <summary>It does so before the game has the Asset, in the very ticks in which the game loads and releases it, and while all use it.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task WhatOneMachinePutsInThePlaceOfAnAssetIsSeenOnlyThere(int ahead)
    {
        await using var table = new Table(delay: 20) { Ahead = ahead };
        var players = table.SitTogether(2, game: OneAsset([]));
        players[0].Press("KeyR");
        table.Frames(30);
        Assert.Equal(("its own", null), (TextOf(players[0]), TextOf(players[1])));
        foreach (var key in new[] { "Space", "KeyA", "Space" })
        {
            players[0].Press(key);
            table.Frames(30);
            players[0].Release(key);
            table.Frames(30);
            Assert.Equal((AssetState.Ready, key == "KeyA" ? AssetState.Released : AssetState.Ready), (StateOf(players[0]), StateOf(players[1])));
            Assert.Equal(("its own", key == "KeyA" ? null : "3"), (TextOf(players[0]), TextOf(players[1])));
        }
        Assert.All(players, static player => Assert.Equal(NetState.Playing, player.Session.State));
        await AssertTheSameAsync(players);
    }

    /// <summary>Whoever puts a Scene together asks for its base only when it is not there, and that has to be so on every machine.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task ABaseSceneThatOneMachineHadBeforeIsThereInTheSameTickForAll(int ahead)
    {
        const string Base = "icicle.scene:base.scene";
        var game = new PluginDefinition("big", requires: [RunnerGame.Plugin], register:
        [
            MemoryAssetSource.FromText("big.files", new Dictionary<string, string> { ["base.scene"] = "format = \"icicle.scene@1\"\n[[entities]]\nid = \"one\"\n" }),
            SystemDefinition.Define("big.look", on: CoreSchedules.Update, run: static (InputStateStore own, AssetStore assets) =>
            {
                if (own.IsKeyDown("KeyL")) assets.Load(Base);
            }),
            SystemDefinition.Define("big.stage", on: CoreSchedules.Update, pinned: true, run: static (World world, Players<Pad> players) =>
            {
                if (!players[1].Held.HasFlag(PadKeys.Jump)) return;
                if (SceneCodec.ResolveSceneDocument(world, new() { ["format"] = "icicle.scene@1", ["base"] = Base }).Status != SceneResolveStatus.Ready) return;
                foreach (Mut<Runner> runner in Query<Mut<Runner>>.In(world)) runner.Value = runner.Value with { Place = runner.Value.Place + 1 };
            }),
        ]);
        await using var table = new Table(delay: 20) { Ahead = ahead };
        var players = table.SitTogether(2, game: game);
        players[0].Press("KeyL");
        table.Frames(60);
        Assert.Equal((AssetState.Ready, null), (players[0].App.Assets.GetInfo(Base)?.State, players[1].App.Assets.GetInfo(Base)?.State));
        players[0].Press("Space");
        table.Frames(60);
        Assert.All(players, static player => Assert.Equal(NetState.Playing, player.Session.State));
        Assert.All(players, static player => Assert.True(player.Runners[1].Place > 30));
        await AssertTheSameAsync(players);
    }

    /// <summary>The World is compared with what such an Asset holds, as soon as all have it and no sooner.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task AnAssetWithoutAFileThatOneMachineHadBeforeCountsTheSameInTheWorld(int ahead)
    {
        static uint Load(AssetStore assets) => assets.LoadInline("big.text", new() { ["says"] = "big" });
        var game = new PluginDefinition("big", requires: [RunnerGame.Plugin], register:
        [
            Sign.Definition,
            AssetKindDefinition.DefineSync<string>("big.text", static (bytes, _) => Encoding.UTF8.GetString(bytes), inline: static (text, _) => (JsonObject)JsonNode.Parse(text)!),
            SystemDefinition.Define("big.look", on: CoreSchedules.Update, run: static (InputStateStore own, AssetStore assets) =>
            {
                if (own.IsKeyDown("KeyL")) Load(assets);
            }),
            SystemDefinition.Define("big.put", on: CoreSchedules.Update, run: static (Players<Pad> players, AssetStore assets, Commands commands) =>
            {
                if (players[1].Held.HasFlag(PadKeys.Jump)) commands.Spawn(new Sign { Text = new(Load(assets)) });
            }),
        ]);
        await using var table = new Table(delay: 20) { Ahead = ahead };
        var players = table.SitTogether(2, game: game);
        foreach (var key in new[] { "KeyL", "Space" })
        {
            players[0].Press(key);
            table.Frames(30);
        }
        Assert.All(players, static player => Assert.Equal(NetState.Playing, player.Session.State));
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
