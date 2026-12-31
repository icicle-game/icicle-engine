using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.Fields;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.Inspector;
using Icicle.Editor.Selection;
using Icicle.Editor.Timeline;
using Icicle.Editor.Undo;
using Icicle.Editor.Viewport;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>The gizmo, Timeline keys and Inspector number fields, dragged with the pointer against real Apps.</summary>
public sealed class UndoableDragTests
{
    private const string ClipPath = "anims/walk.anim";
    private const string ClipText =
        """
        duration = 2.0
        targetPaths = { 0 = "Root" }

        [[channels]]
        target = 0
        path = "translation"
        interpolation = "linear"
        times = [0.0, 0.5, 2.0]
        values = [0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 2.0, 0.0]
        """;

    /// <summary>The Panel that owns one kind of drag, and the pointer that holds its handle.</summary>
    private sealed class DragRig : IAsyncDisposable
    {
        private readonly string _owner;
        private readonly IEditorPanel _panel;
        private (double X, double Y) _at;

        public RealAppRig Apps { get; }
        public int LiveWrites => Apps.Calls.Count(c => c.Method == LiveMethod);
        public bool GizmoShown { get; private set; }
        /// <summary>The world X the arrows of the gizmo point from.</summary>
        public double GizmoX { get; private set; }
        public UndoStack Undo => Apps.Undo;
        public string LiveMethod => _owner == "timeline" ? "asset.preview" : "world.apply";
        public string FinalMethod => _owner == "timeline" ? "asset.write" : "world.apply";
        public int EntityCount => Apps.World().Roots().Count;

        private DragRig(string owner)
        {
            _owner = owner;
            Apps = new RealAppRig(new Dictionary<string, string> { [ClipPath] = ClipText });
            Apps.Faked["render.debug_draw"] = DebugDraw;
            new EntityCommands(new EntityCommandOptions(
                () => Apps.Main, () => Apps.Surface, Apps.Menus, () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))))).Register(Apps.Registry);
            switch (owner)
            {
                case "gizmo":
                    _panel = new ViewportPanel(new ViewportPanelOptions(
                        Apps.Play, Apps.Selection, () => Apps.Surface, () => { }, () => { }, new CorePanelTestHarness.StubFeed()));
                    break;
                case "timeline":
                    _panel = new TimelinePanel(new TimelineOptions(
                        Apps.Main, Apps.Assets, Apps.Play, Apps.Cutscenes, Apps.Menus, static () => null, () => Apps.Selection.Current, () => Apps.Surface, Apps.Services.Toast, () => { }, () => { }));
                    break;
                default:
                    _panel = new InspectorPanel(new InspectorPanelOptions(
                        Apps.Main, Apps.Assets, () => Apps.Play.Shown, () => Apps.Selection.Current, () => null,
                        new EditorFields(new FieldsOptions(() => { }, () => Apps.Surface)), Apps.Menus, () => Apps.Surface, () => { }, () => Apps.Now));
                    break;
            }
        }

        public static async Task<DragRig> StartAsync(string owner)
        {
            var rig = new DragRig(owner);
            var apps = rig.Apps;
            await apps.StartAsync(static world => world.Spawn(CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init()));
            await apps.Main.CallAsync("world.apply", new JsonObject
            {
                ["ops"] = new JsonArray(new JsonObject
                {
                    ["op"] = "insert",
                    ["entity"] = "hero",
                    ["components"] = new JsonObject
                    {
                        ["icicle.AnimationPlayer"] = new JsonObject { ["clip"] = new JsonArray($"{TimelinePanel.ClipKind}:{ClipPath}", "", "", "") },
                    },
                }),
            });
            apps.Show((owner, rig._panel));
            if (owner == "gizmo") Assert.True((await apps.Registry.RunAsync("tool.move")).Ok);
            await apps.Main.CurrentAsync();
            apps.Selection.Set(["hero"], "hero");
            await apps.UntilAsync(() => rig.Handle() is not null);
            await apps.SettleAsync();
            return rig;
        }

        private JsonObject DebugDraw(JsonObject given)
        {
            if (given["layer"]!.GetValue<string>().StartsWith("editor.gizmo:", StringComparison.Ordinal))
            {
                var shapes = given["shapes"]!.AsArray();
                GizmoShown = shapes.Count > 0;
                // The arrow of the Y axis, drawn straight up from the middle.
                var up = shapes.Where(static s => s!["kind"]!.GetValue<string>() == "polyline")
                    .Select(static s => s!["points"]!.AsArray().Select(static p => p![0]!.GetValue<double>()).Distinct().ToArray())
                    .FirstOrDefault(static xs => xs.Length == 1);
                if (up is not null) GizmoX = up[0];
            }
            return new JsonObject();
        }

        // Where a press takes hold of what this owner drags.
        private (double X, double Y)? Handle()
        {
            if (_owner == "gizmo")
            {
                // The camera looks at the hero, so its Move gizmo is in the middle and the X arrow to the right.
                return Apps.Sent("render.bounds").Count > 0 && Apps.Tree.FindKey("viewport-picture-0") is { } pic
                    ? (pic.X + pic.Width / 2.0 + 48.0, pic.Y + pic.Height / 2.0)
                    : null;
            }
            return Apps.Tree.FindKey(_owner == "timeline" ? "key-1" : "icicle.Transform/translation.0") is { Width: > 0.0 } at
                ? (at.X + at.Width / 2.0, at.Y + at.Height / 2.0)
                : null;
        }

        public void Press(InputModifier modifiers = InputModifier.None)
        {
            _at = Handle()!.Value;
            Send(PointerPhase.Down, modifiers);
        }

        public void Drag(double dx)
        {
            for (var i = 0; i < 4; i++)
            {
                _at.X += dx / 4.0;
                Send(PointerPhase.Move, dx: dx / 4.0);
            }
        }

        public void Release() => Send(PointerPhase.Up);

        /// <summary>What Esc does while the pointer holds something.</summary>
        public void Escape() => Apps.Run(() =>
        {
            Apps.Surface!.CancelGesture();
            EditorAsync.Track(_panel.CancelGesturesAsync(), "test.cancel");
        });

        private void Send(PointerPhase phase, InputModifier modifiers = InputModifier.None, double? dx = null) =>
            Apps.Dispatch(new PointerInputEvent(
                "main", phase, 1, _at.X, _at.Y, phase == PointerPhase.Move ? -1 : 0, phase == PointerPhase.Up ? 0 : 1, modifiers, dx, 0.0));

        /// <summary>The X of every Entity that is off the origin, or how far the dragged key is from where it began.</summary>
        public double[] Moved()
        {
            if (_owner == "timeline")
            {
                var time = Clip()["channels"]![0]!["times"]![1]!.GetValue<double>();
                return time == 0.5 ? [] : [time - 0.5];
            }
            var world = Apps.World();
            return [.. world.Roots()
                .Select(e => world.TryGet(e, CoreComponents.Transform, out var at) ? (double)at.Translation.X : 0.0)
                .Where(static x => x != 0.0)];
        }

        private JsonNode Clip() => TomlParser.Parse(Apps.Text(ClipPath));

        public ValueTask DisposeAsync() => Apps.DisposeAsync();
    }

    [Theory]
    [InlineData("gizmo")]
    [InlineData("timeline")]
    [InlineData("field")]
    public async Task ADragIsOneUndoGroupFromPressToRelease(string owner)
    {
        await using var rig = await DragRig.StartAsync(owner);

        rig.Press();
        var before = rig.LiveWrites;
        rig.Drag(40.0);
        await rig.Apps.SettleAsync();
        var first = rig.LiveWrites;
        Assert.True(first > before, "The first move does not show while the pointer is down.");
        rig.Drag(40.0);
        await rig.Apps.SettleAsync();
        Assert.True(rig.LiveWrites > first, "A later move does not show while the pointer is down.");
        rig.Release();
        await rig.Apps.UntilAsync(() => rig.Undo.CanUndo);

        Assert.True(Assert.Single(rig.Moved()) > 0.0);
        Assert.Equal(1, rig.Undo.Depth);
        Assert.NotNull(await rig.Undo.UndoAsync());
        Assert.Empty(rig.Moved());
        Assert.False(rig.Undo.CanUndo);
        Assert.Empty(rig.Apps.Toasts);
    }

    [Theory]
    [InlineData("gizmo")]
    [InlineData("timeline")]
    [InlineData("field")]
    public async Task EscapeDuringADragPutsBackWhatItChanged(string owner)
    {
        await using var rig = await DragRig.StartAsync(owner);

        rig.Press();
        rig.Drag(40.0);
        await rig.Apps.SettleAsync();
        rig.Escape();
        rig.Drag(40.0);
        rig.Release();
        await rig.Apps.SettleAsync();

        Assert.Empty(rig.Moved());
        Assert.False(rig.Undo.CanUndo);
        Assert.Empty(rig.Apps.Toasts);
    }

    [Theory]
    [InlineData("gizmo")]
    [InlineData("timeline")]
    [InlineData("field")]
    public async Task ADragTheAppRefusesTellsTheReasonOnce(string owner)
    {
        await using var rig = await DragRig.StartAsync(owner);
        rig.Apps.Refused = rig.FinalMethod;

        rig.Press();
        rig.Drag(40.0);
        await rig.Apps.SettleAsync();
        rig.Drag(40.0);
        rig.Release();
        await rig.Apps.UntilAsync(() => rig.Apps.Toasts.Count > 0);
        await rig.Apps.SettleAsync();

        Assert.Equal("Refused by the App.", Assert.Single(rig.Apps.Toasts).Detail);
        Assert.Empty(rig.Moved());
        Assert.False(rig.Undo.CanUndo);
    }

    [Theory]
    [InlineData("gizmo")]
    [InlineData("timeline")]
    [InlineData("field")]
    public async Task ADragKeepsWritingTheAppItBeganIn(string owner)
    {
        await using var rig = await DragRig.StartAsync(owner);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Apps.Hold = (rig.LiveMethod, held.Task);

        // The second half of the drag waits behind the first when Play starts and the Panel shows the Play App.
        rig.Press();
        rig.Drag(40.0);
        rig.Drag(40.0);
        await rig.Apps.PlayAsync();
        held.SetResult();
        rig.Release();
        await rig.Apps.UntilAsync(() => rig.Undo.CanUndo);

        Assert.Single(rig.Moved());
        Assert.Empty(rig.Apps.Sent(rig.LiveMethod, "play"));
        Assert.Empty(rig.Apps.Toasts);
    }

    [Fact]
    public async Task TheGizmoIsDrawnWhereTheDragTakesItAndStaysThereWhenReleased()
    {
        await using var rig = await DragRig.StartAsync("gizmo");
        Assert.Equal(0.0, rig.GizmoX, 6);

        rig.Press();
        rig.Drag(80.0);
        await rig.Apps.SettleAsync();
        var taken = Assert.Single(rig.Moved());
        Assert.Equal(taken, rig.GizmoX, 3);

        // The App does not tell yet where the Entity is now.
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Apps.Hold = ("world.get_components", held.Task);
        rig.Release();
        await rig.Apps.SettleAsync();
        Assert.True(rig.GizmoShown);
        Assert.Equal(taken, rig.GizmoX, 3);
        held.SetResult();
        await rig.Apps.SettleAsync();
        Assert.Equal(taken, rig.GizmoX, 3);
    }

    [Fact]
    public async Task TheGizmoOfAnEntityPutUnderAnotherIsRightBeforeTheAppSteps()
    {
        await using var rig = await DragRig.StartAsync("gizmo");
        rig.Apps.Stepping = false;
        await rig.Apps.SpawnAsync("cart", new JsonObject { ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(3, 0, 0) } });
        await rig.Apps.SpawnAsync("crate", new JsonObject { ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(1, 0, 0) } }, "cart");
        await rig.Apps.Main.CallAsync("world.apply", new JsonObject
        {
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "reparent", ["entity"] = "hero", ["parent"] = "crate" }),
        });
        await rig.Apps.SettleAsync();
        Assert.Equal(4.0, rig.GizmoX, 3);
    }

    [Fact]
    public async Task ACancelledDragOfAnEntityAnotherClientMovedMeanwhileSaysSoAndCanBeForcedBack()
    {
        await using var rig = await DragRig.StartAsync("gizmo");
        UndoStack.RegisterCommands(rig.Apps.Registry, rig.Undo, static () => false);
        rig.Press();
        rig.Drag(40.0);
        await rig.Apps.SettleAsync();
        await MoveAsync(rig, 7);
        rig.Escape();
        await rig.Apps.SettleAsync();

        Assert.Equal([7.0], rig.Moved());
        Assert.Contains("edit.force-undo", Assert.Single(rig.Apps.Toasts).Actions!);
        Assert.True((await rig.Apps.Registry.RunAsync("edit.force-undo")).Ok);
        Assert.Empty(rig.Moved());
    }

    private static Task MoveAsync(DragRig rig, double x) => rig.Apps.Main.CallAsync("world.mutate_components", new JsonObject
    {
        ["entity"] = "hero",
        ["components"] = new JsonObject { ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(x, 0, 0) } },
    });

    [Fact]
    public async Task UndoingADragAsksFirstWhenAnotherClientMovedTheEntitySinceAndCanBeForced()
    {
        await using var rig = await DragRig.StartAsync("gizmo");
        UndoStack.RegisterCommands(rig.Apps.Registry, rig.Undo, static () => false);
        rig.Press();
        rig.Drag(40.0);
        await rig.Apps.SettleAsync();
        rig.Drag(40.0);
        rig.Release();
        await rig.Apps.UntilAsync(() => rig.Undo.CanUndo);
        await MoveAsync(rig, 7);

        Assert.False((await rig.Apps.Registry.RunAsync("edit.undo")).Ok);
        Assert.Contains("edit.force-undo", Assert.Single(rig.Apps.Toasts).Actions!);
        Assert.Equal([7.0], rig.Moved());

        Assert.True((await rig.Apps.Registry.RunAsync("edit.force-undo")).Ok);
        Assert.Empty(rig.Moved());
        Assert.False(rig.Undo.CanUndo);
        Assert.True((await rig.Apps.Registry.RunAsync("edit.redo")).Ok);
        Assert.Equal([7.0], rig.Moved());
    }

    [Fact]
    public async Task ADuplicateCopiesAndPastesAsItsOriginalDoes()
    {
        await using var rig = await DragRig.StartAsync("gizmo");
        async Task<string> RunAsync(string command)
        {
            Assert.True((await rig.Apps.Registry.RunAsync(command)).Ok);
            return Assert.Single(rig.Apps.Selection.Current.Ids);
        }

        Assert.Equal("hero-1", await RunAsync("entity.duplicate"));
        Assert.Equal("hero-1", await RunAsync("entity.copy"));
        Assert.Equal("hero-2", await RunAsync("entity.paste"));
        Assert.Equal(3, rig.EntityCount);
    }

    [Fact]
    public async Task TheGizmoFollowsThePointerOutOfThePicture()
    {
        await using var rig = await DragRig.StartAsync("gizmo");

        rig.Press();
        rig.Drag(400.0);
        await rig.Apps.SettleAsync();
        var inside = Assert.Single(rig.Moved());
        rig.Drag(400.0);
        await rig.Apps.SettleAsync();

        Assert.InRange(Assert.Single(rig.Moved()), inside * 1.5, inside * 2.5);
    }

    [Fact]
    public async Task ShiftDraggingTheGizmoMovesACopyInTheSameUndoGroup()
    {
        await using var rig = await DragRig.StartAsync("gizmo");

        rig.Press(InputModifier.Shift);
        rig.Drag(80.0);
        rig.Release();
        await rig.Apps.UntilAsync(() => rig.Undo.CanUndo);

        Assert.Equal(2, rig.EntityCount);
        Assert.Single(rig.Moved());
        Assert.NotEqual("hero", Assert.Single(rig.Apps.Selection.Current.Ids));
        Assert.Equal(1, rig.Undo.Depth);
        Assert.NotNull(await rig.Undo.UndoAsync());
        Assert.Equal(1, rig.EntityCount);
        Assert.Equal("hero", Assert.Single(rig.Apps.Selection.Current.Ids));
    }

    [Fact]
    public async Task ReleasingTheGizmoWhileItsCopyIsBeingMadeLetsGoOfIt()
    {
        await using var rig = await DragRig.StartAsync("gizmo");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Apps.Hold = ("world.duplicate", held.Task);

        rig.Press(InputModifier.Shift);
        await rig.Apps.UntilAsync(() => rig.Apps.Sent("world.duplicate").Count > 0);
        rig.Release();
        held.SetResult();
        await rig.Apps.UntilAsync(() => rig.Undo.CanUndo);
        await rig.Apps.SettleAsync();

        // Nothing is held any more: the gizmo follows the selection, and the next drag starts afresh.
        var copy = rig.Apps.Selection.Current;
        rig.Apps.Selection.Clear();
        await rig.Apps.SettleAsync();
        Assert.False(rig.GizmoShown);
        rig.Apps.Selection.Set(copy);
        await rig.Apps.SettleAsync();
        Assert.True(rig.GizmoShown);
        Assert.Empty(rig.Moved());
        Assert.Equal(2, rig.EntityCount);
        Assert.Equal(1, rig.Undo.Depth);
        rig.Press();
        rig.Drag(40.0);
        rig.Release();
        await rig.Apps.UntilAsync(() => rig.Undo.Depth == 2);
        Assert.Single(rig.Moved());
    }

    [Fact]
    public async Task EscapeWhileTheCopyIsBeingMadeLeavesNoCopy()
    {
        await using var rig = await DragRig.StartAsync("gizmo");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Apps.Hold = ("world.duplicate", held.Task);

        rig.Press(InputModifier.Shift);
        await rig.Apps.UntilAsync(() => rig.Apps.Sent("world.duplicate").Count > 0);
        rig.Escape();
        held.SetResult();
        await rig.Apps.SettleAsync();
        rig.Drag(40.0);
        rig.Release();
        await rig.Apps.SettleAsync();

        Assert.Equal(1, rig.EntityCount);
        Assert.Empty(rig.Moved());
        Assert.Equal("hero", Assert.Single(rig.Apps.Selection.Current.Ids));
        Assert.False(rig.Undo.CanUndo);
        rig.Apps.Selection.Clear();
        await rig.Apps.SettleAsync();
        Assert.False(rig.GizmoShown);
    }

    [Fact]
    public async Task ANewGizmoDragGoesOnWhileTheCancelledOneIsBeingPutBack()
    {
        await using var rig = await DragRig.StartAsync("gizmo");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Apps.Hold = (rig.LiveMethod, held.Task);

        rig.Press();
        rig.Drag(40.0);
        rig.Escape();
        rig.Release();
        rig.Press();
        held.SetResult();
        await rig.Apps.SettleAsync();
        Assert.Empty(rig.Moved());
        rig.Drag(80.0);
        await rig.Apps.SettleAsync();
        Assert.True(Assert.Single(rig.Moved()) > 0.0, "The new drag does not follow the pointer.");
        rig.Release();
        await rig.Apps.UntilAsync(() => rig.Undo.CanUndo);

        Assert.Equal(1, rig.Undo.Depth);
        Assert.NotNull(await rig.Undo.UndoAsync());
        Assert.Empty(rig.Moved());
    }

    [Fact]
    public async Task ACopyTheAppRefusesToMakeCancelsTheDrag()
    {
        await using var rig = await DragRig.StartAsync("gizmo");
        rig.Apps.Refused = "world.duplicate";

        rig.Press(InputModifier.Shift);
        rig.Drag(40.0);
        await rig.Apps.SettleAsync();
        rig.Drag(40.0);
        rig.Release();
        await rig.Apps.SettleAsync();

        Assert.Equal("Refused by the App.", Assert.Single(rig.Apps.Toasts).Detail);
        Assert.Empty(rig.Moved());
        Assert.False(rig.Undo.CanUndo);
    }
}
