using System.Text;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class LogicGraphTests
{
    [Fact]
    public void GraphRejectsMissingPinsCyclesWrongTypesAndExcessWork()
    {
        LogicGraph Invalid(params LogicNode[] nodes) => new(nodes, "points", "gate");
        var points = new LogicNode("points", LogicOp.Score);
        var gate = new LogicNode("gate", LogicOp.Entered);
        Assert.Contains("points", Assert.Throws<FormatException>(() => Invalid(points with { Op = LogicOp.Add, A = "absent", B = "points" }, gate)).Message);
        Assert.Contains("cycle", Assert.Throws<FormatException>(() => Invalid(points with { Op = LogicOp.Add, A = "points", B = "points" }, gate)).Message);
        Assert.Contains("gate", Assert.Throws<FormatException>(() => Invalid(points, gate with { Op = LogicOp.Or, A = "points", B = "points" })).Message);
        Assert.Throws<FormatException>(() => Invalid(points, gate, points));
        var graph = LogicGraph.ScoringGate(2);
        Assert.Throws<InvalidOperationException>(() => graph.Evaluate(new(), true, budget: 1));
        Assert.Throws<FormatException>(() => Invalid(Enumerable.Repeat(points, LogicGraph.MaxNodes + 1).ToArray()));
        var doc = graph.ToJson();
        Assert.Throws<FormatException>(() => LogicGraph.Parse(new() { ["nodes"] = doc["nodes"]!.DeepClone() }));
        Assert.Equal(new LogicState(1, true, false), graph.Evaluate(new(), true));
        Assert.Equal(new LogicState(1, true, false), graph.Evaluate(new(1, true, false), true));
        Assert.Equal(new LogicState(2, true, true), graph.Evaluate(new(1, false, false), true));
    }

    [Theory]
    [InlineData(ExecutorMode.Single)]
    [InlineData(ExecutorMode.Parallel)]
    public async Task TriggerScoreAndGateMatchEquivalentCodeAcrossReload(ExecutorMode executor)
    {
        const string reference = "icicle.logicGraph:Assets/Door.logic";
        string Asset(int threshold) => TomlCodec.Emit(LogicGraph.ScoringGate(threshold).ToJson());
        var source = MemoryAssetSource.FromText("game.files", new Dictionary<string, string> { ["Assets/Door.logic"] = Asset(2) });
        await using var app = App.Create(new AppOptions(Plugins: [LogicPlugin.Instance, new PluginDefinition("game.files", register: [source])],
            Host: new MultithreadedHost(coreBudget: 2), ExecutorMode: executor));
        await using var code = App.Create(new AppOptions(Plugins: [new PluginDefinition("icicle.reference",
            register: [LogicPlugin.State, LogicGraph.Kind, SystemDefinition.Define("icicle.evaluate", on: CoreSchedules.Update,
                paramsMap: new() { ["q"] = SystemParam.Query([QueryTerm.Read(LogicPlugin.State)]), ["cmd"] = SystemParam.Commands() },
                run: ctx => ctx.Query("q").ForEach((entity, row) =>
                {
                    var fields = row.Read(LogicPlugin.State)!;
                    bool inside = (bool)fields["inside"]!;
                    int score = (int)fields["score"]! + (inside && !(bool)fields["previous"]! ? 1 : 0);
                    fields["previous"] = inside;
                    fields["score"] = score;
                    fields["open"] = score >= 2;
                    ctx.Commands.Insert(entity, LogicPlugin.State, fields);
                }))]), new PluginDefinition("game.files", register: [source])],
            Host: new MultithreadedHost(coreBudget: 2), ExecutorMode: executor));
        await app.StartAsync();
        await code.StartAsync();
        var handle = app.Assets.Load(reference);
        var second = code.Assets.Load(reference);
        await app.Assets.SettledAsync();
        await code.Assets.SettledAsync();
        var a = app.World.Spawn(LogicPlugin.State.Init(("graph", handle)));
        var b = code.World.Spawn(LogicPlugin.State.Init(("graph", second)));
        static void Pause(App host, Entity target)
        {
            host.Clock.Paused = true;
            var pending = host.World.Get(target, LogicPlugin.State)!;
            pending["inside"] = true;
            host.World.Insert(target, LogicPlugin.State, pending);
            host.Step(5);
            Assert.Equal(0, host.World.Get(target, LogicPlugin.State)!["score"]);
            host.Clock.Paused = false;
        }
        Pause(app, a);
        Pause(code, b);
        Assert.Equal(WorldHasher.Compute(code.World, code.Assets.ResolveCanonicalForHash).Hash,
            WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash);
        foreach (bool inside in new[] { false, true, true, false, true, false })
        {
            void Step(App host, Entity target)
            {
                var state = host.World.Get(target, LogicPlugin.State)!;
                state["inside"] = inside;
                host.World.Insert(target, LogicPlugin.State, state);
                host.Step(1d / 60);
            }
            Step(app, a);
            Step(code, b);
            Assert.Equal(WorldHasher.Compute(code.World, code.Assets.ResolveCanonicalForHash).Hash,
                WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash);
        }
        Assert.True((bool)app.World.Get(a, LogicPlugin.State)!["open"]!);
        source.SetText("Assets/Door.logic", Asset(3));
        app.Assets.Reload(reference);
        await app.Assets.SettledAsync();
        app.Step(1d / 60);
        var changed = app.World.Get(a, LogicPlugin.State)!;
        Assert.Equal(2, changed["score"]);
        Assert.False((bool)changed["open"]!);
    }
}
