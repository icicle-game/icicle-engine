using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.Inspector;
using Icicle.Editor.Viewport;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>The row under the picture of the game that shows its last Steps again.</summary>
public sealed class PlayTimelineTests
{
    private sealed class Timeline(RealAppRig rig, GameViewPanel game) : IAsyncDisposable
    {
        public RealAppRig Rig => rig;
        public GameViewPanel Game => game;
        public World World => rig.World("play");
        public uint Step => World.GetResource(CoreResources.Time).Frame;
        public IEnumerable<string> Texts => rig.Tree.PaintList.Select(static n => n.Node.Text?.PlainText ?? "");

        public Task UntilAsync(Func<bool> met) => rig.UntilAsync(() =>
        {
            rig.Run(() => rig.Play.Frame(rig.Now));
            return met();
        });

        /// <summary>Does something with the pointer at a share of the slider's length.</summary>
        public void Slide(PointerPhase phase, double at)
        {
            var rail = rig.Tree.PaintList.Single(static n => n.Id.EndsWith("/steps/rail", StringComparison.Ordinal));
            rig.Pointer(phase, rail.X + at * rail.Width, rail.Y + rail.Height / 2.0);
        }

        public ValueTask DisposeAsync() => rig.DisposeAsync();
    }

    private sealed class OtherSlider : IEditorPanel
    {
        public UiNode Build(BuildContext ctx) => new() { Style = new UiStyle { Width = 200.0 }, Children = [new UiNode { Key = "rail", Style = new UiStyle { Height = 4.0 } }] };
    }

    private static async Task<Timeline> PlayingAsync(int steps = 40, Func<RealAppRig, (string, IEditorPanel)[]>? more = null, params (string, IEditorPanel)[] before)
    {
        var rig = new RealAppRig();
        await rig.StartAsync();
        rig.Play.Register(rig.Registry);
        var game = new GameViewPanel(new GameViewOptions(rig.Play, () => rig.Surface, () => rig.Tree?.Invalidate()));
        rig.Show([.. before, (PanelIds.Game, game), .. more?.Invoke(rig) ?? []]);
        await rig.PlayAsync();
        var timeline = new Timeline(rig, game);
        var from = timeline.Step;
        await timeline.UntilAsync(() => timeline.Step >= from + steps);
        return timeline;
    }

    [Fact]
    public async Task APausedGameGoesBackAndForwardThroughItsLastStepsAndReturnsToThePresent()
    {
        await using var t = await PlayingAsync();
        await t.Rig.RunAsync("play.pause");
        await t.Rig.SettleAsync();
        var now = t.Step;
        await t.UntilAsync(() => t.Texts.Any(text => text.EndsWith($"Step {now}", StringComparison.Ordinal)));
        Assert.False(t.Rig.Offers("play.step-forward"));
        Assert.False(t.Rig.Offers("play.now"));

        t.Rig.Click("step-back");
        await t.UntilAsync(() => t.Step == now - 1);
        await t.Rig.RunAsync("play.step-back");
        await t.UntilAsync(() => t.Step == now - 2 && t.Texts.Any(text => text.EndsWith($"Step {now - 2}", StringComparison.Ordinal)));
        Assert.Equal(PlayState.Paused, t.Rig.Play.State);

        t.Rig.Click("step-forward");
        await t.UntilAsync(() => t.Step == now - 1);
        Assert.NotNull(t.World.Shown);
        t.Rig.Click("step-forward");
        await t.UntilAsync(() => t.World.Shown is null);
        Assert.Equal(now, t.Step);

        await t.Rig.RunAsync("play.step-back");
        await t.UntilAsync(() => t.Step == now - 1);
        t.Rig.Click("now");
        await t.UntilAsync(() => t.World.Shown is null);

        // Stepping and running on begin at the present, not at the Step shown.
        await t.Rig.RunAsync("play.step-back");
        await t.Rig.RunAsync("play.step");
        await t.UntilAsync(() => t.Step == now + 1);
        await t.Rig.RunAsync("play.step-back");
        await t.Rig.RunAsync("play.pause");
        await t.UntilAsync(() => t.Step > now + 3);
        Assert.Null(t.World.Shown);
    }

    [Fact]
    public async Task TheSliderShowsTheStepUnderThePointerAndPausesAGameThatRuns()
    {
        await using var t = await PlayingAsync();
        t.Slide(PointerPhase.Down, 0.0);
        await t.UntilAsync(() => t.World.Shown is not null);
        Assert.Equal(PlayState.Paused, t.Rig.Play.State);
        var history = (await t.Rig.Game.CallAsync("play.history"))!;
        var (first, last) = (history["first"]!.GetValue<uint>(), history["last"]!.GetValue<uint>());
        Assert.True(last > first + 20, $"Only the Steps {first} to {last} are kept.");
        Assert.Equal(first, t.Step);

        t.Slide(PointerPhase.Move, 0.5);
        await t.UntilAsync(() => t.Step == first + (uint)Math.Round((last - first) * 0.5));
        t.Slide(PointerPhase.Move, 1.5);
        await t.UntilAsync(() => t.World.Shown is null);
        t.Slide(PointerPhase.Up, 1.5);
        Assert.Equal(last, t.Step);
    }

    /// <summary>A Panel left of it is drawn first.</summary>
    [Fact]
    public async Task TheSliderGoesByItsOwnLengthBesideAPanelWithAnotherSlider()
    {
        await using var t = await PlayingAsync(before: (PanelIds.AnimGraph, new OtherSlider()));
        t.Slide(PointerPhase.Down, 0.0);
        await t.UntilAsync(() => t.World.Shown is not null);
        Assert.Equal((await t.Rig.Game.CallAsync("play.history"))!["first"]!.GetValue<uint>(), t.Step);
    }

    [Fact]
    public async Task ADragAsksOnlyForTheNewestStepWhileAnAnswerIsUnderWay()
    {
        await using var t = await PlayingAsync();
        await t.Rig.RunAsync("play.pause");
        await t.Rig.SettleAsync();
        await t.UntilAsync(() => t.Rig.Offers("play.step-back"));
        var answered = new TaskCompletionSource();
        t.Rig.Hold = ("play.show_step", answered.Task);
        t.Slide(PointerPhase.Down, 0.0);
        foreach (var at in new[] { 0.2, 0.4, 0.6, 0.5 }) t.Slide(PointerPhase.Move, at);
        t.Slide(PointerPhase.Up, 0.5);
        await t.Rig.SettleAsync();
        Assert.Single(t.Rig.Sent("play.show_step", "play"));
        t.Rig.Hold = null;
        answered.SetResult();
        await t.UntilAsync(() => t.Rig.Sent("play.show_step", "play").Count == 2);
        await t.Rig.SettleAsync();
        var history = (await t.Rig.Game.CallAsync("play.history"))!;
        var (first, last) = (history["first"]!.GetValue<uint>(), history["last"]!.GetValue<uint>());
        Assert.Equal(first + (uint)Math.Round((last - first) * 0.5), t.Step);
        Assert.Equal(2, t.Rig.Sent("play.show_step", "play").Count);
    }

    [Fact]
    public async Task TheGameContinuesFromThePastStepShownAndThatCanBeCancelledOnTheWay()
    {
        await using var t = await PlayingAsync();
        await t.Rig.RunAsync("play.pause");
        await t.Rig.SettleAsync();
        await t.UntilAsync(() => t.Rig.Offers("play.step-back"));
        Assert.Equal("This is the present", t.Rig.Reason("play.continue"));
        await t.Rig.RunAsync("play.step-back");
        await t.Rig.RunAsync("play.step-back");
        var from = t.Step;
        await t.UntilAsync(() => t.Rig.Offers("play.continue"));

        var history = t.Rig.History;
        var replaced = new TaskCompletionSource<App>();
        var continuing = Task.CompletedTask;
        t.Rig.Faked["host.continue_app"] = given =>
        {
            Assert.Equal("play", given["appId"]!.GetValue<string>());
            // What the Host does, but for the App that takes the place.
            continuing = history.ContinueAsync((_, ended) => replaced.Task.WaitAsync(ended));
            return new JsonObject();
        };
        var answered = new TaskCompletionSource();
        t.Rig.Hold = ("host.continue_app", answered.Task);
        t.Rig.Click("continue");
        await t.UntilAsync(() => t.Texts.Contains("Continuing · 0%") && history.Continuing == 0);
        for (var reads = t.Rig.Sent("play.history", "play").Count; t.Rig.Sent("play.history", "play").Count < reads + 2;) await t.UntilAsync(static () => true);
        Assert.Contains("Continuing · 0%", t.Texts);
        Assert.False(t.Rig.Offers("play.continue"));

        t.Rig.Click("cancel");
        await t.UntilAsync(() => history.Continuing is null);
        Assert.Equal(IcicleErrorCodes.Conflict, (await Assert.ThrowsAsync<IcicleError>(() => continuing)).Code);
        Assert.Equal(from, t.Step);
        t.Rig.Hold = null;
        answered.SetResult();
        await t.UntilAsync(() => t.Texts.Contains("play.continue"));
    }

    [Theory]
    [InlineData("edit", "Possible up to Step {0}, where you changed Transform of crate.")]
    [InlineData("console", "Possible up to Step {0}, where “what” was run in the console.")]
    [InlineData("reload", "Possible up to Step {0}, where what was loaded again.")]
    [InlineData("call", "Possible up to Step {0}, where what was called.")]
    public async Task AfterAChangeThatPlayingAgainWouldMissTheGameDoesNotContinueAndTheButtonSaysWhy(string kind, string said)
    {
        await using var t = await PlayingAsync();
        await t.Rig.RunAsync("play.pause");
        await t.Rig.SettleAsync();
        var changed = t.Step;
        if (kind == "edit")
        {
            t.World.Insert(t.World.Spawn(CoreComponents.Transform.Init()), CoreComponents.SceneId, "crate");
            await t.Rig.Game.CallAsync("world.mutate_components", new JsonObject { ["entity"] = "crate", ["components"] = new JsonObject { ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(1, 2, 3) } } });
        }
        else
        {
            t.Rig.History.Missed(kind, "what");
        }
        for (var step = 0; step < 3; step++) await t.Rig.RunAsync("play.step");
        await t.UntilAsync(() => t.Rig.Play.Past is { Missing: not null });

        await t.Rig.RunAsync("play.step-back");
        Assert.Equal(string.Format(System.Globalization.CultureInfo.InvariantCulture, said, changed), t.Rig.Reason("play.continue"));
        await t.Rig.RunAsync("play.step-back");
        await t.Rig.RunAsync("play.step-back");
        Assert.Equal(changed, t.Step);
        Assert.Null(t.Rig.Reason("play.continue"));
    }

    [Fact]
    public async Task AnEntityThatWasNotThereYetStaysSelectedForTheReturnToThePresent()
    {
        InspectorPanel? inspector = null;
        await using var t = await PlayingAsync(5, rig =>
        [
            (PanelIds.Inspector, inspector = new InspectorPanel(new InspectorPanelOptions(
                rig.Main, rig.Assets, () => rig.Play.Shown, () => rig.Selection.Current, static () => null,
                new EditorFields(new FieldsOptions(() => inspector!.Invalidate(), () => rig.Surface)), rig.Menus, () => rig.Surface, static () => { }, () => rig.Now))),
            (PanelIds.Hierarchy, new HierarchyPanel(new HierarchyPanelOptions(
                rig.Selection, rig.Main, rig.Play.Game, () => rig.Play.Shown, () => rig.Surface, rig.Menus,
                static () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))), static () => { }, static () => { }, rig.Services.Toast))),
        ]);
        await t.Rig.RunAsync("play.pause");
        await t.Rig.SettleAsync();
        t.World.Insert(t.World.Spawn(CoreComponents.Transform.Init()), CoreComponents.SceneId, "crate");
        await t.Rig.RunAsync("play.step");
        bool Listed() => t.Texts.Contains("crate");
        bool Inspected() => t.Rig.Tree.FindKey("icicle.Transform/translation") is not null || t.Texts.Contains("Transform");
        t.Rig.Selection.Set(["crate"]);
        await t.UntilAsync(() => Listed() && Inspected());

        await t.Rig.RunAsync("play.step-back");
        await t.UntilAsync(() => !Listed() && !Inspected());
        await t.Rig.SettleAsync();
        await t.Rig.RunAsync("play.now");
        await t.UntilAsync(() => Listed() && Inspected());
        Assert.Equal("crate", Assert.Single(t.Rig.Selection.Current.Ids));
        Assert.Empty(t.Rig.Failures);
    }

    [Fact]
    public async Task TheRowIsUnderThePictureThatIsSeen()
    {
        await using var t = await PlayingAsync(5);
        var viewport = new ViewportPanel(new ViewportPanelOptions(
            Play: t.Rig.Play, Selection: t.Rig.Selection, Surface: () => t.Rig.Surface, Rebuild: () => t.Rig.Tree.Invalidate(), RequestFrame: static () => { },
            Feed: new CorePanelTestHarness.StubFeed()));
        t.Rig.Show((PanelIds.Viewport, viewport));
        await t.Rig.SettleAsync();
        // The Game View was the last one seen.
        Assert.Null(t.Rig.Tree.FindKey("play-timeline"));
        t.Rig.Run(() => t.Game.Frame(new PanelFrame(0.016, t.Rig.Now, Visible: false)));
        await t.Rig.SettleAsync();
        var row = t.Rig.Tree.FindKey("play-timeline")!;
        var picture = t.Rig.Tree.FindKey("viewport-picture-0")!;
        Assert.True(row.Y >= picture.Y + picture.Height, $"The row at {row.Y} covers the picture, which ends at {picture.Y + picture.Height}.");

        await t.Rig.PlayAsync();
        Assert.Null(t.Rig.Tree.FindKey("play-timeline"));
    }
}
