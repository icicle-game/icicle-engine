using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class StepSourceTests
{
    /// <summary>Makes as many Steps in a frame as it was told, each a thirtieth of a second.</summary>
    private sealed class Told(params int[] steps) : IStepSource
    {
        public List<double> Asked { get; } = [];

        public void Advance(double elapsed, MakeStep step)
        {
            var count = steps[Asked.Count];
            Asked.Add(elapsed);
            for (var i = 1; i <= count; i++) step(new(1.0 / 30, Draw: i == count));
        }
    }

    private static async Task<(App App, List<string> Ran, Queue<Action<double>> Frames)> StartAsync(IStepSource? source, AppMode mode = AppMode.Play)
    {
        List<string> ran = [];
        var app = App.Create(new AppOptions(
            [new PluginDefinition("game", register:
            [
                SystemDefinition.Define("game.step", on: CoreSchedules.Update, edit: EditPolicy.Run, run: (TimeData time) => ran.Add($"step {time.Dt:0.0000}")),
                SystemDefinition.Define("game.draw", on: CoreSchedules.Render, edit: EditPolicy.Run, run: _ => ran.Add("draw")),
            ])],
            Mode: mode));
        await app.StartAsync();
        if (source is not null) app.World.InsertObjectResource(CoreResources.StepSource, source);
        var frames = new Queue<Action<double>>();
        AppDriver.Start(app, frames.Enqueue);
        return (app, ran, frames);
    }

    [Fact]
    public async Task ADriverMakesTheStepsThatItsStepSourceSaysAndDrawsTheLast()
    {
        var source = new Told(1, 0, 3);
        var (app, ran, frames) = await StartAsync(source);
        await using var _ = app;
        frames.Dequeue()(1000);
        Assert.Equal(["step 0.0333", "draw"], ran);
        frames.Dequeue()(1016);
        Assert.Equal(["step 0.0333", "draw"], ran);
        frames.Dequeue()(1032);
        Assert.Equal(["step 0.0333", "draw", "step 0.0333", "step 0.0333", "step 0.0333", "draw"], ran);
        Assert.Equal([0, 0.016, 0.016], source.Asked.Select(static dt => Math.Round(dt, 6)));
    }

    [Fact]
    public async Task AStepThatFailsUnderAStepSourcePausesTheDriver()
    {
        var (app, _, frames) = await StartAsync(new Told());
        await using var _ = app;
        frames.Dequeue()(1000);
        Assert.True(AppDriver.GetPaused(app));
        Assert.NotNull(AppDriver.GetFailureCode(app));
        Assert.Empty(frames);
    }

    [Fact]
    public async Task AStepByHandIsOneOfTheStepSource()
    {
        var (app, ran, _) = await StartAsync(new Told(2));
        await using var _1 = app;
        AppDriver.TryGet(app)!.Pause();
        AppDriver.TryGet(app)!.ManualStep();
        Assert.Equal(["step 0.0333", "step 0.0333", "draw"], ran);
    }

    [Fact]
    public async Task AnEditAppAsksNoStepSource()
    {
        var source = new Told();
        var (app, ran, frames) = await StartAsync(source, AppMode.Edit);
        await using var _ = app;
        frames.Dequeue()(1000);
        Assert.Equal("step 0.0000", ran[0]);
        Assert.Empty(source.Asked);
    }

    [Fact]
    public async Task AnAppBeginsWithItsStartData()
    {
        StartData? seen = null;
        var game = new PluginDefinition("game", startSync: (ctx, _) => seen = ctx.World.Resource<StartData>());
        await using (var app = App.Create(new AppOptions([game], Start: new StartData(7, new byte[] { 1, 2 }))))
        {
            await app.StartAsync();
            Assert.Equal(7u, app.Seed);
            Assert.Equal(7u, app.World.GetResource(CoreResources.Rng)["state"]);
            Assert.Equal((7u, "0102"), (seen!.Seed, Convert.ToHexString(seen.Data.Span)));
        }
        await using (var app = App.Create(new AppOptions([game])))
        {
            await app.StartAsync();
            Assert.Equal((0u, 0), (seen!.Seed, seen.Data.Length));
        }
    }

    [Fact]
    public void StartDataIsNoLargerThanAMessageCarries()
    {
        Assert.Equal(64 * 1024, new StartData(0, new byte[64 * 1024]).Data.Length);
        Assert.Throws<ArgumentException>(static () => new StartData(0, new byte[64 * 1024 + 1]));
    }

    [Fact]
    public async Task AHostThatCannotStartAgainSaysSo()
    {
        IHost host = NoHost.Instance;
        var refused = await Assert.ThrowsAsync<IcicleError>(() => host.StartAgainAsync(new StartData(1)));
        Assert.Equal(IcicleErrorCodes.BadState, refused.Code);
    }
}
