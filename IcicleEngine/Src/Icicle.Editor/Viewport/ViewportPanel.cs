using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dnd;
using Icicle.Editor.Dock;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Settings;
using Icicle.Editor.Undo;
using Icicle.Text;
using Icicle.UI;
using Icicle.UI.Icons;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Viewport;

/// <summary>Snapshot of the Viewport panel's state published in <c>editor.state</c>.</summary>
public sealed record ViewportState(
    string Tool,
    string Space,
    string Pivot,
    EditorSnapState Snap,
    EditorShowState Show,
    int FocusedCell,
    ImmutableArray<EditorViewportState> Viewports);

/// <summary>Result of picking a single logical point inside a Viewport cell.</summary>
public sealed record ViewportPickResult(
    ulong? Entity,
    string? SceneId,
    Vec3D? Point,
    bool Stale);

/// <summary>Configuration options for <see cref="ViewportPanel"/>.</summary>
public sealed record ViewportPanelOptions(
    AppSession Main,
    AppSession Game,
    ISelectionStore Selection,
    Func<UiSurface?> Surface,
    Action Rebuild,
    Action RequestFrame,
    Func<PlayState> Play,
    IStatusFeedSnapshot Feed,
    Func<int, UiDrop>? Drop = null,
    IUserPreferenceStore? Preferences = null,
    Func<Task>? PullFeed = null,
    Func<bool>? Visible = null,
    StatGroups? Stats = null);

/// <summary>
/// The 3D Viewport panel: 1/2/4 split cells, camera navigation (orbit/pan/fly/dolly/WASD/presets/frame),
/// 18 view modes, floating toolbar chrome with responsive folding, axis compass, picking and marquee box select,
/// hover/selection/active outlines, transform and volume gizmos via <c>render.debug_draw</c>, drop placement,
/// frame stats overlay, and upscaling control.
/// </summary>
public sealed class ViewportPanel : IEditorPanel
{
    /// <summary>Window identifiers for the four split viewport cells.</summary>
    public static readonly ImmutableArray<string> Windows = ["main", "viewport-2", "viewport-3", "viewport-4"];

    /// <summary>The Play App Window the single viewport cell shows during Play; the Play App's <c>main</c> belongs to the Game View.</summary>
    public const string PlayWindow = "viewport";

    /// <summary>Supported split cell counts.</summary>
    public static readonly ImmutableArray<int> CellCounts = [1, 2, 4];

    private static readonly ImmutableArray<PresetView> CellPresets =
        [PresetView.Top, PresetView.Front, PresetView.Right];

    private static readonly ImmutableArray<(string Id, IconName Icon, string TitleKey, string HintKey)> Tools =
    [
        ("select", IconName.Select, "toolSelect", "toolSelectHint"),
        ("move", IconName.Translate, "toolMove", "toolMoveHint"),
        ("rotate", IconName.Rotate, "toolRotate", "toolRotateHint"),
        ("scale", IconName.Scale, "toolScale", "toolScaleHint"),
    ];

    private static readonly ImmutableArray<(string Flag, string TitleKey)> ShowFlags =
    [
        ("grid", "showGrid"),
        ("gizmos", "showGizmos"),
        ("outline", "showOutline"),
        ("stats", "showStats"),
    ];

    private static readonly UiColor CompassInk = new(0.05, 0.06, 0.08, 1.0);
    private static readonly UiColor GizmoCenterColor = new(0.95, 0.96, 0.98, 1.0);

    private const double TurnRadPerPx = 0.005;
    private const double WheelDollyFactor = 0.15;
    private const double DragDollyFactor = 0.005;
    private const double DragThresholdPx = 4.0;
    private const double MinSpeed = 0.25;
    private const double MaxSpeed = 64.0;
    private const double HoverPollMs = 40.0;
    private const double GizmoReadMs = 80.0;
    private const double NarrowWidth = 640.0;
    private const double MidWidth = 520.0;
    private const double ShortHeight = 400.0;
    private const double CompassShortSize = 48.0;
    private const double TopLeftHotZoneHeight = 14.0;
    private const double TopLeftBottomSlop = 6.0;
    private const double TopLeftRetractClearance = 12.0;
    private const double TopLeftPeekWidth = 44.0;
    private const double TopLeftPeekHeight = 4.0;
    private const double TopLeftPeekTop = 2.0;
    private const int VolumePollStride = 4;

    private readonly record struct SizeSyncKey(string Window, int Width, int Height);
    private readonly record struct CameraSyncKey(
        string Window,
        Vec3D Position,
        double Yaw,
        double Pitch,
        double Distance,
        CameraProjection Projection,
        double FovY,
        double Near,
        double Far)
    {
        public static CameraSyncKey From(string window, EditorCamera c) =>
            new(window, c.Position, c.Yaw, c.Pitch, c.Distance, c.Projection, c.FovY, c.Near, c.Far);
    }
    private readonly record struct ModeSyncKey(string Window, string Mode);
    private readonly record struct GridSyncKey(string Window, bool Visible);
    private readonly record struct ScreenLayoutSyncKey(string Window, double Scale, double Toolbar, double Bottom);
    private readonly record struct EnabledSyncKey(string Window, bool Enabled);
    private readonly record struct HighlightSyncKey(string Layer, int Order, UiColor Color, int WindowCount, bool Playing, ulong[] Entities) : IEquatable<HighlightSyncKey>
    {
        public bool Equals(HighlightSyncKey other) =>
            Order == other.Order &&
            WindowCount == other.WindowCount &&
            Playing == other.Playing &&
            Color.Equals(other.Color) &&
            string.Equals(Layer, other.Layer, StringComparison.Ordinal) &&
            Entities.AsSpan().SequenceEqual(other.Entities);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(Layer), Order, Color, WindowCount, Entities.Length);
    }
    private readonly record struct VolumesSyncKey(string Window, bool Visible, ImmutableArray<VolumeGizmoInfo> Volumes, Selection<string> Selection) : IEquatable<VolumesSyncKey>
    {
        public bool Equals(VolumesSyncKey other) =>
            Visible == other.Visible &&
            string.Equals(Window, other.Window, StringComparison.Ordinal) &&
            Volumes == other.Volumes &&
            SameSelection(Selection, other.Selection);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(Window), Visible, Volumes.IsDefault ? 0 : Volumes.Length, Selection.Count);
    }
    private readonly record struct EmptyGizmoSyncKey(string Window);
    private readonly record struct GizmoSyncKey(
        string Window,
        GizmoTool Tool,
        Vec3D Origin,
        Vec3D AxisX,
        Vec3D AxisY,
        Vec3D AxisZ,
        CameraSyncKey Camera,
        double Width,
        double Height,
        double Scale,
        UiColor ColorX,
        UiColor ColorY,
        UiColor ColorZ,
        UiColor ColorHover,
        UiColor ColorCenter,
        GizmoHandle? Hot,
        bool HasRotateSweep,
        Vec3D RotateFrom,
        Vec3D RotateAxis,
        double RotateAngle);

    private sealed class CellState
    {
        public string Mode { get; set; } = "lit";
        public EditorCamera? Camera { get; set; }
        public EditorCamera? PerspectiveBackup { get; set; }
        public bool ReadingCamera { get; set; }
        public bool Stale { get; set; } = true;
    }

    private sealed class SnapAxis
    {
        public bool Enabled { get; set; }
        public double Step { get; set; }
        public SnapAxis(bool enabled, double step)
        {
            Enabled = enabled;
            Step = step;
        }
        public EditorSnapAxisState Snapshot() => new(Enabled, Step);
    }

    private sealed class ShowState
    {
        public bool Grid { get; set; } = true;
        public bool Gizmos { get; set; } = true;
        public bool Outline { get; set; } = true;
        public bool Stats { get; set; }
        public EditorShowState Snapshot() => new(Grid, Gizmos, Outline, Stats);
    }

    private enum GestureKind
    {
        Orbit,
        Pan,
        Fly,
        Dolly,
        Select,
        Marquee,
        Gizmo,
    }

    private sealed class ActiveGesture
    {
        public required GestureKind Kind { get; set; }
        public required int Cell { get; init; }
        public required int Button { get; init; }
        public required InputModifier Modifiers { get; init; }
        public required int ClickCount { get; init; }
        public required double StartX { get; init; }
        public required double StartY { get; init; }
        public double CurrentX { get; set; }
        public double CurrentY { get; set; }
        public Vec3D? Pivot { get; set; }
    }

    private sealed class ActiveGrab
    {
        public required int Cell { get; init; }
        public required GizmoDrag Drag { get; init; }
        public required ImmutableArray<ulong> Entities { get; init; }
        public required ImmutableArray<GizmoTarget> Targets { get; init; }
        public required ImmutableArray<bool> Nested { get; init; }
        public required IUndoGesture Undo { get; init; }
        public bool Pumping { get; set; }
        public bool Dirty { get; set; }
        public bool Finished { get; set; }
        public bool Cancelled { get; set; }
        public TaskCompletionSource? DrainTcs { get; set; }
    }

    private readonly ViewportPanelOptions _options;
    private readonly CellState[] _cells = [new(), new(), new(), new()];
    private readonly SnapAxis _snap = new(false, 1.0);
    private readonly SnapAxis _angleSnap = new(false, 15.0);
    private readonly ShowState _show = new();
    private readonly StatGroups _stats;
    private (double Width, double Height) _statsSize;
    private readonly FrameStatsOverlay _mainStats;
    private readonly FrameStatsOverlay _gameStats;

    private AppSession _app;
    private PlayState _lastPlay;
    private string _lastFeedSignature = string.Empty;
    private string _tool = "select";
    private GizmoSpace _space = GizmoSpace.World;
    private GizmoPivot _pivot = GizmoPivot.Center;
    private string _defaultMode = "lit";
    private double _defaultSpeed = CameraMath.DefaultSpeed;
    private int _count = 1;
    private int _focused;
    private int _version;

    private bool _foldNarrow;
    private bool _foldMid;
    private bool _foldShort;
    private bool _topLeftHovered;
    private string? _topLeftFocusedKey;

    private bool IsTopLeftRevealed => _topLeftHovered || _topLeftFocusedKey is not null;

    private ActiveGesture? _gesture;
    private ActiveGrab? _grab;
    private GizmoHandle? _hotHandle;
    private int _hotCell = -1;
    private ulong? _hoveredEntity;
    private double _lastHoverPoll = double.NegativeInfinity;
    private bool _pickingHover;

    private ImmutableArray<ulong> _cachedGizmoEntities = [];
    private ImmutableArray<GizmoTarget> _cachedGizmoTargets = [];
    private ImmutableArray<bool> _cachedGizmoNested = [];
    private Vec3D? _cachedBoxCenter;
    private Selection<string>? _cachedSelection;
    private (Selection<string>? Selection, AppSession? App, EntityIndex? Index, ulong[] Entities) _highlighted = (null, null, null, []);
    private double _lastGizmoRead = double.NegativeInfinity;
    private bool _readingGizmo;
    private (AppSession? App, long Version)? _lastGizmoStamp;

    private ImmutableArray<VolumeGizmoInfo> _volumes = [];
    private bool _volumesDisabled;
    private bool _readingVolumes;
    private int _volumeFrameCounter;
    private (AppSession? App, long Version)? _lastVolumesStamp;

    private readonly HashSet<string> _extraWindowsOpen = new(StringComparer.Ordinal);
    private EditorCamera?[] _savedEditCameras = new EditorCamera?[4];
    private bool _hasSavedEditCameras;
    private (int Count, int Focused) _savedEditCells = (1, 0);

    private DesignTokens? _theme;
    private EditorCommandRegistry? _registry;
    private string? _upscalingError;
    private JsonObject? _requestedUpscaling;

    public int Version => _version;
    public string? UpscalingError => _upscalingError;
    public JsonObject? RequestedUpscaling => _requestedUpscaling is null ? null : (JsonObject)_requestedUpscaling.DeepClone();
    public int CellCount => _count;
    public int FocusedCell => _focused;
    public string ActiveTool => _tool;

    private bool IsPlaying => !ReferenceEquals(_app, _options.Main);

    private FrameStatsOverlay StatsOverlay => IsPlaying ? _gameStats : _mainStats;

    /// <summary>The Window cell <paramref name="cell"/> shows: an Edit App cell Window, or <see cref="PlayWindow"/> during Play.</summary>
    public string WindowOf(int cell) => IsPlaying ? PlayWindow : Windows[cell];

    public ViewportPanel(ViewportPanelOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _lastPlay = options.Play();
        _app = _lastPlay == PlayState.Stopped ? options.Main : options.Game;
        _stats = options.Stats ?? new StatGroups();
        _mainStats = new FrameStatsOverlay(options.Main, "viewport.stats", _stats, Bump);
        _gameStats = new FrameStatsOverlay(options.Game, "viewport.stats", _stats, Bump);
        _lastFeedSignature = FeedSignature(options.Feed);

        options.Main.OnReplaced(() =>
        {
            HandleAppReplaced(options.Main);
            if (_requestedUpscaling is not null)
                EditorAsync.Track(options.Main.CallAsync("render.set_upscaling", (JsonObject)_requestedUpscaling.DeepClone()), "viewport.restore_upscaling");
        });
        options.Game.OnReplaced(() => HandleAppReplaced(options.Game));
    }

    /// <summary>The 1 px inset play outline around a viewport or game picture while Play is running or paused.</summary>
    public static UiOutline? PlayEdge(DesignTokens tokens, PlayState play)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (play == PlayState.Stopped) return null;
        var width = tokens.Stroke.PlayEdge;
        return new UiOutline(
            width,
            -width,
            play == PlayState.Running ? tokens.Color.Play.Running : tokens.Color.Play.Paused);
    }

    /// <summary>Applies persisted <c>[viewport]</c> settings from <c>settings.toml</c>.</summary>
    public void Configure(JsonObject settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var table = settings["viewport"] as JsonObject;
        if (table is null) return;

        var changed = false;
        if (JsonNodeHelpers.TryGetString(table["viewMode"], out var mode) && IsValidViewMode(mode))
        {
            _defaultMode = mode;
            foreach (var cell in _cells) cell.Mode = mode;
            changed = true;
        }
        if (JsonNodeHelpers.TryGetBool(table["grid"], out var grid)) { _show.Grid = grid; changed = true; }
        if (JsonNodeHelpers.TryGetBool(table["gizmos"], out var gizmos)) { _show.Gizmos = gizmos; changed = true; }
        if (JsonNodeHelpers.TryGetBool(table["outline"], out var outline)) { _show.Outline = outline; changed = true; }
        if (JsonNodeHelpers.TryGetBool(table["stats"], out var stats)) { _show.Stats = stats; changed = true; }
        if (table["statGroups"] is JsonArray groups) { _stats.Load(groups); changed = true; }
        if (JsonNodeHelpers.TryGetDouble(table["cameraSpeed"], out var speed) && speed > 0.0)
        {
            _defaultSpeed = ClampSpeed(speed);
            for (var i = 0; i < _cells.Length; i++)
            {
                if (_cells[i].Camera is { } cam)
                    _cells[i].Camera = cam with { Speed = _defaultSpeed };
            }
            changed = true;
        }
        if (changed) Bump();
    }

    /// <summary>Marks every cell's camera, gizmo cache, and volume cache as needing a fresh read.</summary>
    public void MarkStale()
    {
        // A Play world read can land before this panel's next frame; save the Edit cameras before clearing them.
        FollowPlayState(bump: false);
        foreach (var cell in _cells)
        {
            cell.Camera = null;
            cell.PerspectiveBackup = null;
            cell.Stale = true;
        }
        MarkWorldChanged();
        Bump();
    }

    /// <summary>Invalidates cached entity gizmo and volume overlays after an incremental world update without wiping active cameras.</summary>
    public void MarkWorldChanged()
    {
        _cachedGizmoTargets = [];
        _cachedGizmoEntities = [];
        _cachedSelection = null;
        _lastGizmoStamp = null;
        _volumes = [];
        _lastVolumesStamp = null;
    }

    /// <summary>Resets transient session state when another Project opens.</summary>
    public void Opened()
    {
        _gesture = null;
        _hoveredEntity = null;
        _hotHandle = null;
        _hotCell = -1;
        _volumesDisabled = false;
        _extraWindowsOpen.Clear();
        _hasSavedEditCameras = false;
        _savedEditCameras = new EditorCamera?[4];
        _requestedUpscaling = null;
        _upscalingError = null;
        ClearTopLeftReveal();
        ClearTopLeftSurfaceFocus();
        MarkStale();
    }

    /// <summary>Cancels any active gizmo drag, restoring original entity transforms via <see cref="IUndoGesture.CancelAsync"/>.</summary>
    public async Task CancelGrabAsync()
    {
        var grab = _grab;
        if (grab is null) return;
        grab.Cancelled = true;
        grab.Finished = true;
        _grab = null;
        if (_gesture?.Kind == GestureKind.Gizmo) _gesture = null;
        if (grab.Pumping && grab.DrainTcs is { } tcs)
            await tcs.Task;
        await grab.Undo.CancelAsync();
        InvalidateGizmoCache();
        Bump();
    }

    /// <summary>Returns the current Settings modal viewport snapshot.</summary>
    public ViewportSettingsSnapshot SettingsSnapshot()
    {
        var st = State();
        return new ViewportSettingsSnapshot(st.Viewports, st.FocusedCell, st.Snap, st.Show);
    }

    /// <summary>Context keys contributed to Editor When Clauses.</summary>
    public (bool Flying, string ViewportTool) ContextKeys() =>
        (_gesture?.Kind == GestureKind.Fly, _tool);

    /// <summary>Returns the full <c>editor.state</c> snapshot for the Viewport panel.</summary>
    public ViewportState State()
    {
        FollowPlayState(bump: false);
        var viewports = ImmutableArray.CreateBuilder<EditorViewportState>(_count);
        for (var i = 0; i < _count; i++)
        {
            var cell = _cells[i];
            viewports.Add(new EditorViewportState(
                App: _app.Id,
                Window: WindowOf(i),
                Mode: cell.Mode,
                Camera: cell.Camera is { } c ? CameraMath.ToProtocolState(c) : null));
        }
        return new ViewportState(
            Tool: _tool,
            Space: _space == GizmoSpace.Local ? "local" : "world",
            Pivot: _pivot == GizmoPivot.Active ? "active" : "center",
            Snap: new EditorSnapState(_snap.Snapshot(), _angleSnap.Snapshot()),
            Show: _show.Snapshot(),
            FocusedCell: _focused,
            Viewports: viewports.MoveToImmutable());
    }

    /// <summary>Picks a single logical window coordinate in cell <paramref name="cellIndex"/> (retries once if stale).</summary>
    public async Task<ViewportPickResult> PickAtAsync(int cellIndex, double x, double y)
    {
        var px = PixelOf(cellIndex, x, y);
        if (!px.HasValue) return new ViewportPickResult(null, null, null, false);
        var window = WindowOf(cellIndex);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            JsonObject? raw;
            try
            {
                raw = await _app.CallAsync("render.pick", new JsonObject
                {
                    ["window"] = window,
                    ["x"] = px.Value.X,
                    ["y"] = px.Value.Y,
                }) as JsonObject;
            }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("viewport.pick", ex);
                return new ViewportPickResult(null, null, null, false);
            }
            if (raw is null) return new ViewportPickResult(null, null, null, false);
            var stale = JsonNodeHelpers.TryGetBool(raw["stale"], out var st) && st;
            if (stale && attempt == 0) continue;

            ulong? entity = raw["entity"] is { } en && en is not null ? ReadOptionalEntity(en) : null;
            string? sceneId = JsonNodeHelpers.TryGetString(raw["sceneId"], out var sid) ? sid : null;
            Vec3D? point = ReadVec3(raw["point"]);
            return new ViewportPickResult(entity, sceneId, point, stale);
        }
        return new ViewportPickResult(null, null, null, true);
    }

    /// <summary>Computes the 3D world placement point for a drop at logical <c>(x, y)</c> in <paramref name="cellIndex"/>.</summary>
    public async Task<(double X, double Y, double Z)> DropPointAsync(int cellIndex, double x, double y)
    {
        if (cellIndex >= 0 && cellIndex < _count)
        {
            var picked = await PickAtAsync(cellIndex, x, y);
            if (picked.Point is { } hit)
                return hit.ToTuple();

            var cell = _cells[cellIndex];
            if (cell.Camera is { } cam && PictureOf(cellIndex) is { } pic && pic.Width > 0 && pic.Height > 0)
            {
                var u = ((x - pic.X) / pic.Width) * 2.0 - 1.0;
                var v = 1.0 - ((y - pic.Y) / pic.Height) * 2.0;
                return DropPoint.GroundPoint(CameraMath.RayOf(cam, u, v, pic.Width / pic.Height));
            }
            if (cell.Camera is { } camFallback)
                return DropPoint.GroundPoint(CameraMath.RayOf(camFallback, 0.0, 0.0, 16.0 / 9.0));
        }
        return (0.0, 0.0, 0.0);
    }

    /// <summary>Computes anchor and world spawn point for <c>entity.add-menu</c>.</summary>
    public async Task<EntityAddPoint> AddPointAsync()
    {
        var s = _options.Surface();
        var pointerX = s?.State.PointerX ?? double.NaN;
        var pointerY = s?.State.PointerY ?? double.NaN;
        var pointed = double.IsFinite(pointerX) && double.IsFinite(pointerY);
        var over = -1;
        if (pointed)
        {
            for (var i = 0; i < _count; i++)
            {
                if (PixelOf(i, pointerX, pointerY).HasValue)
                {
                    over = i;
                    break;
                }
            }
        }
        var pic = PictureOf(_focused);
        (double X, double Y) anchor;
        if (over >= 0 || (pic is null && pointed))
            anchor = (pointerX, pointerY);
        else if (pic is { } entry)
            anchor = (entry.X + entry.Width * 0.5, entry.Y + entry.Height * 0.5);
        else
            anchor = ((s?.Tree.Width ?? 0.0) * 0.5, (s?.Tree.Height ?? 0.0) * 0.5);

        var targetCell = over >= 0 ? over : _focused;
        return new EntityAddPoint(anchor, await DropPointAsync(targetCell, anchor.X, anchor.Y));
    }

    /// <summary>Per-frame update: syncs play switch, extra split windows, window sizes, cameras, WASD fly, highlights, gizmos, volumes, grid, view mode, and frame stats.</summary>
    public void Frame(double dt, double now)
    {
        var changed = FollowPlayState(bump: false);

        var feedSig = FeedSignature(_options.Feed);
        if (!string.Equals(feedSig, _lastFeedSignature, StringComparison.Ordinal))
        {
            _lastFeedSignature = feedSig;
            changed = true;
        }

        if (SyncTopLeftReveal()) changed = true;
        if (UpdateFold()) changed = true;
        if (changed) Bump();

        SyncSplitWindows();

        var s = _options.Surface();
        var dpr = s?.Tree.Scale ?? 1.0;

        for (var i = 0; i < _count; i++)
        {
            var win = WindowOf(i);
            var cell = _cells[i];
            if (PictureOf(i) is { } pic)
            {
                var snapped = UiPaint.SnapRect(pic.X, pic.Y, pic.Width, pic.Height, dpr);
                var w = Math.Max(0, (int)Math.Round(snapped.Width));
                var h = Math.Max(0, (int)Math.Round(snapped.Height));
                if (w > 0 && h > 0)
                {
                    var sizeKey = new SizeSyncKey(win, w, h);
                    _app.Sync($"size:{win}", "render.set_window_size", in sizeKey, static k => new JsonObject
                    {
                        ["window"] = k.Window,
                        ["width"] = k.Width,
                        ["height"] = k.Height,
                    });
                }
            }

            if (cell.Camera is null && !cell.ReadingCamera)
            {
                if (i == 0 || _cells[0].Camera is null)
                {
                    cell.ReadingCamera = true;
                    EditorAsync.Track(ReadCameraAsync(i), "viewport.read_camera");
                }
                else if (_cells[0].Camera is { } mainCam)
                {
                    cell.Camera = CameraMath.Preset(mainCam, CellPresets[i - 1]);
                    cell.Stale = false;
                    Bump();
                }
            }

            if (_gesture?.Kind == GestureKind.Fly && _gesture.Cell == i && cell.Camera is { } flyCam && s is not null)
            {
                var keys = s.State.PressedKeys;
                // The first frame after an idle gap has dt 0, so a held key asks for frames, not only a move.
                if (StepFly(flyCam, keys, 1.0) != flyCam)
                {
                    cell.Camera = StepFly(flyCam, keys, dt);
                    _options.RequestFrame();
                }
            }

            if (cell.Camera is { } activeCam)
            {
                var camKey = CameraSyncKey.From(win, activeCam);
                _app.Sync($"camera:{win}", "render.set_view_override", in camKey, _ => new JsonObject
                {
                    ["window"] = win,
                    ["override"] = CameraMath.ViewOverrideJson(activeCam),
                });
            }

            var modeKey = new ModeSyncKey(win, cell.Mode);
            _app.Sync($"mode:{win}", "render.set_view_mode", in modeKey, static k => new JsonObject
            {
                ["window"] = k.Window,
                ["mode"] = k.Mode,
            });

            var gridKey = new GridSyncKey(win, _show.Grid);
            _app.Sync($"grid:{win}", "render.set_grid", in gridKey, static k => new JsonObject
            {
                ["window"] = k.Window,
                ["grid"] = k.Visible,
            });

            if (_theme is { } theme)
            {
                var bottom = i == _focused ? (_foldShort ? CompassShortSize : FrameStatsOverlay.CompassSize) : 0.0;
                var screenKey = new ScreenLayoutSyncKey(win, dpr, theme.Size.Toolbar, bottom);
                _app.Sync($"screen:{win}", "render.set_screen_layout", in screenKey,
                    k => FrameStatsOverlay.ScreenLayout(theme, k.Scale, k.Window, k.Bottom));
            }
        }

        SyncHighlights();
        SyncGizmos(now, dpr);
        SyncVolumes();
        SyncStats(now);
    }

    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        FollowPlayState(bump: false);
        _theme = ctx.Tokens;

        var gap = ctx.Tokens.Size.Island.Gap;
        var builtCells = new UiNode[_count];
        for (var i = 0; i < _count; i++) builtCells[i] = BuildCell(ctx, i);

        static UiNode Row(IReadOnlyList<UiNode> children, string key, double g) => new()
        {
            Key = key,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                Gap = g,
                FlexGrow = 1.0,
                FlexBasis = 0.0,
                MinHeight = 0.0,
            },
            Children = children,
        };

        return new UiNode
        {
            Key = "viewport",
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Column,
                Gap = gap,
                FlexGrow = 1.0,
                MinHeight = 0.0,
            },
            Children = _count == 4
                ? [Row([builtCells[0], builtCells[1]], "row-0", gap), Row([builtCells[2], builtCells[3]], "row-1", gap)]
                : [Row(builtCells, "row-0", gap)],
        };
    }

    public void Register(EditorCommandRegistry commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        _registry = commands;

        foreach (var (id, icon, titleKey, hintKey) in Tools)
        {
            var captured = id;
            commands.Register(new EditorCommand(
                $"tool.{captured}",
                m => m.Get("viewport", titleKey),
                (_, _) =>
                {
                    _tool = captured;
                    Bump();
                    return Task.FromResult<JsonNode?>(null);
                })
            {
                Icon = icon,
                Description = m => m.Get("viewport", hintKey),
                Checked = _ => string.Equals(_tool, captured, StringComparison.Ordinal),
            });
        }

        commands.Register(new EditorCommand(
            "viewport.toggle-space",
            m => m.Get(I18nKeys.ViewportUseLocalSpace),
            (_, args) =>
            {
                if (args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["space"], out var sp))
                    _space = sp == "local" ? GizmoSpace.Local : GizmoSpace.World;
                else
                    _space = _space == GizmoSpace.Local ? GizmoSpace.World : GizmoSpace.Local;
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["space"] = JsonSchemaValidator.EnumSchema("world", "local"),
            }),
            Checked = _ => _space == GizmoSpace.Local,
        });

        commands.Register(new EditorCommand(
            "viewport.toggle-pivot",
            m => m.Get(I18nKeys.ViewportPivotActive),
            (_, args) =>
            {
                var nextActive = args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["active"], out var a)
                    ? a
                    : _pivot != GizmoPivot.Active;
                _pivot = nextActive ? GizmoPivot.Active : GizmoPivot.Center;
                _options.RequestFrame();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["active"] = JsonSchemaValidator.BoolSchema(),
            }),
            Checked = _ => _pivot == GizmoPivot.Active,
        });

        RegisterSnapToggle(commands, "viewport.toggle-snap", "snap", _snap);
        RegisterSnapToggle(commands, "viewport.toggle-angle-snap", "angleSnap", _angleSnap);

        RegisterStepCommand(
            commands,
            "viewport.snap-step",
            "snapStep",
            _snap,
            SettingsModal.SnapSteps,
            static (m, v) => m.Format(I18nKeys.ViewportMeters, ("value", FormatNumber(v))));

        RegisterStepCommand(
            commands,
            "viewport.angle-snap-step",
            "angleSnapStep",
            _angleSnap,
            SettingsModal.AngleSteps,
            static (m, v) => m.Format(I18nKeys.ViewportDegrees, ("value", FormatNumber(v))));

        var viewNames = new List<string>(1 + CameraMath.Presets.Length) { "perspective" };
        foreach (var p in CameraMath.Presets) viewNames.Add(p.Id);

        commands.Register(new EditorCommand(
            "viewport.view",
            m => m.Get(I18nKeys.ViewportSetView),
            (_, args) =>
            {
                if (args is JsonObject obj && JsonNodeHelpers.TryGetString(obj["view"], out var v))
                    SetView(v);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["view"] = JsonSchemaValidator.EnumSchema([.. viewNames]),
                },
                required: ["view"]),
            Ask = async ctx =>
            {
                var items = new List<QuickPickItem<JsonNode>>(viewNames.Count)
                {
                    new("perspective", new JsonObject { ["view"] = "perspective" }, m => m.Get(I18nKeys.ViewportPerspective)),
                };
                foreach (var p in CameraMath.Presets)
                {
                    var pid = p.Id;
                    var tk = p.TitleKey;
                    items.Add(new(pid, new JsonObject { ["view"] = pid }, m => m.Get("viewport", tk)));
                }
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonNode>(
                    m => m.Get(I18nKeys.ViewportSearchViews),
                    items));
                return (picked, value);
            },
        });

        foreach (var preset in CameraMath.Presets)
        {
            var pId = preset.Id;
            var cmdKey = preset.CommandKey;
            commands.Register(new EditorCommand(
                $"viewport.view-{pId}",
                m => m.Get("viewport", cmdKey),
                (_, _) =>
                {
                    SetView(pId);
                    return Task.FromResult<JsonNode?>(null);
                }));
        }

        commands.Register(new EditorCommand(
            "viewport.toggle-projection",
            m => m.Get(I18nKeys.ViewportToggleProjection),
            (_, _) =>
            {
                UpdateFocused(c => c with
                {
                    Projection = c.Projection == CameraProjection.Perspective
                        ? CameraProjection.Orthographic
                        : CameraProjection.Perspective,
                });
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Checked = _ => FocusedCamera()?.Projection == CameraProjection.Orthographic,
        });

        commands.Register(new EditorCommand(
            "viewport.frame-selection",
            m => m.Get(I18nKeys.ViewportFrameSelection),
            async (_, _) =>
            {
                await FrameBoxAsync(ResolvedEntities(_options.Selection.Current.Ids));
                return null;
            }));

        commands.Register(new EditorCommand(
            "viewport.frame-all",
            m => m.Get(I18nKeys.ViewportFrameAll),
            async (_, _) =>
            {
                await FrameBoxAsync(_app.Cache.Hierarchy);
                return null;
            }));

        commands.Register(new EditorCommand(
            "viewport.set-camera",
            m => m.Get(I18nKeys.ViewportSetCamera),
            (_, args) =>
            {
                var obj = (JsonObject)args!;
                var trans = ReadDoubleList(obj["translation"]);
                var rot = obj["rotation"] is not null ? ReadDoubleList(obj["rotation"]) : null;
                if (trans is null || trans.Length != 3 || (rot is not null && rot.Length != 4))
                    throw new InvalidOperationException("translation takes 3 numbers and rotation 4.");
                var idx = JsonNodeHelpers.TryGetInt64(obj["cell"], out var ci) ? (int)ci : _focused;
                if (idx < 0 || idx >= _count)
                    throw new InvalidOperationException($"The Viewport has no cell {idx}.");
                var cam = _cells[idx].Camera;
                if (cam is null)
                    throw new InvalidOperationException("The Viewport has not read main's camera yet.");

                var posed = CameraMath.FromPose(
                    cam,
                    new Vec3D(trans[0], trans[1], trans[2]),
                    rot ?? CameraMath.RotationOf(cam).ToArray());

                var proj = posed.Projection;
                if (JsonNodeHelpers.TryGetString(obj["projection"], out var pStr))
                    proj = pStr == "orthographic" ? CameraProjection.Orthographic : CameraProjection.Perspective;
                var fovY = JsonNodeHelpers.TryGetDouble(obj["fovY"], out var fv) ? fv : posed.FovY;
                var dist = JsonNodeHelpers.TryGetDouble(obj["distance"], out var dv) ? dv : posed.Distance;
                var speed = JsonNodeHelpers.TryGetDouble(obj["speed"], out var sv) ? ClampSpeed(sv) : posed.Speed;

                SetCamera(idx, posed with { Projection = proj, FovY = fovY, Distance = dist, Speed = speed });
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["cell"] = JsonSchemaValidator.IntegerSchema(),
                    ["translation"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.NumberSchema()),
                    ["rotation"] = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.NumberSchema()),
                    ["projection"] = JsonSchemaValidator.EnumSchema("perspective", "orthographic"),
                    ["fovY"] = JsonSchemaValidator.NumberSchema(),
                    ["distance"] = JsonSchemaValidator.NumberSchema(),
                    ["speed"] = JsonSchemaValidator.NumberSchema(),
                },
                required: ["translation"]),
        });

        var modeNames = SettingsModal.ViewModes.Select(static v => v.Mode).ToArray();
        commands.Register(new EditorCommand(
            "viewport.view-mode",
            m => m.Get(I18nKeys.ViewportViewMode),
            (_, args) =>
            {
                var obj = (JsonObject)args!;
                if (JsonNodeHelpers.TryGetString(obj["mode"], out var mode))
                {
                    _cells[_focused].Mode = mode;
                    _defaultMode = mode;
                    Remember("viewMode", JsonValue.Create(mode));
                    Bump();
                }
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["mode"] = JsonSchemaValidator.EnumSchema(modeNames),
                },
                required: ["mode"]),
            Ask = async ctx =>
            {
                var items = new List<QuickPickItem<JsonNode>>(SettingsModal.ViewModes.Length);
                foreach (var (mode, msgKey) in SettingsModal.ViewModes)
                {
                    var cm = mode;
                    var ck = msgKey;
                    items.Add(new(cm, new JsonObject { ["mode"] = cm }, m => m.Get("viewport", ck)));
                }
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonNode>(
                    m => m.Get(I18nKeys.ViewportSearchViewModes),
                    items,
                    ActiveId: _cells[_focused].Mode));
                return (picked, value);
            },
        });

        foreach (var (flag, titleKey) in ShowFlags)
        {
            var cf = flag;
            var tk = titleKey;
            commands.Register(new EditorCommand(
                $"viewport.toggle-{cf}",
                m => m.Get("viewport", tk),
                (_, args) =>
                {
                    var next = args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["visible"], out var vis)
                        ? vis
                        : !GetShowFlag(cf);
                    SetShowFlag(cf, next);
                    Remember(cf, JsonValue.Create(next));
                    if (cf == "stats" && next && !StatGroups.All.Any(_stats.Has))
                    {
                        _stats.Set(StatGroups.Unit, true);
                        Remember("statGroups", _stats.ToJson());
                    }
                    Bump();
                    return Task.FromResult<JsonNode?>(null);
                })
            {
                ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["visible"] = JsonSchemaValidator.BoolSchema(),
                }),
                Checked = _ => GetShowFlag(cf),
            });
        }

        foreach (var group in StatGroups.All)
        {
            var g = group;
            commands.Register(new EditorCommand(
                $"viewport.stat-{g}",
                m => m.Get("viewport", StatTitleKey(g)),
                (_, args) =>
                {
                    var next = args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["visible"], out var vis)
                        ? vis
                        : !_stats.Has(g);
                    _stats.Set(g, next);
                    Remember("statGroups", _stats.ToJson());
                    // Like Show Stats: on with the first group, off with the last.
                    var anyShown = StatGroups.All.Any(_stats.Has);
                    if (anyShown != _show.Stats && (next || !anyShown))
                    {
                        _show.Stats = anyShown;
                        Remember("stats", JsonValue.Create(anyShown));
                    }
                    Bump();
                    return Task.FromResult<JsonNode?>(null);
                })
            {
                ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["visible"] = JsonSchemaValidator.BoolSchema(),
                }),
                Checked = _ => _stats.Has(g),
            });
        }

        commands.Register(new EditorCommand(
            "viewport.stat-none",
            m => m.Get(I18nKeys.ViewportStatNone),
            (_, _) =>
            {
                _stats.Clear();
                Remember("statGroups", _stats.ToJson());
                _show.Stats = false;
                Remember("stats", JsonValue.Create(false));
                Bump();
                return Task.FromResult<JsonNode?>(null);
            }));

        commands.Register(new EditorCommand(
            "viewport.camera-speed",
            m => m.Get(I18nKeys.ViewportSetCameraSpeed),
            (_, args) =>
            {
                var obj = (JsonObject)args!;
                var speed = JsonNodeHelpers.TryGetDouble(obj["speed"], out var s) ? s : 0.0;
                if (!(speed > 0.0))
                    throw new InvalidOperationException($"The speed must be above 0, not {FormatNumber(speed)}.");
                _defaultSpeed = ClampSpeed(speed);
                for (var i = 0; i < _cells.Length; i++)
                {
                    if (_cells[i].Camera is { } cam)
                        SetCamera(i, cam with { Speed = _defaultSpeed });
                }
                Remember("cameraSpeed", JsonValue.Create(_defaultSpeed));
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["speed"] = JsonSchemaValidator.NumberSchema(),
                },
                required: ["speed"]),
        });

        commands.Register(new EditorCommand(
            "viewport.cells",
            m => m.Get(I18nKeys.ViewportCells),
            (_, args) =>
            {
                var obj = (JsonObject)args!;
                var next = JsonNodeHelpers.TryGetInt64(obj["count"], out var c) ? (int)c : 1;
                SetCells(next);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            // During Play the viewport is the Play App's single viewport Window.
            Enabled = _ => IsPlaying ? static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying) : null,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["count"] = new JsonObject { ["enum"] = new JsonArray(1, 2, 4) },
                },
                required: ["count"]),
            Ask = async ctx =>
            {
                var items = CellCounts.Select(n => new QuickPickItem<JsonNode>(
                    n.ToString(CultureInfo.InvariantCulture),
                    new JsonObject { ["count"] = n },
                    m => m.Format(I18nKeys.ViewportCellCount, ("count", n)))).ToArray();
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonNode>(
                    m => m.Get(I18nKeys.ViewportSearchViews),
                    items,
                    ActiveId: _count.ToString(CultureInfo.InvariantCulture)));
                return (picked, value);
            },
        });

        commands.Register(new EditorCommand(
            "viewport.focus-cell",
            m => m.Get(I18nKeys.ViewportFocusCell),
            (_, args) =>
            {
                var obj = (JsonObject)args!;
                var cell = JsonNodeHelpers.TryGetInt64(obj["cell"], out var c) ? (int)c : -1;
                if (cell < 0 || cell >= _count)
                    throw new InvalidOperationException($"The Viewport has no cell {cell}.");
                if (_focused != cell)
                {
                    _focused = cell;
                    ClearTopLeftReveal();
                }
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["cell"] = JsonSchemaValidator.IntegerSchema(min: 0),
                },
                required: ["cell"]),
        });

        commands.Register(new EditorCommand(
            "viewport.upscaling",
            m => m.Get(I18nKeys.CommandsViewportUpscaling),
            async (ctx, args) =>
            {
                var obj = args as JsonObject ?? new JsonObject();
                var current = _options.Feed.Upscaling;
                var asked = new JsonObject
                {
                    ["window"] = JsonNodeHelpers.TryGetString(obj["window"], out var w) ? w : "main",
                    ["enabled"] = JsonNodeHelpers.TryGetBool(obj["enabled"], out var en) ? en : (current?.Enabled ?? true),
                    ["backend"] = JsonNodeHelpers.TryGetString(obj["backend"], out var bk) ? bk : (current?.Backend ?? "auto"),
                    ["quality"] = JsonNodeHelpers.TryGetString(obj["quality"], out var ql) ? ql : (current?.Quality ?? "quality"),
                };
                if (JsonNodeHelpers.TryGetDouble(obj["renderScale"], out var rs))
                    asked["renderScale"] = rs;
                if (JsonNodeHelpers.TryGetDouble(obj["sharpness"], out var sh))
                    asked["sharpness"] = sh;

                try
                {
                    await ctx.CallAsync(_options.Main.Id, "render.set_upscaling", asked);
                    _requestedUpscaling = (JsonObject)asked.DeepClone();
                    _upscalingError = null;
                }
                catch (Exception ex)
                {
                    _upscalingError = ex.Message;
                    throw;
                }
                finally
                {
                    if (_options.PullFeed is not null)
                    {
                        try { await _options.PullFeed(); }
                        catch (Exception ex) { EditorAsync.ReportIfUnexpected("viewport.pull_feed", ex); }
                    }
                    Bump();
                }
                return null;
            })
        {
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["window"] = JsonSchemaValidator.StringSchema(),
                ["enabled"] = JsonSchemaValidator.BoolSchema(),
                ["backend"] = JsonSchemaValidator.EnumSchema([.. SettingsModal.UpscalerChoices]),
                ["quality"] = JsonSchemaValidator.EnumSchema([.. SettingsModal.UpscaleQualities]),
                ["renderScale"] = JsonSchemaValidator.NumberSchema(),
                ["sharpness"] = JsonSchemaValidator.NumberSchema(),
            }),
        });
    }

    private void RegisterSnapToggle(EditorCommandRegistry commands, string id, string titleKey, SnapAxis target)
    {
        commands.Register(new EditorCommand(
            id,
            m => m.Get("viewport", titleKey),
            (_, args) =>
            {
                target.Enabled = args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["enabled"], out var en)
                    ? en
                    : !target.Enabled;
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["enabled"] = JsonSchemaValidator.BoolSchema(),
            }),
            Checked = _ => target.Enabled,
        });
    }

    private void RegisterStepCommand(
        EditorCommandRegistry commands,
        string id,
        string titleKey,
        SnapAxis target,
        ImmutableArray<double> steps,
        Func<MessageCatalog, double, string> formatLabel)
    {
        commands.Register(new EditorCommand(
            id,
            m => m.Get("viewport", titleKey),
            (_, args) =>
            {
                var obj = (JsonObject)args!;
                var step = JsonNodeHelpers.TryGetDouble(obj["step"], out var st) ? st : 0.0;
                if (!(step > 0.0))
                    throw new InvalidOperationException($"The step must be above 0, not {FormatNumber(step)}.");
                target.Step = step;
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["step"] = JsonSchemaValidator.NumberSchema(),
                },
                required: ["step"]),
            Ask = async ctx =>
            {
                var items = steps.Select(step => new QuickPickItem<JsonNode>(
                    FormatNumber(step),
                    new JsonObject { ["step"] = step },
                    m => formatLabel(m, step))).ToArray();
                var (picked, value) = await ctx.QuickPickAsync(new QuickPickSpec<JsonNode>(
                    m => m.Get(I18nKeys.ViewportSearchSteps),
                    items,
                    ActiveId: FormatNumber(target.Step)));
                return (picked, value);
            },
        });
    }

    // ---- UI Construction ----

    private UiNode BuildCell(BuildContext ctx, int index)
    {
        var t = ctx.Tokens;
        var m = ctx.Messages;
        var win = WindowOf(index);
        var cell = _cells[index];
        var isFocused = index == _focused;
        var play = _options.Play();
        var playOutline = PlayEdge(t, play);
        var cellOutline = _count > 1 && isFocused && playOutline is null
            ? new UiOutline(t.Stroke.Hairline, -t.Stroke.Hairline, t.Color.Accent.Base)
            : playOutline;

        var overlays = new List<UiNode>(8)
        {
            new()
            {
                Key = $"viewport-picture-{index}",
                Role = UiRole.Image,
                Name = m.Get(I18nKeys.PanelsViewport),
                Focusable = true,
                DefaultFocus = index == 0,
                Image = new UiImage(UiImageSource.FromWindowTexture(_app.Id, win), UiImageFit.Fill),
                Drop = _options.Drop?.Invoke(index),
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Top = 0.0,
                    Right = 0.0,
                    Bottom = 0.0,
                    Left = 0.0,
                },
                OnPointerDown = e => OnPointerDown(index, e),
                OnPointerMove = e => OnPointerMove(index, e),
                OnDrag = e => OnPointerDrag(index, e),
                OnPointerUp = e => OnPointerUp(index, e),
                OnPointerCancel = OnPointerCancel,
                OnPointerLeave = () =>
                {
                    if (_hoveredEntity.HasValue) _hoveredEntity = null;
                    if (_hotCell == index) { _hotHandle = null; _hotCell = -1; }
                },
                OnCapturePress = e =>
                {
                    if (e.Button == 2 && _grab is not null)
                    {
                        e.Stop();
                        EditorAsync.Track(CancelGrabAsync(), "viewport.cancel_grab");
                    }
                },
                OnWheel = e => OnWheel(index, e),
            },
        };

        if (isFocused)
        {
            var topLeft = new List<UiNode>(2) { WithTopLeftFocus(BuildToolsGroup(ctx, _foldNarrow)) };
            if (!_foldNarrow) topLeft.Add(WithTopLeftFocus(BuildSnappingGroup(ctx)));
            overlays.Add(BuildTopLeftChrome(t, topLeft));

            var topRight = new List<UiNode>(3);
            topRight.AddRange(BuildWarningMarkers(ctx));
            if (!_foldMid) topRight.Add(BuildCameraGroup(ctx));
            topRight.Add(BuildDisplayGroup(ctx));
            overlays.Add(new UiNode
            {
                Key = "top-right",
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Right = FrameStatsOverlay.ChromeInset,
                    Top = FrameStatsOverlay.ChromeInset,
                    FlexDirection = FlexDirection.Row,
                    Gap = 6.0,
                },
                Children = topRight,
            });

            if (BuildCompass(ctx, cell.Camera) is { } compass)
                overlays.Add(compass);

            var statsTop = FrameStatsOverlay.ChromeInset + t.Size.Toolbar + FrameStatsOverlay.ChromeInset;
            var statsBottom = 2.0 * FrameStatsOverlay.ChromeInset + (_foldShort ? CompassShortSize : FrameStatsOverlay.CompassSize);
            overlays.AddRange(StatsOverlay.BuildPlaced(t, m, _foldShort, statsTop, statsBottom, _statsSize.Width, _statsSize.Height));

            if (_gesture?.Kind == GestureKind.Fly && _gesture.Cell == index)
            {
                overlays.Add(new UiNode
                {
                    Key = "fly-hint",
                    PointerEvents = UiPointerEvents.None,
                    Style = new UiStyle
                    {
                        Position = PositionMode.Absolute,
                        Left = FrameStatsOverlay.ChromeInset,
                        Bottom = FrameStatsOverlay.ChromeInset,
                        Padding = Edges.Symmetric(4.0, 8.0),
                        Radius = t.Radius.Sm,
                        Background = t.Color.Viewport.Chrome,
                        Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
                        Color = t.Color.Text.Secondary,
                    },
                    Text = new UiText(m.Get(I18nKeys.ViewportFlyHint), EditorControls.TextStyleOf(t.Type.Caption)),
                });
            }
        }
        else
        {
            var label = m.Format(I18nKeys.ViewportCellLabel,
                ("view", ViewTitle(m, cell.Camera)),
                ("mode", ViewModeTitle(m, cell.Mode)));
            overlays.Add(new UiNode
            {
                Key = "cell-label",
                PointerEvents = UiPointerEvents.None,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = FrameStatsOverlay.ChromeInset,
                    Top = FrameStatsOverlay.ChromeInset,
                    Padding = Edges.Symmetric(2.0, 6.0),
                    Radius = t.Radius.Sm,
                    Background = t.Color.Viewport.Chrome,
                    Color = t.Color.Text.Secondary,
                },
                Text = new UiText(label, EditorControls.TextStyleOf(t.Type.Caption)),
            });
        }

        if (_gesture is { Kind: GestureKind.Marquee } mq && mq.Cell == index && PictureOf(index) is { } mPic)
        {
            var x0 = Math.Min(mq.StartX, mq.CurrentX) - mPic.X;
            var y0 = Math.Min(mq.StartY, mq.CurrentY) - mPic.Y;
            var w = Math.Abs(mq.CurrentX - mq.StartX);
            var h = Math.Abs(mq.CurrentY - mq.StartY);
            overlays.Add(new UiNode
            {
                Key = "marquee",
                PointerEvents = UiPointerEvents.None,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = x0,
                    Top = y0,
                    Width = w,
                    Height = h,
                    Background = t.Color.Accent.Base with { A = 0.16 },
                    Border = new UiBorder(t.Stroke.Hairline, t.Color.Accent.Base),
                },
            });
        }

        return new UiNode
        {
            Key = $"viewport-cell-{index}",
            Style = new UiStyle
            {
                Position = PositionMode.Relative,
                FlexGrow = 1.0,
                FlexBasis = 0.0,
                MinWidth = 0.0,
                MinHeight = 0.0,
                Radius = t.Size.Island.Radius,
                Overflow = OverflowMode.Clip,
                Outline = cellOutline,
            },
            Children = overlays,
        };
    }

    private UiNode BuildTopLeftChrome(DesignTokens t, IReadOnlyList<UiNode> groups)
    {
        var revealed = IsTopLeftRevealed;
        var barTop = revealed ? FrameStatsOverlay.ChromeInset : -(t.Size.Toolbar + TopLeftRetractClearance);
        var children = new List<UiNode>(2);
        if (!revealed)
        {
            children.Add(new UiNode
            {
                Key = "top-left-peek",
                PointerEvents = UiPointerEvents.None,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = 0.0,
                    Top = TopLeftPeekTop,
                    Width = TopLeftPeekWidth,
                    Height = TopLeftPeekHeight,
                    Radius = TopLeftPeekHeight * 0.5,
                    Background = t.Color.Viewport.Chrome,
                    Border = new UiBorder(t.Stroke.Hairline, t.Color.Border.Default),
                },
            });
        }
        children.Add(new UiNode
        {
            Key = "top-left-bar",
            LayoutTransition = true,
            PointerEvents = revealed ? null : UiPointerEvents.None,
            Style = new UiStyle
            {
                FlexDirection = FlexDirection.Row,
                Gap = 6.0,
                FlexShrink = 0.0,
                Margin = new Edges(barTop, 0.0, 0.0, 0.0),
            },
            Children = groups,
        });
        return new UiNode
        {
            Key = "top-left",
            OnPointerEnter = () => SetTopLeftHovered(true),
            OnPointerLeave = () => SetTopLeftHovered(false),
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = FrameStatsOverlay.ChromeInset,
                Top = 0.0,
                Height = revealed
                    ? FrameStatsOverlay.ChromeInset + t.Size.Toolbar + TopLeftBottomSlop
                    : TopLeftHotZoneHeight,
                FlexDirection = FlexDirection.Column,
                AlignItems = AlignItems.Start,
            },
            Children = children,
        };
    }

    private UiNode WithTopLeftFocus(UiNode group)
    {
        if (group.Children is not { Count: > 0 } items) return group;
        var wrapped = new UiNode[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var child = items[i];
            var key = child.Key;
            if (string.IsNullOrEmpty(key))
            {
                wrapped[i] = child;
                continue;
            }
            var prevFocus = child.OnFocus;
            var prevBlur = child.OnBlur;
            wrapped[i] = child with
            {
                OnFocus = () =>
                {
                    prevFocus?.Invoke();
                    SetTopLeftFocused(key, true);
                },
                OnBlur = () =>
                {
                    prevBlur?.Invoke();
                    SetTopLeftFocused(key, false);
                },
            };
        }
        return group with { Children = wrapped };
    }

    private void SetTopLeftHovered(bool hovered)
    {
        if (hovered && _options.Surface()?.State.Drag is not null) return;
        var wasRevealed = IsTopLeftRevealed;
        _topLeftHovered = hovered;
        if (!hovered && _topLeftFocusedKey is not null &&
            _options.Surface()?.State.Modality != UiInputModality.Keyboard)
        {
            _topLeftFocusedKey = null;
        }
        if (IsTopLeftRevealed != wasRevealed) Bump();
    }

    private void SetTopLeftFocused(string key, bool focused)
    {
        if (focused)
        {
            if (_options.Surface()?.State.Modality != UiInputModality.Keyboard)
            {
                var prev = IsTopLeftRevealed;
                _topLeftFocusedKey = null;
                if (IsTopLeftRevealed != prev) Bump();
                return;
            }
            if (string.Equals(_topLeftFocusedKey, key, StringComparison.Ordinal)) return;
            var wasRevealed = IsTopLeftRevealed;
            _topLeftFocusedKey = key;
            if (!wasRevealed) Bump();
        }
        else if (string.Equals(_topLeftFocusedKey, key, StringComparison.Ordinal))
        {
            _topLeftFocusedKey = null;
            if (!IsTopLeftRevealed) Bump();
        }
    }

    private bool SyncTopLeftReveal()
    {
        var s = _options.Surface();
        if (s is null) return false;
        var zone = FocusedTopLeftZone(s);
        if (zone is null) return ClearTopLeftReveal();

        var state = s.State;
        var wasRevealed = IsTopLeftRevealed;
        _topLeftHovered = state.Drag is null && state.Hovered.Contains(zone.Id);
        _topLeftFocusedKey = state.Modality == UiInputModality.Keyboard &&
                             state.FocusedId is { } fid &&
                             s.Tree.FindLayout(fid) is { } focusedLayout &&
                             IsDescendantOf(focusedLayout, zone)
            ? focusedLayout.Key
            : null;
        return IsTopLeftRevealed != wasRevealed;
    }

    private void ClearTopLeftSurfaceFocus()
    {
        var s = _options.Surface();
        if (s is null || s.State.FocusedId is not { } fid) return;
        var zone = FocusedTopLeftZone(s);
        if (zone is not null && s.Tree.FindLayout(fid) is { } focusedLayout && IsDescendantOf(focusedLayout, zone))
            s.Focus(null, UiInputModality.Pointer);
    }

    private LaidOutUiNode? FocusedTopLeftZone(UiSurface surface)
    {
        var cell = surface.Tree.FindKey($"viewport-cell-{_focused}");
        return cell is null ? null : surface.Tree.FindLayout($"{cell.Id}/top-left");
    }

    private static bool IsDescendantOf(LaidOutUiNode node, LaidOutUiNode ancestor)
    {
        for (var cur = node.Parent; cur is not null; cur = cur.Parent)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
        }
        return false;
    }

    private bool ClearTopLeftReveal()
    {
        var wasRevealed = IsTopLeftRevealed;
        _topLeftHovered = false;
        _topLeftFocusedKey = null;
        return wasRevealed;
    }

    private static bool IsToolsButtonKey(string key)
    {
        if (string.Equals(key, "more", StringComparison.Ordinal)) return true;
        foreach (var (id, _, _, _) in Tools)
        {
            if (key.Length == 5 + id.Length &&
                key.StartsWith("tool-", StringComparison.Ordinal) &&
                key.AsSpan(5).SequenceEqual(id.AsSpan()))
            {
                return true;
            }
        }
        return false;
    }

    private UiNode BuildToolsGroup(BuildContext ctx, bool includeMore)
    {
        var t = ctx.Tokens;
        var m = ctx.Messages;
        var children = new List<UiNode>(Tools.Length + (includeMore ? 1 : 0));
        foreach (var (id, icon, _, _) in Tools)
        {
            var cmdId = $"tool.{id}";
            children.Add(CommandButton(ctx, cmdId, $"tool-{id}", icon: icon, on: _tool == id));
        }
        if (includeMore)
        {
            children.Add(EditorControls.ChromeButton(t, new ChromeButtonSpec(
                Key: "more",
                Tooltip: new UiTooltip(m.Get(I18nKeys.ViewportMore)),
                Icon: IconName.More,
                OnClick: () => EditorAsync.Track(PickCommandAsync(
                [
                    "viewport.toggle-space",
                    "viewport.toggle-snap",
                    "viewport.snap-step",
                    "viewport.toggle-angle-snap",
                    "viewport.angle-snap-step",
                ],
                msg => msg.Get(I18nKeys.ViewportSearchCommands)), "viewport.pick_command"))));
        }
        return EditorControls.ChromeGroup(t, "tools", m.Get(I18nKeys.ViewportGroupTools), children);
    }

    private UiNode BuildSnappingGroup(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var m = ctx.Messages;
        var local = _space == GizmoSpace.Local;
        return EditorControls.ChromeGroup(t, "snapping", m.Get(I18nKeys.ViewportGroupSnapping),
        [
            CommandButton(ctx, "viewport.toggle-space", "space",
                icon: local ? IconName.SpaceLocal : IconName.SpaceWorld,
                label: m.Get(local ? I18nKeys.ViewportLocal : I18nKeys.ViewportWorld)),
            CommandButton(ctx, "viewport.toggle-snap", "snap",
                icon: IconName.Snap,
                on: _snap.Enabled,
                padding: new Edges(0, 2, 0, 8)),
            CommandButton(ctx, "viewport.snap-step", "snap-step",
                label: m.Format(I18nKeys.ViewportMeters, ("value", FormatNumber(_snap.Step))),
                chevron: true,
                padding: new Edges(0, 6, 0, 2)),
            CommandButton(ctx, "viewport.toggle-angle-snap", "angle-snap",
                icon: IconName.SnapAngle,
                on: _angleSnap.Enabled,
                padding: new Edges(0, 2, 0, 8)),
            CommandButton(ctx, "viewport.angle-snap-step", "angle-step",
                label: m.Format(I18nKeys.ViewportDegrees, ("value", FormatNumber(_angleSnap.Step))),
                chevron: true,
                padding: new Edges(0, 6, 0, 2)),
        ]);
    }

    private UiNode BuildCameraGroup(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var m = ctx.Messages;
        return EditorControls.ChromeGroup(t, "camera", m.Get(I18nKeys.ViewportGroupCamera),
        [
            CommandButton(ctx, "viewport.view", "view",
                label: ViewTitle(m, FocusedCamera()),
                chevron: true),
        ]);
    }

    private UiNode BuildDisplayGroup(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var m = ctx.Messages;
        var mode = _cells[_focused].Mode;
        return EditorControls.ChromeGroup(t, "display", m.Get(I18nKeys.ViewportGroupDisplay),
        [
            CommandButton(ctx, "viewport.view-mode", "view-mode",
                label: ViewModeTitle(m, mode),
                chevron: true),
            EditorControls.ChromeButton(t, new ChromeButtonSpec(
                Key: "show",
                Icon: IconName.ShowFlags,
                Chevron: true,
                Tooltip: new UiTooltip(m.Get(I18nKeys.ViewportShow)),
                OnClick: () => EditorAsync.Track(PickCommandAsync(
                    ShowFlags.Select(static f => $"viewport.toggle-{f.Flag}")
                        .Concat(StatGroups.All.Select(static g => $"viewport.stat-{g}"))
                        .Append("viewport.stat-none")
                        .ToArray(),
                    msg => msg.Get(I18nKeys.ViewportSearchCommands)), "viewport.pick_show"))),
            CommandButton(ctx, "viewport.cells", "cells",
                icon: IconName.ViewportCells,
                chevron: true),
        ]);
    }

    private List<UiNode> BuildWarningMarkers(BuildContext ctx)
    {
        var t = ctx.Tokens;
        var m = ctx.Messages;
        var buttons = new List<UiNode>(2);
        if (_options.Feed.Gpu is { Software: true } gpu)
        {
            buttons.Add(EditorControls.ChromeButton(t, new ChromeButtonSpec(
                Key: "software",
                Icon: IconName.Warning,
                Color: t.Color.Status.Warning,
                Tooltip: new UiTooltip(
                    m.Get(I18nKeys.ViewportSoftwareTitle),
                    Description: m.Format(I18nKeys.ViewportSoftwareHint, ("name", gpu.Name))),
                OnClick: static () => { })));
        }
        if (_options.Feed.MissingUpscaler is { } missing)
        {
            buttons.Add(EditorControls.ChromeButton(t, new ChromeButtonSpec(
                Key: "upscaler",
                Icon: IconName.Warning,
                Color: t.Color.Status.Warning,
                Tooltip: new UiTooltip(
                    m.Get(I18nKeys.ViewportUpscalerTitle),
                    Description: m.Format(I18nKeys.ViewportUpscalerHint, ("name", missing.ToUpperInvariant()))),
                OnClick: static () => { })));
        }
        if (buttons.Count == 0) return [];
        return [EditorControls.ChromeGroup(t, "warnings", m.Get(I18nKeys.ViewportGroupWarnings), buttons)];
    }

    private UiNode? BuildCompass(BuildContext ctx, EditorCamera? camera)
    {
        if (camera is null) return null;
        var t = ctx.Tokens;
        var m = ctx.Messages;
        var size = _foldShort ? CompassShortSize : FrameStatsOverlay.CompassSize;
        var c = size * 0.5;
        var r = c - 10.0;
        var forward = CameraMath.ForwardOf(camera);
        var right = CameraMath.RightOf(camera);
        var up = CameraMath.UpOf(camera);

        (string Letter, Vec3D Dir, UiColor Color, string PosView, string NegView)[] axes =
        [
            ("X", Vec3D.UnitX, t.Color.Gizmo.X, "right", "left"),
            ("Y", Vec3D.UnitY, t.Color.Gizmo.Y, "top", "bottom"),
            ("Z", Vec3D.UnitZ, t.Color.Gizmo.Z, "front", "back"),
        ];

        var ends = new List<(string Letter, bool Positive, UiColor Color, double X, double Y, double Depth, string View)>(6);
        foreach (var (letter, dir, color, posView, negView) in axes)
        {
            foreach (var sign in new[] { 1.0, -1.0 })
            {
                var pos = sign > 0.0;
                ends.Add((
                    letter,
                    pos,
                    color,
                    c + sign * Vec3D.Dot(dir, right) * r,
                    c - sign * Vec3D.Dot(dir, up) * r,
                    -sign * Vec3D.Dot(dir, forward),
                    pos ? posView : negView));
            }
        }
        ends.Sort(static (a, b) => a.Depth.CompareTo(b.Depth));

        void Turn(UiDragEvent e)
        {
            if (_cells[_focused].Camera is { } at)
                SetCamera(_focused, CameraMath.Orbit(at, -e.Dx * TurnRadPerPx, -e.Dy * TurnRadPerPx));
        }

        var lines = new List<UiVectorStroke>(3);
        var children = new List<UiNode>(6);
        foreach (var e in ends)
        {
            if (e.Positive)
            {
                lines.Add(new UiVectorStroke(
                    [(c, c), (c + (e.X - c) * 0.7, c + (e.Y - c) * 0.7)],
                    Width: 2.0,
                    Color: e.Color));
            }
            var radius = e.Positive ? 7.5 : 5.0;
            var viewId = e.View;
            var cmdKey = CameraMath.Presets.First(p => p.Id == viewId).CommandKey;
            children.Add(new UiNode
            {
                Key = $"{(e.Positive ? string.Empty : "-")}{e.Letter}",
                Role = UiRole.Button,
                Name = m.Get("viewport", cmdKey),
                OnClick = _ => RunCommand($"viewport.view-{viewId}"),
                OnDrag = Turn,
                Style = new UiStyle
                {
                    Position = PositionMode.Absolute,
                    Left = e.X - radius,
                    Top = e.Y - radius,
                    Width = radius * 2.0,
                    Height = radius * 2.0,
                    Radius = radius,
                    AlignItems = AlignItems.Center,
                    JustifyContent = JustifyContent.Center,
                    Color = CompassInk,
                    Background = e.Positive ? e.Color : null,
                    Border = e.Positive ? null : new UiBorder(1.5, e.Color),
                },
                Children = e.Positive
                    ?
                    [
                        new UiNode
                        {
                            Key = "letter",
                            Text = new UiText(e.Letter, new TextStyle("ui", 11.0, 12.0, 600.0), Verbatim: true),
                        },
                    ]
                    : null,
            });
        }

        return new UiNode
        {
            Key = "compass",
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Right = FrameStatsOverlay.ChromeInset,
                Bottom = FrameStatsOverlay.ChromeInset,
                Width = size,
                Height = size,
            },
            OnDrag = Turn,
            VectorPaths = lines,
            Children = children,
        };
    }

    private UiNode CommandButton(
        BuildContext ctx,
        string id,
        string key,
        IconName? icon = null,
        string? label = null,
        bool chevron = false,
        bool? on = null,
        Edges? padding = null) =>
        EditorControls.ChromeButton(ctx.Tokens, new ChromeButtonSpec(
            Key: key,
            Tooltip: ctx.CommandTooltip(id),
            OnClick: () => RunCommand(id),
            Icon: icon,
            Label: label,
            Chevron: chevron,
            On: on,
            Padding: padding));

    // ---- Pointer / Wheel Interaction ----

    private void OnPointerDown(int cellIndex, UiPointerEvent e)
    {
        if (_focused != cellIndex)
        {
            _focused = cellIndex;
            ClearTopLeftReveal();
            Bump();
        }
        var alt = e.Modifiers.HasFlag(InputModifier.Alt);
        var shift = e.Modifiers.HasFlag(InputModifier.Shift);

        if (e.Button == 2 && !alt)
        {
            e.Capture(pointerLock: true);
            _gesture = StartGesture(GestureKind.Fly, cellIndex, e);
            Bump();
            return;
        }
        if (e.Button == 1 || (e.Button == 0 && alt && shift))
        {
            e.Capture();
            _gesture = StartGesture(GestureKind.Pan, cellIndex, e);
            return;
        }
        if (e.Button == 2 && alt)
        {
            e.Capture();
            _gesture = StartGesture(GestureKind.Dolly, cellIndex, e);
            return;
        }
        if (e.Button == 0 && alt)
        {
            e.Capture();
            var g = StartGesture(GestureKind.Orbit, cellIndex, e);
            g.Pivot = _cachedBoxCenter;
            _gesture = g;
            return;
        }
        if (e.Button == 0)
        {
            var handle = HitGizmoAt(cellIndex, e.X, e.Y);
            if (handle.HasValue && CurrentGizmoPlacement() is { } placement && LensOf(cellIndex) is { } lens &&
                PixelOf(cellIndex, e.X, e.Y) is { } px)
            {
                e.Capture();
                _gesture = StartGesture(GestureKind.Gizmo, cellIndex, e);
                EditorAsync.Track(BeginGrabAsync(cellIndex, placement, handle.Value, lens, px.X, px.Y, shift), "viewport.begin_grab");
                return;
            }
            e.Capture();
            _gesture = StartGesture(GestureKind.Select, cellIndex, e);
        }
    }

    private void OnPointerDrag(int cellIndex, UiDragEvent e)
    {
        var g = _gesture;
        if (g is null || g.Cell != cellIndex) return;
        var dx = e.Dx;
        var dy = e.Dy;
        if (dx == 0.0 && dy == 0.0) return;

        var cam = _cells[cellIndex].Camera;
        if (cam is null) return;
        switch (g.Kind)
        {
            case GestureKind.Fly:
                SetCamera(cellIndex, CameraMath.Look(cam, -dx * TurnRadPerPx, -dy * TurnRadPerPx));
                break;
            case GestureKind.Orbit:
                SetCamera(cellIndex, CameraMath.Orbit(cam, -dx * TurnRadPerPx, -dy * TurnRadPerPx, g.Pivot));
                break;
            case GestureKind.Pan when PictureOf(cellIndex) is { } pic && pic.Height > 0:
            {
                var mpp = (2.0 * cam.Distance * Math.Tan(cam.FovY * 0.5)) / pic.Height;
                SetCamera(cellIndex, CameraMath.Pan(cam, -dx * mpp, dy * mpp), rebuild: false);
                break;
            }
            case GestureKind.Dolly:
                SetCamera(cellIndex, CameraMath.Dolly(cam, (dx - dy) * cam.Distance * DragDollyFactor), rebuild: false);
                break;
        }
    }

    private void OnPointerMove(int cellIndex, UiPointerEvent e)
    {
        var g = _gesture;
        if (g is not null && g.Cell == cellIndex)
        {
            g.CurrentX = e.X;
            g.CurrentY = e.Y;
            switch (g.Kind)
            {
                case GestureKind.Select:
                    if (double.Hypot(e.X - g.StartX, e.Y - g.StartY) >= DragThresholdPx)
                    {
                        g.Kind = GestureKind.Marquee;
                        Bump();
                    }
                    break;
                case GestureKind.Marquee:
                    Bump();
                    break;
                case GestureKind.Gizmo when _grab is { Cancelled: false } grab:
                    DragGrab(grab, e.X, e.Y, e.Modifiers.HasFlag(InputModifier.Control));
                    break;
            }
            return;
        }

        // Hover hit-test against gizmo handles first, otherwise throttled render.pick outline.
        var hot = HitGizmoAt(cellIndex, e.X, e.Y);
        if (hot != _hotHandle || (hot.HasValue && _hotCell != cellIndex))
        {
            _hotHandle = hot;
            _hotCell = hot.HasValue ? cellIndex : -1;
            _options.RequestFrame();
        }
        if (hot.HasValue)
        {
            _hoveredEntity = null;
            return;
        }
        if (_show.Outline && !_pickingHover)
        {
            var now = Environment.TickCount64;
            if (now - _lastHoverPoll >= HoverPollMs)
            {
                _lastHoverPoll = now;
                _pickingHover = true;
                EditorAsync.Track(PollHoverAsync(cellIndex, e.X, e.Y), "viewport.poll_hover");
            }
        }
    }

    private void OnPointerUp(int cellIndex, UiPointerEvent e)
    {
        var g = _gesture;
        if (g is null || g.Cell != cellIndex) return;
        _gesture = null;

        switch (g.Kind)
        {
            case GestureKind.Fly:
                Bump();
                break;
            case GestureKind.Select:
                EditorAsync.Track(CompleteClickPickAsync(cellIndex, e.X, e.Y, g.Modifiers, g.ClickCount), "viewport.click_pick");
                break;
            case GestureKind.Marquee:
                Bump();
                EditorAsync.Track(CompleteMarqueePickAsync(cellIndex, g.StartX, g.StartY, e.X, e.Y, g.Modifiers), "viewport.marquee_pick");
                break;
            case GestureKind.Gizmo:
                ReleaseGrab();
                break;
        }
    }

    private void OnPointerCancel()
    {
        if (_grab is not null)
        {
            EditorAsync.Track(CancelGrabAsync(), "viewport.cancel_grab");
            return;
        }
        if (_gesture is not null)
        {
            var needBump = _gesture.Kind is GestureKind.Fly or GestureKind.Marquee;
            _gesture = null;
            if (needBump) Bump();
        }
    }

    private void OnWheel(int cellIndex, UiWheelEvent e)
    {
        e.Stop();
        var cam = _cells[cellIndex].Camera;
        if (cam is null || !double.IsFinite(e.Dy) || e.Dy == 0.0) return;

        var notches = Math.Clamp(e.Dy, -20.0, 20.0);
        if (_gesture?.Kind == GestureKind.Fly && _gesture.Cell == cellIndex)
        {
            var factor = Math.Pow(1.15, notches);
            _defaultSpeed = ClampSpeed(cam.Speed * factor);
            SetCamera(cellIndex, cam with { Speed = _defaultSpeed }, rebuild: false);
            return;
        }

        var meters = cam.Distance * (1.0 - Math.Pow(1.0 - WheelDollyFactor, notches));
        if (PictureOf(cellIndex) is { } pic && pic.Width > 0 && pic.Height > 0)
        {
            var u = ((e.X - pic.X) / pic.Width) * 2.0 - 1.0;
            var v = 1.0 - ((e.Y - pic.Y) / pic.Height) * 2.0;
            SetCamera(cellIndex, CameraMath.DollyToward(cam, u, v, pic.Width / pic.Height, meters), rebuild: false);
        }
        else
        {
            SetCamera(cellIndex, CameraMath.Dolly(cam, meters), rebuild: false);
        }
    }

    private static ActiveGesture StartGesture(GestureKind kind, int cell, UiPointerEvent e) => new()
    {
        Kind = kind,
        Cell = cell,
        Button = e.Button,
        Modifiers = e.Modifiers,
        ClickCount = e.ClickCount,
        StartX = e.X,
        StartY = e.Y,
        CurrentX = e.X,
        CurrentY = e.Y,
    };

    private async Task PollHoverAsync(int cellIndex, double x, double y)
    {
        try
        {
            var res = await PickAtAsync(cellIndex, x, y);
            if (_hoveredEntity != res.Entity)
            {
                _hoveredEntity = res.Entity;
                _options.RequestFrame();
            }
        }
        finally
        {
            _pickingHover = false;
        }
    }

    private async Task CompleteClickPickAsync(int cellIndex, double x, double y, InputModifier mods, int clickCount)
    {
        var pick = await PickAtAsync(cellIndex, x, y);
        var effectiveMods = mods.HasFlag(InputModifier.Meta) ? mods | InputModifier.Control : mods;
        var id = pick.Entity.HasValue
            ? ResolveSelectionId(pick.Entity.Value, pick.SceneId, drillIn: clickCount >= 2)
            : null;
        _options.Selection.Set(SelectionOps.Clicked(_options.Selection.Current, id, effectiveMods, StringComparer.Ordinal));
    }

    private async Task CompleteMarqueePickAsync(int cellIndex, double x0, double y0, double x1, double y1, InputModifier mods)
    {
        var p0 = PixelOf(cellIndex, Math.Min(x0, x1), Math.Min(y0, y1));
        var p1 = PixelOf(cellIndex, Math.Max(x0, x1), Math.Max(y0, y1));
        if (!p0.HasValue || !p1.HasValue) return;
        try
        {
            var raw = await _app.CallAsync("render.pick_rect", new JsonObject
            {
                ["window"] = WindowOf(cellIndex),
                ["x"] = p0.Value.X,
                ["y"] = p0.Value.Y,
                ["width"] = Math.Max(1.0, p1.Value.X - p0.Value.X),
                ["height"] = Math.Max(1.0, p1.Value.Y - p0.Value.Y),
            }) as JsonObject;
            var picked = new List<string>();
            if (raw?["entities"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    var en = ReadOptionalEntity(item);
                    if (en.HasValue) picked.Add(ResolveSelectionId(en.Value, null, drillIn: false));
                }
            }
            var distinct = picked.Distinct(StringComparer.Ordinal).ToList();
            var effectiveMods = mods.HasFlag(InputModifier.Meta) ? mods | InputModifier.Control : mods;
            _options.Selection.Set(SelectionOps.Boxed(_options.Selection.Current, distinct, effectiveMods, StringComparer.Ordinal));
        }
        catch (Exception ex) { EditorAsync.ReportIfUnexpected("viewport.pick_rect", ex); }
    }

    private string ResolveSelectionId(ulong entity, string? sceneId, bool drillIn)
    {
        var index = _app.LastIndex;
        if (!drillIn && index is not null)
        {
            var promoted = index.Promoted(entity);
            if (promoted != entity) return index.IdOf(promoted);
        }
        if (sceneId is { Length: > 0 }) return sceneId;
        if (index is not null) return index.IdOf(entity);
        return SelectionIds.ForEntity(entity, null);
    }

    // ---- Gizmo & Volume Sync ----

    private GizmoTool? ActiveGizmoTool() => _tool switch
    {
        "move" => GizmoTool.Move,
        "rotate" => GizmoTool.Rotate,
        "scale" => GizmoTool.Scale,
        _ => null,
    };

    private GizmoPlacement? CurrentGizmoPlacement()
    {
        if (!_show.Gizmos || ActiveGizmoTool() is not { } gtool || _cachedGizmoTargets.Length == 0)
            return null;
        return TransformGizmo.Place(gtool, _space, _pivot, _cachedGizmoTargets, _cachedBoxCenter);
    }

    private GizmoHandle? HitGizmoAt(int cellIndex, double x, double y)
    {
        var placement = CurrentGizmoPlacement();
        var lens = LensOf(cellIndex);
        var px = PixelOf(cellIndex, x, y);
        if (placement is null || !lens.HasValue || !px.HasValue) return null;
        var scale = _options.Surface()?.Tree.Scale ?? 1.0;
        return TransformGizmo.Hit(placement, lens.Value, px.Value.X, px.Value.Y, scale);
    }

    private async Task BeginGrabAsync(
        int cellIndex,
        GizmoPlacement placement,
        GizmoHandle handle,
        GizmoLens lens,
        double px,
        double py,
        bool duplicateFirst)
    {
        var scale = _options.Surface()?.Tree.Scale ?? 1.0;
        var labelKey = placement.Tool switch
        {
            GizmoTool.Move => "toolMove",
            GizmoTool.Rotate => "toolRotate",
            _ => "toolScale",
        };
        var undo = _app.Undo.Begin(
            m => m.Get("viewport", labelKey),
            new UndoBeginOptions(Stop: CancelGrabAsync));

        try
        {
            if (duplicateFirst && placement.Tool == GizmoTool.Move && _registry is not null)
            {
                await _registry.RunAsync("entity.duplicate", null, CommandSource.Button, interactive: false);
                await ReadSelectedTargetsAsync(_app, _app.ChangeVersion);
            }

            if (_cachedGizmoEntities.Length == 0 || _cachedGizmoTargets.Length != _cachedGizmoEntities.Length)
            {
                undo.End();
                return;
            }

            var drag = TransformGizmo.StartDrag(placement, handle, lens, px, py, scale);
            if (drag is null)
            {
                undo.End();
                return;
            }

            var grab = new ActiveGrab
            {
                Cell = cellIndex,
                Drag = drag,
                Entities = _cachedGizmoEntities,
                Targets = _cachedGizmoTargets,
                Nested = _cachedGizmoNested,
                Undo = undo,
            };
            _grab = grab;
            _hotHandle = handle;
            _hotCell = cellIndex;
            _options.RequestFrame();
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("viewport.begin_grab", ex);
            await undo.CancelAsync();
        }
    }

    private void DragGrab(ActiveGrab grab, double x, double y, bool flipSnap)
    {
        var lens = LensOf(grab.Cell);
        var px = PixelOf(grab.Cell, x, y);
        if (!lens.HasValue || !px.HasValue) return;
        var scale = _options.Surface()?.Tree.Scale ?? 1.0;
        var useMoveSnap = _snap.Enabled ^ flipSnap;
        var useAngleSnap = _angleSnap.Enabled ^ flipSnap;
        TransformGizmo.DragChange(
            grab.Drag,
            lens.Value,
            px.Value.X,
            px.Value.Y,
            moveSnap: useMoveSnap ? _snap.Step : null,
            angleSnapDeg: useAngleSnap ? _angleSnap.Step : null,
            scale: scale);
        grab.Dirty = true;
        if (!grab.Pumping)
            EditorAsync.Track(PumpGrabAsync(grab), "viewport.pump_grab");
        _options.RequestFrame();
    }

    private void ReleaseGrab()
    {
        var grab = _grab;
        if (grab is null) return;
        _grab = null;
        grab.Finished = true;
        if (!grab.Pumping)
            grab.Undo.End();
        else
            grab.Undo.End(grab.DrainTcs?.Task);
        InvalidateGizmoCache();
        _options.RequestFrame();
    }

    private async Task PumpGrabAsync(ActiveGrab grab)
    {
        grab.Pumping = true;
        grab.DrainTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            while (grab.Dirty && !grab.Cancelled)
            {
                grab.Dirty = false;
                var change = grab.Drag.Change;
                var ops = new JsonArray();
                for (var i = 0; i < grab.Entities.Length; i++)
                {
                    if (grab.Nested[i]) continue;
                    var pose = TransformGizmo.ApplyChange(change, grab.Targets[i]);
                    ops.Add((JsonNode)new JsonObject
                    {
                        ["op"] = "mutate",
                        ["entity"] = grab.Entities[i],
                        ["components"] = new JsonObject
                        {
                            ["icicle.Transform"] = new JsonObject
                            {
                                ["translation"] = pose.Translation.ToJson(),
                                ["rotation"] = pose.Rotation.ToJson(),
                                ["scale"] = pose.Scale.ToJson(),
                            },
                        },
                    });
                }
                var res = await _app.CallAsync("world.apply", new JsonObject { ["ops"] = ops }) as JsonObject;
                if (res?["inverse"] is JsonArray inv)
                    grab.Undo.Record(UndoWrite.FromInverse(inv));
            }
        }
        catch (Exception ex) { EditorAsync.ReportIfUnexpected("viewport.pump_grab", ex); }
        finally
        {
            grab.Pumping = false;
            grab.DrainTcs.TrySetResult();
        }
    }

    private void SyncGizmos(double now, double dpr)
    {
        var sel = _options.Selection.Current;
        if (!SameSelection(sel, _cachedSelection))
        {
            _cachedSelection = sel;
            _lastGizmoRead = double.NegativeInfinity;
            _lastGizmoStamp = null;
            if (sel.Ids.Length == 0)
            {
                _cachedGizmoEntities = [];
                _cachedGizmoTargets = [];
                _cachedBoxCenter = null;
            }
        }

        var gizmoVersion = _app.ChangeVersion;
        var gizmoIdle = gizmoVersion.HasValue &&
            _lastGizmoStamp is { } gs &&
            ReferenceEquals(gs.App, _app) &&
            gs.Version == gizmoVersion.Value;
        var gizmoVersionChanged = gizmoVersion.HasValue && !gizmoIdle;
        if (_grab is null && sel.Ids.Length > 0 && !_readingGizmo && !gizmoIdle &&
            (gizmoVersionChanged || now - _lastGizmoRead >= GizmoReadMs))
        {
            _lastGizmoRead = now;
            _readingGizmo = true;
            EditorAsync.Track(ReadSelectedTargetsAsync(_app, gizmoVersion), "viewport.read_gizmo");
        }

        var placement = _grab is not null ? _grab.Drag.Gizmo : CurrentGizmoPlacement();
        var gizmoColors = _theme?.Color.Gizmo;

        for (var i = 0; i < _count; i++)
        {
            var win = WindowOf(i);
            if (placement is not null && gizmoColors is { } gc && LensOf(i) is { } lens)
            {
                var hot = _hotCell == i ? _hotHandle : null;
                var drag = _grab is not null && _grab.Cell == i ? _grab.Drag : null;
                var rotChange = drag?.Change as RotateGizmoChange;
                var hasSweep = rotChange is not null && drag!.From.HasValue;
                var gizmoKey = new GizmoSyncKey(
                    win,
                    placement.Tool,
                    placement.Origin,
                    placement.AxisX,
                    placement.AxisY,
                    placement.AxisZ,
                    CameraSyncKey.From(win, lens.Camera),
                    lens.Width,
                    lens.Height,
                    dpr,
                    gc.X,
                    gc.Y,
                    gc.Z,
                    gc.Hover,
                    GizmoCenterColor,
                    hot,
                    hasSweep,
                    hasSweep ? drag!.From!.Value : default,
                    hasSweep ? rotChange!.Axis : default,
                    hasSweep ? rotChange!.Angle : 0.0);
                _app.Sync($"gizmo:{win}", "render.debug_draw", in gizmoKey, static k =>
                {
                    var placed = new GizmoPlacement(k.Tool, k.Origin, k.AxisX, k.AxisY, k.AxisZ);
                    var cam = new EditorCamera(
                        k.Camera.Position,
                        k.Camera.Yaw,
                        k.Camera.Pitch,
                        k.Camera.Distance,
                        k.Camera.Projection,
                        k.Camera.FovY,
                        k.Camera.Near,
                        k.Camera.Far,
                        CameraMath.DefaultSpeed);
                    var pal = new GizmoPalette(k.ColorX, k.ColorY, k.ColorZ, k.ColorHover, k.ColorCenter);
                    var sweep = k.HasRotateSweep
                        ? new GizmoDrag(
                            placed,
                            k.Hot ?? GizmoHandle.View,
                            0.0,
                            (0.0, 0.0),
                            0.0,
                            default,
                            k.RotateFrom,
                            onScreen: true,
                            last: null,
                            new RotateGizmoChange(k.RotateAxis, k.RotateAngle, k.Origin))
                        : null;
                    return new JsonObject
                    {
                        ["windows"] = new JsonArray((JsonNode?)k.Window),
                        ["layer"] = $"editor.gizmo:{k.Window}",
                        ["shapes"] = TransformGizmo.ShapesJson(placed, new GizmoLens(cam, k.Width, k.Height), k.Scale, pal, k.Hot, sweep),
                    };
                });
            }
            else
            {
                var emptyKey = new EmptyGizmoSyncKey(win);
                _app.Sync($"gizmo:{win}", "render.debug_draw", in emptyKey, static k => new JsonObject
                {
                    ["windows"] = new JsonArray((JsonNode?)k.Window),
                    ["layer"] = $"editor.gizmo:{k.Window}",
                    ["shapes"] = new JsonArray(),
                });
            }
        }
    }

    private async Task ReadSelectedTargetsAsync(AppSession targetApp, long? versionBefore)
    {
        try
        {
            var sel = _options.Selection.Current;
            var ids = ResolvedEntities(sel.Ids);
            if (ids.Count == 0)
            {
                _cachedGizmoEntities = [];
                _cachedGizmoTargets = [];
                _cachedBoxCenter = null;
                return;
            }

            // Place the active entity last to match TransformGizmo.Place semantics.
            if (sel.Active is { } activeId)
            {
                var activeEnt = ResolveSingleEntity(activeId);
                if (activeEnt.HasValue)
                {
                    var idx = ids.IndexOf(activeEnt.Value);
                    if (idx >= 0 && idx < ids.Count - 1)
                    {
                        ids.RemoveAt(idx);
                        ids.Add(activeEnt.Value);
                    }
                }
            }

            var idSet = new HashSet<ulong>(ids);
            var index = _app.LastIndex;
            var entitiesBuilder = ImmutableArray.CreateBuilder<ulong>(ids.Count);
            var targetsBuilder = ImmutableArray.CreateBuilder<GizmoTarget>(ids.Count);
            var nestedBuilder = ImmutableArray.CreateBuilder<bool>(ids.Count);
            foreach (var ent in ids)
            {
                var info = await _app.CallAsync("world.get_components", new JsonObject
                {
                    ["entity"] = ent,
                    ["components"] = JsonUtil.StringArray(["icicle.Transform", "icicle.ChildOf"]),
                }) as JsonObject;
                if (info?["components"] is not JsonObject comps || comps["icicle.Transform"] is not JsonObject tr)
                    continue;
                var local = new GizmoPose(
                    ReadVec3(tr["translation"]) ?? Vec3D.Zero,
                    ReadQuat(tr["rotation"]) ?? QuatD.Identity,
                    ReadVec3(tr["scale"]) ?? new Vec3D(1.0, 1.0, 1.0));
                var parentMat = TransformGizmo.IdentityAffine;
                var isNested = false;
                if (comps["icicle.ChildOf"] is JsonObject co && ReadOptionalEntity(co["parent"]) is { } parentEnt)
                {
                    var pInfo = await _app.CallAsync("world.get_components", new JsonObject
                    {
                        ["entity"] = parentEnt,
                        ["components"] = JsonUtil.StringArray(["icicle.GlobalTransform"]),
                    }) as JsonObject;
                    if (pInfo?["components"] is JsonObject pComps && pComps["icicle.GlobalTransform"] is JsonObject gt)
                        parentMat = ReadAffine(gt["matrix"]) ?? TransformGizmo.IdentityAffine;

                    if (index is not null)
                    {
                        for (ulong? anc = parentEnt; anc.HasValue; anc = index.ParentOf(anc.Value))
                        {
                            if (idSet.Contains(anc.Value)) { isNested = true; break; }
                        }
                    }
                    else if (idSet.Contains(parentEnt))
                    {
                        isNested = true;
                    }
                }
                entitiesBuilder.Add(ent);
                targetsBuilder.Add(new GizmoTarget(parentMat, local));
                nestedBuilder.Add(isNested);
            }
            _cachedGizmoEntities = entitiesBuilder.ToImmutable();
            _cachedGizmoTargets = targetsBuilder.ToImmutable();
            _cachedGizmoNested = nestedBuilder.ToImmutable();

            var boundsArr = new JsonArray();
            foreach (var e in ids) boundsArr.Add((JsonNode?)JsonValue.Create(e));
            try
            {
                var bObj = await _app.CallAsync("render.bounds", new JsonObject { ["entities"] = boundsArr }) as JsonObject;
                _cachedBoxCenter = ReadBox(bObj)?.Center;
            }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("viewport.bounds", ex);
                _cachedBoxCenter = null;
            }
            if (versionBefore.HasValue)
                _lastGizmoStamp = (targetApp, versionBefore.Value);
        }
        catch (Exception ex)
        {
            // Keep last valid cache on transient read failure.
            EditorAsync.ReportIfUnexpected("viewport.read_gizmo", ex);
        }
        finally
        {
            _readingGizmo = false;
        }
    }

    private void SyncVolumes()
    {
        if (!_show.Gizmos)
        {
            for (var i = 0; i < _count; i++)
            {
                var win = WindowOf(i);
                if (_app.IsSynced($"volumes:{win}"))
                {
                    var hideKey = new VolumesSyncKey(win, false, ImmutableArray<VolumeGizmoInfo>.Empty, SelectionOps.Empty);
                    _app.Sync($"volumes:{win}", "render.debug_draw", in hideKey, static k => new JsonObject
                    {
                        ["windows"] = new JsonArray((JsonNode?)k.Window),
                        ["layer"] = $"editor.volumes:{k.Window}",
                        ["shapes"] = new JsonArray(),
                    });
                }
            }
            return;
        }

        var volumesVersion = _app.ChangeVersion;
        var volumesIdle = volumesVersion.HasValue &&
            _lastVolumesStamp is { } vs &&
            ReferenceEquals(vs.App, _app) &&
            vs.Version == volumesVersion.Value;
        if (!_volumesDisabled && !_readingVolumes && !volumesIdle &&
            (volumesVersion.HasValue || (_volumeFrameCounter++ % VolumePollStride) == 0))
        {
            _readingVolumes = true;
            EditorAsync.Track(PollVolumesAsync(_app, volumesVersion), "viewport.poll_volumes");
        }

        if (_volumes.IsDefaultOrEmpty && !_app.IsSynced($"volumes:{WindowOf(0)}"))
            return;

        JsonArray? builtShapes = null;
        for (var i = 0; i < _count; i++)
        {
            var win = WindowOf(i);
            var volKey = new VolumesSyncKey(win, true, _volumes, _options.Selection.Current);
            _app.Sync($"volumes:{win}", "render.debug_draw", in volKey, k =>
            {
                builtShapes ??= VolumeGizmo.ShapesJson(_volumes, new HashSet<ulong>(ResolvedEntities(_options.Selection.Current.Ids)));
                return new JsonObject
                {
                    ["windows"] = new JsonArray((JsonNode?)k.Window),
                    ["layer"] = $"editor.volumes:{k.Window}",
                    ["shapes"] = builtShapes.DeepClone(),
                };
            });
        }
    }

    private async Task PollVolumesAsync(AppSession targetApp, long? versionBefore)
    {
        try
        {
            var res = await _app.CallAsync("volume.list");
            _volumes = VolumeGizmo.ParseList(res);
            if (versionBefore.HasValue)
                _lastVolumesStamp = (targetApp, versionBefore.Value);
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("viewport.poll_volumes", ex);
            _volumesDisabled = true;
            _volumes = [];
        }
        finally
        {
            _readingVolumes = false;
        }
    }

    private void SyncHighlights()
    {
        if (_theme is null) return;
        var vpColors = _theme.Color.Viewport;
        var sel = _options.Selection.Current;
        var hoverList = _show.Outline && _hoveredEntity.HasValue ? new[] { _hoveredEntity.Value } : Array.Empty<ulong>();
        var selList = _show.Outline ? SelectedEntities(sel) : Array.Empty<ulong>();
        var activeEnt = _show.Outline && sel.Active is { } act ? ResolveSingleEntity(act) : null;
        var activeList = activeEnt.HasValue ? new[] { activeEnt.Value } : Array.Empty<ulong>();

        SyncHighlightLayer("hover", 0, hoverList, vpColors.Hover, _count);
        SyncHighlightLayer("selection", 1, selList, vpColors.Selection, _count);
        SyncHighlightLayer("active", 2, activeList, vpColors.Active, _count);
    }

    // Resolves the selection once per selection or index change instead of every frame.
    private ulong[] SelectedEntities(Selection<string> sel)
    {
        var (last, app, index, entities) = _highlighted;
        var current = _app.LastIndex;
        if (ReferenceEquals(app, _app) && ReferenceEquals(index, current) && SameSelection(sel, last))
            return entities;
        entities = [.. ResolvedEntities(sel.Ids)];
        _highlighted = (sel, _app, current, entities);
        return entities;
    }

    private static bool SameSelection(Selection<string> a, Selection<string>? b) =>
        ReferenceEquals(a, b) || a.SequenceEquals(b, StringComparer.Ordinal);

    private void SyncHighlightLayer(string layer, int order, ulong[] entities, UiColor color, int windowCount)
    {
        var key = new HighlightSyncKey(layer, order, color, windowCount, IsPlaying, entities);
        _app.Sync($"highlight:{layer}", "render.set_highlight", in key, static k =>
        {
            var lin = ColorMath.LinearColor(k.Color);
            var entArr = new JsonArray();
            foreach (var e in k.Entities) entArr.Add((JsonNode?)JsonValue.Create(e));
            var winArr = new JsonArray();
            for (var i = 0; i < k.WindowCount; i++) winArr.Add((JsonNode?)JsonValue.Create(k.Playing ? PlayWindow : Windows[i]));
            return new JsonObject
            {
                ["entities"] = entArr,
                ["layer"] = k.Layer,
                ["order"] = k.Order,
                ["color"] = new JsonArray(lin.R, lin.G, lin.B, lin.A),
                ["windows"] = winArr,
            };
        });
    }

    private void SyncStats(double now)
    {
        var overlay = ReferenceEquals(_app, _options.Main) ? _mainStats : _gameStats;
        var other = ReferenceEquals(_app, _options.Main) ? _gameStats : _mainStats;
        other.Hide();

        overlay.Frame(now, _show.Stats && (_options.Visible?.Invoke() ?? true));
        // The tables fit the focused cell's last laid-out size; rebuild when it changes.
        var size = PictureOf(_focused) is { } r ? (r.Width, r.Height) : (0.0, 0.0);
        if (_show.Stats && size != _statsSize)
        {
            _statsSize = size;
            Bump();
        }
    }

    private void SyncSplitWindows()
    {
        if (IsPlaying)
        {
            // Sent every frame: Sync dedups, and resends after a failure or a replaced Play App.
            var addKey = new SizeSyncKey(PlayWindow, 1, 1);
            _app.Sync($"add:{PlayWindow}", "render.add_window", in addKey, static k => new JsonObject
            {
                ["window"] = k.Window,
                ["width"] = k.Width,
                ["height"] = k.Height,
            });
            var shownKey = new EnabledSyncKey(PlayWindow, _options.Visible?.Invoke() ?? true);
            _app.Sync($"enabled:{PlayWindow}", "render.set_enabled", in shownKey, static k => new JsonObject
            {
                ["window"] = k.Window,
                ["enabled"] = k.Enabled,
            });
            return;
        }
        for (var i = 1; i < Windows.Length; i++)
        {
            var win = Windows[i];
            var want = i < _count;
            if (want && _extraWindowsOpen.Add(win))
            {
                var addKey = new SizeSyncKey(win, 1, 1);
                _app.Sync($"add:{win}", "render.add_window", in addKey, static k => new JsonObject
                {
                    ["window"] = k.Window,
                    ["width"] = k.Width,
                    ["height"] = k.Height,
                });
            }
            if (want || _extraWindowsOpen.Contains(win) || _app.IsSynced($"enabled:{win}"))
            {
                var enabledKey = new EnabledSyncKey(win, want);
                _app.Sync($"enabled:{win}", "render.set_enabled", in enabledKey, static k => new JsonObject
                {
                    ["window"] = k.Window,
                    ["enabled"] = k.Enabled,
                });
            }
        }
    }

    // ---- Camera Helpers ----

    private async Task ReadCameraAsync(int index)
    {
        var targetApp = _app;
        try
        {
            // During Play the viewport Window has no view until it gets an override, so start from the game camera on main.
            var win = Windows[index];
            var res = await targetApp.CallAsync("render.view_info") as JsonObject;
            if (!ReferenceEquals(targetApp, _app)) return;
            if (res?["views"] is JsonArray views)
            {
                double[]? bestTransform = null;
                double[]? bestProjection = null;
                var bestRank = -1;
                foreach (var item in views)
                {
                    if (item is not JsonObject vo) continue;
                    if (!JsonNodeHelpers.TryGetString(vo["window"], out var wn) || wn != win) continue;
                    var transformMat = ReadDoubleList(vo["transform"]);
                    var projMat = ReadDoubleList(vo["projection"]);
                    if (transformMat is not { Length: >= 12 } || projMat is not { Length: >= 16 }) continue;
                    var rank = JsonNodeHelpers.TryGetString(vo["path"], out var path)
                        ? path switch
                        {
                            "icicle.ui" => 0,
                            "icicle.2d" => 1,
                            _ => 2,
                        }
                        : 2;
                    if (rank > bestRank)
                    {
                        bestRank = rank;
                        bestTransform = transformMat;
                        bestProjection = projMat;
                        if (rank == 2) break;
                    }
                }
                // A hidden Game panel turns main off during Play, so fall back to the cell's Edit camera.
                var cam = bestTransform is not null && bestProjection is not null
                    ? CameraMath.FromTransform(bestTransform, bestProjection) with { Speed = _defaultSpeed }
                    : IsPlaying ? _savedEditCameras[index] : null;
                if (cam is not null)
                {
                    AdoptCamera(index, cam);
                    Bump();
                }
            }
        }
        catch (Exception ex) { EditorAsync.ReportIfUnexpected("viewport.read_camera", ex); }
        finally
        {
            _cells[index].ReadingCamera = false;
        }
    }

    private void AdoptCamera(int index, EditorCamera camera)
    {
        var win = WindowOf(index);
        var camKey = CameraSyncKey.From(win, camera);
        // During Play the camera was read from main, so the viewport Window still needs it sent.
        if (!IsPlaying) _app.Assume($"camera:{win}", in camKey);
        _cells[index].Camera = camera;
        _cells[index].Stale = false;
    }

    private EditorCamera? FocusedCamera() => _cells[_focused].Camera;

    private void SetCamera(int index, EditorCamera camera, bool rebuild = true)
    {
        _cells[index].Camera = camera;
        _cells[index].Stale = false;
        if (rebuild) Bump();
        else _options.RequestFrame();
    }

    private void UpdateFocused(Func<EditorCamera, EditorCamera> transform)
    {
        var cam = _cells[_focused].Camera;
        if (cam is not null)
            SetCamera(_focused, transform(cam));
    }

    private void SetView(string view)
    {
        var cell = _cells[_focused];
        var cam = cell.Camera;
        if (cam is null) return;

        if (view == "perspective")
        {
            if (cam.Projection == CameraProjection.Perspective) return;
            SetCamera(_focused, cell.PerspectiveBackup ?? cam with { Projection = CameraProjection.Perspective });
            cell.PerspectiveBackup = null;
            return;
        }

        if (!CameraMath.TryParsePreset(view, out var preset)) return;
        if (cam.Projection == CameraProjection.Perspective)
            cell.PerspectiveBackup = cam;
        SetCamera(_focused, CameraMath.Preset(cam, preset));
    }

    private void SetCells(int next)
    {
        var first = _cells[0].Camera;
        for (var i = 1; i < next; i++)
        {
            var cell = _cells[i];
            if (cell.Camera is null && first is not null)
            {
                cell.Camera = CameraMath.Preset(first, CellPresets[i - 1]);
                cell.Mode = _defaultMode;
                cell.Stale = false;
            }
        }
        _count = next;
        if (_focused >= _count)
        {
            _focused = 0;
            ClearTopLeftReveal();
        }
        Bump();
    }

    private async Task FrameBoxAsync(IReadOnlyList<ulong> entities)
    {
        var arr = new JsonArray();
        foreach (var e in entities) arr.Add((JsonNode?)JsonValue.Create(e));
        var res = await _app.CallAsync("render.bounds", new JsonObject { ["entities"] = arr }) as JsonObject;
        var box = ReadBox(res) ?? throw new InvalidOperationException("Nothing in it draws a box to frame.");
        UpdateFocused(c => CameraMath.Frame(c, box));
    }

    private static EditorCamera StepFly(EditorCamera cam, IReadOnlySet<string> keys, double dt)
    {
        var fwd = (keys.Contains("KeyW") ? 1.0 : 0.0) - (keys.Contains("KeyS") ? 1.0 : 0.0);
        var right = (keys.Contains("KeyD") ? 1.0 : 0.0) - (keys.Contains("KeyA") ? 1.0 : 0.0);
        var up = (keys.Contains("KeyE") ? 1.0 : 0.0) - (keys.Contains("KeyQ") ? 1.0 : 0.0);
        if (fwd == 0.0 && right == 0.0 && up == 0.0) return cam;

        var boost = keys.Contains("ShiftLeft") || keys.Contains("ShiftRight")
            ? 3.0
            : (keys.Contains("ControlLeft") || keys.Contains("ControlRight") ? 0.25 : 1.0);
        var dist = cam.Speed * boost * dt;
        var len = Math.Sqrt(fwd * fwd + right * right + up * up);
        return CameraMath.Fly(cam, (right / len) * dist, (up / len) * dist, (fwd / len) * dist);
    }

    // ---- Internal Helpers ----

    private bool FollowPlayState(bool bump)
    {
        var play = _options.Play();
        var wantApp = play == PlayState.Stopped ? _options.Main : _options.Game;
        var stateChanged = play != _lastPlay || !ReferenceEquals(_app, wantApp);
        if (!stateChanged) return false;

        var enteringPlay = _lastPlay == PlayState.Stopped && play != PlayState.Stopped;
        var leavingPlay = _lastPlay != PlayState.Stopped && play == PlayState.Stopped;
        _lastPlay = play;

        if (!ReferenceEquals(_app, wantApp))
        {
            if (enteringPlay)
            {
                for (var i = 0; i < 4; i++) _savedEditCameras[i] = _cells[i].Camera;
                _hasSavedEditCameras = true;
                _savedEditCells = (_count, _focused);
                (_count, _focused) = (1, 0);
            }
            _app = wantApp;
            _extraWindowsOpen.Clear();
            _volumes = [];
            _volumesDisabled = false;
            _hoveredEntity = null;
            _hotHandle = null;
            _hotCell = -1;
            InvalidateGizmoCache();
            if (leavingPlay) (_count, _focused) = _savedEditCells;
            if (leavingPlay && _hasSavedEditCameras)
            {
                for (var i = 0; i < 4; i++) _cells[i].Camera = _savedEditCameras[i];
                _hasSavedEditCameras = false;
            }
            else if (enteringPlay)
            {
                for (var i = 0; i < 4; i++) _cells[i].Stale = true;
            }
        }

        if (bump) Bump();
        return true;
    }

    private void HandleAppReplaced(AppSession session)
    {
        if (!ReferenceEquals(session, _app)) return;
        _extraWindowsOpen.Clear();
        _volumesDisabled = false;
        _volumes = [];
        _lastVolumesStamp = null;
        _hoveredEntity = null;
        InvalidateGizmoCache();
        foreach (var cell in _cells)
        {
            cell.Camera = null;
            cell.PerspectiveBackup = null;
            cell.Stale = true;
        }
        Bump();
    }

    private void InvalidateGizmoCache()
    {
        _cachedSelection = null;
        _lastGizmoRead = double.NegativeInfinity;
        _lastGizmoStamp = null;
    }

    private bool UpdateFold()
    {
        var pic = PictureOf(_focused);
        if (pic is null) return false;
        var narrow = pic.Value.Width < NarrowWidth;
        var mid = pic.Value.Width < MidWidth;
        var isShort = pic.Value.Height < ShortHeight;
        if (narrow == _foldNarrow && mid == _foldMid && isShort == _foldShort) return false;
        _foldNarrow = narrow;
        _foldMid = mid;
        _foldShort = isShort;
        if (_topLeftFocusedKey is { } key &&
            ((narrow && !IsToolsButtonKey(key)) || (!narrow && string.Equals(key, "more", StringComparison.Ordinal))))
        {
            _topLeftFocusedKey = null;
        }
        return true;
    }

    private LayoutRect? PictureOf(int cellIndex)
    {
        var entry = _options.Surface()?.Tree.FindKey($"viewport-picture-{cellIndex}");
        return entry?.Rect;
    }

    private (double X, double Y)? PixelOf(int cellIndex, double logicalX, double logicalY)
    {
        var s = _options.Surface();
        var pic = PictureOf(cellIndex);
        if (s is null || pic is null) return null;
        var r = pic.Value;
        if (logicalX < r.X || logicalY < r.Y || logicalX > r.X + r.Width || logicalY > r.Y + r.Height)
            return null;
        var k = s.Tree.Scale;
        return ((logicalX - r.X) * k, (logicalY - r.Y) * k);
    }

    private GizmoLens? LensOf(int cellIndex)
    {
        var s = _options.Surface();
        var pic = PictureOf(cellIndex);
        var cam = _cells[cellIndex].Camera;
        if (s is null || pic is null || cam is null || pic.Value.Width <= 0 || pic.Value.Height <= 0)
            return null;
        var k = s.Tree.Scale;
        return new GizmoLens(cam, pic.Value.Width * k, pic.Value.Height * k);
    }

    private List<ulong> ResolvedEntities(IReadOnlyList<string> ids)
    {
        var list = new List<ulong>(ids.Count);
        var seen = new HashSet<ulong>();
        foreach (var id in ids)
        {
            if (ResolveSingleEntity(id) is { } e && seen.Add(e))
                list.Add(e);
        }
        return list;
    }

    private ulong? ResolveSingleEntity(string id)
    {
        if (SelectionIds.TryParseEntityNumber(id, out var parsed)) return parsed;
        return _app.LastIndex?.EntityOf(id);
    }

    private void RunCommand(string id)
    {
        if (_registry is not null)
            EditorAsync.Track(_registry.RunAsync(id, null, CommandSource.Button, interactive: true), $"cmd:{id}");
    }

    private async Task PickCommandAsync(IReadOnlyList<string> ids, Func<MessageCatalog, string> placeholder)
    {
        if (_registry is null) return;
        var reg = _registry;
        var ctx = reg.CreateContext(CommandSource.Button, interactive: true);
        var items = new List<QuickPickItem<string>>(ids.Count);
        foreach (var id in ids)
        {
            if (reg.Get(id) is { } cmd)
                items.Add(new QuickPickItem<string>(id, id, cmd.Title));
        }
        var (picked, chosen) = await ctx.QuickPickAsync(new QuickPickSpec<string>(placeholder, items));
        if (picked && chosen is not null)
            await reg.RunAsync(chosen, null, CommandSource.Menu, interactive: true);
    }

    private void Remember(string key, JsonNode value)
    {
        if (_options.Preferences is { } prefs)
            EditorAsync.Track(prefs.WriteSettingAsync("viewport", key, value), $"viewport.save:{key}");
    }

    private static string StatTitleKey(string group) => group switch
    {
        StatGroups.Unit => "statUnit",
        StatGroups.Systems => "statSystems",
        StatGroups.Gpu => "statGpu",
        StatGroups.Counters => "statCounters",
        _ => "statMemory",
    };

    private bool GetShowFlag(string flag) => flag switch
    {
        "grid" => _show.Grid,
        "gizmos" => _show.Gizmos,
        "outline" => _show.Outline,
        _ => _show.Stats,
    };

    private void SetShowFlag(string flag, bool value)
    {
        switch (flag)
        {
            case "grid": _show.Grid = value; break;
            case "gizmos": _show.Gizmos = value; break;
            case "outline": _show.Outline = value; break;
            default: _show.Stats = value; break;
        }
    }

    private void Bump()
    {
        _version++;
        _options.Rebuild();
    }

    private static string ViewTitle(MessageCatalog m, EditorCamera? cam)
    {
        if (cam is { Projection: CameraProjection.Orthographic } && CameraMath.PresetOf(cam) is { } preset)
        {
            var titleKey = CameraMath.Presets.First(p => p.View == preset).TitleKey;
            return m.Get("viewport", titleKey);
        }
        return m.Get("viewport", cam?.Projection == CameraProjection.Orthographic ? "orthographic" : "perspective");
    }

    private static string ViewModeTitle(MessageCatalog m, string mode)
    {
        foreach (var (id, key) in SettingsModal.ViewModes)
        {
            if (string.Equals(id, mode, StringComparison.Ordinal))
                return m.Get("viewport", key);
        }
        return mode;
    }

    private static bool IsValidViewMode(string mode) =>
        SettingsModal.ViewModes.Any(v => string.Equals(v.Mode, mode, StringComparison.Ordinal));

    private static double ClampSpeed(double speed) => Math.Clamp(speed, MinSpeed, MaxSpeed);

    private static string FormatNumber(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string FeedSignature(IStatusFeedSnapshot feed) =>
        $"{feed.Gpu?.Software}|{feed.Gpu?.Name}|{feed.MissingUpscaler}";

    private static ulong? ReadOptionalEntity(JsonNode? node)
    {
        if (node is null) return null;
        if (JsonNodeHelpers.TryGetInt64(node, out var l) && l >= 0) return (ulong)l;
        if (JsonNodeHelpers.TryGetDouble(node, out var d) && d >= 0 && double.IsFinite(d)) return (ulong)d;
        return null;
    }

    private static double[]? ReadDoubleList(JsonNode? node)
    {
        if (node is not JsonArray arr) return null;
        var result = new double[arr.Count];
        for (var i = 0; i < arr.Count; i++)
        {
            if (!JsonNodeHelpers.TryGetDouble(arr[i], out var v)) return null;
            result[i] = v;
        }
        return result;
    }

    private static Vec3D? ReadVec3(JsonNode? node)
    {
        var a = ReadDoubleList(node);
        return a is { Length: >= 3 } ? new Vec3D(a[0], a[1], a[2]) : null;
    }

    private static QuatD? ReadQuat(JsonNode? node)
    {
        var a = ReadDoubleList(node);
        return a is { Length: >= 4 } ? new QuatD(a[0], a[1], a[2], a[3]) : null;
    }

    private static double[]? ReadAffine(JsonNode? node)
    {
        var a = ReadDoubleList(node);
        return a is { Length: >= 12 } ? a[..12] : null;
    }

    private static WorldBox? ReadBox(JsonObject? obj)
    {
        if (obj is null) return null;
        var min = ReadVec3(obj["min"]);
        var max = ReadVec3(obj["max"]);
        return min.HasValue && max.HasValue ? new WorldBox(min.Value, max.Value) : null;
    }

}
