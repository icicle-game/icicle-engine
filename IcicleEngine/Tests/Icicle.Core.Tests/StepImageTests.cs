using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Tests;

namespace Icicle.Core.Tests;

/// <summary>Sent in every Step; whoever reads it adds up what it says.</summary>
[IcicleMessage("typed.Throw")]
public partial struct Throw
{
    /// <summary>What was thrown.</summary>
    public float Value;
}

/// <summary>Worked out in every Step.</summary>
[IcicleComponent("typed.Aura", Derived = true)]
public partial struct Aura
{
    /// <summary>How bright it is.</summary>
    public float Glow;
}

public sealed class StepImageTests
{
    /// <summary>What a System keeps outside the World.</summary>
    private sealed class Kept
    {
        public int Steps;
    }

    private static readonly KeyInputEvent Down = new("main", KeyPhase.Down, "Space", " ");
    private static readonly KeyInputEvent Up = Down with { Phase = KeyPhase.Up };

    private static async Task<App> StartAsync(ExecutorMode executor = ExecutorMode.Single, params SystemDefinition[] more)
    {
        SystemDefinition[] systems =
        [
            SystemDefinition.Define("typed.begin", on: CoreSchedules.Startup, run: static (Commands commands) => commands.Spawn(Hat.Definition.Init(new Hat { Height = 9 }))),
            SystemDefinition.Define("typed.throw", on: CoreSchedules.Update, run: static (Rng random, MessageWriter<Throw> thrown, Commands commands, TimeData time) =>
            {
                thrown.Write(new Throw { Value = random.Next() });
                if (time.Frame % 3 == 0) commands.Spawn(Hat.Definition.Init(new Hat { Height = random.Next() }));
            }),
            // Reads every other time, so what it has not read yet waits over a Step.
            SystemDefinition.Define("typed.catch", on: CoreSchedules.Update, before: ["typed.throw"], run: static (MessageReader<Throw> thrown, TimeData time, ResMut<Score> score) =>
            {
                if (time.Frame % 2 != 0) return;
                foreach (var one in thrown) score.Value = new Score { Points = score.Value.Points * 31 + (int)(one.Value * 1000) };
            }),
            SystemDefinition.Define("typed.grow", on: CoreSchedules.Update, after: ["typed.throw"], run: static (Query<Mut<Hat>> hats, TimeData time) =>
            {
                if (time.Frame % 4 == 0) foreach (Mut<Hat> hat in hats) hat.Value = new Hat { Height = hat.Value.Height + time.Dt };
            }),
            SystemDefinition.Define("typed.count", on: CoreSchedules.Last, run: static (Query<Changed<Hat>> changed, ResMut<Score> score) =>
                score.Value = new Score { Points = score.Value.Points * 31 + changed.Count() }),
            SystemDefinition.Define("typed.jump", on: CoreSchedules.FixedUpdate, run: static (InputStateStore input, ResMut<Score> score) =>
            {
                if (input.JustPressed("jump")) score.Value = new Score { Points = score.Value.Points * 31 + 7 };
                if (input.IsPressed("jump")) score.Value = new Score { Points = score.Value.Points * 31 + 5 };
            }),
            // The mouse and the real time, for a menu say.
            SystemDefinition.Define("typed.menu", on: CoreSchedules.Update, run: static (InputStateStore input, GameClock clock, ResMut<Score> score) =>
                score.Value = new Score { Points = score.Value.Points * 31 + (input.IsMouseDown(0) ? 3 : 0) + (int)(clock.UnscaledElapsed * 1000) }),
            SystemDefinition.Define("typed.rush", on: CoreSchedules.Update, run: static (GameClock clock, TimeData time) => clock.Scale = time.Frame is > 10 and < 20 ? 2 : 1),
            .. more,
        ];
        var app = App.Create(new AppOptions(
            [
                InputPlugin.Instance,
                new PluginDefinition("typed", register: [Hat.Definition, Aura.Definition, Score.Definition, Throw.Definition, .. systems]),
            ],
            Host: executor == ExecutorMode.Parallel ? new MultithreadedHost(coreBudget: 6) : null,
            ExecutorMode: executor));
        await app.StartAsync();
        app.World.Resource<InputActionsStore>().Bind("jump", [new KeyBinding("Space")]);
        return app;
    }

    private static void StepWithInput(App app, int step)
    {
        // At 144 Steps a second most have no FixedUpdate, so a press waits for the next one.
        if (step % 7 == 3) app.World.Resource<InputFrameStore>().Queue([step % 2 == 1 ? Down : Up]);
        if (step % 7 == 5) app.World.Resource<InputFrameStore>().Queue([new PointerInputEvent("main", step % 2 == 1 ? PointerPhase.Down : PointerPhase.Up, 1, step, 0, 0, step % 2)]);
        app.Step(1.0 / 144);
    }

    private static string HashOf(App app) => WorldHasher.Compute(app.World).Hash;

    [Theory]
    [InlineData(ExecutorMode.Single)]
    [InlineData(ExecutorMode.Parallel)]
    public async Task AnAppThatWentBackGoesOnAsItDidTheFirstTime(ExecutorMode executor)
    {
        await using var app = await StartAsync(executor);
        List<StepImage> before = [];
        List<string> after = [];
        for (var step = 0; step < 40; step++)
        {
            before.Add(app.Capture(before.LastOrDefault()));
            StepWithInput(app, step);
            after.Add(HashOf(app));
        }
        Assert.Equal(after.Count, after.Distinct().Count());

        foreach (var back in new[] { 0, 1, 4, 5, 11, 18, 19, 37, 2 })
        {
            app.GoBack(before[back]);
            for (var step = back; step < 40; step++)
            {
                StepWithInput(app, step);
                Assert.Equal((back, step, after[step]), (back, step, HashOf(app)));
            }
        }
    }

    [Fact]
    public async Task ASceneInstanceThatWentAndCameBackKnowsItsEntities()
    {
        await using var app = App.Create(new AppOptions(
            [new PluginDefinition("typed", register: [Hat.Definition, MemoryAssetSource.FromText("typed.scenes", new Dictionary<string, string>
            {
                ["one.scene"] = """
                    format = "icicle.scene@1"
                    [components]
                    "typed.Hat" = 1
                    [[entities]]
                    id = "hat"
                    [entities.components."typed.Hat"]
                    """,
            })])],
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        var scene = app.Assets.Load("icicle.scene:one.scene");
        await app.Assets.SettledAsync();
        app.Step(0);
        var none = app.Capture();
        var instance = app.World.Spawn(SceneComponents.SceneInstance.Init(("scene", scene)));
        app.Step(0);
        var hat = Assert.Single(app.World.Children(instance));
        Assert.True(SceneInstanceLedger.TryGet(app.World, hat, out var member));

        using var image = app.Capture();
        app.World.Despawn(instance);
        app.Step(0);
        app.GoBack(image);
        Assert.True(SceneInstanceLedger.TryGet(app.World, hat, out var again));
        Assert.Equal(member, again);

        app.GoBack(none);
        // Another Entity gets the number of the hat, and is no part of the Scene.
        while (!app.World.Alive(hat)) app.World.Spawn(new Hat());
        Assert.False(SceneInstanceLedger.TryGet(app.World, hat, out _));
    }

    [Fact]
    public async Task AnImageBelongsToItsApp()
    {
        await using var app = await StartAsync();
        await using var other = await StartAsync();
        app.Step(1.0 / 60);
        other.Step(1.0 / 60);
        var image = app.Capture();
        Assert.Throws<ArgumentException>(() => other.GoBack(image));
    }

    [Fact]
    public async Task PlayingTheLastStepsAgainChangesNothingForAGameThatKeepsAllInTheWorld()
    {
        await using var app = await StartAsync();
        await using var plain = await StartAsync();
        var test = new SyncTest(app, 5);
        for (var step = 0; step < 40; step++)
        {
            test.BeforeStep();
            StepWithInput(app, step);
            StepWithInput(plain, step);
            Assert.Null(test.AfterStep());
            Assert.Equal(HashOf(plain), HashOf(app));
        }
        Assert.Equal((40, 0), (test.Compared, test.Restarts));
    }

    [Fact]
    public async Task PlayingTheLastStepsAgainSaysNothingTwice()
    {
        var talk = SystemDefinition.Define("typed.talk", on: CoreSchedules.Update, run: static (TimeData time, SystemLogger log, ScreenPrinter print) =>
        {
            if (time.Frame % 5 != 0) return;
            log.Info($"at {time.Frame}");
            print.Print($"at {time.Frame}", seconds: 0.1);
            print.Print($"last at {time.Frame}", key: "last", seconds: 0.1);
        });
        await using var app = await StartAsync(more: talk);
        await using var plain = await StartAsync(more: talk);
        static string[] LogOf(App app) => [.. app.Log.Read(minLevel: LogLevel.Info).Records.Select(static record => $"{record.Frame}: {record.Message}")];
        static string[] ShownBy(App app) => [.. app.World.GetObjectResource(ScreenState.Resource)!.Read().Select(static line => line.Text)];
        static long NumberOf(App app) => app.World.GetObjectResource<StepNumber>(CoreResources.StepNumber)!.Value;
        var test = new SyncTest(app, 3);
        for (var step = 0; step < 40; step++)
        {
            test.BeforeStep();
            StepWithInput(app, step);
            StepWithInput(plain, step);
            Assert.Null(test.AfterStep());
            Assert.Equal(ShownBy(plain), ShownBy(app));
            Assert.Equal(LogOf(plain), LogOf(app));
            Assert.Equal(NumberOf(plain), NumberOf(app));
        }
        Assert.Equal((40, 0, 8), (test.Compared, test.Restarts, LogOf(app).Length));
    }

    [Fact]
    public async Task WhatASystemKeepsOutsideTheWorldIsFoundByWhatItWrites()
    {
        var kept = new Kept();
        await using var app = await StartAsync(more: SystemDefinition.Define("typed.hidden", on: CoreSchedules.Update, run: (Query<Mut<Hat>> hats) =>
        {
            if (++kept.Steps < 6) return;
            foreach (Mut<Hat> hat in hats) hat.Value = new Hat { Height = 1000 + kept.Steps };
        }));
        var test = new SyncTest(app, 3);
        IReadOnlyList<WorldDifference>? found = null;
        var step = 0;
        for (; found is null && step < 40; step++)
        {
            test.BeforeStep();
            StepWithInput(app, step);
            found = test.AfterStep();
        }
        Assert.NotNull(found);
        Assert.Contains(found, static difference => difference.Path.EndsWith("components.typed.Hat.height", StringComparison.Ordinal));
        Assert.Equal((uint)test.DiffersAt!, app.World.GetResource(CoreResources.Time).Frame);
    }

    [Fact]
    public async Task ItIsAlsoFoundInWhatTheWorldHashLeavesOut()
    {
        var kept = new Kept();
        await using var app = await StartAsync(more: SystemDefinition.Define("typed.hidden", on: CoreSchedules.PostUpdate, run: (Query<Mut<Aura>> auras, Commands commands) =>
        {
            kept.Steps++;
            if (auras.Count() == 0) commands.Spawn(new Aura());
            foreach (Mut<Aura> aura in auras) aura.Value = new Aura { Glow = kept.Steps };
        }));
        var test = new SyncTest(app, 3);
        IReadOnlyList<WorldDifference>? found = null;
        for (var step = 0; found is null && step < 40; step++)
        {
            test.BeforeStep();
            StepWithInput(app, step);
            found = test.AfterStep();
        }
        Assert.EndsWith("components.typed.Aura.glow", Assert.Single(found!).Path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangeBetweenTwoStepsBeginsThePastAnew()
    {
        await using var app = await StartAsync();
        var test = new SyncTest(app, 5);
        for (var step = 0; step < 20; step++)
        {
            if (step == 10) app.World.Spawn(Hat.Definition.Init(new Hat { Height = 3 }));
            if (step == 15) app.World.Send(new Throw { Value = 0.5f });
            test.BeforeStep();
            StepWithInput(app, step);
            Assert.Null(test.AfterStep());
        }
        Assert.Equal((20, 2), (test.Compared, test.Restarts));
    }

    /// <summary>As a line of the Dev Console does it: a command that writes into a Component, and a variable that a System reads.</summary>
    [Fact]
    public async Task WhatIsTypedBetweenTwoStepsBeginsThePastAnew()
    {
        var gain = new ConsoleVariable("typed.gain", FieldSchema.F32.Default(1f));
        var visit = new ConsoleCommand("typed.visit", "Gives every hat a height.", static call =>
        {
            foreach (Mut<Hat> hat in Query<Mut<Hat>>.In(call.World)) hat.Value = new Hat { Height = 5000 };
        });
        await using var app = App.Create(new AppOptions([DevConsolePlugin.Instance, new PluginDefinition("typed", register:
        [
            Hat.Definition, gain, visit,
            SystemDefinition.Define("typed.grow", on: CoreSchedules.Update, run: (Query<Mut<Hat>> hats, ConsoleValues console) =>
            {
                foreach (Mut<Hat> hat in hats) hat.Value = new Hat { Height = hat.Value.Height + console.Get<float>(gain) };
            }),
        ])], ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        var hat = app.World.Spawn(new Hat());
        var test = new SyncTest(app, 5);
        for (var step = 0; step < 20; step++)
        {
            if (step == 10) app.World.GetObjectResource(DevConsole.Resource)!.Run("typed.visit");
            if (step == 15) app.World.GetObjectResource(DevConsole.Resource)!.Run("typed.gain 3");
            test.BeforeStep();
            app.Step(1.0 / 60);
            Assert.Null(test.AfterStep());
        }
        Assert.Equal((20, 2), (test.Compared, test.Restarts));
        Assert.Equal(5000 + 5 + 5 * 3, app.World.Get<Hat>(hat).Height);
    }

    /// <summary>Which field of a menu has the keys is no part of the World, so the same key goes to the game when it is played again.</summary>
    [Fact]
    public async Task AKeyThatTheInterfaceTookOnceIsNotPlayedAgainAndOneThatItLeftIsLeftAgain()
    {
        var isOpen = false;
        await using var app = await StartAsync(more: SystemDefinition.Define("typed.field", on: CoreSchedules.First,
            @in: [HostInputPlugin.ConsumeSetId], after: [HostInputPlugin.DrainSystemId], run: (InputFrameStore input, TimeData time) =>
            {
                for (var i = 0; i < input.Events.Count; i++)
                {
                    if (!isOpen || input.IsTaken(i)) continue;
                    input.Consume(i);
                    if (input.Events[i] is KeyInputEvent { Code: "Escape" }) isOpen = false;
                }
                if (time.Frame is 6 or 23) isOpen = true;
            }));
        var test = new SyncTest(app, 5);
        for (var step = 0; step < 40; step++)
        {
            HostInputEvent[] keys = step is 10 or 20 or 21 or 26 ? [Down, Up] : step == 12 ? [Down with { Code = "Escape", Key = "Escape" }] : [];
            app.World.Resource<InputFrameStore>().Queue(keys);
            test.BeforeStep();
            app.Step(1.0 / 60);
            Assert.Null(test.AfterStep());
        }
        Assert.Equal((37, 3), (test.Compared, test.Restarts));
    }

    /// <summary>It does not come again when its Step is played again, and what the game made of it would look like a difference.</summary>
    [Fact]
    public async Task AnAssetThatComesBeginsThePastAnew()
    {
        var comes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var note = AssetKindDefinition.DefineAsync<string>("typed.note", async (_, _) =>
        {
            await comes.Task;
            return "ok";
        });
        App? made = null;
        AssetHandle handle = default;
        await using var app = made = App.Create(new AppOptions([new PluginDefinition("typed", register:
        [
            MemoryAssetSource.FromText("typed.files", new Dictionary<string, string> { ["a.note"] = "" }), note, Score.Definition,
            SystemDefinition.Define("typed.look", on: CoreSchedules.Update, run: (ResMut<Score> score) =>
                score.Value = new Score { Points = score.Value.Points * 31 + (made!.Assets.GetState(handle) == AssetState.Ready ? 1 : 2) }),
        ])]));
        await app.StartAsync();
        handle = app.Assets.Load("typed.note:a.note");
        var test = new SyncTest(app, 3);
        for (var step = 0; step < 12; step++)
        {
            if (step == 6)
            {
                comes.SetResult();
                await app.Assets.SettledAsync();
            }
            test.BeforeStep();
            app.Step(1.0 / 60);
            Assert.Null(test.AfterStep());
        }
        Assert.Equal((11, 1), (test.Compared, test.Restarts));
    }

    private sealed class Tally
    {
        public static readonly ResourceDefinition<Tally> Definition = ResourceDefinition.DefineObject<Tally>(
            "typed.Tally", serializer: new ValueSerializer<Tally>(static tally => tally.Count, static json => new Tally { Count = json!.GetValue<int>() }));

        public int Count;
    }

    /// <summary>An image has the same object, so only the World Hash tells that there is something else in it.</summary>
    [Fact]
    public async Task AnObjectThatIsChangedInItsPlaceIsFound()
    {
        await using var app = App.Create(new AppOptions([new PluginDefinition("typed", register:
        [
            Tally.Definition, SystemDefinition.Define("typed.tally", on: CoreSchedules.Update, pinned: true, run: static (World world) => world.GetObjectResource<Tally>(Tally.Definition)!.Count++),
        ])]));
        await app.StartAsync();
        app.World.InsertObjectResource(Tally.Definition, new Tally());
        var test = new SyncTest(app, 2);
        test.BeforeStep();
        app.Step(1.0 / 60);
        Assert.NotNull(test.AfterStep());
        Assert.Equal(1, test.DiffersAt);
    }
}
