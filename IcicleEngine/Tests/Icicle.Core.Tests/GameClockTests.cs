using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class GameClockTests
{
    [Fact]
    public async Task ZeroScaleDoesNotReplayBufferedMenuInput()
    {
        var jump = 0;
        var system = SystemDefinition.Define("test.jump", ctx =>
        {
            if (ctx.Resource<InputStateStore>("input").IsKeyJustPressed("Enter")) jump++;
        }, on: CoreSchedules.FixedUpdate, paramsMap: new() { ["input"] = SystemParam.Res(CoreResources.InputState) });
        await using var app = App.Create(new AppOptions([new PluginDefinition("test.clock", requires: [InputPlugin.Instance], register: [system])]));
        await app.StartAsync();
        var input = app.World.GetObjectResource<InputFrameStore>(CoreResources.InputFrame)!;
        var down = new KeyInputEvent("main", KeyPhase.Down, "Enter", "Enter");
        input.Queue([down]);
        app.Step(0.001);
        app.Clock.Scale = 0;
        input.Queue([down with { Phase = KeyPhase.Up }, down]);
        app.Step(5);
        app.Clock.Scale = 1;
        app.Step(0.02);
        Assert.Equal(0, jump);
        Assert.Throws<ArgumentOutOfRangeException>(() => app.Clock.Scale = double.NaN);
        Assert.Throws<ArgumentOutOfRangeException>(() => app.Clock.Scale = -1);
    }

    [Theory]
    [InlineData(ExecutorMode.Single)]
    [InlineData(ExecutorMode.Parallel)]
    public async Task PauseKeepsMenuLiveWithoutFixedCatchUp(ExecutorMode mode)
    {
        var menu = 0;
        var fixedSteps = 0;
        var simulation = 0;
        var animation = 0;
        var controls = new PluginDefinition("test.clock", requires: [InputPlugin.Instance], register:
        [
            SystemDefinition.Define("test.menu", _ => menu++, on: CoreSchedules.First),
            SystemDefinition.Define("test.fixed", _ => fixedSteps++, on: CoreSchedules.FixedUpdate),
            SystemDefinition.Define("test.simulation", _ => simulation++, on: CoreSchedules.Update),
            SystemDefinition.Define("test.animation", _ => animation++, on: CoreSchedules.PostUpdate, edit: EditPolicy.Skip),
        ]);
        await using var app = App.Create(new AppOptions([controls], ExecutorMode: mode,
            Host: new MultithreadedHost(coreBudget: 4), Workers: 2));
        await app.StartAsync();
        app.Step(0.01);
        app.Clock.Paused = true;
        app.Step(5);
        Assert.Equal((2, 0, 1, 1), (menu, fixedSteps, simulation, animation));
        Assert.Equal(5.01, app.Clock.UnscaledElapsed, 6);
        Assert.Equal(0.01f, (float)app.World.GetResource(CoreResources.Time)["elapsed"]!, 6);
        Assert.Equal(0f, (float)app.World.GetResource(CoreResources.Time)["dt"]!);
        app.Clock.Paused = false;
        app.Clock.Scale = 0.5;
        app.Step(0.02);
        Assert.Equal((3, 1, 2, 2), (menu, fixedSteps, simulation, animation));
        Assert.Equal(0.02f, (float)app.World.GetResource(CoreResources.Time)["elapsed"]!, 6);
        Assert.Equal(5.03, app.Clock.UnscaledElapsed, 6);
        app.Redraw();
        Assert.Equal(5.03, app.Clock.UnscaledElapsed, 6);
    }
}
