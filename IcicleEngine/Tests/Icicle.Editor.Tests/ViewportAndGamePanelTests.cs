using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Decals;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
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
    private static PanelFrame Shown(double dt, double now) => new(dt, now, Visible: true);

    private static double[] MakeWorldTransform(Vector3 translation, double yaw = 0.0, double pitch = 0.0, Vector3? scale = null)
    {
        var hy = yaw * 0.5;
        var hp = pitch * 0.5;
        var rot = new Quaternion(
            (float)(Math.Cos(hy) * Math.Sin(hp)),
            (float)(Math.Sin(hy) * Math.Cos(hp)),
            (float)(-Math.Sin(hy) * Math.Sin(hp)),
            (float)(Math.Cos(hy) * Math.Cos(hp)));
        var mat = TransformMath.GlobalMatrix(new Transform(translation, rot, scale ?? Vector3.One));
        return mat.Select(static v => (double)v).ToArray();
    }

    private static double[] MakeReversedDepthOrtho(double height, double aspect, double near, double far)
    {
        var halfH = height * 0.5;
        var halfW = halfH * aspect;
        return
        [
            1.0 / halfW, 0, 0, 0,
            0, 1.0 / halfH, 0, 0,
            0, 0, 1.0 / (far - near), 0,
            0, 0, far / (far - near), 1,
        ];
    }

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

        // The largest ground there is, with a camera made for a game, and looked at from ever farther away.
        var wide = CameraMath.Frame(cam, new WorldBox(new Vec3D(-1024, 0, -1024), new Vec3D(1024, 100, 1024)));
        foreach (var far in new[] { wide, CameraMath.Dolly(wide, -20_000.0), CameraMath.Preset(wide, PresetView.Top) })
            Assert.True(CameraMath.ProjectionStateOf(far).Far > (far.Position - Vec3D.Zero).Length + 1500.0, $"{CameraMath.ProjectionStateOf(far)} at {far.Position}");
        Assert.Equal(cam.Far, CameraMath.ProjectionStateOf(cam).Far);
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
        var worldMat = MakeWorldTransform(new Vector3(0, 0, 10));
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
                        ["path"] = "icicle.forwardPlus",
                        ["transform"] = new JsonArray(worldMat.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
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
        var feed = new CorePanelTestHarness.StubFeed();
        var prefs = new CorePanelTestHarness.MemoryPreferences();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        var play = new CorePanelTestHarness.PlayDriver(main, game);
        UiSurface? surface = null;

        var panel = new ViewportPanel(new ViewportPanelOptions(
            Play: play.Session,
            Selection: sel,
            Surface: () => surface,
            Rebuild: () => { },
            RequestFrame: () => { },
            Feed: feed,
            Preferences: prefs));

        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Viewport);
        surface = surf;
        CorePanelTestHarness.BuildTwoFrames(tree);

        var fresh = panel.State();
        Assert.Equal(("move", 0.5, 15.0, false), (fresh.Tool, fresh.Snap.Move.Step, fresh.Snap.Rotate.Step, fresh.Snap.Move.Enabled));

        // Read initial camera in Frame
        panel.Frame(Shown(0.016, 100.0));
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
        await play.ToggleAsync(400.0);
        panel.Frame(Shown(0.016, 400.0));
        Assert.Equal("play", panel.State().Viewports[0].App);
        CorePanelTestHarness.BuildTwoFrames(tree);

        await play.ToggleAsync(500.0);
        panel.Frame(Shown(0.016, 500.0));
        Assert.Equal("main", panel.State().Viewports[0].App);
        CorePanelTestHarness.BuildTwoFrames(tree);
    }

    private const double LowElevationShadowSpreadPx = 11.0;

    private static void AssertTopLeftCollapsed(UiTree tree, int cellIndex)
    {
        var cell = tree.FindKey($"viewport-cell-{cellIndex}")!;
        var bar = tree.FindKey("top-left-bar")!;
        Assert.True(
            bar.Y + bar.Height <= cell.Y - LowElevationShadowSpreadPx,
            $"Expected collapsed bar above viewport top edge with {LowElevationShadowSpreadPx}px shadow clearance, got bottom={bar.Y + bar.Height}, cellTop={cell.Y}.");
        Assert.Equal(UiPointerEvents.None, bar.Node.PointerEvents);
        var peek = tree.FindKey("top-left-peek");
        Assert.NotNull(peek);
        Assert.Equal(UiPointerEvents.None, peek!.Node.PointerEvents);
        Assert.True(peek.TreeOrder < bar.TreeOrder, "Expected top-left-peek to paint behind the sliding top-left-bar.");
    }

    [Fact]
    public void ViewportTopLeftChromeCollapsesUpwardWhenPointerIsOutsideAndRevealsOnHover()
    {
        var (panel, _, tree, surface) = CreateViewportHarness();
        CorePanelTestHarness.BuildTwoFrames(tree);

        var cell = tree.FindKey("viewport-cell-0")!;
        var zone = tree.FindKey("top-left")!;
        var bar = tree.FindKey("top-left-bar")!;
        Assert.True(bar.Node.LayoutTransition);
        Assert.Equal(cell.X + FrameStatsOverlay.ChromeInset, zone.X, 3);
        Assert.Equal(cell.Y, zone.Y, 3);
        Assert.InRange(zone.Height, 8.0, 16.0);
        Assert.Equal(bar.Width, zone.Width, 3);
        AssertTopLeftCollapsed(tree, 0);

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

        // Clicking tool-rotate with the mouse switches tools without pinning the bar open once the pointer leaves.
        var button = tree.FindKey("tool-rotate")!;
        var buttonX = button.X + button.Width * 0.5;
        var buttonY = button.Y + button.Height * 0.5;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, buttonX, buttonY, 0, 1));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 0, buttonX, buttonY, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal("rotate", panel.ActiveTool);

        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, cell.X + 300.0, cell.Y + 300.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        AssertTopLeftCollapsed(tree, 0);

        // PointerCancel (cursor leaves window) also collapses the bar upward.
        zone = tree.FindKey("top-left")!;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone.X + 12.0, cell.Y + 4.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(cell.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Cancel, 0, 0.0, 0.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        AssertTopLeftCollapsed(tree, 0);

        // A captured viewport drag passing across the top-left edge keeps the bar collapsed.
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, cell.X + 300.0, cell.Y + 300.0, 0, 1));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone.X + 12.0, cell.Y + 4.0, 0, 1));
        CorePanelTestHarness.BuildTwoFrames(tree);
        AssertTopLeftCollapsed(tree, 0);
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

        // Keyboard focus reveals the bar; clicking the same button with the mouse and leaving collapses it.
        surface.Focus(moveBtn.Id, UiInputModality.Keyboard);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(cell0.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        var moveExpanded = tree.FindKey("tool-move")!;
        var mx = moveExpanded.X + moveExpanded.Width * 0.5;
        var my = moveExpanded.Y + moveExpanded.Height * 0.5;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, mx, my, 0, 1));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 0, mx, my, 0, 0));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, cell0.X + 300.0, cell0.Y + 300.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        AssertTopLeftCollapsed(tree, 0);

        // Same-node modality transitions (Pointer -> Keyboard and Keyboard -> Pointer) reconcile in Frame().
        surface.Focus(moveBtn.Id, UiInputModality.Keyboard);
        panel.Frame(Shown(0.016, 50.0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(cell0.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        surface.Focus(moveBtn.Id, UiInputModality.Pointer);
        panel.Frame(Shown(0.016, 66.0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        AssertTopLeftCollapsed(tree, 0);

        // Blurring keyboard focus retracts immediately.
        surface.Focus(moveBtn.Id, UiInputModality.Keyboard);
        panel.Frame(Shown(0.016, 82.0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        surface.Focus(null, UiInputModality.Keyboard);
        CorePanelTestHarness.BuildTwoFrames(tree);
        AssertTopLeftCollapsed(tree, 0);

        // Wide -> narrow fold removes snapping; stale keyboard focus on space collapses immediately.
        var spaceBtn = tree.FindKey("space")!;
        surface.Focus(spaceBtn.Id, UiInputModality.Keyboard);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(cell0.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        Assert.True((await registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 2 }, CommandSource.Protocol)).Ok);
        CorePanelTestHarness.BuildTwoFrames(tree);
        panel.Frame(Shown(0.016, 100.0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Null(tree.FindKey("snapping"));
        AssertTopLeftCollapsed(tree, 0);

        // Narrow -> wide fold removes "more"; stale keyboard focus on more collapses immediately.
        var moreBtn = tree.FindKey("more")!;
        surface.Focus(moreBtn.Id, UiInputModality.Keyboard);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(tree.FindKey("viewport-cell-0")!.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        Assert.True((await registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 1 }, CommandSource.Protocol)).Ok);
        CorePanelTestHarness.BuildTwoFrames(tree);
        panel.Frame(Shown(0.016, 116.0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Null(tree.FindKey("more"));
        AssertTopLeftCollapsed(tree, 0);

        // Hovering cell 0 then switching focus to cell 1 leaves cell 1 collapsed.
        Assert.True((await registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 2 }, CommandSource.Protocol)).Ok);
        CorePanelTestHarness.BuildTwoFrames(tree);
        var zone0 = tree.FindKey("top-left")!;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone0.X + 8.0, zone0.Y + 4.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(tree.FindKey("viewport-cell-0")!.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        Assert.True((await registry.RunAsync("viewport.focus-cell", new JsonObject { ["cell"] = 1 }, CommandSource.Protocol)).Ok);
        CorePanelTestHarness.BuildTwoFrames(tree);
        AssertTopLeftCollapsed(tree, 1);

        // Shrinking cell count while cell 1 is focused and hovered resets reveal state on cell 0.
        var zone1 = tree.FindKey("top-left")!;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone1.X + 8.0, zone1.Y + 4.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(tree.FindKey("viewport-cell-1")!.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        Assert.True((await registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 1 }, CommandSource.Protocol)).Ok);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(0, panel.FocusedCell);
        AssertTopLeftCollapsed(tree, 0);

        // Direct OnPointerDown on another cell clears keyboard-focus reveal on the previously focused cell.
        Assert.True((await registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 2 }, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("viewport.focus-cell", new JsonObject { ["cell"] = 1 }, CommandSource.Protocol)).Ok);
        CorePanelTestHarness.BuildTwoFrames(tree);
        surface.Focus(tree.FindKey("tool-move")!.Id, UiInputModality.Keyboard);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(tree.FindKey("viewport-cell-1")!.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        var pic0 = tree.FindKey("viewport-picture-0")!;
        pic0.Node.OnPointerDown!(new UiPointerEvent(pic0.Id, pic0.Id, pic0.Id, pic0.X + 50.0, pic0.Y + 200.0, 0, InputModifier.None, 1, () => { }, _ => { }));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(0, panel.FocusedCell);
        AssertTopLeftCollapsed(tree, 0);

        // OpenedAsync() clears keyboard focus on UiSurface and bumps Version once.
        surface.Focus(tree.FindKey("tool-move")!.Id, UiInputModality.Keyboard);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(tree.FindKey("viewport-cell-0")!.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        var versionBeforeOpen = panel.Version;
        await panel.OpenedAsync();
        Assert.Equal(versionBeforeOpen + 1, panel.Version);
        Assert.Null(surface.State.FocusedId);
        CorePanelTestHarness.BuildTwoFrames(tree);
        panel.Frame(Shown(0.016, 150.0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        AssertTopLeftCollapsed(tree, 0);
    }

    [Fact]
    public void ViewportFrameWithUnchangedLargeSelectionDoesNotAllocatePerSelectedId()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc();
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        UiSurface? surface = null;
        var panel = new ViewportPanel(new ViewportPanelOptions(
            Play: CorePanelTestHarness.Play(main, main),
            Selection: sel,
            Surface: () => surface,
            Rebuild: () => { },
            RequestFrame: () => { },
            Feed: new CorePanelTestHarness.StubFeed()));
        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Viewport);
        surface = surf;
        CorePanelTestHarness.BuildTwoFrames(tree);

        long AllocatedOver100Frames(int selected)
        {
            sel.Set(Enumerable.Range(1, selected).Select(static i => $"#{i}"), "#1");
            // Warm-up absorbs the one-time work a selection change triggers (gizmo target read, volume poll).
            for (var i = 0; i < 100; i++) panel.Frame(Shown(0.0, 100.0));
            return Allocations.Measure(() =>
            {
                for (var i = 0; i < 100; i++) panel.Frame(Shown(0.0, 100.0));
            });
        }

        var one = AllocatedOver100Frames(1);
        var many = AllocatedOver100Frames(2_000);

        // The least that grows with the selection is one 8-byte reference per id and frame. Collections that tests running
        // beside this one cause add some KB to either number.
        const int idsTimesFrames = 2_000 * 100;
        Assert.True(many - one < idsTimesFrames, $"100 frames allocated {many} bytes with 2000 selected vs {one} with 1");
    }

    [Fact]
    public void ViewportTopLeftChromeResetsWhenPanelIsUnmounted()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc();
        var sel = new SelectionModel();
        var feed = new CorePanelTestHarness.StubFeed();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        var mounted = true;
        UiTree? tree = null;
        UiSurface? surface = null;
        var panel = new ViewportPanel(new ViewportPanelOptions(
            Play: CorePanelTestHarness.Play(main, game),
            Selection: sel,
            Surface: () => surface,
            Rebuild: () => tree?.Invalidate(),
            RequestFrame: () => { },
            Feed: feed));

        var tokens = CorePanelTestHarness.DefaultTokens();
        var messages = MessageCatalog.EnUs;
        tree = new UiTree(
            ui =>
            {
                var ctx = new BuildContext(tokens, messages, id => new UiTooltip(id), ui);
                var body = mounted
                    ? ui.Memo($"panel:{PanelIds.Viewport}", [tokens, messages, panel.Version], () => panel.Build(ctx))
                    : new UiNode { Key = "other-tab", Style = new UiStyle { FlexGrow = 1.0 } };
                return new UiNode
                {
                    Key = "root",
                    Style = new UiStyle { Width = 960, Height = 600, FlexDirection = FlexDirection.Column },
                    Children = [body],
                };
            },
            width: 960,
            height: 600)
        {
            CheckBoundaries = true,
        };
        surface = new UiSurface(tree);
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Hover top-left, then unmount panel (simulates switching to Game tab / Play / maximize).
        var zone = tree.FindKey("top-left")!;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, zone.X + 8.0, zone.Y + 4.0, 0, 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(tree.FindKey("viewport-cell-0")!.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        mounted = false;
        CorePanelTestHarness.BuildTwoFrames(tree);
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, 480.0, 300.0, 0, 0));
        panel.Frame(Shown(0.016, 100.0));

        mounted = true;
        CorePanelTestHarness.BuildTwoFrames(tree);
        AssertTopLeftCollapsed(tree, 0);

        // Repeat with keyboard focus held before unmount.
        surface.Focus(tree.FindKey("tool-move")!.Id, UiInputModality.Keyboard);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Equal(tree.FindKey("viewport-cell-0")!.Y + FrameStatsOverlay.ChromeInset, tree.FindKey("top-left-bar")!.Y, 3);

        mounted = false;
        CorePanelTestHarness.BuildTwoFrames(tree);
        panel.Frame(Shown(0.016, 132.0));

        mounted = true;
        CorePanelTestHarness.BuildTwoFrames(tree);
        AssertTopLeftCollapsed(tree, 0);
    }

    [Fact]
    public async Task ViewportCameraNavigationReadsTransformHandlesPointerLockedFlyDragWheelAndCompassBoundaries()
    {
        var fov = Math.PI / 3.0;
        var expectedYaw = 0.35;
        var expectedPitch = -0.2;
        var transform3d = MakeWorldTransform(new Vector3(1f, 2f, 10f), expectedYaw, expectedPitch, new Vector3(2f, 2f, 2f));
        var proj3d = MakeReversedDepthPerspective(fov, 16.0 / 9.0, 0.1, 500.0);
        var transform2d = MakeWorldTransform(new Vector3(99f, 99f, 5f));
        var proj2d = MakeReversedDepthOrtho(12.0, 16.0 / 9.0, -1000.0, 1000.0);
        var transformUi = MakeWorldTransform(new Vector3(-50f, -50f, 1f));
        var projUi = MakeReversedDepthOrtho(2.0, 16.0 / 9.0, -1.0, 1.0);
        var only2d = false;
        var viewInfoCalls = 0;
        JsonObject? lastOverride = null;

        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, parameters) =>
            {
                if (method == "render.view_info")
                {
                    viewInfoCalls++;
                    var views = new JsonArray(
                        new JsonObject
                        {
                            ["window"] = "main",
                            ["path"] = "icicle.ui",
                            ["transform"] = new JsonArray(transformUi.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                            ["projection"] = new JsonArray(projUi.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                        },
                        new JsonObject
                        {
                            ["window"] = "main",
                            ["path"] = "icicle.2d",
                            ["transform"] = new JsonArray(transform2d.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                            ["projection"] = new JsonArray(proj2d.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                        });
                    if (!only2d)
                    {
                        // Malformed 3D entry must be skipped rather than stopping the scan.
                        views.Add((JsonNode?)new JsonObject
                        {
                            ["window"] = "main",
                            ["path"] = "icicle.forwardPlus",
                            ["transform"] = new JsonArray(1.0, 2.0),
                            ["projection"] = new JsonArray(proj3d.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                        });
                        views.Add((JsonNode?)new JsonObject
                        {
                            ["window"] = "main",
                            ["path"] = "icicle.forwardPlus",
                            ["transform"] = new JsonArray(transform3d.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                            ["projection"] = new JsonArray(proj3d.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                        });
                    }
                    return Task.FromResult<JsonNode?>(new JsonObject { ["views"] = views });
                }
                if (method == "render.set_view_override" && parameters is JsonObject obj)
                    lastOverride = (JsonObject)obj.DeepClone();
                return Task.FromResult<JsonNode?>(new JsonObject());
            },
        };

        var sel = new SelectionModel();
        var feed = new CorePanelTestHarness.StubFeed();
        var nowMs = 0.0;
        var requested = 0;
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => nowMs));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => nowMs));
        UiTree? tree = null;
        UiSurface? surface = null;
        var panel = new ViewportPanel(new ViewportPanelOptions(
            Play: CorePanelTestHarness.Play(main, game),
            Selection: sel,
            Surface: () => surface,
            Rebuild: () => tree?.Invalidate(),
            RequestFrame: () => requested++,
            Feed: feed));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);
        (tree, surface) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Viewport);
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Prefers valid 3D view over icicle.2d and icicle.ui, normalizes (2,2,2) scale, recovers rotation, and mounts compass.
        panel.Frame(Shown(0.016, 100.0));
        await WaitUntilAsync(() => panel.State().Viewports[0].Camera is not null);
        var initial = panel.State().Viewports[0].Camera!;
        Assert.Equal("perspective", initial.Projection.Kind);
        Assert.InRange(initial.Translation[0], 0.99, 1.01);
        Assert.InRange(initial.Translation[1], 1.99, 2.01);
        Assert.InRange(initial.Translation[2], 9.99, 10.01);
        var expectedRot = CameraMath.RotationOf(new EditorCamera(
            Vec3D.Zero, expectedYaw, expectedPitch, 10.0, CameraProjection.Perspective, fov, 0.1, 500.0, 4.0));
        for (var i = 0; i < 4; i++)
            Assert.InRange(initial.Rotation[i], expectedRot[i] - 1e-4, expectedRot[i] + 1e-4);
        Assert.InRange(initial.Projection.FovY!.Value, fov - 1e-4, fov + 1e-4);
        Assert.InRange(initial.Projection.Near, 0.099, 0.101);
        Assert.InRange(initial.Projection.Far, 499.9, 500.1);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.NotNull(tree.FindKey("compass"));

        // Pointer-locked right-drag Fly: X/Y stay frozen at lock point while Dx/Dy carry raw motion.
        var pic = tree.FindKey("viewport-picture-0")!;
        var cx = pic.X + pic.Width * 0.5;
        var cy = pic.Y + pic.Height * 0.5;
        var rotBefore = initial.Rotation;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 1, cx, cy, Button: 2, Buttons: 2));
        var versionBeforeLook = panel.Version;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 1, cx, cy, Button: -1, Buttons: 2, Dx: 40.0, Dy: -20.0));
        Assert.True(panel.Version > versionBeforeLook, "Fly look must bump Version so compass stays fresh.");
        CorePanelTestHarness.BuildTwoFrames(tree);
        var afterLook = panel.State().Viewports[0].Camera!;
        Assert.NotEqual(rotBefore.ToArray(), afterLook.Rotation.ToArray());

        // A left tap while flying keeps the right-button capture and fly look alive.
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 1, cx, cy, Button: 0, Buttons: 3));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 1, cx, cy, Button: 0, Buttons: 2));
        Assert.True(surface.HoldsPointer);
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 1, cx, cy, Button: -1, Buttons: 2, Dx: -10.0, Dy: 5.0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.NotEqual(afterLook.Rotation.ToArray(), panel.State().Viewports[0].Camera!.Rotation.ToArray());
        afterLook = panel.State().Viewports[0].Camera!;

        // Holding W while flying steps forward without staling boundaries; wheel adjusts Fly speed smoothly.
        var posBeforeFly = afterLook.Translation;
        var speedBefore = afterLook.Speed;
        surface.Dispatch(new KeyInputEvent("main", KeyPhase.Down, "KeyW", "w"));
        requested = 0;
        panel.Frame(Shown(0.0, 150.0));
        Assert.True(requested > 0, "A held fly key must ask for the next frame even when this frame's dt is 0.");
        panel.Frame(Shown(0.5, 200.0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        var afterFly = panel.State().Viewports[0].Camera!;
        var moved = Math.Sqrt(
            Math.Pow(afterFly.Translation[0] - posBeforeFly[0], 2) +
            Math.Pow(afterFly.Translation[1] - posBeforeFly[1], 2) +
            Math.Pow(afterFly.Translation[2] - posBeforeFly[2], 2));
        Assert.InRange(moved, speedBefore * 0.5 - 1e-3, speedBefore * 0.5 + 1e-3);

        surface.Dispatch(new WheelInputEvent("main", cx, cy, 0.0, 1.0));
        Assert.InRange(panel.State().Viewports[0].Camera!.Speed, speedBefore * 1.15 - 1e-4, speedBefore * 1.15 + 1e-4);
        surface.Dispatch(new WheelInputEvent("main", cx, cy, 0.0, -1.0));
        Assert.InRange(panel.State().Viewports[0].Camera!.Speed, speedBefore - 1e-4, speedBefore + 1e-4);

        surface.Dispatch(new KeyInputEvent("main", KeyPhase.Up, "KeyW", "w"));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 1, cx, cy, Button: 2, Buttons: 0));
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Exponential notch wheel: +1 scales distance by 0.85x, -1 restores symmetrically, large +10 avoids MinDistance collapse, NaN ignored.
        var distBefore = panel.State().Viewports[0].Camera!.Distance;
        surface.Dispatch(new WheelInputEvent("main", cx, cy, 0.0, double.NaN));
        Assert.Equal(distBefore, panel.State().Viewports[0].Camera!.Distance, 6);
        surface.Dispatch(new WheelInputEvent("main", cx, cy, 0.0, 1.0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        var distAfterIn = panel.State().Viewports[0].Camera!.Distance;
        Assert.InRange(distAfterIn, distBefore * 0.85 - 1e-4, distBefore * 0.85 + 1e-4);
        surface.Dispatch(new WheelInputEvent("main", cx, cy, 0.0, -1.0));
        Assert.InRange(panel.State().Viewports[0].Camera!.Distance, distBefore - 1e-3, distBefore + 1e-3);

        surface.Dispatch(new WheelInputEvent("main", cx, cy, 0.0, 10.0));
        Assert.True(panel.State().Viewports[0].Camera!.Distance > distBefore * 0.15, "Large wheel notch should scale exponentially instead of collapsing to MinDistance.");
        surface.Dispatch(new WheelInputEvent("main", cx, cy, 0.0, -10.0));

        // Alt+Left Orbit rotates camera and keeps memoized compass boundary fresh.
        var orbitRotBefore = panel.State().Viewports[0].Camera!.Rotation;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 1, cx, cy, Button: 0, Buttons: 1, InputModifier.Alt));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 1, cx + 30.0, cy + 15.0, Button: -1, Buttons: 1, InputModifier.Alt));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 1, cx + 30.0, cy + 15.0, Button: 0, Buttons: 0, InputModifier.Alt));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.NotEqual(orbitRotBefore.ToArray(), panel.State().Viewports[0].Camera!.Rotation.ToArray());

        // Middle-drag Pan and Alt+Right Dolly move camera without staling memoized boundaries.
        var panPosBefore = panel.State().Viewports[0].Camera!.Translation;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 1, cx, cy, Button: 1, Buttons: 4));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 1, cx + 40.0, cy - 20.0, Button: -1, Buttons: 4));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 1, cx + 40.0, cy - 20.0, Button: 1, Buttons: 0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.NotEqual(panPosBefore.ToArray(), panel.State().Viewports[0].Camera!.Translation.ToArray());

        var dollyDistBefore = panel.State().Viewports[0].Camera!.Distance;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 1, cx, cy, Button: 2, Buttons: 2, InputModifier.Alt));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 1, cx + 50.0, cy, Button: -1, Buttons: 2, InputModifier.Alt));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 1, cx + 50.0, cy, Button: 2, Buttons: 0, InputModifier.Alt));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.True(panel.State().Viewports[0].Camera!.Distance < dollyDistBefore);

        // Incremental world changes preserve the active viewport camera (no wipe or snap-back during Edit/Play).
        var savedCam = panel.State().Viewports[0].Camera!;
        panel.MarkWorldChanged();
        Assert.Equal(savedCam.Translation.ToArray(), panel.State().Viewports[0].Camera!.Translation.ToArray());
        Assert.Equal(savedCam.Rotation.ToArray(), panel.State().Viewports[0].Camera!.Rotation.ToArray());

        // render.set_view_override carries valid payload AND invalidates AppSession's 250ms render.view_info cache immediately (same nowMs).
        lastOverride = null;
        var callsBeforeOverride = viewInfoCalls;
        panel.Frame(Shown(0.016, 300.0));
        await WaitUntilAsync(() => lastOverride is not null);
        Assert.Equal("main", lastOverride!["window"]!.GetValue<string>());
        var ov = lastOverride["override"]!.AsObject();
        Assert.Equal(3, ov["transform"]!["translation"]!.AsArray().Count);
        Assert.Equal(4, ov["transform"]!["rotation"]!.AsArray().Count);
        Assert.Equal("perspective", ov["projection"]!["kind"]!.GetValue<string>());
        await main.CallAsync("render.view_info");
        Assert.Equal(callsBeforeOverride + 1, viewInfoCalls);

        // Splitting to 2 cells and clearing cell cameras adopts preset on cell 1 without stale boundaries.
        Assert.True((await registry.RunAsync("viewport.cells", new JsonObject { ["count"] = 2 }, CommandSource.Protocol)).Ok);
        nowMs = 1000.0;
        await panel.OpenedAsync();
        CorePanelTestHarness.BuildTwoFrames(tree);
        panel.Frame(Shown(0.016, 1000.0));
        await WaitUntilAsync(() => panel.State().Viewports[0].Camera is not null);
        panel.Frame(Shown(0.016, 1016.0));
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.NotNull(panel.State().Viewports[1].Camera);

        // Without 3D views, selects icicle.2d over icicle.ui and preserves negative orthographic near (-1000..1000).
        only2d = true;
        nowMs = 2000.0;
        await panel.OpenedAsync();
        panel.Frame(Shown(0.016, 2000.0));
        await WaitUntilAsync(() => panel.State().Viewports[0].Camera is not null);
        var ortho = panel.State().Viewports[0].Camera!;
        Assert.Equal("orthographic", ortho.Projection.Kind);
        Assert.InRange(ortho.Translation[0], 98.99, 99.01);
        Assert.InRange(ortho.Projection.Height!.Value, 11.99, 12.01);
        Assert.InRange(ortho.Projection.Near, -1000.01, -999.99);
        Assert.InRange(ortho.Projection.Far, 999.99, 1000.01);
        CorePanelTestHarness.BuildTwoFrames(tree);
    }

    [Fact]
    public void CameraMathFromTransformHandlesDegenerateInfiniteAndShortMatrices()
    {
        var identity = MakeWorldTransform(Vector3.Zero);

        // Degenerate zero perspective & zero transform.
        var camPersp = CameraMath.FromTransform(new double[12], new double[16]);
        Assert.True(double.IsFinite(camPersp.Position.X) && double.IsFinite(camPersp.Yaw) && double.IsFinite(camPersp.Pitch));
        Assert.InRange(camPersp.FovY, 1e-3, Math.PI - 1e-3);
        Assert.True(camPersp.Near > 0.0 && camPersp.Far > camPersp.Near);

        // Degenerate orthographic (p15 == 1, p10 == 0, p5 == 0).
        var zeroOrtho = new double[16];
        zeroOrtho[15] = 1.0;
        var camOrtho = CameraMath.FromTransform(identity, zeroOrtho);
        Assert.Equal(CameraProjection.Orthographic, camOrtho.Projection);
        Assert.True(double.IsFinite(camOrtho.FovY) && camOrtho.Far > camOrtho.Near);

        // Perspective p10 == -1 (zero denominator in 1 + p10) and ultra-tiny p5 (atan -> pi/2).
        var badPersp = new double[16];
        badPersp[5] = 1e-20;
        badPersp[10] = -1.0;
        badPersp[14] = 1.0;
        var camBad = CameraMath.FromTransform(identity, badPersp);
        Assert.InRange(camBad.FovY, 1e-3, Math.PI - 1e-3);
        Assert.True(camBad.Near > 0.0 && camBad.Far > camBad.Near);

        // Infinite reversed-Z projection (p10 == 0, p14 == near) preserves near.
        var infPersp = new double[16];
        infPersp[5] = 1.0;
        infPersp[14] = 0.25;
        var camInf = CameraMath.FromTransform(identity, infPersp);
        Assert.InRange(camInf.Near, 0.249, 0.251);
        Assert.True(camInf.Far > camInf.Near);

        // Short matrix length validation.
        Assert.Throws<ArgumentException>(() => CameraMath.FromTransform(new double[11], new double[16]));
        Assert.Throws<ArgumentException>(() => CameraMath.FromTransform(identity, new double[15]));
        Assert.Throws<ArgumentException>(() => CameraMath.FromView(new double[15], new double[16]));
    }

    [Fact]
    public async Task StatGroupsShowTheUnitCornerAndCenteredTablesAndHoldPassTimingWhileGpuIsShown()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) => Task.FromResult<JsonNode?>(method switch
            {
                "render.frame_stats" => new JsonObject
                {
                    ["completedFps"] = 50.0,
                    ["gpuFrameMs"] = 4.0,
                    ["gpuMemory"] = new JsonObject { ["buffers"] = 3, ["bufferBytes"] = 2048, ["textures"] = 2, ["textureBytes"] = 3 * 1024 * 1024 },
                },
                "app.info" => new JsonObject { ["paused"] = false },
                "perf.profiles" => new JsonObject
                {
                    ["cursor"] = 1,
                    ["profiles"] = new JsonArray(new JsonObject
                    {
                        ["step"] = 1,
                        ["startMs"] = 0.0,
                        ["wallMs"] = 12.0,
                        ["schedules"] = new JsonArray(new JsonObject { ["schedule"] = "update", ["wallMs"] = 10.0 }),
                        ["spans"] = new JsonArray(new JsonObject { ["schedule"] = "update", ["system"] = "ai", ["startMs"] = 0.0, ["endMs"] = 9.0 }),
                    }),
                },
                "render.gpu_profiles" => new JsonObject
                {
                    ["cursor"] = 1,
                    ["profiles"] = new JsonArray(new JsonObject
                    {
                        ["step"] = 1,
                        ["ms"] = 4.0,
                        ["passes"] = new JsonArray(new JsonObject { ["id"] = "opaque", ["view"] = "main", ["ms"] = 3.0 }),
                    }),
                },
                "perf.read" => new JsonObject { ["counters"] = new JsonObject { ["icicle.render.draws"] = 42.0 } },
                "perf.memory" => new JsonObject { ["gcHeapBytes"] = 1536, ["gcCounts"] = new JsonArray(4, 2, 1), ["gcPauseMs"] = 1.5 },
                _ => new JsonObject(),
            }),
        };
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        UiTree? tree = null;
        UiSurface? surface = null;
        var panel = new ViewportPanel(new ViewportPanelOptions(
            Play: CorePanelTestHarness.Play(main, game),
            Selection: sel,
            Surface: () => surface,
            Rebuild: () => tree?.Invalidate(),
            RequestFrame: () => { },
            Feed: new CorePanelTestHarness.StubFeed()));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);
        (tree, surface) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Viewport, 1280, 800);
        var now = 0.0;

        async Task<LaidOutUiNode?> PollUntil(string key)
        {
            for (var i = 0; i < 200; i++)
            {
                now += 300.0;
                panel.Frame(Shown(0.016, now));
                await Task.Delay(5);
                CorePanelTestHarness.BuildTwoFrames(tree!);
                if (tree!.FindKey(key) is { } found) return found;
            }
            return null;
        }

        foreach (var g in new[] { "systems", "gpu", "counters", "memory" })
            Assert.True((await registry.RunAsync($"viewport.stat-{g}", new JsonObject { ["visible"] = true }, CommandSource.Protocol)).Ok);

        Assert.NotNull(await PollUntil("system-update-ai"));
        Assert.NotNull(await PollUntil("pass-main-opaque"));
        Assert.NotNull(tree.FindKey("schedule-update"));
        Assert.NotNull(tree.FindKey("counter-icicle.render.draws"));
        Assert.NotNull(tree.FindKey("memory-heap"));
        Assert.NotNull(tree.FindKey("memory-gpu-textures"));
        Assert.NotNull(tree.FindKey("stats-unit"));

        var cell = tree.FindKey("viewport-cell-0")!;
        var tables = tree.FindKey("stats-tables")!;
        Assert.Equal(cell.X + cell.Width / 2.0, tables.X + tables.Width / 2.0, 1);
        var corner = tree.FindKey("stats-unit")!;
        Assert.Equal(cell.X + cell.Width - FrameStatsOverlay.ChromeInset, corner.X + corner.Width, 1);

        Assert.Contains(rpc.Calls, c => c.Method == "render.set_pass_timing" && c.Params!["enabled"]!.GetValue<bool>());
        Assert.Contains(rpc.Calls, c => c.Method == "perf.profiles" && c.Params!["spans"]!.GetValue<bool>());

        Assert.True((await registry.RunAsync("viewport.stat-none", null, CommandSource.Protocol)).Ok);
        now += 300.0;
        panel.Frame(Shown(0.016, now));
        await Task.Delay(5);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Null(tree.FindKey("stats-tables"));
        Assert.Null(tree.FindKey("stats-unit"));
        Assert.False(panel.State().Show.Stats);
        Assert.False(rpc.Calls.Last(c => c.Method == "render.set_pass_timing").Params!["enabled"]!.GetValue<bool>());

        Assert.True((await registry.RunAsync("viewport.toggle-stats", new JsonObject { ["visible"] = true }, CommandSource.Protocol)).Ok);
        Assert.NotNull(await PollUntil("stats-unit"));
        Assert.Null(tree.FindKey("stats-tables"));

        // Turning off the last group turns the stats off, like Show Stats.
        Assert.True((await registry.RunAsync("viewport.stat-unit", new JsonObject { ["visible"] = false }, CommandSource.Protocol)).Ok);
        Assert.False(panel.State().Show.Stats);
        Assert.Empty(rpc.Rejected);
    }

    [Fact]
    public async Task GameViewShowsStatsDuringPlayAndRebuildsWhenAnotherViewChangesTheSharedGroups()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) => Task.FromResult<JsonNode?>(method switch
            {
                "render.frame_stats" => new JsonObject { ["completedFps"] = 60.0, ["gpuFrameMs"] = 5.0 },
                "perf.profiles" => new JsonObject
                {
                    ["cursor"] = 1,
                    ["profiles"] = new JsonArray(new JsonObject
                    {
                        ["step"] = 1,
                        ["startMs"] = 0.0,
                        ["wallMs"] = 8.0,
                        ["schedules"] = new JsonArray(new JsonObject { ["schedule"] = "update", ["wallMs"] = 7.0 }),
                        ["spans"] = new JsonArray(),
                    }),
                },
                _ => new JsonObject(),
            }),
        };
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        var groups = new StatGroups();
        var play = new CorePanelTestHarness.PlayDriver(main, game);
        await play.ToggleAsync();
        UiSurface? surface = null;
        UiTree? tree = null;
        var panel = new GameViewPanel(new GameViewOptions(play.Session, () => surface, () => tree?.Invalidate(), Stats: groups));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);
        (tree, surface) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Game, 1280, 800);
        CorePanelTestHarness.BuildTwoFrames(tree);

        groups.Set(StatGroups.Systems, true);
        Assert.True((await registry.RunAsync("game.toggle-stats", new JsonObject { ["visible"] = true }, CommandSource.Protocol)).Ok);
        var now = 0.0;
        for (var i = 0; i < 200 && tree.FindKey("schedule-update") is null; i++)
        {
            now += 300.0;
            panel.Frame(Shown(0.016, now));
            await Task.Delay(5);
            CorePanelTestHarness.BuildTwoFrames(tree);
        }
        Assert.NotNull(tree.FindKey("schedule-update"));
        Assert.NotNull(tree.FindKey("stats-unit"));
        Assert.NotNull(tree.FindKey("frame"));
        Assert.NotNull(tree.FindKey("gpu"));

        // Another view changes the shared groups: this one rebuilds before its next Frame.
        groups.Set(StatGroups.Systems, false);
        CorePanelTestHarness.BuildTwoFrames(tree);
        Assert.Null(tree.FindKey("stats-tables"));
        Assert.Empty(rpc.Rejected);
    }

    private static (ViewportPanel Panel, EditorCommandRegistry Registry, UiTree Tree, UiSurface Surface) CreateViewportHarness(
        double width = 960,
        double height = 600,
        CorePanelTestHarness.RecordingRpc? transport = null,
        SelectionModel? selection = null)
    {
        var rpc = transport ?? new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) => Task.FromResult<JsonNode?>(method == "render.pick"
                ? new JsonObject { ["stale"] = false }
                : new JsonObject()),
        };
        var sel = selection ?? new SelectionModel();
        var feed = new CorePanelTestHarness.StubFeed();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        UiTree? tree = null;
        UiSurface? surface = null;
        var panel = new ViewportPanel(new ViewportPanelOptions(
            Play: CorePanelTestHarness.Play(main, game),
            Selection: sel,
            Surface: () => surface,
            Rebuild: () => tree?.Invalidate(),
            RequestFrame: () => { },
            Feed: feed));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);
        (tree, surface) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Viewport, width, height);
        return (panel, registry, tree, surface);
    }

    [Fact]
    public async Task MarqueeSelectsNamedAndHighGenerationEntitiesFromPickRecords()
    {
        var selection = new SelectionModel();
        var rpc = new CorePanelTestHarness.RecordingRpc
        {
            Handler = (_, method, _) => Task.FromResult<JsonNode?>(method == "render.pick_rect"
                ? JsonNode.Parse("""{"entities":[{"entity":0,"sceneId":"cube"},{"entity":"9007199254740993"}]}""")
                : new JsonObject()),
        };
        var (_, _, tree, surface) = CreateViewportHarness(transport: rpc, selection: selection);
        CorePanelTestHarness.BuildTwoFrames(tree);
        var pic = tree.FindKey("viewport-picture-0")!;
        var x = pic.X + pic.Width * 0.5;
        var y = pic.Y + pic.Height * 0.5;
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Down, 0, x, y, 0, 1));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Move, 0, x + 30, y + 30, -1, 1));
        surface.Dispatch(new PointerInputEvent("main", PointerPhase.Up, 0, x + 30, y + 30, 0, 0));
        await WaitUntilAsync(() => selection.Ids.Count > 0);
        Assert.Equal<string>(["cube", "#9007199254740993"], selection.Ids);
    }

    // The Viewport of a real App whose World holds a box Volume, `zone`.
    private static async Task<(RealAppRig Rig, ViewportPanel Panel)> ShowZoneAsync(Action<World>? more = null)
    {
        var rig = new RealAppRig();
        var panel = new ViewportPanel(new ViewportPanelOptions(
            rig.Play, rig.Selection, () => rig.Surface, () => { }, () => { }, new CorePanelTestHarness.StubFeed()));
        await rig.StartAsync(world =>
        {
            world.Spawn(CoreComponents.SceneId.Init("zone"), CoreComponents.Transform.Init(), VolumeComponents.Volume.Init());
            more?.Invoke(world);
        });
        rig.Show((PanelIds.Viewport, panel));
        await rig.UntilAsync(() => panel.State().Viewports[0].Camera is not null);
        return (rig, panel);
    }

    [Fact]
    public async Task TheGridTheGizmoAndTheVolumesAreDrawnInTheWindowOfTheCell()
    {
        var (rig, _) = await ShowZoneAsync();
        await using var __ = rig;
        await rig.RunAsync("tool.move");
        rig.Selection.Set(["zone"], "zone");
        await rig.SettleAsync();
        await rig.RunAsync("viewport.toggle-grid", new JsonObject { ["visible"] = false });
        await rig.SettleAsync();

        Assert.Equal(["xz", null], rig.Sent("render.set_grid").Select(static p => p["grid"]?["plane"]!.GetValue<string>()));
        var layers = rig.Sent("render.debug_draw");
        Assert.Contains(layers, static p => p["layer"]!.GetValue<string>() == "editor.gizmo:main" && p["shapes"]!.AsArray().Count > 0);
        Assert.Contains(layers, static p => p["layer"]!.GetValue<string>() == "editor.volumes:main" && p["shapes"]!.AsArray().Count > 0);
        Assert.All(layers, static p => Assert.Equal("main", p["windows"]!.AsArray().Single()!.GetValue<string>()));

        // What changes elsewhere in the World takes neither away.
        rig.Calls.Clear();
        await rig.SpawnAsync("other");
        await rig.SettleAsync();
        Assert.Empty(rig.Sent("render.debug_draw"));
    }

    [Fact]
    public async Task ASelectedDecalShowsItsBoxUnderItsParentAndOthersDoNot()
    {
        var (rig, _) = await ShowZoneAsync(static world =>
        {
            var parent = world.Spawn(CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })));
            world.Spawn(CoreComponents.SceneId.Init("sticker"), CoreComponents.ChildOf.Init(("parent", parent)),
                CoreComponents.Transform.Init(("scale", new[] { 2f, 4f, 6f })), DecalPlugin.Decal.Init());
        });
        await using var __ = rig;
        double[][] Corners() => [.. rig.Sent("render.debug_draw").Last(static p => p["layer"]!.GetValue<string>() == "editor.volumes:main")["shapes"]!.AsArray()
            .SelectMany(static s => s!["points"]?.AsArray() ?? []).Select(static p => p!.AsArray().Select(static v => v!.GetValue<double>()).ToArray())];
        await rig.SettleAsync();
        Assert.DoesNotContain(Corners(), static c => c[0] > 5);

        rig.Selection.Set(["sticker"], "sticker");
        await rig.SettleAsync();
        var box = Corners().Where(static c => c[0] > 5).ToArray();
        Assert.Equal([9.0, -2.0, -3.0], [box.Min(static c => c[0]), box.Min(static c => c[1]), box.Min(static c => c[2])]);
        Assert.Equal([11.0, 2.0, 3.0], [box.Max(static c => c[0]), box.Max(static c => c[1]), box.Max(static c => c[2])]);

        rig.Calls.Clear();
        await rig.SpawnAsync("other");
        await rig.SettleAsync();
        Assert.Empty(rig.Sent("render.debug_draw"));
    }

    [Fact]
    public async Task AReadOfTheGamesVolumesThatFailsAfterStopLeavesThoseOfTheScene()
    {
        var (rig, _) = await ShowZoneAsync();
        await using var __ = rig;
        await rig.PlayAsync();
        var gone = new TaskCompletionSource();
        rig.Calls.Clear();
        (rig.Refused, rig.Hold) = ("volume.list", ("volume.list", gone.Task));
        await rig.UntilAsync(() => rig.Sent("volume.list", "play").Count > 0);
        (rig.Refused, rig.Hold) = (null, null);
        await rig.PlayAsync();
        rig.Calls.Clear();
        gone.SetResult();
        await rig.SettleAsync();

        var drawn = rig.Sent("render.debug_draw").Last(static p => p["layer"]!.GetValue<string>() == "editor.volumes:main");
        Assert.NotEmpty(drawn["shapes"]!.AsArray());
    }

    [Fact]
    public async Task TheCamerasStayWhereTheyWereWhenTheAppIsReplacedAndAreReadAgainForAnotherProject()
    {
        var (rig, panel) = await ShowZoneAsync();
        await using var _ = rig;
        string[] Cameras() => [.. panel.State().Viewports.Select(static v => v.ToJson()["camera"]?.ToJsonString() ?? "none")];
        var ofTheScene = Cameras()[0];
        await rig.RunAsync("viewport.set-camera", new JsonObject { ["translation"] = new JsonArray(1, 2, 3) });
        await rig.RunAsync("viewport.cells", new JsonObject { ["count"] = 2 });
        await rig.RunAsync("viewport.focus-cell", new JsonObject { ["cell"] = 1 });
        await rig.RunAsync("viewport.view", new JsonObject { ["view"] = "perspective" });
        await rig.RunAsync("viewport.set-camera", new JsonObject { ["translation"] = new JsonArray(4, 5, 6), ["rotation"] = new JsonArray(0, 0, 0, 1) });
        var perspective = Cameras();
        await rig.RunAsync("viewport.view", new JsonObject { ["view"] = "top" });
        await rig.SettleAsync();
        var before = Cameras();

        rig.Calls.Clear();
        await rig.ReplaceAsync();
        await rig.SettleAsync();
        Assert.Equal(before, Cameras());
        Assert.Equal(["main", "viewport-2"], rig.Sent("render.set_view_override").Select(static p => p["window"]!.GetValue<string>()));
        await rig.RunAsync("viewport.view", new JsonObject { ["view"] = "perspective" });
        Assert.Equal(perspective, Cameras());

        await rig.DoAsync(panel.OpenedAsync);
        await rig.SettleAsync();
        Assert.Equal(ofTheScene, Cameras()[0]);
        Assert.DoesNotContain(perspective[1], Cameras());
    }

    [Fact]
    public async Task PlayTakesTheViewModeOfTheFocusedCellAndStopGivesTheCellsBackAsTheyWere()
    {
        var (rig, panel) = await ShowZoneAsync();
        await using var _ = rig;
        async Task ModeAsync(string mode) => await rig.RunAsync("viewport.view-mode", new JsonObject { ["mode"] = mode });
        async Task ViewAsync(string view) => await rig.RunAsync("viewport.view", new JsonObject { ["view"] = view });
        string[] Cells() => [.. panel.State().Viewports.Select(static v => v.ToJson().ToJsonString())];
        await rig.RunAsync("viewport.cells", new JsonObject { ["count"] = 2 });
        await rig.RunAsync("viewport.focus-cell", new JsonObject { ["cell"] = 1 });
        await ViewAsync("perspective");
        await rig.RunAsync("viewport.set-camera", new JsonObject { ["translation"] = new JsonArray(4, 5, 6) });
        await ModeAsync("wireframe");
        var perspective = Cells();
        await ViewAsync("top");
        await rig.SettleAsync();
        var before = Cells();

        await rig.PlayAsync();
        Assert.Equal("wireframe", Assert.Single(panel.State().Viewports).Mode);
        await ModeAsync("normals");
        await rig.PlayAsync();
        Assert.Equal(before, Cells());
        await ViewAsync("perspective");
        Assert.Equal(perspective, Cells());
    }

    [Fact]
    public async Task AnEditOfTheSettingsFileChangesOnlyWhatItChangedAndADeletedKeyGoesBackToItsDefault()
    {
        var (rig, panel) = await ShowZoneAsync();
        await using var _ = rig;
        (string Mode, double Speed, bool Grid, bool Outline) Now()
        {
            var state = panel.State();
            return (state.Viewports[0].Mode, state.Viewports[0].Camera!.Speed, state.Show.Grid, state.Show.Outline);
        }
        var standard = Now();
        void Edit(string viewport) => rig.Run(() => panel.Configure(JsonNode.Parse($$"""{"viewport":{{viewport}}}""")!.AsObject()));

        Edit("""{"viewMode":"wireframe","cameraSpeed":9,"grid":false}""");
        Assert.Equal(("wireframe", 9.0, false, true), Now());

        // What the Panel wrote itself comes back with the next edit from outside.
        await rig.RunAsync("viewport.view-mode", new JsonObject { ["mode"] = "normals" });
        await rig.RunAsync("viewport.cells", new JsonObject { ["count"] = 2 });
        await rig.RunAsync("viewport.focus-cell", new JsonObject { ["cell"] = 1 });
        await rig.RunAsync("viewport.view-mode", new JsonObject { ["mode"] = "lit" });
        Edit("""{"viewMode":"lit","cameraSpeed":9,"grid":false,"outline":false}""");
        Assert.Equal(("normals", 9.0, false, false), Now());

        // A value that is none is left out.
        Edit("""{"viewMode":"none","cameraSpeed":-1,"grid":3,"outline":false}""");
        Assert.Equal(("normals", 9.0, false, false), Now());

        Edit("{}");
        Assert.Equal(standard, Now());
    }

    private static IEnumerable<string> WindowsOf(JsonObject? p)
    {
        if (p?["window"] is JsonValue w) yield return w.GetValue<string>();
        if (p?["windows"] is JsonArray ws)
        {
            foreach (var x in ws) yield return x!.GetValue<string>();
        }
    }

    [Fact]
    public async Task PlayRoutesTheViewportToItsOwnPlayAppWindowBesideTheGameViewAndStopRestoresTheEditCells()
    {
        var (rig, panel) = await ShowZoneAsync();
        await using var _ = rig;
        var gameView = new GameViewPanel(new GameViewOptions(rig.Play, () => null, () => { }));
        var gameShown = false;

        // Whether a Window of an App was last switched on or off.
        bool? Enabled(string app, string window) => rig.Calls.LastOrDefault(c => c.App == app && c.Method == "render.set_enabled" &&
            c.Params!["window"]!.GetValue<string>() == window)?.Params!["enabled"]!.GetValue<bool>();
        // Like the real renderer: only an enabled main has a camera view until another Window gets a View Override.
        var drawn = rig.Faked["render.view_info"];
        rig.Faked["render.view_info"] = given => Enabled(rig.Calls[^1].App, "main") == false ? new JsonObject { ["views"] = new JsonArray() } : drawn(given);

        async Task FramesAsync(int count = 4)
        {
            for (var i = 0; i < count; i++)
            {
                rig.Run(() => gameView.Frame(new PanelFrame(0.016, rig.Now, gameShown)));
                await rig.FrameAsync();
            }
        }

        await rig.RunAsync("tool.move");
        await rig.RunAsync("viewport.cells", new JsonObject { ["count"] = 2 });
        await rig.RunAsync("viewport.focus-cell", new JsonObject { ["cell"] = 1 });
        rig.Selection.Set(["zone"], "zone");
        await FramesAsync(20);
        Assert.All(panel.State().Viewports, static v => Assert.NotNull(v.Camera));

        // Play starts with the Game panel hidden, so the Play App's main has no view, and the Viewport falls back to
        // the saved Edit camera.
        rig.Play.OnEntered(() => gameView.Frame(new PanelFrame(0.016, rig.Now, gameShown)));
        await rig.PlayAsync();
        await FramesAsync();

        var playCalls = rig.Calls.Where(static c => c.App == "play").ToList();
        Assert.Contains(playCalls, static c => c.Method == "render.add_window" && c.Params!["window"]!.GetValue<string>() == "viewport");
        Assert.Contains(playCalls, static c => c.Method == "render.set_view_override" && c.Params!["window"]!.GetValue<string>() == "viewport");
        Assert.Contains(playCalls, static c => c.Method == "render.set_grid" && c.Params!["window"]!.GetValue<string>() == "viewport");
        Assert.Contains(playCalls, static c => c.Method == "render.set_highlight");
        Assert.Contains(playCalls, static c => c.Method == "render.debug_draw" && c.Params!["layer"]!.GetValue<string>() == "editor.gizmo:viewport");
        // The Game View alone drives the Play App's main.
        Assert.All(playCalls.Where(static c => WindowsOf(c.Params).Any(static w => w != "viewport")), static c =>
        {
            Assert.Equal("render.set_enabled", c.Method);
            Assert.Equal("main", c.Params!["window"]!.GetValue<string>());
        });
        Assert.Single(playCalls, static c => c.Method == "render.view_info");
        var playing = panel.State();
        Assert.Equal(0, playing.FocusedCell);
        Assert.Equal(("play", "viewport"), (playing.Viewports.Single().App, playing.Viewports.Single().Window));
        Assert.NotNull(playing.Viewports.Single().Camera);
        Assert.Equal(UiImageSource.FromWindowTexture("play", "viewport"), rig.Tree.FindKey("viewport-picture-0")?.Node.Image?.Source);
        Assert.False((await rig.TryAsync("viewport.cells", new JsonObject { ["count"] = 4 })).Ok);

        // Each panel stops its own Play App Window while its tab is hidden.
        Assert.Equal((true, false), (Enabled("play", "viewport"), Enabled("play", "main")));
        (rig.Shown, gameShown) = (false, true);
        await FramesAsync();
        Assert.Equal((false, true), (Enabled("play", "viewport"), Enabled("play", "main")));
        rig.Shown = true;
        await FramesAsync();
        Assert.True(Enabled("play", "viewport"));

        // A replaced Play App gets both panels' Window state back, the viewport's seeded from the game camera on main.
        rig.Calls.Clear();
        rig.Run(rig.Game.Forget);
        await FramesAsync(20);
        Assert.NotEmpty(rig.Sent("render.add_window", "play"));
        Assert.Contains(rig.Sent("render.set_view_override", "play"), static p => p["window"]!.GetValue<string>() == "viewport");
        Assert.True(Enabled("play", "main"));
        Assert.Single(rig.Sent("render.view_info", "play"));

        await rig.PlayAsync();
        var stopped = panel.State();
        Assert.Equal(1, stopped.FocusedCell);
        Assert.Equal(["main", "viewport-2"], stopped.Viewports.Select(static v => v.Window));
        Assert.All(stopped.Viewports, static v => Assert.Equal("main", v.App));
        Assert.All(stopped.Viewports, static v => Assert.NotNull(v.Camera));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDevConsoleOfTheViewportHasTheKeyboardUntilItClosesOrSomethingElseTakesIt(bool closes)
    {
        string? open = null;
        string? focus = null;
        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            if (method == "console.open") open = p!["window"]?.GetValue<string>();
            if (method == "host.set_input_focus") focus = p!["appId"]?.GetValue<string>();
            return Task.FromResult<JsonNode?>(method switch
            {
                "console.state" => new JsonObject { ["window"] = open },
                "host.window" => new JsonObject { ["inputFocus"] = focus is null ? null : new JsonObject { ["appId"] = focus } },
                _ => new JsonObject(),
            });
        };
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        UiSurface? surface = null;
        var panel = new ViewportPanel(new ViewportPanelOptions(
            Play: CorePanelTestHarness.Play(main, main), Selection: sel, Surface: () => surface, Rebuild: () => { }, RequestFrame: () => { }, Feed: new CorePanelTestHarness.StubFeed()));
        var registry = new EditorCommandRegistry(() => new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p)), () => main.Undo);
        panel.Register(registry);

        Assert.True((await registry.RunAsync("viewport.dev-console", null, CommandSource.Key)).Ok);
        Assert.Equal((panel.WindowOf(0), "main"), (open, focus));
        // The native window takes only a rectangle with a size, and a press inside of it would not come back to the Editor.
        var rect = rpc.Calls.Last(static c => c.Method == "host.set_input_focus").Params!["rect"]!;
        double Of(string name) => rect[name]!.GetValue<double>();
        Assert.True(Of("width") > 0 && Of("height") > 0 && Of("x") + Of("width") <= 0 && Of("y") + Of("height") <= 0);

        if (closes) open = null;
        else focus = null;
        for (var i = 0; i < 100 && (open is not null || focus is not null); i++) await Task.Delay(20);
        Assert.Equal((null, null), (open, focus));
        Assert.Empty(rpc.Rejected);
    }

    [Fact]
    public async Task TheKeyboardComesBackWhenTheAppOfTheDevConsoleIsGone()
    {
        string? focus = null;
        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (_, method, p) =>
        {
            if (method == "host.set_input_focus") focus = p!["appId"]?.GetValue<string>();
            return method switch
            {
                "console.state" => Task.FromException<JsonNode?>(new InvalidOperationException("no such App")),
                "host.window" => Task.FromResult<JsonNode?>(new JsonObject { ["inputFocus"] = new JsonObject { ["appId"] = focus } }),
                _ => Task.FromResult<JsonNode?>(new JsonObject()),
            };
        };
        var sel = new SelectionModel();
        AppSession Session(string id) => new(new AppSessionOptions(id, rpc.Connect, sel, () => 0.0));
        await DevConsoleLoan.OpenAsync(Session("main"), Session("play"), "main");
        Assert.Equal("play", focus);
        for (var i = 0; i < 100 && focus is not null; i++) await Task.Delay(20);
        Assert.Null(focus);
    }

    [Fact]
    public async Task ADevConsoleOpenedElsewhereIsNotClosedByTheOneBefore()
    {
        var open = new Dictionary<string, string?>();
        string? focus = null;
        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = (app, method, p) =>
        {
            if (method == "console.open") open[app] = p!["window"]?.GetValue<string>();
            if (method == "host.set_input_focus") focus = p!["appId"]?.GetValue<string>();
            return Task.FromResult<JsonNode?>(method switch
            {
                "console.state" => new JsonObject { ["window"] = open.GetValueOrDefault(app) },
                "host.window" => new JsonObject { ["inputFocus"] = new JsonObject { ["appId"] = focus } },
                _ => new JsonObject(),
            });
        };
        var sel = new SelectionModel();
        AppSession Session(string id) => new(new AppSessionOptions(id, rpc.Connect, sel, () => 0.0));
        var (main, play) = (Session("main"), Session("play"));
        await DevConsoleLoan.OpenAsync(main, main, "main");
        await DevConsoleLoan.OpenAsync(main, play, "main");
        await Task.Delay(400);
        Assert.Equal((null, "main", "play"), (open["main"], open["play"], focus));
    }

    [Fact]
    public async Task ADevConsoleThatCannotHaveTheKeyboardIsClosedAgain()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc();
        rpc.Handler = static (_, method, _) => method == "host.set_input_focus"
            ? Task.FromException<JsonNode?>(new InvalidOperationException("no native window"))
            : Task.FromResult<JsonNode?>(new JsonObject());
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        UiSurface? surface = null;
        var panel = new ViewportPanel(new ViewportPanelOptions(
            Play: CorePanelTestHarness.Play(main, main), Selection: sel, Surface: () => surface, Rebuild: () => { }, RequestFrame: () => { }, Feed: new CorePanelTestHarness.StubFeed()));
        var registry = new EditorCommandRegistry(() => new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p)), () => main.Undo);
        panel.Register(registry);
        Assert.False((await registry.RunAsync("viewport.dev-console", null, CommandSource.Key)).Ok);
        Assert.Null(rpc.Calls.Last(static c => c.Method == "console.open").Params!["window"]);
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

        GameViewPanel? panel = null;
        string[] StripKeys() => [.. panel!.Actions(new BuildContext(CorePanelTestHarness.DefaultTokens(), MessageCatalog.EnUs, id => new UiTooltip(id)))!.Select(static node => node.Key!)];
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
        var play = new CorePanelTestHarness.PlayDriver(main, game);
        UiSurface? surface = null;
        panel = new GameViewPanel(new GameViewOptions(play.Session, () => surface, () => { }));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Game);
        surface = surf;
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Stopped -> Running
        await play.ToggleAsync();
        panel.Frame(Shown(0.016, 100.0));
        CorePanelTestHarness.BuildTwoFrames(tree);

        // Commands
        Assert.True((await registry.RunAsync("game.size", new JsonObject { ["size"] = "16:9" }, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("game.scale", new JsonObject { ["scale"] = 2.0 }, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("game.toggle-stats", new JsonObject { ["visible"] = true }, CommandSource.Protocol)).Ok);
        Assert.False((await registry.RunAsync("game.scale", new JsonObject { ["scale"] = 3.0 }, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("game.dev-console", null, CommandSource.Protocol)).Ok);
        Assert.Equal(["play", "main"], rpc.Calls.Where(static c => c.Method is "console.open" or "host.set_input_focus").Select(static c => c.App));

        var st = panel.State();
        Assert.Equal("16:9", st.Size);
        Assert.Equal(2.0, st.Scale);
        Assert.True(st.ShowStats);

        // Pressing game-picture requests host.set_input_focus and shows release hint
        var pic = tree.FindKey("game-picture");
        Assert.NotNull(pic);
        // What the panel offers is in its strip: on the picture it would lie on what the game writes there.
        Assert.Equal(["size", "scale", "stats"], StripKeys());
        Assert.All(new[] { "size", "scale", "stats" }, key => Assert.DoesNotContain("/game/", tree.FindKey(key)!.Id));
        pic!.Node.OnPointerDown!(new UiPointerEvent(pic.Id, pic.Id, pic.Id, 10, 10, 0, InputModifier.None, 1, () => { }, _ => { }));
        await Task.Delay(20);
        Assert.True(panel.InputToGame);
        Assert.Equal(["release", "size", "scale", "stats"], StripKeys());

        // Shift+F1 on the picture hands the input back, and the next press takes it again.
        JsonObject LastFocusCall() => rpc.Calls.Last(static c => c.Method == "host.set_input_focus").Params!;
        Assert.Equal("play", LastFocusCall()["appId"]!.GetValue<string>());
        pic.Node.OnKeyDown!(new UiKeyEvent(pic.Id, "F1", "F1", InputModifier.Shift, false, "", () => { }));
        Assert.False(panel.InputToGame);
        Assert.Null(LastFocusCall()["appId"]);
        pic.Node.OnPointerDown!(new UiPointerEvent(pic.Id, pic.Id, pic.Id, 10, 10, 0, InputModifier.None, 1, () => { }, _ => { }));
        Assert.True(panel.InputToGame);
        Assert.Empty(rpc.Rejected);

        // Host focus polling clears InputToGame when host takes input back
        focusHeld = false;
        panel.Frame(Shown(0.016, 500.0));
        await Task.Delay(20);
        Assert.False(panel.InputToGame);

        CorePanelTestHarness.BuildTwoFrames(tree);
    }

    [Fact]
    public async Task GameViewPanelReadsTheInputFocusEvery250MsAndDropsAnAnswerFromBeforeTheGameTookItAgain()
    {
        var pump = new EditorTaskPump();
        var stale = new TaskCompletionSource<string?>();
        JsonNode? staleId = null;
        var reads = 0;
        static string Reply(JsonNode? id, JsonNode result) =>
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString();
        ProtocolSend Connect(string _) => (request, _) =>
        {
            var parsed = JsonNode.Parse(request)!.AsObject();
            var id = parsed["id"]?.DeepClone();
            CorePanelTestHarness.EngineSchemas.Check(parsed["method"]!.GetValue<string>(), parsed["params"] as JsonObject);
            if (parsed["method"]!.GetValue<string>() != "host.window")
                return Task.FromResult<string?>(Reply(id, new JsonObject()));
            if (++reads == 2)
            {
                staleId = id;
                return stale.Task;
            }
            return Task.FromResult<string?>(Reply(id, new JsonObject { ["inputFocus"] = new JsonObject { ["appId"] = "play" } }));
        };
        var sel = new SelectionModel();
        var play = new CorePanelTestHarness.PlayDriver(
            new AppSession(new AppSessionOptions("main", Connect, sel, () => 0.0)),
            new AppSession(new AppSessionOptions("play", Connect, sel, () => 0.0)));
        UiSurface? surface = null;
        var panel = new GameViewPanel(new GameViewOptions(play.Session, () => surface, () => { }));
        var (tree, surf) = CorePanelTestHarness.CreateMemoizedSurface(panel, PanelIds.Game);
        surface = surf;
        void Frame(double now) => pump.RunScoped(() => panel.Frame(Shown(0.016, now)));
        async Task StartAndPressAsync()
        {
            await play.ToggleAsync();
            CorePanelTestHarness.BuildTwoFrames(tree);
            var pic = tree.FindKey("game-picture")!;
            pump.RunScoped(() => pic.Node.OnPointerDown!(new UiPointerEvent(pic.Id, pic.Id, pic.Id, 10, 10, 0, InputModifier.None, 1, () => { }, _ => { })));
            Assert.True(panel.InputToGame);
        }

        Frame(0.0);
        Assert.Equal(0, reads);
        await StartAndPressAsync();
        Frame(1000.0);
        Assert.Equal(1, reads);
        Frame(1249.0);
        Assert.Equal(1, reads);
        Frame(1250.0);
        Assert.Equal(2, reads);

        // Play stops and starts while that read is in flight; pressing the picture hands the input over again.
        await play.ToggleAsync();
        Assert.False(panel.InputToGame);
        await StartAndPressAsync();
        Frame(1251.0);
        Assert.Equal(3, reads);

        // Answered on a thread of its own, as a real transport answers: nobody had the input then.
        var answering = new Thread(() => stale.SetResult(Reply(staleId, new JsonObject { ["inputFocus"] = null })));
        answering.Start();
        answering.Join();
        Assert.NotEqual(0, pump.Drain());
        Assert.True(panel.InputToGame);
    }

    [Fact]
    public async Task GameViewPanelAdjustsScreenLayoutInsetsForFreeCroppedResizedAndLetterboxedViews()
    {
        var rpc = new CorePanelTestHarness.RecordingRpc();
        var sel = new SelectionModel();
        var main = new AppSession(new AppSessionOptions("main", rpc.Connect, sel, () => 0.0));
        var game = new AppSession(new AppSessionOptions("play", rpc.Connect, sel, () => 0.0));
        var tokens = CorePanelTestHarness.DefaultTokens();
        var boxW = 800.0;
        // The row of past Steps under the picture is 40 high.
        const double Row = 40.0;
        var boxH = 600.0 + Row;

        var play = new CorePanelTestHarness.PlayDriver(main, game);
        await play.ToggleAsync();
        UiSurface? surface = null;
        UiTree? tree = null;
        var panel = new GameViewPanel(new GameViewOptions(play.Session, () => surface, () => tree?.Invalidate()));
        var services = new CorePanelTestHarness.StubServices(sel, (_, m, p) => main.CallAsync(m, p));
        var registry = new EditorCommandRegistry(() => services, () => main.Undo);
        panel.Register(registry);

        tree = new UiTree(
            ui =>
            {
                var ctx = new BuildContext(tokens, MessageCatalog.EnUs, id => new UiTooltip(id), ui);
                var body = ui.Memo($"panel:{PanelIds.Game}", [tokens, MessageCatalog.EnUs, panel.Version], () => panel.Build(ctx));
                return new UiNode
                {
                    Key = "root",
                    Style = new UiStyle { Width = boxW, Height = boxH, FlexDirection = FlexDirection.Column },
                    Children = [body],
                };
            },
            width: boxW,
            height: boxH);
        tree.CheckBoundaries = true;
        surface = new UiSurface(tree);

        var now = 0.0;
        void StepFrames()
        {
            CorePanelTestHarness.BuildTwoFrames(tree);
            now += 16.0;
            panel.Frame(Shown(0.016, now));
            CorePanelTestHarness.BuildTwoFrames(tree);
            now += 16.0;
            panel.Frame(Shown(0.016, now));
        }

        List<JsonObject> LayoutCalls() => rpc.Calls
            .Where(static c => c.App == "play" && c.Method == "render.set_screen_layout")
            .Select(static c => c.Params!)
            .ToList();

        static void AssertLayout(JsonObject p, double scale, double top, double right, double bottom, double left)
        {
            Assert.Equal("main", p["window"]!.GetValue<string>());
            Assert.Equal(scale, p["scale"]!.GetValue<double>(), 6);
            var inset = p["inset"]!.AsObject();
            Assert.Equal(top, inset["top"]!.GetValue<double>(), 6);
            Assert.Equal(right, inset["right"]!.GetValue<double>(), 6);
            Assert.Equal(bottom, inset["bottom"]!.GetValue<double>(), 6);
            Assert.Equal(left, inset["left"]!.GetValue<double>(), 6);
        }

        // 1. Free fit in 800x600 (chrome inset 8).
        StepFrames();
        Assert.NotEmpty(LayoutCalls());
        AssertLayout(LayoutCalls()[^1], scale: 1.0, top: 8.0, right: 8.0, bottom: 8.0, left: 8.0);

        // 2. Fixed 1920x1080 center-cropped in 800x600: cropX = 560, cropY = 240.
        var countBeforeCrop = LayoutCalls().Count;
        Assert.True((await registry.RunAsync("game.size", new JsonObject { ["size"] = "1920x1080" }, CommandSource.Protocol)).Ok);
        StepFrames();
        Assert.True(LayoutCalls().Count > countBeforeCrop);
        AssertLayout(LayoutCalls()[^1], scale: 1.0, top: 248.0, right: 568.0, bottom: 248.0, left: 568.0);

        // 3. Resizing the panel box to 600x400 resends render.set_screen_layout (cropX = 660, cropY = 340).
        var countBeforeResize = LayoutCalls().Count;
        boxW = 600.0;
        boxH = 400.0 + Row;
        tree.SetViewport(boxW, boxH);
        StepFrames();
        Assert.True(LayoutCalls().Count > countBeforeResize, "Resizing the Game panel box should resend render.set_screen_layout.");
        AssertLayout(LayoutCalls()[^1], scale: 1.0, top: 348.0, right: 668.0, bottom: 348.0, left: 668.0);

        // 4. Scale 0.5 on 1920x1080 in 600x400 -> picture 960x540 (cropX = 180, cropY = 70), layout scale = 2.0.
        Assert.True((await registry.RunAsync("game.scale", new JsonObject { ["scale"] = 0.5 }, CommandSource.Protocol)).Ok);
        StepFrames();
        AssertLayout(LayoutCalls()[^1], scale: 2.0, top: 78.0, right: 188.0, bottom: 78.0, left: 188.0);

        // 5. Letterboxed 16:9 in taller 800x800 box (picture 800x450 starts at y = 175).
        Assert.True((await registry.RunAsync("game.scale", new JsonObject { ["scale"] = 1.0 }, CommandSource.Protocol)).Ok);
        Assert.True((await registry.RunAsync("game.size", new JsonObject { ["size"] = "16:9" }, CommandSource.Protocol)).Ok);
        boxW = 800.0;
        boxH = 800.0 + Row;
        tree.SetViewport(boxW, boxH);
        StepFrames();
        AssertLayout(LayoutCalls()[^1], scale: 1.0, top: 8.0, right: 8.0, bottom: 8.0, left: 8.0);

        // 6. Partially letterboxed 16:9 in 800x490 box (picture 800x450 starts at y = 20).
        boxW = 800.0;
        boxH = 490.0 + Row;
        tree.SetViewport(boxW, boxH);
        StepFrames();
        AssertLayout(LayoutCalls()[^1], scale: 1.0, top: 8.0, right: 8.0, bottom: 8.0, left: 8.0);

        Assert.Empty(rpc.Rejected);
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

        var assets = new AssetsPanel(new AssetsPanelOptions(main, cat, () => MessageCatalog.EnUs, () => null, menus, () => { }, () => { }, _ => { }));
        var hierarchy = new HierarchyPanel(new HierarchyPanelOptions(sel, main, game, () => main, () => null, menus, () => Task.FromResult(new EntityAddPoint((0, 0), (0, 0, 0))), () => { }, () => { }, _ => { }));
        var inspector = new InspectorPanel(new InspectorPanelOptions(main, cat, () => main, () => sel.Current, () => null, fields, menus, () => null, () => { }, () => 0.0));
        var play = CorePanelTestHarness.Play(main, game);
        var viewport = new ViewportPanel(new ViewportPanelOptions(play, sel, () => null, () => { }, () => { }, feed, Ground: new GroundFiles(main, _ => { }, () => { }), Assets: cat));
        var gameView = new GameViewPanel(new GameViewOptions(play, () => null, () => { }));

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
        Assert.Equal(112, actual.Length);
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
