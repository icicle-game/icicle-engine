using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Tests;

namespace Icicle.Core.Tests;

public sealed class StepHistoryTests
{
    /// <summary>What an Extract System of the game keeps outside the World.</summary>
    private sealed class Drawn : IResource<Drawn>
    {
        public static ResourceDefinition<Drawn> Definition { get; } = ResourceDefinition.DefineObject<Drawn>("typed.Drawn", state: false);

        public Dictionary<Entity, float> Heights { get; } = [];
    }

    private static readonly SystemDefinition Grow = SystemDefinition.Define(
        "typed.grow",
        on: CoreSchedules.Update,
        run: static (Query<Mut<Hat>> hats, Commands commands, TimeData time) =>
        {
            foreach (Mut<Hat> hat in hats) hat.Value = new Hat { Height = hat.Value.Height + 1f };
            commands.Spawn(Hat.Definition.Init(new Hat { Height = 100f * time.Frame }));
        });

    // Counts what a System sees as changed, which a wrong change tick would alter.
    private static readonly SystemDefinition Count = SystemDefinition.Define(
        "typed.count",
        on: CoreSchedules.Update,
        after: ["typed.grow"],
        run: static (Query<Changed<Hat>> changed, Added<Speed> added, ResMut<Score> score) =>
        {
            var seen = changed.Count();
            foreach (var _ in added) seen += 1000;
            score.Value = new Score { Points = score.Value.Points + seen };
        });

    private static readonly SystemDefinition Draw = SystemDefinition.Define(
        "typed.draw",
        on: CoreSchedules.Extract,
        run: static (Query<Changed<Hat>, Hat> hats, Drawn drawn) =>
        {
            foreach (var (entity, _, hat) in hats) drawn.Heights[entity] = hat.Height;
        });

    private static async Task<App> StartAsync(ExecutorMode executor = ExecutorMode.Single)
    {
        var app = App.Create(new AppOptions(
            [
                InspectionPlugin.Instance,
                TransformPlugin.Instance,
                new PluginDefinition(
                    "typed",
                    register: [Hat.Definition, Speed.Definition, Score.Definition, Drawn.Definition, Grow, Count, Draw],
                    startSync: static (ctx, _) =>
                    {
                        ctx.World.InsertObjectResource(Drawn.Definition, new Drawn());
                        ctx.World.Spawn(Hat.Definition, new Hat { Height = 0.5f });
                    }),
            ],
            Host: executor == ExecutorMode.Parallel ? new MultithreadedHost(coreBudget: 6) : null,
            ExecutorMode: executor));
        await app.StartAsync();
        return app;
    }

    private static float FirstHeight(App app) => app.World.Get<Hat>(Entity.FromParts(0, 0)).Height;

    [Fact]
    public async Task APastStepShowsAsItWasAndTheGameGoesOnAsIfNobodyHadLooked()
    {
        await using var app = await StartAsync();
        await using var other = await StartAsync();
        var history = app.KeepHistory();
        Assert.Equal((0u, 0u), (history.First, history.Last));
        for (var n = 0; n < 50; n++) { app.Step(1.0 / 60); other.Step(1.0 / 60); }
        Assert.Equal((1u, 50u), (history.First, history.Last));

        history.Show(12);
        Assert.Equal(12u, history.Shown);
        Assert.Equal((12.5f, 13), (FirstHeight(app), app.World.AliveEntityCount));
        Assert.Equal(12u, app.World.GetResource(CoreResources.Time).Frame);

        // Drawing goes on; the game does not.
        app.Redraw();
        Assert.Equal((12.5f, 13), (FirstHeight(app), app.World.AliveEntityCount));
        Assert.Equal(12.5f, app.World.GetObjectResource(Drawn.Definition)!.Heights[Entity.FromParts(0, 0)]);

        history.Show(null);
        Assert.Null(history.Shown);
        app.Redraw();
        Assert.Equal(50.5f, app.World.GetObjectResource(Drawn.Definition)!.Heights[Entity.FromParts(0, 0)]);

        for (var n = 0; n < 50; n++) { app.Step(1.0 / 60); other.Step(1.0 / 60); }
        Assert.Equal(other.World.GetResource(Score.Definition).Points, app.World.GetResource(Score.Definition).Points);
        Assert.Equal(WorldHasher.Compute(other.World).Hash, WorldHasher.Compute(app.World).Hash);
        Assert.Equal((1u, 100u), (history.First, history.Last));
    }

    [Fact]
    public async Task TheOldestStepsGoWhenTheLimitIsReached()
    {
        await using var app = await StartAsync();
        await using var other = await StartAsync();
        for (var n = 0; n < 31; n++) other.Step(1.0 / 60);
        var one = other.World.Capture().Bytes;
        var history = app.KeepHistory(limit: 5 * one);
        for (var n = 0; n < 31; n++) app.Step(1.0 / 60);

        // No Step takes more than the last one, so five go in at least.
        Assert.Equal(31u, history.Last);
        Assert.InRange(history.First, 2u, 27u);
        Assert.InRange(history.Bytes, 4 * one, 5 * one);
        // The images kept share nothing any more with those that went.
        history.Show(history.First);
        Assert.Equal(history.First + 0.5f, FirstHeight(app));
        var gone = Assert.Throws<IcicleError>(() => history.Show(history.First - 1));
        Assert.Equal($"Invalid params: \"step\" is not kept: the Steps {history.First} to 31 are.", gone.Message);
    }

    [Fact]
    public async Task OnlyAnAppInPlayModeKeepsSteps()
    {
        await using var app = App.Create(new AppOptions([], Mode: AppMode.Edit));
        Assert.Throws<InvalidOperationException>(() => app.KeepHistory());
        Assert.Null(app.History);
    }

    [Fact]
    public async Task TheProtocolShowsAStepAndRefusesToChangeIt()
    {
        await using var app = await StartAsync();
        var none = await Assert.ThrowsAsync<IcicleError>(() => Rpc.CallRpcAsync(app, "play.history"));
        Assert.Equal(IcicleErrorCodes.BadState, none.Code);

        app.KeepHistory(limit: 1 << 20);
        for (var n = 0; n < 5; n++) app.Step(1.0 / 60);
        var history = await Rpc.CallRpcAsync(app, "play.history");
        Assert.Equal((1, 5), (history!["first"]!.GetValue<int>(), history["last"]!.GetValue<int>()));
        Assert.Null(history["shown"]);
        Assert.Equal(1 << 20, history["limit"]!.GetValue<long>());
        Assert.InRange(history["bytes"]!.GetValue<long>(), 1, 1 << 20);

        var cursor = (await Rpc.CallRpcAsync(app, "world.changes"))!["cursor"]!.GetValue<string>();
        var version = app.Inspection.ChangeVersion;
        await Rpc.CallRpcAsync(app, "play.show_step", new JsonObject { ["step"] = 2 });
        Assert.Equal(2, (await Rpc.CallRpcAsync(app, "play.history"))!["shown"]!.GetValue<int>());
        Assert.Equal(2, (await Rpc.CallRpcAsync(app, "app.info"))!["frame"]!.GetValue<int>());
        Assert.True(app.Inspection.ChangeVersion > version);
        var stale = await Assert.ThrowsAsync<IcicleError>(() => Rpc.CallRpcAsync(app, "world.changes", new JsonObject { ["since"] = cursor }));
        Assert.Contains("older than the changes kept", stale.Message);

        var refused = await Assert.ThrowsAsync<IcicleError>(() => Rpc.CallRpcAsync(app, "world.spawn_entity", new JsonObject()));
        Assert.Equal((IcicleErrorCodes.BadState, "Step 2 of the past is shown: return to the present to change something."), (refused.Code, refused.Message));

        await Rpc.CallRpcAsync(app, "play.show_step", new JsonObject { ["step"] = null });
        Assert.Equal(5.5f, FirstHeight(app));
        await Rpc.CallRpcAsync(app, "world.spawn_entity", new JsonObject());
    }

    [Fact]
    public async Task ResumeAndStepFirstReturnToThePresent()
    {
        await using var app = await StartAsync();
        var history = app.KeepHistory();
        for (var n = 0; n < 5; n++) app.Step(1.0 / 60);

        history.Show(2);
        Assert.Equal(6, (await Rpc.CallRpcAsync(app, "app.step"))!["frame"]!.GetValue<int>());
        Assert.Equal((null, 6.5f), (history.Shown, FirstHeight(app)));

        var driver = AppDriver.Start(app, static _ => { }, new DriveOptions(Paused: true));
        history.Show(2);
        await Rpc.CallRpcAsync(app, "app.resume");
        Assert.Equal((null, 6.5f), (history.Shown, FirstHeight(app)));
        var running = await Assert.ThrowsAsync<IcicleError>(() => Rpc.CallRpcAsync(app, "play.show_step", new JsonObject { ["step"] = 2 }));
        Assert.Equal("The App is running; only a paused App shows a past Step.", running.Message);
        driver.Stop();
    }

    [Fact]
    public async Task ALookBackLeavesNoTraceInAParallelRunEither()
    {
        await using var app = await StartAsync(ExecutorMode.Parallel);
        await using var other = await StartAsync();
        var history = app.KeepHistory();
        for (var n = 0; n < 30; n++)
        {
            app.Step(1.0 / 60);
            other.Step(1.0 / 60);
            if (n % 7 != 6) continue;
            history.Show((uint)n - 3);
            app.Redraw();
        }
        Assert.Equal(other.World.GetResource(Score.Definition).Points, app.World.GetResource(Score.Definition).Points);
        Assert.Equal(WorldHasher.Compute(other.World).Hash, WorldHasher.Compute(app.World).Hash);
    }

    [Fact]
    public async Task TheFirstChangeThatNoRunFromTheStartWouldDoAgainIsNamed()
    {
        await using var app = await StartAsync();
        var history = app.KeepHistory();
        for (var n = 0; n < 5; n++) app.Step(1.0 / 60);
        await Rpc.CallRpcAsync(app, "world.query", new JsonObject { ["with"] = new JsonArray("typed.Hat") });
        Assert.Equal((5u, null), (history.ContinuesTo, history.Missing));

        await Rpc.CallRpcAsync(app, "world.apply", new JsonObject
        {
            ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "spawn", ["sceneId"] = "crate", ["components"] = new JsonObject { ["typed.Hat"] = new JsonObject() } }),
        });
        for (var n = 0; n < 3; n++) app.Step(1.0 / 60);
        await Rpc.CallRpcAsync(app, "world.mutate_components", new JsonObject { ["entity"] = "crate", ["components"] = new JsonObject { ["typed.Hat"] = new JsonObject { ["height"] = 3 } } });

        var answer = await Rpc.CallRpcAsync(app, "play.history");
        Assert.Equal(5, answer!["continuesTo"]!.GetValue<int>());
        Assert.Equal("""{"step":5,"kind":"call","what":"world.apply","of":null}""", answer["missing"]!.ToJsonString());
        Assert.Null(answer["continuing"]);
    }

    [Theory]
    [InlineData("world.mutate_components", """{"entity":"crate","components":{"typed.Hat":{"height":3}}}""", "edit", "Hat", "crate")]
    [InlineData("world.apply", """{"ops":[{"op":"mutate","entity":"crate","components":{"typed.Hat":{"height":3}}}]}""", "edit", "Hat", "crate")]
    [InlineData("world.mutate_components", """{"entity":0,"components":{"typed.Hat":{"height":3}}}""", "edit", "Hat", "Entity 0")]
    [InlineData("world.despawn_entity", """{"entity":"crate"}""", "call", "world.despawn_entity", null)]
    public async Task AChangeIsNamedByWhatItChanged(string method, string parameters, string kind, string what, string? of)
    {
        await using var app = await StartAsync();
        app.World.Insert(app.World.Spawn(Hat.Definition.Init(new Hat())), CoreComponents.SceneId, "crate");
        var history = app.KeepHistory();
        for (var n = 0; n < 5; n++) app.Step(1.0 / 60);
        await Rpc.CallRpcAsync(app, method, JsonNode.Parse(parameters)!.AsObject());
        Assert.Equal(new MissedChange(5, kind, what, of), history.Missing);
    }

    [Fact]
    public async Task ALineOfTheDevConsoleIsAChangeToo()
    {
        await using var app = App.Create(new AppOptions([InspectionPlugin.Instance, DevConsolePlugin.Instance]));
        await app.StartAsync();
        var history = app.KeepHistory();
        app.Step(1.0 / 60);
        app.World.GetObjectResource(DevConsole.Resource)!.Run("reset all");
        Assert.Equal(new MissedChange(1, "console", "reset all"), history.Missing);
    }

    /// <summary>The game would do it again from the start; nobody would save a file again at the same Step.</summary>
    [Fact]
    public async Task AnAssetThatTheGameChangesIsNoMissedChangeAndAFileThatIsLoadedAgainIsOne()
    {
        var kind = AssetKindDefinition.DefineSync("game.text", static (bytes, _) => System.Text.Encoding.UTF8.GetString(bytes), extensions: [".txt"]);
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string> { ["assets/a.txt"] = "hello" });
        var tell = SystemDefinition.Define("game.tell", on: CoreSchedules.Update, run: static (AssetStore assets, TimeData time) => assets.Replace("game.text:#told", $"Step {time.Frame}"));
        await using var app = App.Create(new AppOptions([InspectionPlugin.Instance, new PluginDefinition("game.assets", register: [kind, source, tell])]));
        await app.StartAsync();
        app.Assets.Load("game.text:assets/a.txt");
        await app.Assets.SettledAsync();
        var history = app.KeepHistory();
        for (var n = 0; n < 5; n++) app.Step(1.0 / 60);
        Assert.Equal("Step 3", app.Assets.GetData(app.Assets.Lookup("game.text:#told")!.Value));
        Assert.Equal((5u, null), (history.ContinuesTo, history.Missing));

        app.Assets.Reload("game.text:assets/a.txt");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60);
        Assert.Equal(new MissedChange(5, "reload", "game.text:assets/a.txt"), history.Missing);
    }
}
