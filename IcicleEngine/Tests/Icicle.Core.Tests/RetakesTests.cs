using Icicle.Core;

namespace Icicle.Core.Tests;

[IcicleComponent("take.Ball", Track = true)]
public partial struct Ball
{
    public uint Owner;
    public float Height;
}

/// <summary>What the players do in a Step.</summary>
[IcicleResource("take.Input")]
public partial struct TakeInput
{
    public uint Keys;
}

[IcicleMessage("take.Thrown")]
public partial struct Thrown
{
    public uint Owner;
    public float Height;
}

/// <summary>How often this machine has looked: no part of what is played.</summary>
[IcicleResource("take.Looks", State = false)]
public partial struct Looks
{
    public uint Count;
}

/// <summary>A game that goes back over some of its Steps and makes them again.</summary>
public sealed class RetakesTests
{
    /// <summary>What the player sees and hears. It is no part of the World.</summary>
    private sealed class Screen : IResource<Screen>
    {
        public static ResourceDefinition<Screen> Definition { get; } = ResourceDefinition.DefineObject<Screen>("take.Screen", state: false);

        public int Runs;
        public readonly List<uint> Thrown = [];
        /// <summary>The Balls there are, as one knows them who only looks at what comes and goes.</summary>
        public readonly HashSet<Entity> Balls = [];
        /// <summary>Their heights, as one knows them who only looks at what has changed.</summary>
        public readonly Dictionary<Entity, float> Heights = [];
        public int Changes;
    }

    private const double Dt = 1.0 / 60;

    // Key 1 throws a Ball for player 1, key 2 one for player 2, key 4 takes all away, key 8 asks for an Asset, key 16 fails, key 256 fails in its Commands.
    private static readonly SystemDefinition Play = SystemDefinition.Define("take.play", on: CoreSchedules.Update,
        run: static (TakeInput input, Commands commands, MessageWriter<Thrown> thrown, Query<Ball> balls, SystemLogger log, ScreenPrinter print, AssetStore assets, TimeData time) =>
        {
            for (uint owner = 1; owner <= 2; owner++)
            {
                if ((input.Keys & owner) == 0) continue;
                commands.Spawn(new Ball { Owner = owner, Height = 1 });
                thrown.Write(new Thrown { Owner = owner, Height = time.Elapsed });
                log.Info($"thrown by {owner}");
                print.Print($"thrown by {owner}", seconds: 5);
                print.Print($"last by {owner}", key: "last", seconds: 5);
            }
            if ((input.Keys & 4) != 0) foreach (var (entity, _) in balls) commands.Despawn(entity);
            if ((input.Keys & 8) != 0) assets.Load("icicle.script:never.cs");
            if ((input.Keys & 16) != 0) throw new InvalidOperationException("The game failed.");
            if ((input.Keys & 256) != 0) commands.Spawn(new Hat());
        });

    // Every fourth Step, so that in most of them nothing of a Ball is written.
    private static readonly SystemDefinition Rise = SystemDefinition.Define("take.rise", on: CoreSchedules.Update, after: ["take.play"],
        run: static (Query<Mut<Ball>> balls, TimeData time, TakeInput input) =>
        {
            if (time.Frame % 4 != 0) return;
            foreach (Mut<Ball> ball in balls) ball.Value = ball.Value with { Height = ball.Value.Height + 1 + input.Keys };
        });

    private static readonly SystemDefinition Look = SystemDefinition.Define("take.look", on: CoreSchedules.PostUpdate,
        run: static (Screen screen, ResMut<Looks> looks, MessageReader<Thrown> thrown, Added<Ball> added, Removed<Ball> removed, Query<Ball, Changed<Ball>> changed) =>
        {
            screen.Runs++;
            looks.Value = new Looks { Count = looks.Value.Count + 1 };
            foreach (var one in thrown) screen.Thrown.Add(one.Owner);
            foreach (var entity in added) screen.Balls.Add(entity);
            foreach (var entity in removed) screen.Balls.Remove(entity);
            foreach (var (entity, ball, _) in changed)
            {
                screen.Changes++;
                screen.Heights[entity] = ball.Height;
            }
        });

    private sealed class Game : IAsyncDisposable
    {
        public required App App { get; init; }
        public required Retakes Retakes { get; init; }
        public Screen Screen => App.World.Resource<Screen>();
        public string Hash => WorldHasher.Compute(App.World).Hash;
        public string[] Log => [.. App.Log.Read(minLevel: LogLevel.Info).Records.Select(static record => record.Message)];
        public string[] Shown => [.. App.World.GetObjectResource<ScreenState>(ScreenState.Resource)!.Read().Select(static line => line.Text)];

        public bool Step(uint keys, Take take = Take.Final, bool draw = true)
        {
            App.World.SetResource(new TakeInput { Keys = keys });
            return Retakes.Step(new(Dt, draw) { Take = take });
        }

        /// <summary>What <see cref="Look"/> would know that sees everything for the first time.</summary>
        public void AssertTheScreenIsRight()
        {
            Dictionary<Entity, float> there = [];
            foreach (var (entity, ball) in Query<Ball>.In(App.World)) there[entity] = ball.Height;
            Assert.Equal(there.Keys.OrderBy(static entity => entity.Raw), Screen.Balls.OrderBy(static entity => entity.Raw));
            Assert.All(there, one => Assert.Equal(one.Value, Screen.Heights[one.Key]));
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private static async Task<Game> StartAsync(ExecutorMode executor = ExecutorMode.Single, params IRegistrable[] more)
    {
        var app = App.Create(new AppOptions(
            [new PluginDefinition("take", register: [Ball.Definition, TakeInput.Definition, Thrown.Definition, Screen.Definition, Looks.Definition, Play, Rise, Look, .. more], requires: [StoragePlugin.Instance])],
            Host: executor == ExecutorMode.Parallel ? new MultithreadedHost(coreBudget: 6) : null, ExecutorMode: executor));
        await app.StartAsync();
        app.World.InsertObjectResource(Screen.Definition, new Screen());
        return new() { App = app, Retakes = app.GoOver(8) };
    }

    [Theory]
    [InlineData(ExecutorMode.Single)]
    [InlineData(ExecutorMode.Parallel)]
    public async Task WhatIsPlayedAgainIsHeardAndShownOnce(ExecutorMode executor)
    {
        await using var game = await StartAsync(executor);
        game.Step(0);
        var before = game.Retakes.Capture(null);
        game.Step(1, Take.Guess);
        game.Step(0, Take.Guess);
        Assert.Equal(3, game.Screen.Runs);

        // Player 2 did something as well, and player 1 a Step later than was thought.
        game.Retakes.GoBack(before);
        game.Step(2, Take.Again);
        game.Step(1, Take.Again | Take.Guess);
        game.Step(0, Take.Guess);

        Assert.Equal((4, 4u), (game.Screen.Runs, game.App.World.GetResource(Looks.Definition).Count));
        Assert.Equal([1u, 2u], game.Screen.Thrown);
        Assert.Equal(["thrown by 1", "thrown by 2"], game.Log);
        Assert.Equal(["last by 1", "thrown by 2", "thrown by 1"], game.Shown);
        game.AssertTheScreenIsRight();
    }

    /// <summary>It has no fields, and is read by its name.</summary>
    [Fact]
    public async Task ABareMessageThatComesLateIsHeardToo()
    {
        var bell = MessageDefinition.Define("take.Bell", ComponentSchema.Empty);
        var heard = 0;
        await using var game = await StartAsync(more:
        [
            bell,
            SystemDefinition.Define("take.ring", static ctx => { if ((ctx.Resource<TakeInput>("input").Keys & 128) != 0) ctx.MessagesWriter("bells").Write(); },
                new() { ["input"] = SystemParam.Res(TakeInput.Definition), ["bells"] = SystemParam.WriteMessages(bell) }, on: CoreSchedules.Update),
            SystemDefinition.Define("take.listen", ctx => heard += ctx.MessagesReader("bells").Read().Count(),
                new() { ["screen"] = SystemParam.Res(Screen.Definition), ["bells"] = SystemParam.ReadMessages(bell) }, on: CoreSchedules.PostUpdate),
        ]);
        var before = game.Retakes.Capture(null);
        game.Step(0, Take.Guess);
        game.Step(0, Take.Guess);
        game.Retakes.GoBack(before);
        game.Step(128, Take.Again);
        game.Step(0, Take.Again);
        game.Step(128);
        Assert.Equal(2, heard);
    }

    [Fact]
    public async Task WhatComesInTheNextStepAfterAllIsNotHeardTwice()
    {
        await using var game = await StartAsync();
        var before = game.Retakes.Capture(null);
        game.Step(1, Take.Guess);
        game.Retakes.GoBack(before);
        game.Step(0, Take.Again);
        game.Step(1);
        game.Step(0);
        Assert.Equal([1u], game.Screen.Thrown);
        Assert.Equal(["thrown by 1"], game.Log);
        // Much later it is another one.
        for (var i = 0; i < 20; i++) game.Step(0);
        game.Step(1);
        Assert.Equal([1u, 1u], game.Screen.Thrown);
        Assert.Equal(["thrown by 1", "thrown by 1"], game.Log);
    }

    [Fact]
    public async Task WhoLooksOnlyAtChangesKnowsTheWorldAfterGoingBack()
    {
        await using var game = await StartAsync();
        var random = new Random(3);
        for (var round = 0; round < 200; round++)
        {
            var before = game.Retakes.Capture(null);
            var steps = random.Next(1, 7);
            for (var i = 0; i < steps; i++) game.Step(Keys(), Take.Guess);
            game.Retakes.GoBack(before);
            for (var i = 0; i < steps; i++) game.Step(Keys(), Take.Again);
            game.Step(Keys());
            game.AssertTheScreenIsRight();
        }
        Assert.NotEmpty(game.Screen.Balls);

        uint Keys() => random.Next(6) switch { 0 => 1, 1 => 2, 2 when random.Next(4) == 0 => 4, _ => 0 };
    }

    [Fact]
    public async Task WhatCameOutTheSameHasNotChanged()
    {
        await using var game = await StartAsync();
        for (var i = 0; i < 5; i++) game.Step(i == 0 ? 1u : 0);
        // Of the next three Steps none writes to a Ball.
        var changes = game.Screen.Changes;
        var before = game.Retakes.Capture(null);
        game.Step(0, Take.Guess);
        game.Retakes.GoBack(before);
        game.Step(0, Take.Again);
        game.Step(0);
        Assert.Equal(changes, game.Screen.Changes);
    }

    /// <summary>A game that waits for its connection, or is paused, draws the World as it is after it went back, though no new Step has come.</summary>
    [Fact]
    public async Task WhatIsDrawnAgainAfterGoingBackIsTheWorldThatThereIs()
    {
        Dictionary<Entity, float> drawn = [];
        await using var game = await StartAsync(more: SystemDefinition.Define("take.draw", on: CoreSchedules.Extract, run: (Added<Ball> added, Removed<Ball> removed, Query<Ball, Changed<Ball>> changed) =>
        {
            foreach (var entity in removed) drawn.Remove(entity);
            foreach (var entity in added) drawn[entity] = 0;
            foreach (var (entity, ball, _) in changed) drawn[entity] = ball.Height;
        }));
        for (var i = 0; i < 7; i++) game.Step(i == 0 ? 1u : 0);
        var before = game.Retakes.Capture(null);
        for (var i = 0; i < 2; i++) game.Step(2, Take.Guess);
        Assert.Equal([1f, 4f, 5f], drawn.Values.Order());
        var last = game.Retakes.Capture(null);
        Assert.False(game.Step(16, Take.Guess));
        game.Retakes.GoBack(last, isLate: false);
        game.Retakes.GoBack(before);
        for (var i = 0; i < 2; i++) game.Step(0, Take.Again);
        game.App.DrawAgain(Dt);
        Assert.Equal([3f], drawn.Values);
    }

    [Theory]
    [InlineData(8, ExecutorMode.Single)]
    [InlineData(16, ExecutorMode.Single)]
    [InlineData(256, ExecutorMode.Single)]
    [InlineData(8, ExecutorMode.Parallel)]
    [InlineData(16, ExecutorMode.Parallel)]
    [InlineData(256, ExecutorMode.Parallel)]
    public async Task AGuessThatAsksForAnAssetOrFailsComesToNothing(uint keys, ExecutorMode executor)
    {
        // This one is of this machine as well. Some guesses fail before its turn, and some after it.
        var listened = 0;
        await using var game = await StartAsync(executor, more: SystemDefinition.Define("take.listen", on: CoreSchedules.Update, after: ["take.play"], run: (Screen _) => listened++));
        game.Step(1);
        var (hash, assets) = (game.Hash, game.App.Assets.GetEntries().Count);
        var before = game.Retakes.Capture(null);
        Assert.False(game.Step(keys, Take.Guess));
        game.Retakes.GoBack(before, isLate: false);
        Assert.Equal((hash, assets, 1), (game.Hash, game.App.Assets.GetEntries().Count, game.Screen.Runs));

        // It was wrong, so nothing of it stays. Each local System has run once.
        Assert.True(game.Step(2, Take.Again));
        Assert.Equal((assets, 2, 2), (game.App.Assets.GetEntries().Count, game.Screen.Runs, listened));
        Assert.Equal([1u, 2u], game.Screen.Thrown);
        game.AssertTheScreenIsRight();

        if (keys == 8)
        {
            Assert.True(game.Step(keys));
            Assert.Equal(assets + 1, game.App.Assets.GetEntries().Count);
        }
        else Assert.Contains(keys == 16 ? "The game failed." : "not registered", Assert.ThrowsAny<Exception>(() => game.Step(keys)).Message);
    }

    /// <summary>What such a System saw before the guess failed never was, and nothing in the World says so afterwards.</summary>
    [Theory]
    [InlineData(ExecutorMode.Single)]
    [InlineData(ExecutorMode.Parallel)]
    public async Task WhoLooksAtAGuessThatComesToNothingKnowsTheWorldAfterIt(ExecutorMode executor)
    {
        Dictionary<Entity, float> heights = [];
        HashSet<Entity> balls = [];
        await using var game = await StartAsync(executor,
            SystemDefinition.Define("take.push", on: CoreSchedules.First, run: static (TakeInput input, Query<Mut<Ball>> balls, Commands commands) =>
            {
                if ((input.Keys & 256) == 0) return;
                foreach (Mut<Ball> ball in balls) ball.Value = ball.Value with { Height = 99 };
                commands.Spawn(new Ball { Owner = 7 });
            }),
            SystemDefinition.Define("take.listen", on: CoreSchedules.Update, before: ["take.play"], run: (Screen _, Added<Ball> added, Removed<Ball> removed, Query<Ball, Changed<Ball>> changed) =>
            {
                foreach (var entity in added) Assert.True(balls.Add(entity));
                foreach (var entity in removed) Assert.True(balls.Remove(entity));
                foreach (var (entity, ball, _) in changed) heights[entity] = ball.Height;
            }));
        game.Step(1);
        game.Step(0);
        var ball = Assert.Single(balls);
        var before = game.Retakes.Capture(null);
        Assert.False(game.Step(256, Take.Guess));
        Assert.Equal((2, 99f), (balls.Count, heights[ball]));
        game.Retakes.GoBack(before, isLate: false);
        Assert.True(game.Step(0, Take.Again));
        Assert.True(game.Step(0));
        Assert.Equal(ball, Assert.Single(balls));
        Assert.Equal(1f, heights[ball]);
        game.AssertTheScreenIsRight();
    }

    /// <summary>A System may take a refusal for a fault of the file and say so.</summary>
    [Theory]
    [InlineData(ExecutorMode.Single)]
    [InlineData(ExecutorMode.Parallel)]
    public async Task WhatIsSaidInAGuessThatComesToNothingIsNotHeard(ExecutorMode executor)
    {
        await using var game = await StartAsync(executor, more: SystemDefinition.Define("take.stream", on: CoreSchedules.Update, before: ["take.play"], run: static (TakeInput input, AssetStore assets, SystemLogger log) =>
        {
            if ((input.Keys & 128) == 0) return;
            try { assets.Load("icicle.script:never.cs"); }
            catch (Exception wrong) { log.Error($"It cannot be loaded: {wrong.Message}"); }
            log.Info("It is asked for.");
        }));
        var before = game.Retakes.Capture(null);
        Assert.False(game.Step(128, Take.Guess));
        game.Retakes.GoBack(before, isLate: false);
        Assert.Empty(game.Log);
        Assert.True(game.Step(128, Take.Again));
        Assert.Equal(["It is asked for."], game.Log);
    }

    [Fact]
    public async Task AnAssetThatHasComeWaitsForAStepThatIsCertain()
    {
        await using var game = await StartAsync();
        var asset = game.App.Assets.Create("icicle.script:#made", "text");
        var before = game.Retakes.Capture(null);
        game.Step(0, Take.Guess);
        Assert.Equal(AssetState.Loading, game.App.Assets.GetState(asset));
        game.Retakes.GoBack(before);
        game.Step(0, Take.Again);
        Assert.Equal(AssetState.Ready, game.App.Assets.GetState(asset));
    }

    [Fact]
    public async Task ThePastThatIsKeptIsTheOneThatHappened()
    {
        await using var game = await StartAsync();
        var history = game.App.KeepHistory();
        game.Step(1);
        var before = game.Retakes.Capture(null);
        for (var i = 0; i < 4; i++) game.Step(1, Take.Guess);
        game.Retakes.GoBack(before);
        Assert.Equal((1u, 1u), (history.First, history.Last));
        for (var i = 0; i < 4; i++) game.Step(i == 0 ? 2u : 0, Take.Again);
        Assert.Equal((1u, 5u), (history.First, history.Last));
        history.Show(3);
        Assert.Equal([1u, 2u], Owners());
        history.Show(1);
        Assert.Equal([1u], Owners());

        uint[] Owners()
        {
            List<uint> owners = [];
            foreach (var (_, ball) in Query<Ball>.In(game.App.World)) owners.Add(ball.Owner);
            return [.. owners.Order()];
        }
    }

    [Fact]
    public async Task ImagesThatAreGivenBackAreWrittenOverAndNoOthers()
    {
        await using var game = await StartAsync();
        List<(StepImage Image, string Hash)> kept = [];
        var random = new Random(5);
        for (var i = 0; i < 300; i++)
        {
            kept.Add((game.Retakes.Capture(kept.LastOrDefault().Image), game.Hash));
            game.Step((uint)random.Next(4), Take.Guess);
            if (kept.Count > 6)
            {
                game.Retakes.Drop(kept[0].Image, kept[1].Image);
                kept.RemoveAt(0);
            }
            if (random.Next(5) != 0) continue;
            var to = random.Next(kept.Count);
            for (var k = kept.Count - 1; k >= to; k--)
            {
                game.Retakes.GoBack(kept[k].Image);
                Assert.Equal(kept[k].Hash, game.Hash);
                game.Retakes.Drop(kept[k].Image, k == 0 ? null : kept[k - 1].Image);
            }
            kept.RemoveRange(to, kept.Count - to);
        }
    }

    /// <summary>A game in which a System saves with key 32, and the disk it saves to.</summary>
    private static async Task<(Game Game, SlowDisk Disk)> StartSavingAsync(Action<HostStorage, uint> save)
    {
        var game = await StartAsync(more: SystemDefinition.Define("take.save", on: CoreSchedules.Last, run: (TakeInput input, HostStorage storage, TimeData time) =>
        {
            if ((input.Keys & 32) != 0) save(storage, time.Frame * 100 + input.Keys);
        }));
        return (game, UseSlowDisk(game));
    }

    private static SlowDisk UseSlowDisk(Game game)
    {
        var disk = new SlowDisk();
        disk.Open();
        game.App.World.InsertObjectResource<HostStorage>(StoragePlugin.Resource, disk);
        return disk;
    }

    [Theory]
    [MemberData(nameof(SavingTests.AllWays), MemberType = typeof(SavingTests))]
    public async Task ASaveGoesOutOnceItsStepIsCertain(string way)
    {
        var (game, disk) = await StartSavingAsync((storage, number) => SavingTests.Save(way, storage, number));
        await using var closing = game;
        async Task<int[]> Saved()
        {
            await disk.WrittenAsync();
            return disk.Numbers;
        }

        game.Step(32);
        Assert.Equal((int[])[32], await Saved());
        var images = new List<StepImage>();
        foreach (var keys in new uint[] { 32, 0, 32 })
        {
            images.Add(game.Retakes.Capture(images.LastOrDefault()));
            game.Step(keys, Take.Guess);
        }
        Assert.Equal((int[])[32], await Saved());
        // The first was right, and of the others it was the second that saved.
        var input = new FocusInputEvent("main", true);
        game.Retakes.Settle(1, input);
        Assert.Equal((int[])[32, 132], await Saved());
        game.Retakes.GoBack(images[1]);
        game.Retakes.Settle(2, input);
        game.Step(33, Take.Again);
        game.Step(0, Take.Again | Take.Guess);
        game.Retakes.Settle(3, input);
        Assert.Equal((int[])[32, 132, 233], await Saved());
    }

    [Fact]
    public async Task WhatAGuessSavesAfterItHasLoadedGoesOutOnceItsStepIsCertain()
    {
        List<Task> asked = [];
        var (game, disk) = await StartSavingAsync((storage, number) =>
        {
            async Task RaiseAsync()
            {
                var saves = SavingTests.Slots(storage);
                if ((await saves.LoadAsync("best").ConfigureAwait(false))?.Data is null or 0) await saves.SaveAsync("best", number).ConfigureAwait(false);
            }
            asked.Add(RaiseAsync());
        });
        await using var closing = game;
        var before = game.Retakes.Capture(null);
        game.Step(32, Take.Guess);
        await Task.WhenAny(asked[0], Task.Delay(100));
        Assert.Empty(disk.Written);
        game.Retakes.GoBack(before);
        game.Step(33, Take.Again | Take.Guess);
        game.Retakes.Settle(0, null);
        await asked[1];
        Assert.False(asked[0].IsCompleted);
        Assert.Equal([33], disk.Numbers);
    }

    [Fact]
    public async Task WhatOnlyThisMachineHasSavesAtOnce()
    {
        await using var game = await StartAsync(more: SystemDefinition.Define("take.volume", on: CoreSchedules.Last, run: (TakeInput input, Screen _, HostStorage storage) =>
        {
            if (input.Keys == 32) SavingTests.Slots(storage).SaveAsync("volume", input.Keys);
        }));
        var disk = UseSlowDisk(game);
        game.Step(32, Take.Guess);
        await disk.WrittenAsync();
        Assert.Equal([32], disk.Numbers);
    }

    [Fact]
    public async Task WhoWaitsForWhatIsNotTakenBackHearsOfItOnceItIsCertain()
    {
        List<string> told = [];
        await using var game = await StartAsync(more: SystemDefinition.Define("take.again", on: CoreSchedules.Last, run: (TakeInput input, TimeData time) =>
        {
            async void Ask(uint step)
            {
                await Retakes.WhenCertain(() => { told.Add($"done {step}"); return Task.CompletedTask; }).ConfigureAwait(false);
                lock (told) told.Add($"known {step}");
            }
            if ((input.Keys & 64) != 0) Ask(time.Frame);
        }));
        var before = game.Retakes.Capture(null);
        game.Step(64, Take.Guess);
        Assert.Empty(told);
        game.Retakes.GoBack(before);
        game.Step(0, Take.Again);
        game.Step(64);
        Assert.Equal(["done 1", "known 1"], told);
        game.Step(64, Take.Guess);
        game.Retakes.Settle(2, null);
        Assert.True(SpinWait.SpinUntil(() => { lock (told) return told.Count == 4; }, 5000));
        Assert.Equal(["done 1", "known 1", "done 2", "known 2"], told);
    }
}
