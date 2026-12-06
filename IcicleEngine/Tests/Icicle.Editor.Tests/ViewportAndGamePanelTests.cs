using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dnd;
using Icicle.Editor.Fields;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Editor.Selection;
using Icicle.Editor.Settings;
using Icicle.Editor.Viewport;
using Icicle.UI;
using Xunit;

namespace Icicle.Editor.Tests;

public sealed class ViewportAndGamePanelTests
{
    private static double[] MakeViewMatrixAtZ(double z) =>
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, -z, 1,
    ];

    private static double[] MakeReversedDepthPerspective(double fovY, double aspect, double near, double far)
    {
        var f = 1.0 / Math.Tan(fovY * 0.5);
        var p10 = near / (far - near);
        var p14 = (far * near) / (far - near);
        return
        [
            f / aspect, 0, 0, 0,
            0, f, 0, 0,
            0, 0, p10, -1,
            0, 0, p14, 0,
        ];
    }

    [Fact]
    public void CameraMathHandlesFromViewOrbitPanDollyFlyFrameAndPresets()
    {
        var fov = Math.PI / 3.0;
        var cam = CameraMath.FromView(MakeViewMatrixAtZ(10.0), MakeReversedDepthPerspective(fov, 16.0 / 9.0, 0.1, 1000.0));
        Assert.Equal(CameraProjection.Perspective, cam.Projection);
        Assert.InRange(cam.Position.Z, 9.99, 10.01);
        Assert.InRange(cam.FovY, fov - 1e-6, fov + 1e-6);
        Assert.InRange(cam.Near, 0.099, 0.101);
        Assert.InRange(cam.Far, 999.9, 1000.1);

        var orbited = CameraMath.Orbit(cam, Math.PI * 0.5, 0.0, Vec3D.Zero);
        Assert.InRange(orbited.Position.Length, 9.99, 10.01);

        var panned = CameraMath.Pan(cam, 2.0, -1.0);
        Assert.InRange(panned.Position.X, 1.99, 2.01);
        Assert.InRange(panned.Position.Y, -1.01, -0.99);

        var dollied = CameraMath.Dolly(cam, 3.0);
        Assert.InRange(dollied.Distance, 6.99, 7.01);

        var flew = CameraMath.Fly(cam, 1.0, 2.0, 3.0);
        Assert.InRange(flew.Position.X, 0.99, 1.01);
        Assert.InRange(flew.Position.Y, 1.99, 2.01);
        Assert.InRange(flew.Position.Z, 6.99, 7.01);

        var top = CameraMath.Preset(cam, PresetView.Top);
        Assert.Equal(CameraProjection.Orthographic, top.Projection);
        Assert.Equal(PresetView.Top, CameraMath.PresetOf(top));

        var framed = CameraMath.Frame(cam, new WorldBox(new Vec3D(-1, -1, -1), new Vec3D(1, 1, 1)));
        Assert.True(framed.Distance > 1.0);
        Assert.InRange(CameraMath.PivotOf(framed).Length, 0.0, 1e-6);
    }

    [Fact]
    public void TransformGizmoPlacesHitsDragsWithSnapAndEmitsDebugDrawShapes()
    {
        var cam = new EditorCamera(new Vec3D(0, 0, 10), 0, 0, 10, CameraProjection.Perspective, Math.PI / 3.0, 0.1, 500, 4.0);
        var lens = new GizmoLens(cam, 800, 600);
        var target = new GizmoTarget(TransformGizmo.IdentityAffine, new GizmoPose(Vec3D.Zero, QuatD.Identity, new Vec3D(1, 1, 1)));

        var placement = TransformGizmo.Place(GizmoTool.Move, GizmoSpace.World, GizmoPivot.Center, [target])!;
        Assert.Equal(Vec3D.Zero, placement.Origin);
        Assert.Equal(Vec3D.UnitX, placement.AxisX);

        // Project a point along +X axis shaft and confirm Hit returns X
        var originPt = TransformGizmo.Project(lens, Vec3D.Zero)!.Value;
        var hit = TransformGizmo.Hit(placement, lens, originPt.X + 48.0, originPt.Y, 1.0);
        Assert.Equal(GizmoHandle.X, hit);

        var drag = TransformGizmo.StartDrag(placement, GizmoHandle.X, lens, originPt.X + 48.0, originPt.Y, 1.0)!;
        var change = Assert.IsType<MoveGizmoChange>(TransformGizmo.DragChange(drag, lens, originPt.X + 160.0, originPt.Y, moveSnap: 1.0, scale: 1.0));
        Assert.Equal(0.0, change.Delta.Y, 6);
        Assert.Equal(Math.Round(change.Delta.X), change.Delta.X, 6);
        Assert.True(change.Delta.X > 0.0);

        var applied = TransformGizmo.ApplyChange(change, target);
        Assert.Equal(change.Delta.X, applied.Translation.X, 6);

        var palette = new GizmoPalette(new UiColor(1, 0, 0, 1), new UiColor(0, 1, 0, 1), new UiColor(0, 0, 1, 1), new UiColor(1, 1, 0, 1), UiColor.White);
        Assert.NotEmpty(TransformGizmo.ShapesJson(placement, lens, 1.0, palette, GizmoHandle.X, drag));

        var rotPlacement = TransformGizmo.Place(GizmoTool.Rotate, GizmoSpace.Local, GizmoPivot.Active, [target])!;
        Assert.NotEmpty(TransformGizmo.ShapesJson(rotPlacement, lens, 1.0, palette));

        var scalePlacement = TransformGizmo.Place(GizmoTool.Scale, GizmoSpace.World, GizmoPivot.Center, [target])!;
        Assert.NotEmpty(TransformGizmo.ShapesJson(scalePlacement, lens, 1.0, palette));
    }

    [Fact]
    public void VolumeGizmoEmitsSixHandlesBlendShellAndSkipsUnbound()
    {
        var box = new VolumeGizmoInfo(1, "box", new Vec3D(2, 3, 4), 1, 1, 0.5, true, false, TransformGizmo.IdentityAffine, ["icicle.TriggerVolume"]);
        var sphere = new VolumeGizmoInfo(2, "sphere", Vec3D.Zero, 2.5, 1, 0.0, true, false, TransformGizmo.IdentityAffine, ["icicle.PostProcess"]);
        var capsule = new VolumeGizmoInfo(3, "capsule", Vec3D.Zero, 1.0, 2.0, 0.0, false, false, TransformGizmo.IdentityAffine, ["icicle.AudioVolume"]);
        var unbound = new VolumeGizmoInfo(4, "box", new Vec3D(1, 1, 1), 1, 1, 0.0, true, true, TransformGizmo.IdentityAffine, ["icicle.SkyEnvironment"]);

        var handles = VolumeGizmo.Handles(box);
        Assert.Equal(6, handles.Count);
        Assert.Contains(handles, h => h.Axis == 0 && h.Sign == 1 && h.Position == new Vec3D(2, 0, 0));
        Assert.Contains(handles, h => h.Axis == 1 && h.Sign == -1 && h.Position == new Vec3D(0, -3, 0));
        Assert.Empty(VolumeGizmo.Handles(unbound));

        // Selected box emits: 6 inner edges + 6 blend edges + 6 handle diamonds = 18 shapes
        var selectedBoxShapes = VolumeGizmo.ShapesJson([box, unbound], new HashSet<ulong> { 1 });
        Assert.Equal(18, selectedBoxShapes.Count);

        var allShapes = VolumeGizmo.ShapesJson([sphere, capsule], new HashSet<ulong>());
        Assert.Equal(3 + 8, allShapes.Count);
    }

    [Fact]
    public async Task ViewportPanelSupportsSplitCellsViewModesUpscalingDropPointAndMemoBoundaries()
    {
        var viewMat = MakeViewMatrixAtZ(10.0);
        var projMat = MakeReversedDepthPerspective(Math.PI / 3.0, 16.0 / 9.0, 0.1, 500.0);
        var refuseUpscaler = false;

        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, _) =>
        {
            if (method == "render.view_info")
            {
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["views"] = new JsonArray(new JsonObject
                    {
                        ["window"] = "main",
                        ["view"] = new JsonArray(viewMat.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                        ["projection"] = new JsonArray(projMat.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                    }),
                });
            }
            if (method == "render.bounds")
            {
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["min"] = new JsonArray(-2, 0, -2),
                    ["max"] = new JsonArray(2, 4, 2),
                });
            }
            if (method == "render.pick")
                return Task.FromResult<JsonNode?>(new JsonObject { ["stale"] = false });
            if (method == "render.set_upscaling" && refuseUpscaler)
                return Task.FromException<JsonNode?>(new InvalidOperationException("dlss unavailable"));
            return Task.FromResult<JsonNode?>(new JsonObject());
        };

        var sel = new SelectionModel();
        var play = PlayState.Stopped;
        var feed = new CorePanelTestHarness.StubFeed();
        var prefs = new CorePanelTestHarness.MemoryPreferences();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        UiSurface? surface = null;

        var panel = new ViewportPanel(new ViewportPanelOptions(
            Main: main,
            Game: game,
            Selection: sel,
            Surface: () => surface,
            Rebuild: () => { },
            RequestFrame: () => { },
            Play: () => play,
            Feed: feed,
            Preferences: prefs));

        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Viewport);
        surface = surf;
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Read initial camera in Frame
        panel.Frame(0.016, 100.0);
        await Task.Delay(20);
        Assert.NotNull(panel.State().Viewports[0].Camera);
        Assert.Equal(["main", "viewport-2", "viewport-3", "viewport-4"], ViewportPanel.Windows.ToArray());

        // Tools, space, pivot, snap
        Assert.True((await registry.RunAsync("tool.move", null, CommandSource.Protocol)).Ok);
        Assert.Equal("move", panel.ActiveTool);
        Assert.True((await registry.RunAsync("viewport.toggle-space", new JsonObject { ["space"] = "local" }, CommandSource.Protocol)).Ok);
        Assert.Equal("local", panel.State().Space);
        Assert.True((await registry.RunAsync("viewport.toggle-pivot", new JsonObject { ["active"] = true }, CommandSource.Protocol)).Ok);
        Assert.Equal("active", panel.State().Pivot);
        Assert.True((await registry.RunAsync("viewport.snap-step", new JsonObject { ["step"] = 0.5 }, CommandSource.Protocol)).Ok);
        Assert.Equal(0.5, panel.State().Snap.Move.Step);
        Assert.False((await registry.RunAsync("viewport.snap-step", new JsonObject { ["step"] = 0 }, CommandSource.Protocol)).Ok);

        // 18 ViewModes
        Assert.Equal(18, SettingsModal.ViewModes.Length);
        foreach (var (mode, _) in SettingsModal.ViewModes)
        {
            var r = await registry.RunAsync("viewport.view-mode", new JsonObject { ["mode"] = mode }, CommandSource.Protocol);
            Assert.True(r.Ok, $"Failed for view mode {mode}: {r.Message}");
            Assert.Equal(mode, panel.State().Viewports[0].Mode);
        }

        // Split cells 1 -> 4 -> focus cell 2 -> back to 2 (and reject invalid 3)
        Assert.True((await registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 4 }, CommandSource.Protocol)).Ok);
        Assert.Equal(4, panel.CellCount);
        Assert.True((await registry.RunAsync("viewport.focus-cell", new JsonObject { ["cell"] = 2 }, CommandSource.Protocol)).Ok);
        Assert.Equal(2, panel.FocusedCell);
        Assert.False((await registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 3 }, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 2 }, CommandSource.Protocol)).Ok);
        Assert.Equal(0, panel.FocusedCell);

        // Camera views, projection, set-camera, frame-all, speed
        Assert.True((await registry.RunAsync("viewport.view-top", null, CommandSource.Protocol)).Ok);
        Assert.Equal("top", panel.State().Viewports[0].Camera!.View);
        Assert.True((await registry.RunAsync("viewport.view", new JsonObject { ["view"] = "perspective" }, CommandSource.Protocol)).Ok);
        Assert.Equal("perspective", panel.State().Viewports[0].Camera!.Projection.Kind);
        Assert.True((await registry.RunAsync("viewport.set-camera", new JsonObject
        {
            ["translation"] = new JsonArray(0, 5, 10),
        }, CommandSource.Protocol)).Ok);
        Assert.Equal(5.0, panel.State().Viewports[0].Camera!.Translation[1], 4);
        Assert.True((await registry.RunAsync("viewport.frame-all", null, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("viewport.camera-speed", new JsonObject { ["speed"] = 12.0 }, CommandSource.Protocol)).Ok);
        Assert.Equal(12.0, panel.State().Viewports[0].Camera!.Speed);

        // Upscaling success & error recording
        Assert.True((await registry.RunAsync("viewport.upscaling", new JsonObject
        {
            ["backend"] = "tsr",
            ["quality"] = "balanced",
        }, CommandSource.Protocol)).Ok);
        Assert.Null(panel.UpscalingError);
        Assert.Equal("tsr", panel.RequestedUpscaling!["backend"]!.GetValue<string>());

        refuseUpscaler = true;
        var refused = await registry.RunAsync("viewport.upscaling", new JsonObject { ["backend"] = "dlss" }, CommandSource.Protocol);
        Assert.False(refused.Ok);
        Assert.Contains("dlss unavailable", panel.UpscalingError);

        // DropPoint falls back to GroundPoint when pick returns no hit
        var pt = await panel.DropPointAsync(0, 240, 300);
        Assert.True(double.IsFinite(pt.X) && double.IsFinite(pt.Y) && double.IsFinite(pt.Z));
        var addPt = await panel.AddPointAsync();
        Assert.True(double.IsFinite(addPt.Anchor.X));

        // SettingsSnapshot & Play transition
        Assert.Equal(2, panel.SettingsSnapshot().Viewports.Count);
        play = PlayState.Running;
        panel.Frame(0.016, 400.0);
        Assert.Equal("play", panel.State().Viewports[0].App);
        CorePanelTestHarness.BuildTwoFrames(tree);

        play = PlayState.Stopped;
        panel.Frame(0.016, 500.0);
        Assert.Equal("main", panel.State().Viewports[0].App);
        CorePanelTestHarness.BuildTwoFrames(tree);
    }

    [Fact]
    public void ViewportTopLeftChromeCollapsesUpwardWhenPointerIsOutsideAndRevealsOnHover()
    {
        var (panel, _, tree, surface) = CreateViewportHarness();
        CorePanelTestHarness.BuildTwoFrames(tree);

        var cell = tree.FindKey("viewport-cell-0")!;
        var zone = tree.FindKey("top-left")!;
        var bar = tree.FindKey("top-left-bar")!;
        Assert.NotNull(tree.FindKey("top-left-peek"));
        Assert.Equal(UiPointerEvents.None, tree.FindKey("top-left-peek")!.Node.PointerEvents);
        Assert.True(bar.Node.LayoutTransition);
        Assert.Equal(UiPointerEvents.None, bar.Node.PointerEvents);
        Assert.Equal(cell.Y, zone.Y, 3);
        Assert.InRange(zone.Height, 8.0, 16.0);
        Assert.Equal(bar.Width, zone.Width, 3);
        Assert.True(bar.Y + bar.Height <= cell.Y - 8.0, $"Expected collapsed bar above viewport top edge with shadow clearance, got bottom={bar.Y + bar.Height}, cellTop={cell.Y}.");

        // Moving into top-left hot zone expands the bar down to ChromeInset and bumps memo Version.
        var versionBefore = panel.Version;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone.X + 12.0, cell.Y + 4.0, 0, 0));
        Assert.True(panel.Version > versionBefore);
        CorePanelTestHarness.BuildTwoFrames(tree);

        bar = tree.FindKey("top-left-bar")!;
        Assert.Null(tree.FindKey("top-left-peek"));
        Assert.NotEqual(UiPointerEvents.None, bar.Node.PointerEvents);
        Assert.Equal(cell.Y + FrameStatsOverlay.ChromeInset, bar.Y, 3);

        // Moving across the horizontal gap between tools and snapping keeps the bar revealed.
        var tools = tree.FindKey("tools")!;
        var snapping = tree.FindKey("snapping")!;
        var gapX = (tools.X + tools.Width + snapping.X) * 0.5;
        var midY = bar.Y + bar.Height * 0.5;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, gapX, midY, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(cell.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        // Clicking tool-move with the mouse switches tools without pinning the bar open once the pointer leaves.
        var moveBtn = tree.FindKey("tool-move")!;
        var moveX = moveBtn.X + moveBtn.Width * 0.5;
        var moveY = moveBtn.Y + moveBtn.Height * 0.5;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, moveX, moveY, 0, 1));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 0, moveX, moveY, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal("move", panel.ActiveTool);

        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, cell.X + 300.0, cell.Y + 300.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        bar = tree.FindKey("top-left-bar")!;
        Assert.True(bar.Y + bar.Height <= cell.Y - 8.0);
        Assert.NotNull(tree.FindKey("top-left-peek"));

        // PointerCancel (cursor leaves window) also collapses the bar upward.
        zone = tree.FindKey("top-left")!;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone.X + 12.0, cell.Y + 4.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(cell.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Cancel, 0, 0.0, 0.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        bar = tree.FindKey("top-left-bar")!;
        Assert.True(bar.Y + bar.Height <= cell.Y - 8.0);

        // A captured viewport drag passing across the top-left edge keeps the bar collapsed.
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, cell.X + 300.0, cell.Y + 300.0, 0, 1));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone.X + 12.0, cell.Y + 4.0, 0, 1));
        CorePanelTestHarness.BuildTwoFrames(tree);
        bar = tree.FindKey("top-left-bar")!;
        Assert.True(bar.Y + bar.Height <= cell.Y - 8.0);
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 0, cell.X + 300.0, cell.Y + 300.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
    }

    [Fact]
    public async Task ViewportTopLeftChromeRevealsOnKeyboardFocusAndResetsOnCellSwitchNarrowFoldAndOpen()
    {
        var (panel, registry, tree, surface) = CreateViewportHarness(width: 960, height: 600);
        CorePanelTestHarness.BuildTwoFrames(tree);

        var cell0 = tree.FindKey("viewport-cell-0")!;
        var moveBtn = tree.FindKey("tool-move")!;

        // Keyboard focus reveals the bar; blurring retracts it.
        surface.Focus(moveBtn.Id, UiInputModality.Keyboard);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(cell0.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        surface.Focus(null, UiInputModality.Keyboard);
        CorePanelTestHarness.BuildTwoFrames(tree);
        var collapsed = tree.FindKey("top-left-bar")!;
        Assert.True(collapsed.Y + collapsed.Height <= cell0.Y - 8.0);

        // Narrow fold removes snapping; stale keyboard focus on space must not keep the bar stuck open.
        var spaceBtn = tree.FindKey("space")!;
        surface.Focus(spaceBtn.Id, UiInputModality.Keyboard);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(cell0.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        Assert.True((await registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 2 }, CommandSource.Protocol)).Ok);
        CorePanelTestHarness.BuildTwoFrames(tree);
        panel.Frame(0.016, 100.0);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Null(tree.FindKey("snapping"));
        collapsed = tree.FindKey("top-left-bar")!;
        Assert.True(collapsed.Y + collapsed.Height <= tree.FindKey("viewport-cell-0")!.Y - 8.0);

        // Hovering cell 0 then switching focus to cell 1 leaves cell 1 collapsed.
        var zone0 = tree.FindKey("top-left")!;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone0.X + 8.0, zone0.Y + 4.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(tree.FindKey("viewport-cell-0")!.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        Assert.True((await registry.RunAsync("viewport.focus-cell", new JsonObject { ["cell"] = 1 }, CommandSource.Protocol)).Ok);
        CorePanelTestHarness.BuildTwoFrames(tree);
        var cell1 = tree.FindKey("viewport-cell-1")!;
        collapsed = tree.FindKey("top-left-bar")!;
        Assert.True(collapsed.Y + collapsed.Height <= cell1.Y - 8.0);

        // Hovering cell 1 then clicking cell 0 resets reveal state on the newly focused cell.
        var zone1 = tree.FindKey("top-left")!;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone1.X + 8.0, zone1.Y + 4.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(cell1.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        var pic0 = tree.FindKey("viewport-picture-0")!;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, pic0.X + 50.0, pic0.Y + 200.0, 0, 1));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 0, pic0.X + 50.0, pic0.Y + 200.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(0, panel.FocusedCell);
        collapsed = tree.FindKey("top-left-bar")!;
        Assert.True(collapsed.Y + collapsed.Height <= tree.FindKey("viewport-cell-0")!.Y - 8.0);

        // Opened() clears hover reveal state.
        zone0 = tree.FindKey("top-left")!;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone0.X + 8.0, zone0.Y + 4.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(tree.FindKey("viewport-cell-0")!.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        panel.Opened();
        CorePanelTestHarness.BuildTwoFrames(tree);
        collapsed = tree.FindKey("top-left-bar")!;
        Assert.True(collapsed.Y + collapsed.Height <= tree.FindKey("viewport-cell-0")!.Y - 8.0);
    }

    private static (ViewportPanel Panel, EditorCommandRegistry Registry, UiTree Tree, UiSurface Surface) CreateViewportHarness(
        double width = 960,
        double height = 600)
    {
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) => Task.FromResult<JsonNode?>(method == "render.pick"
                ? new JsonObject { ["stale"] = false }
                : new JsonObject()),
        };
        var sel = new SelectionModel();
        var feed = new CorePanelTestHarness.StubFeed();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        UiTree? tree = null;
        UiSurface? surface = null;
        var panel = new ViewportPanel(new ViewportPanelOptions(
            Main: main,
            Game: game,
            Selection: sel,
            Surface: () => surface,
            Rebuild: () => tree?.Invalidate(),
            RequestFrame: () => { },
            Play: () => PlayState.Stopped,
            Feed: feed));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);
        (tree, surface) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Viewport, width, height);
        return (panel, registry, tree, surface);
    }

    [Fact]
    public async Task GameViewPanelFitCommandsInputFocusAndMemoBoundariesWork()
    {
        var free = GameViewPanel.Fit("free", 1.0, 800, 600, 2.0);
        Assert.Equal(1600, free.WindowWidth);
        Assert.Equal(1200, free.WindowHeight);
        Assert.Equal(800.0, free.PictureWidth);

        var aspect = GameViewPanel.Fit("16:9", 1.0, 800, 800, 1.0);
        Assert.Equal(800, aspect.WindowWidth);
        Assert.Equal(450, aspect.WindowHeight);

        var fixedRes = GameViewPanel.Fit("1920x1080", 0.5, 400, 300, 1.0);
        Assert.Equal(1920, fixedRes.WindowWidth);
        Assert.Equal(1080, fixedRes.WindowHeight);
        Assert.Equal(960.0, fixedRes.PictureWidth);
        Assert.Equal(540.0, fixedRes.PictureHeight);

        var focusHeld = true;
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) => Task.FromResult<JsonNode?>(method == "host.window"
                ? new JsonObject { ["inputFocus"] = focusHeld ? new JsonObject { ["appId"] = "play" } : null }
                : new JsonObject()),
        };

        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        var play = PlayState.Stopped;
        UiSurface? surface = null;
        var panel = new GameViewPanel(new GameViewOptions(() => play, main, game, () => surface, () => { }));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Game);
        surface = surf;
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Stopped -> Running
        play = PlayState.Running;
        panel.Frame(0.016, 100.0);
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Commands
        Assert.True((await registry.RunAsync("game.size", new JsonObject { ["size"] = "16:9" }, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("game.scale", new JsonObject { ["scale"] = 2.0 }, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("game.toggle-stats", new JsonObject { ["visible"] = true }, CommandSource.Protocol)).Ok);
        Assert.False((await registry.RunAsync("game.scale", new JsonObject { ["scale"] = 3.0 }, CommandSource.Protocol)).Ok);

        var st = panel.State();
        Assert.Equal("16:9", st.Size);
        Assert.Equal(2.0, st.Scale);
        Assert.True(st.ShowStats);

        // Pressing game-picture requests host.set_input_focus and shows release hint
        var pic = tree.FindKey("game-picture");
        Assert.NotNull(pic);
        pic!.Node.OnPointerDown!(new UiPointerEvent(pic.Id, pic.Id, pic.Id, 10, 10, 0, InputModifier.None, 1, () => { }, _ => { }));
        await Task.Delay(20);
        Assert.True(panel.InputToGame);
        var ctx = new BuildContext(CorePanelTestHarness.DefaultTokens(), MessageCatalog.EnUs, id => new UiTooltip(id));
        Assert.Single(panel.Actions(ctx)!);

        // Host focus polling clears InputToGame when host takes input back
        focusHeld = false;
        panel.Frame(0.016, 500.0);
        await Task.Delay(20);
        Assert.False(panel.InputToGame);

        CorePanelTestHarness.BuildTwoFrames(tree);
    }

    [Fact]
    public void RegisteredCommandIdsMatchEnUsDescriptionsVerbatim()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc();
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        var cat = new AssetCatalogue(main);
        var menus = new CorePanelTestHarness.StubMenuController();
        var feed = new CorePanelTestHarness.StubFeed();
        var fields = new EditorFields(new FieldsOptions(() => { }, () => null));

        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);

        var assets = new AssetsPanel(new AssetsPanelOptions(main, cat, () => MessageCatalog.EnUs, () => null, menus, () => { }, () => { }));
        var hierarchy = new HierarchyPanel(new HierarchyPanelOptions(sel, main, game, () => main, () => null, menus, () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))), () => { }, () => { }));
        var inspector = new InspectorPanel(new InspectorPanelOptions(main, cat, () => main, () => sel.Current, () => null, fields, menus, () => null, () => { }, () => 0.0));
        var viewport = new ViewportPanel(new ViewportPanelOptions(main, game, sel, () => null, () => { }, () => { }, () => PlayState.Stopped, feed));
        var gameView = new GameViewPanel(new GameViewOptions(() => PlayState.Stopped, main, game, () => null, () => { }));

        DndCommands.Register(registry, new DndCommandOptions(main, cat, () => main.IndexAsync()));
        assets.Register(registry);
        hierarchy.Register(registry);
        inspector.Register(registry);
        viewport.Register(registry);
        gameView.Register(registry);

        string[] ownedPrefixes = ["assets.", "entity.", "hierarchy.", "inspector.", "tool.", "viewport.", "game."];
        var enJson = FindEnUsJson();
        var descriptions = JsonNode.Parse(File.ReadAllText(enJson))!.AsObject()["descriptions"]!.AsObject();
        var expected = descriptions
            .Select(kv => kv.Key)
            .Where(id => ownedPrefixes.Any(p => id.StartsWith(p, StringComparison.Ordinal)))
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToArray();

        var actual = registry.List()
            .Select(c => c.Id)
            .Where(id => ownedPrefixes.Any(p => id.StartsWith(p, StringComparison.Ordinal)))
            .OrderBy(static s => s, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected, actual);
        // 23 assets + 17 hierarchy/entity + 10 inspector + 30 tool/viewport + 3 game + 3 dnd = 86
        Assert.Equal(86, actual.Length);
    }

    private static string FindEnUsJson()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Src", "Icicle.Editor", "I18n", "en-US.json");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate Src/Icicle.Editor/I18n/en-US.json");
    }
}
