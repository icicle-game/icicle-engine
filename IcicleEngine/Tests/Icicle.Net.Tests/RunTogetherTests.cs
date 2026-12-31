using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;
using Icicle.Net;

namespace Icicle.Net.Tests;

/// <summary><c>icicle run --players</c>, without its command line.</summary>
public sealed class RunTogetherTests
{
    private static RunScript Script(string key, int down, int up, int frame, string expect) => RunScriptCodec.Read($$"""
        format = "icicle.run@1"
        [[steps]]
        frame = {{down}}
        call = "input.send"
        params = { events = [{ kind = "key", code = "{{key}}", phase = "down" }] }
        [[steps]]
        frame = {{up}}
        call = "input.send"
        params = { events = [{ kind = "key", code = "{{key}}", phase = "up" }] }
        [[steps]]
        frame = {{frame}}
        call = "world.get_resources"
        params = { resources = ["game.Pad"] }
        expect = { resources = { "game.Pad" = {{expect}} } }
        """);

    private static Task<RunResult[]> RunAsync(PluginDefinition game, params RunScript?[] scripts) => HeadlessRunner.RunTogetherAsync([.. scripts.Select(script => new RunOptions
    {
        Launch = new AppLaunchInputs { GamePlugin = game, Engine = new EnginePlugins([], [NetPlugin.Instance]) },
        Script = script ?? new RunScript(RunScript.CurrentFormat, []),
    })]);

    [Fact]
    public async Task EachPlayerHasAScriptAndAllHaveOneWorld()
    {
        // Pressed after 10 Steps it is seen in the 11th, and counts for all three ticks later.
        var results = await RunAsync(RunnerGame.Plugin,
            Script("KeyD", 10, 20, 14, """{ here = 3, held = [2, 0, 0, 0, 0, 0, 0, 0] }"""),
            Script("KeyA", 30, 90, 32, """{ held = [0, 0, 0, 0, 0, 0, 0, 0] }"""));
        Assert.All(results, static result => Assert.Equal(("", 90), (string.Join("\n", result.Errors.Select(static error => error.Message)), result.Frames)));
        Assert.All(results, static result => Assert.True(result.Ok, string.Join("\n", result.Expects.SelectMany(static expect => expect.Diff ?? []).Select(static diff => $"{diff.Path} {diff.Actual}"))));
        Assert.Equal(results[0].WorldHash, results[1].WorldHash);
        Assert.Equal(results[0].WorldHash, (await RunAsync(RunnerGame.Plugin, Script("KeyD", 10, 20, 90, "{}"), Script("KeyA", 30, 90, 90, "{}")))[0].WorldHash);
    }

    [Fact]
    public async Task ADifferenceFailsTheRunOfBoth()
    {
        var calls = 0;
        var results = await RunAsync(new PluginDefinition("fault", requires: [RunnerGame.Plugin], register:
        [
            SystemDefinition.Define("fault.drift", on: CoreSchedules.Update, after: ["game.run"], run: (Query<Mut<Runner>> runners) =>
            {
                if (Interlocked.Increment(ref calls) < 21) return;
                foreach (Mut<Runner> runner in runners) runner.Value = runner.Value with { Place = calls };
            }),
        ]), Script("KeyD", 1, 2, 60, "{}"), null);
        Assert.Equal([(1, 11), (1, 10)], results.Select(static result => (result.ExitCode, result.Frames)));
        Assert.All(results, static result => Assert.StartsWith("After tick 11 game.Runner.place of ", Assert.Single(result.Errors).Message));
    }

    [Fact]
    public async Task APlayerCanLeaveAndTheRunsGoOn()
    {
        var game = new PluginDefinition("leaver", requires: [RunnerGame.Plugin], register:
        [
            SystemDefinition.Define("leaver.leave", on: CoreSchedules.PostUpdate, run: static (NetSession session, LocalPlayer me, TimeData time) =>
            {
                if (me.Number == 2 && time.Frame == 20) session.Leave();
            }),
        ]);
        var results = await RunAsync(game, Script("KeyD", 1, 2, 60, "{ here = 1 }"), Script("KeyA", 1, 2, 60, "{ here = 2 }"));
        Assert.All(results, static result => Assert.Equal(("", 60, true), (string.Join("\n", result.Errors.Select(static error => error.Message)), result.Frames, result.Ok)));
    }

    [Fact]
    public async Task AGameForOneIsRefused()
    {
        var results = await RunAsync(new PluginDefinition("game"), null, null);
        Assert.All(results, static result => Assert.Equal("The game is for one player.", Assert.Single(result.Errors).Message));
    }
}
