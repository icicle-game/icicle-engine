using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.Controls;
using Icicle.Editor.Dnd;
using Icicle.Editor.Dock;
using Icicle.Editor.Hierarchy;
using Icicle.Editor.I18n;
using Icicle.Editor.Protocol;
using Icicle.Editor.Selection;
using Icicle.Editor.Settings;
using Icicle.Editor.Timeline;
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
    PlaySession Play,
    ISelectionStore Selection,
    Func<UiSurface?> Surface,
    Action Rebuild,
    Action RequestFrame,
    IStatusFeedSnapshot Feed,
    Func<int, UiDrop>? Drop = null,
    IUserPreferenceStore? Preferences = null,
    Func<Task>? PullFeed = null,
    StatGroups? Stats = null,
    GroundFiles? Ground = null,
    AssetCatalogue? Assets = null,
    CutsceneSession? Cutscenes = null);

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

    // The Render Paths a camera read ranks below any other, lowest first: they draw no scene camera.
    private static readonly ImmutableArray<string> FlatRenderPaths = ["icicle.ui", "icicle.2d"];

    private static readonly ImmutableArray<string> PlayWindows = [PlayWindow];
    private static readonly ImmutableArray<ImmutableArray<string>> CellWindows = [.. Windows.Select(static w => ImmutableArray.Create(w))];
    private static readonly ImmutableArray<ImmutableArray<string>> FirstWindows = [.. Enumerable.Range(0, Windows.Length + 1).Select(static n => Windows.Take(n).ToImmutableArray())];
    private static readonly ImmutableArray<string> GizmoLayers = [.. Windows.Select(static w => $"editor.gizmo:{w}")];
    private static readonly ImmutableArray<string> VolumeLayers = [.. Windows.Select(static w => $"editor.volumes:{w}")];
    private const string PlayGizmoLayer = "editor.gizmo:" + PlayWindow;
    private const string PlayVolumeLayer = "editor.volumes:" + PlayWindow;
    private static readonly ImmutableArray<string> BrushLayers = [.. Windows.Select(static w => $"editor.brush:{w}")];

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

    private const string DefaultMode = "lit";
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

    private readonly struct VolumesKey(ImmutableArray<VolumeGizmoInfo> volumes, ulong[] selected, double[] decals, JsonArray physics, JsonArray sounds, JsonArray shots) : IEquatable<VolumesKey>
    {
        /// <summary>What was read of the selected bodies, joints and Ragdolls; the same array as long as none of it changes.</summary>
        public JsonArray Physics { get; } = physics;
        public JsonArray Sounds { get; } = sounds;
        public JsonArray Shots { get; } = shots;
        public double[] Decals { get; } = decals;
        public ImmutableArray<VolumeGizmoInfo> Volumes { get; } = volumes;
        public ulong[] Selected { get; } = selected;

        public bool Equals(VolumesKey other) =>
            Volumes == other.Volumes &&
            Physics == other.Physics &&
            Sounds == other.Sounds &&
            Shots == other.Shots &&
            Decals.AsSpan().SequenceEqual(other.Decals) &&
            (ReferenceEquals(Selected, other.Selected) || Selected.AsSpan().SequenceEqual(other.Selected));

        public override bool Equals(object? obj) => obj is VolumesKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Volumes.IsDefault ? 0 : Volumes.Length, Selected.Length);
    }
    private readonly record struct GizmoKey(
        GizmoTool Tool,
        Vec3D Origin,
        Vec3D AxisX,
        Vec3D AxisY,
        Vec3D AxisZ,
        CameraKey Camera,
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
        public string Mode { get; set; } = DefaultMode;
        public EditorCamera? Camera { get; set; }
        public EditorCamera? PerspectiveBackup { get; set; }
        public bool ReadingCamera { get; set; }

        /// <summary>Whether the camera is the Edit one, taken because the Play App showed none to start from.</summary>
        public bool Guessed { get; set; }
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
        Brush,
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
        public double StartSpeed { get; init; }
    }

    /// <summary>The Entities the gizmo stands on and where each one is.</summary>
    private sealed record GizmoTargets(ImmutableArray<ulong> Entities, ImmutableArray<GizmoTarget> Targets, ImmutableArray<bool> Nested)
    {
        public static readonly GizmoTargets None = new([], [], []);
    }

    private sealed class ActiveGrab
    {
        public required int Cell { get; init; }
        public required GizmoDrag Gizmo { get; init; }
        public required GizmoTargets Moving { get; set; }
        public UndoableDrag<GizmoChange>? Drag { get; set; }
    }

    private readonly ViewportPanelOptions _options;
    private JsonObject _stored = [];
    private readonly CellState[] _cells = [new(), new(), new(), new()];
    private readonly SnapAxis _snap = new(false, 0.5);
    private readonly SnapAxis _angleSnap = new(false, 15.0);
    private readonly ShowState _show = new();
    private readonly StatGroups _stats;
    private (double Width, double Height) _statsSize;
    private readonly PlayTimeline _timeline;
    private bool _hasTimeline;
    private readonly FrameStatsOverlay _mainStats;
    private readonly FrameStatsOverlay _gameStats;

    private string _lastFeedSignature = string.Empty;
    private string _tool = "move";
    private GizmoSpace _space = GizmoSpace.World;
    private GizmoPivot _pivot = GizmoPivot.Center;
    private string _defaultMode = DefaultMode;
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
    private ActiveGrab? Grab => _grab is { Drag.Active: true } ? _grab : null;
    private GizmoHandle? _hotHandle;
    private int _hotCell = -1;
    private ulong[] _hovered = [];
    private double _lastHoverPoll = double.NegativeInfinity;
    private bool _pickingHover;
    /// <summary>The Scene Instance a double-click went into: a click selects its parts until the Selection leaves it.</summary>
    private ulong? _entered;

    private GizmoTargets _cachedGizmo = GizmoTargets.None;
    private Vec3D? _cachedBoxCenter;
    private Selection<string>? _cachedSelection;
    private (Selection<string>? Selection, AppSession? App, EntityIndex? Index, (ulong[] Entities, ulong[] Drawn, ulong[] Outlined, ulong[] Active) Selected) _selected =
        (null, null, null, ([], [], [], []));
    private double _lastGizmoRead = double.NegativeInfinity;
    private bool _readingGizmo;
    private (AppSession? App, long Version)? _lastGizmoStamp;

    private ImmutableArray<VolumeGizmoInfo> _volumes = [];
    private JsonNode? _volumesRead;
    private JsonArray _physics = [];
    private JsonArray _sounds = [];
    private JsonArray _shots = [];
    private bool _volumesDisabled;
    private bool _readingVolumes;
    private int _volumeFrameCounter;
    private (AppSession? App, long Version, ulong[] Selected, int Cutscene)? _lastVolumesStamp;

    /// <summary>During Play, the cells of the Edit App as they were.</summary>
    private (CellState[] Cells, int Count, int Focused, bool Flat)? _edit;

    // Whether the cameras were read from a View that draws no 3D.
    private bool _flat;

    private readonly SceneSound _sound;
    private readonly GroundBrush? _brush;
    private readonly HashSet<string> _brushTools = [.. GroundBrush.Tools.Select(static tool => tool.Id)];
    /// <summary>Where the pointer is in which cell, for the ring of the brush.</summary>
    private (int Cell, double X, double Y)? _pointer;
    private Task<JsonNode?>? _schemaRead;
    /// <summary>Whether the Project has a Plugin that plays sounds.</summary>
    private bool _hasSound;

    private DesignTokens? _theme;
    private EditorCommandRegistry? _registry;
    private string? _upscalingError;
    private JsonObject? _requestedUpscaling;

    public int Version => _version + (_options.Cutscenes?.Version ?? 0);
    public string? UpscalingError => _upscalingError;
    public JsonObject? RequestedUpscaling => _requestedUpscaling is null ? null : (JsonObject)_requestedUpscaling.DeepClone();
    public int CellCount => _count;
    public int FocusedCell => _focused;
    public string ActiveTool => _tool;

    private AppSession App => _options.Play.Shown;

    private bool IsPlaying => _options.Play.Playing;

    private FrameStatsOverlay StatsOverlay => IsPlaying ? _gameStats : _mainStats;

    /// <summary>The Window cell <paramref name="cell"/> shows: an Edit App cell Window, or <see cref="PlayWindow"/> during Play.</summary>
    public string WindowOf(int cell) => IsPlaying ? PlayWindow : Windows[cell];

    public ViewportPanel(ViewportPanelOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        var main = options.Play.Main;
        var game = options.Play.Game;
        _stats = options.Stats ?? new StatGroups();
        _timeline = new PlayTimeline(options.Play, options.Surface, RunCommand, () => { if (_hasTimeline) Bump(); });
        _mainStats = new FrameStatsOverlay(main, "viewport.stats", _stats, Bump);
        _gameStats = new FrameStatsOverlay(game, "viewport.stats", _stats, Bump);
        _lastFeedSignature = FeedSignature(options.Feed);
        _sound = new SceneSound(main, () => IsPlaying ? null : FocusedCamera(), Bump);
        if (options is { Ground: { } ground, Assets: { } assets })
            _brush = new GroundBrush(ground, assets, toast => _registry?.CreateContext(CommandSource.Button, interactive: true).Toast(toast), Bump);

        main.OnReplaced(() =>
        {
            HandleAppReplaced(main);
            if (_requestedUpscaling is not null)
                EditorAsync.Track(main.CallAsync("render.set_upscaling", (JsonObject)_requestedUpscaling.DeepClone()), "viewport.restore_upscaling");
        });
        game.OnReplaced(() => HandleAppReplaced(game));
        options.Play.OnEntered(EnterPlay);
        options.Play.OnLeft(LeavePlay);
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

    /// <summary>
    /// Takes the <c>[viewport]</c> table of <c>settings.toml</c>, at start and after each edit of the file: only the keys that
    /// differ from what was last read or written. A deleted key goes back to its default, and a value that is none is left out.
    /// </summary>
    public void Configure(JsonObject settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var (before, table) = (_stored, settings["viewport"] as JsonObject ?? []);
        _stored = (JsonObject)table.DeepClone();
        bool Changed(string key) => !JsonNode.DeepEquals(table[key], before[key]);

        foreach (var (flag, _) in ShowFlags)
        {
            if (Changed(flag) && JsonNodeHelpers.TryGetBool(table[flag] ?? DefaultShow(flag), out var shown)) SetShowFlag(flag, shown);
        }
        if (Changed("statGroups") && (table["statGroups"] ?? new StatGroups().ToJson()) is JsonArray groups) _stats.Load(groups);
        if (Changed("viewMode") && JsonNodeHelpers.TryGetString(table["viewMode"] ?? DefaultMode, out var mode) && IsValidViewMode(mode))
        {
            _defaultMode = mode;
            foreach (var cell in _cells) cell.Mode = mode;
        }
        if (Changed("cameraSpeed") && JsonNodeHelpers.TryGetDouble(table["cameraSpeed"] ?? CameraMath.DefaultSpeed, out var speed) && speed > 0.0)
            SetSpeed(speed);
        Bump();
    }

    /// <summary>Has the gizmo and volume overlays read again after an incremental world update; both stay as they are until then.</summary>
    public void MarkWorldChanged()
    {
        _cachedSelection = null;
        _lastGizmoStamp = null;
        _lastVolumesStamp = null;
    }

    /// <summary>Resets transient session state when another Project opens; its Scene gives the cameras.</summary>
    public Task OpenedAsync()
    {
        _gesture = null;
        _sound.Turn(false);
        ForgetShownWorld();
        _requestedUpscaling = null;
        _upscalingError = null;
        ClearTopLeftReveal();
        ClearTopLeftSurfaceFocus();
        foreach (var cells in _edit is { } edit ? new[] { _cells, edit.Cells } : [_cells])
        {
            for (var i = 0; i < cells.Length; i++) cells[i] = new CellState { Mode = cells[i].Mode };
        }
        Bump();
        return Task.CompletedTask;
    }

    /// <summary>Rereads the overlays when the shown App's World changed; the cameras stay where the user left them.</summary>
    public void WorldChanged(AppSession app, IReadOnlySet<string>? components)
    {
        if (!ReferenceEquals(app, App)) return;
        MarkWorldChanged();
        if (components is not null) return;
        _cachedGizmo = GizmoTargets.None;
        _cachedBoxCenter = null;
        foreach (var cell in _cells)
        {
            if (cell.Guessed) cell.Camera = null;
        }
        Bump();
    }

    /// <inheritdoc />
    public Task CancelGesturesAsync() => Task.WhenAll(CancelGrabAsync(), CancelStrokeAsync());

    private Task CancelStrokeAsync()
    {
        if (_gesture?.Kind == GestureKind.Brush) _gesture = null;
        return _brush?.CancelAsync() ?? Task.CompletedTask;
    }

    /// <summary>Has the brush that raises the ground in the hand.</summary>
    public void TakeBrush()
    {
        _tool = GroundBrush.Tools[0].Id;
        Bump();
    }

    /// <summary>Whether what the pointer does in the picture is done by the brush.</summary>
    private bool Brushing => _brush is { HasGround: true } && !IsPlaying && _brushTools.Contains(_tool);

    /// <summary>Cancels any active gizmo drag, restoring original entity transforms via <see cref="UndoableDrag{T}"/>.</summary>
    public Task CancelGrabAsync() => Grab?.Drag!.CancelAsync() ?? Task.CompletedTask;

    /// <summary>Returns the current Settings modal viewport snapshot.</summary>
    public ViewportSettingsSnapshot SettingsSnapshot()
    {
        var st = State();
        return new ViewportSettingsSnapshot(st.Viewports, st.FocusedCell, st.Snap, st.Show);
    }

    /// <summary>Context keys contributed to Editor When Clauses.</summary>
    public (bool Flying, string ViewportTool) ContextKeys() =>
        (_gesture?.Kind == GestureKind.Fly, _tool);

    /// <inheritdoc />
    public void State(JsonObject state)
    {
        var vp = State();
        var viewports = new JsonArray();
        foreach (var v in vp.Viewports) viewports.Add((JsonNode)v.ToJson());
        state["tool"] = vp.Tool;
        state["space"] = vp.Space;
        state["pivot"] = vp.Pivot;
        state["snap"] = vp.Snap.ToJson();
        state["show"] = vp.Show.ToJson();
        state["focusedCell"] = vp.FocusedCell;
        state["viewports"] = viewports;
    }

    /// <summary>Returns the full <c>editor.state</c> snapshot for the Viewport panel.</summary>
    public ViewportState State()
    {
        var viewports = ImmutableArray.CreateBuilder<EditorViewportState>(_count);
        for (var i = 0; i < _count; i++)
        {
            var cell = _cells[i];
            viewports.Add(new EditorViewportState(
                App: App.Id,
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
        if (PixelIn(cellIndex, x, y) is not { } px) return new ViewportPickResult(null, null, null, false);
        var window = WindowOf(cellIndex);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            JsonObject? raw;
            try
            {
                raw = await App.CallAsync("render.pick", new JsonObject
                {
                    ["window"] = window,
                    ["x"] = px.X,
                    ["y"] = px.Y,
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

            var (entity, sceneId) = ReadPickRecord(raw);
            if (entity is { } drawn && await PlantedByAsync(drawn) is { } ground) (entity, sceneId) = (ground, null);
            Vec3D? point = ReadVec3(raw["point"]);
            return new ViewportPickResult(entity, sceneId, point, stale);
        }
        return new ViewportPickResult(null, null, null, true);
    }

    /// <summary>The ground that a tree grows on: the tree is made from it, and stands in the World beside it.</summary>
    private async Task<ulong?> PlantedByAsync(ulong tree)
    {
        const string Trunk = "icicle.PlantTrunk";
        if (App.LastIndex?.ComponentsOf(tree).Contains(Trunk) != true) return null;
        var read = await App.CallAsync("world.get_components", new JsonObject { ["entity"] = tree, ["components"] = JsonUtil.StringArray([Trunk]) });
        return ReadOptionalEntity(read?["components"]?[Trunk]?["of"]);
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
                if (PixelIn(i, pointerX, pointerY).HasValue)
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

    /// <summary>Per-frame update: holds the shown App's Window, layer and highlight leases (split windows, sizes, cameras, grid, view mode, gizmos, volumes) and runs WASD fly and frame stats.</summary>
    public void Frame(PanelFrame frame)
    {
        var (dt, now) = (frame.Dt, frame.Now);
        var changed = false;
        var feedSig = FeedSignature(_options.Feed);
        if (!string.Equals(feedSig, _lastFeedSignature, StringComparison.Ordinal))
        {
            _lastFeedSignature = feedSig;
            changed = true;
        }

        if (SyncTopLeftReveal()) changed = true;
        if (UpdateFold()) changed = true;
        if (_hasTimeline != (IsPlaying && !_options.Play.GameViewSeen && _options.Play.Games.Count == 1))
        {
            _hasTimeline = !_hasTimeline;
            changed = true;
        }
        if (changed) Bump();
        _timeline.Frame();

        LeaseSplitWindows(frame.Visible);

        var s = _options.Surface();
        var dpr = s?.Tree.Scale ?? 1.0;

        for (var i = 0; i < _count; i++)
        {
            var window = WindowLeaseOf(i);
            var cell = _cells[i];
            if (PixelsOf(i) is { Width: > 0.0, Height: > 0.0 } pixels)
                window.Size((int)pixels.Width, (int)pixels.Height);

            if (cell.Camera is null && !cell.ReadingCamera)
            {
                if (i == 0 || _cells[0].Camera is null)
                {
                    cell.ReadingCamera = true;
                    EditorAsync.Track(ReadCameraAsync(i, cell), "viewport.read_camera");
                }
                else if (_cells[0].Camera is { } mainCam)
                {
                    cell.Camera = CameraMath.Preset(mainCam, CellPresets[i - 1]);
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

            if (Looked is not null) window.HoldView();
            if (cell.Camera is { } activeCam)
                window.View(ShowsShot(i) ? null : activeCam);
            window.Mode(cell.Mode);
            window.Grid(_show.Grid && !ShowsShot(i) ? CameraMath.GridPlane(cell.Camera, _flat) : null);

            if (_theme is { } theme)
            {
                var compass = i == _focused && !ShowsShot(i) ? (_foldShort ? CompassShortSize : FrameStatsOverlay.CompassSize) : 0.0;
                window.Screen(
                    dpr,
                    FrameStatsOverlay.ChromeInset + theme.Size.Toolbar + FrameStatsOverlay.ChromeInset,
                    bottom: compass > 0.0 ? compass + 2.0 * FrameStatsOverlay.ChromeInset : null);
            }
        }

        var schema = _options.Play.Main.OnceAsync("registry.schema");
        if (!ReferenceEquals(schema, _schemaRead))
        {
            _schemaRead = schema;
            EditorAsync.Track(ObserveSchemaAsync(schema), "viewport.schema");
        }

        LeaveInstance();
        FollowBrush(dt);
        LeaseHighlightLayers();
        LeaseGizmoLayers(now, dpr);
        LeaseVolumeLayers();
        SyncStats(now, frame.Visible);
    }

    public UiNode Build(BuildContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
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
            Children =
            [
                .. _count == 4
                    ? new[] { Row([builtCells[0], builtCells[1]], "row-0", gap), Row([builtCells[2], builtCells[3]], "row-1", gap) }
                    : [Row(builtCells, "row-0", gap)],
                .. IsPlaying && _hasTimeline ? new[] { _timeline.Build(ctx) } : [],
            ],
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

        if (_brush is not null) RegisterBrush(commands, _brush);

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
            "viewport.dev-console",
            m => m.Get(I18nKeys.ViewportDevConsole),
            async (_, _) =>
            {
                await DevConsoleLoan.OpenAsync(_options.Play.Main, App, WindowOf(_focused));
                return null;
            }));

        commands.Register(new EditorCommand(
            "viewport.frame-selection",
            m => m.Get(I18nKeys.ViewportFrameSelection),
            async (_, _) =>
            {
                await FrameBoxAsync(Selected(_options.Selection.Current).Drawn);
                return null;
            }));

        commands.Register(new EditorCommand(
            "entity.move-to-view",
            m => m.Get(I18nKeys.CommandsEntityMoveToView),
            async (ctx, _) =>
            {
                if (_options.Selection.Current.Active is not { } id || ResolveSingleEntity(id) is not { } entity || FocusedCamera() is not { } camera) return null;
                var read = await App.CallAsync("world.get_components", new JsonObject { ["entity"] = entity, ["components"] = JsonUtil.StringArray(["icicle.ChildOf"]) });
                var parent = ValueCodec.TryDecodeEntityId(read?["components"]?["icicle.ChildOf"]?["parent"], out var of) ? await App.PlaceAsync(of.Raw) : null;
                var (at, turn) = (camera.Position, CameraMath.RotationOf(camera));
                var world = TransformMath.GlobalMatrix(new Transform(
                    new Vector3((float)at.X, (float)at.Y, (float)at.Z), new Quaternion((float)turn[0], (float)turn[1], (float)turn[2], (float)turn[3]), Vector3.One));
                if (!TransformMath.TransformUnder(world, parent).TryGetValue(out var local))
                    throw new InvalidOperationException($"\"{id}\" cannot get there: what it is in is scaled to nothing.");
                // Its size stays as it is.
                await ctx.CallAsync(App.Id, "world.mutate_components", new JsonObject
                {
                    ["entity"] = entity,
                    ["components"] = new JsonObject
                    {
                        ["icicle.Transform"] = new JsonObject
                        {
                            ["translation"] = new JsonArray(local.Translation.X, local.Translation.Y, local.Translation.Z),
                            ["rotation"] = new JsonArray(local.Rotation.X, local.Rotation.Y, local.Rotation.Z, local.Rotation.W),
                        },
                    },
                });
                return null;
            })
        {
            Icon = IconName.Viewport,
            Enabled = _ => _options.Selection.Current is not { Ids: [var id] } || ResolveSingleEntity(id) is not { } entity || App.LastIndex?.ComponentsOf(entity).Contains("icicle.Transform") != true
                ? static m => m.Get(I18nKeys.CommandsRequiresOneTransform)
                : FocusedCamera() is null ? static m => m.Get(I18nKeys.CommandsRequiresView) : null,
        });

        commands.Register(new EditorCommand(
            "viewport.frame-all",
            m => m.Get(I18nKeys.ViewportFrameAll),
            async (_, _) =>
            {
                await FrameBoxAsync(App.Cache.Hierarchy);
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
                SetSpeed(speed);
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
            "viewport.listen",
            m => m.Get(I18nKeys.ViewportListen),
            (_, args) =>
            {
                _sound.Turn(args is JsonObject obj && JsonNodeHelpers.TryGetBool(obj["on"], out var on) ? on : !_sound.On);
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Icon = IconName.Audio,
            Enabled = _ => !_hasSound ? static m => m.Get(I18nKeys.ViewportRequiresAudio)
                : IsPlaying ? static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying) : null,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["on"] = JsonSchemaValidator.BoolSchema(),
            }),
            Checked = _ => _sound.On,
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
                    await ctx.CallAsync(_options.Play.Main.Id, "render.set_upscaling", asked);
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

    private void RegisterBrush(EditorCommandRegistry commands, GroundBrush brush)
    {
        Func<MessageCatalog, string>? NeedsGround(CommandContext _) => brush.HasGround && !IsPlaying ? null : static m => m.Get(I18nKeys.ViewportRequiresTerrain);
        Func<MessageCatalog, string>? NeedsPlants(CommandContext ctx) => NeedsGround(ctx) ?? (brush.Kinds.Count > 0 ? null : static m => m.Get(I18nKeys.ViewportRequiresPlants));

        foreach (var (id, titleKey, _) in GroundBrush.Tools)
        {
            commands.Register(new EditorCommand($"tool.{id}", m => m.Get("viewport", titleKey), (_, _) =>
            {
                _tool = id;
                Bump();
                return Task.FromResult<JsonNode?>(null);
            })
            {
                Checked = _ => _tool == id,
                Enabled = id == GroundBrush.Plant ? NeedsPlants : NeedsGround,
            });
        }

        commands.Register(new EditorCommand("viewport.brush-plant", static m => m.Get(I18nKeys.ViewportBrushPlant), (_, args) =>
        {
            brush.SetKind((int)ValueOf(args, "kind"));
            _tool = GroundBrush.Plant;
            Bump();
            return Task.FromResult<JsonNode?>(null);
        })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { ["kind"] = JsonSchemaValidator.IntegerSchema(0) }, required: ["kind"]),
            Enabled = NeedsPlants,
            Ask = ctx => ctx.QuickPickAsync(new QuickPickSpec<JsonNode>(
                static m => m.Get(I18nKeys.ViewportSearchPlants),
                [.. brush.Kinds.Select(static (kind, i) => new QuickPickItem<JsonNode>(FormatNumber(i), new JsonObject { ["kind"] = i }, _ => kind.Name))],
                ActiveId: FormatNumber(brush.Kind))),
        });
        RegisterBrushNumber(commands, "viewport.brush-radius", "brushRadius", "radius", GroundBrush.Radii, () => brush.Radius, brush.SetRadius,
            static (m, v) => m.Format(I18nKeys.ViewportMeters, ("value", FormatNumber(v))), NeedsGround);
        RegisterBrushNumber(commands, "viewport.brush-strength", "brushStrength", "percent", GroundBrush.Strengths, () => 100.0 * brush.Strength, v => brush.SetStrength(v / 100.0),
            static (m, v) => m.Format(I18nKeys.ViewportPercent, ("value", FormatNumber(v))), NeedsGround);
        foreach (var (id, titleKey, steps) in new[] { ("viewport.brush-smaller", "brushSmaller", -1), ("viewport.brush-larger", "brushLarger", 1) })
        {
            commands.Register(new EditorCommand(id, m => m.Get("viewport", titleKey), (_, _) =>
            {
                brush.Grow(steps);
                Bump();
                return Task.FromResult<JsonNode?>(null);
            }) { Enabled = NeedsGround });
        }
    }

    private static double ValueOf(JsonNode? args, string name) => JsonNodeHelpers.TryGetDouble(args![name], out var value) ? value : throw new InvalidOperationException($"{name} must be a number.");

    private void RegisterBrushNumber(
        EditorCommandRegistry commands, string id, string titleKey, string name, ImmutableArray<double> choices, Func<double> now, Action<double> set,
        Func<MessageCatalog, double, string> label, Func<CommandContext, Func<MessageCatalog, string>?> enabled) =>
        commands.Register(new EditorCommand(id, m => m.Get("viewport", titleKey), (_, args) =>
        {
            set(ValueOf(args, name));
            Bump();
            return Task.FromResult<JsonNode?>(null);
        })
        {
            ParamsSchema = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject> { [name] = JsonSchemaValidator.NumberSchema() }, required: [name]),
            Enabled = enabled,
            Ask = ctx => ctx.QuickPickAsync(new QuickPickSpec<JsonNode>(
                static m => m.Get(I18nKeys.ViewportSearchValues),
                [.. choices.Select(v => new QuickPickItem<JsonNode>(FormatNumber(v), new JsonObject { [name] = v }, m => label(m, v)))],
                ActiveId: FormatNumber(now()))),
        });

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
        var playOutline = IsPlaying ? PlayEdge(t, _options.Play.ShownState) : null;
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
                Image = new UiImage(UiImageSource.FromWindowTexture(App.Id, win), UiImageFit.Fill),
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
                    _pointer = null;
                    _hovered = [];
                    if (_hotCell == index) { _hotHandle = null; _hotCell = -1; }
                },
                OnCapturePress = e =>
                {
                    if (e.Button == 2 && (Grab is not null || _brush?.IsPainting == true))
                    {
                        e.Stop();
                        EditorAsync.Track(CancelGesturesAsync(), "viewport.cancel_grab");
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

            if (!ShowsShot(index) && BuildCompass(ctx, cell.Camera) is { } compass)
                overlays.Add(compass);
            if (_brush is { HasGround: true } && !IsPlaying && !ShowsShot(index) && _gesture?.Kind != GestureKind.Fly) overlays.Add(BuildBrushBar(ctx, _brush));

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

    /// <summary>The bar of the brush, at the bottom of the picture while a Terrain is selected.</summary>
    private UiNode BuildBrushBar(BuildContext ctx, GroundBrush brush)
    {
        var m = ctx.Messages;
        // Another click puts the tool away.
        UiNode Tool(string id, IReadOnlyList<UiVectorStroke> look) => EditorControls.ChromeButton(ctx.Tokens, new ChromeButtonSpec(
            $"tool-{id}", ctx.CommandTooltip($"tool.{id}"), () => RunCommand(_tool == id ? "tool.move" : $"tool.{id}"), On: _tool == id, Drawing: look));
        string Text(string key, double value) => m.Format(_foldNarrow ? key == I18nKeys.ViewportBrushRadiusValue ? I18nKeys.ViewportMeters : I18nKeys.ViewportPercent : key, ("value", FormatNumber(value)));

        var plants = brush.Kinds;
        // Beside the compass, and in the middle where there is room for that.
        var side = 2.0 * FrameStatsOverlay.ChromeInset + (_foldShort ? CompassShortSize : FrameStatsOverlay.CompassSize);
        return new UiNode
        {
            Key = "brush-bar",
            Style = new UiStyle
            {
                Position = PositionMode.Absolute,
                Left = _foldMid ? FrameStatsOverlay.ChromeInset : side,
                Right = side,
                Bottom = FrameStatsOverlay.ChromeInset,
                FlexDirection = _foldMid ? FlexDirection.Column : FlexDirection.Row,
                JustifyContent = JustifyContent.Center,
                AlignItems = AlignItems.Start,
                Gap = 6.0,
            },
            Children =
            [
                EditorControls.ChromeGroup(ctx.Tokens, "shape", m.Get(I18nKeys.ViewportGroupShape),
                    [.. GroundBrush.Tools.Where(static tool => tool.Id != GroundBrush.Plant).Select(tool => Tool(tool.Id, tool.Look))]),
                .. plants.Count == 0 ? [] : new[]
                {
                    EditorControls.ChromeGroup(ctx.Tokens, "plants", m.Get(I18nKeys.ViewportGroupPlants),
                    [
                        Tool(GroundBrush.Plant, GroundBrush.Tools[^1].Look),
                        EditorControls.ChromeButton(ctx.Tokens, new ChromeButtonSpec(
                            "brush-plant", ctx.CommandTooltip("viewport.brush-plant"), () => RunCommand("viewport.brush-plant"),
                            Label: plants[brush.Kind].Name, Verbatim: true, Chevron: true, Padding: new Edges(0, 6, 0, 4))),
                    ]),
                },
                EditorControls.ChromeGroup(ctx.Tokens, "brush", m.Get(I18nKeys.ViewportGroupBrush),
                [
                    CommandButton(ctx, "viewport.brush-radius", "brush-radius", label: Text(I18nKeys.ViewportBrushRadiusValue, brush.Radius), chevron: true),
                    CommandButton(ctx, "viewport.brush-strength", "brush-strength", label: Text(I18nKeys.ViewportBrushStrengthValue, Math.Round(100.0 * brush.Strength)), chevron: true),
                ]),
            ],
        };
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
            .. _hasSound && !IsPlaying ? new[] { CommandButton(ctx, "viewport.listen", "listen", icon: IconName.Audio, on: _sound.On) } : [],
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
        if (e.Button == 0 && Brushing)
        {
            _pointer = (cellIndex, e.X, e.Y);
            if (GroundAt(cellIndex, e.X, e.Y) is not { } spot) return;
            e.Capture();
            _gesture = StartGesture(GestureKind.Brush, cellIndex, e);
            _brush!.Begin(_tool, reverse: shift, spot, App.Undo);
            _options.RequestFrame();
            return;
        }
        if (e.Button == 0)
        {
            var handle = HitGizmoAt(cellIndex, e.X, e.Y);
            if (handle.HasValue && CurrentGizmoPlacement() is { } placement && LensOf(cellIndex) is { } lens &&
                PixelIn(cellIndex, e.X, e.Y) is { } px)
            {
                e.Capture();
                _gesture = StartGesture(GestureKind.Gizmo, cellIndex, e);
                BeginGrab(cellIndex, placement, handle.Value, lens, px.X, px.Y, copyFirst: shift && placement.Tool == GizmoTool.Move);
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
        _pointer = (cellIndex, e.X, e.Y);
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
                case GestureKind.Gizmo when Grab is { } grab:
                    DragGrab(grab, e.X, e.Y, e.Modifiers.HasFlag(InputModifier.Control));
                    break;
            }
            return;
        }

        if (Brushing)
        {
            _hovered = [];
            _options.RequestFrame();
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
            _hovered = [];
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
                EndFly(g);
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
            case GestureKind.Brush:
                EditorAsync.Track(_brush!.EndAsync(), "viewport.end_stroke");
                break;
        }
    }

    private void OnPointerCancel()
    {
        if (_gesture?.Kind == GestureKind.Brush)
        {
            EditorAsync.Track(CancelStrokeAsync(), "viewport.cancel_stroke");
            return;
        }
        if (Grab is not null)
        {
            EditorAsync.Track(CancelGrabAsync(), "viewport.cancel_grab");
            return;
        }
        var g = _gesture;
        _gesture = null;
        if (g?.Kind == GestureKind.Fly) EndFly(g);
        else if (g?.Kind == GestureKind.Marquee) Bump();
    }

    private void EndFly(ActiveGesture g)
    {
        if (_defaultSpeed != g.StartSpeed) Remember("cameraSpeed", JsonValue.Create(_defaultSpeed));
        Bump();
    }

    private void OnWheel(int cellIndex, UiWheelEvent e)
    {
        e.Stop();
        var cam = _cells[cellIndex].Camera;
        if (cam is null || !double.IsFinite(e.Dy) || e.Dy == 0.0) return;

        var notches = Math.Clamp(e.Dy, -20.0, 20.0);
        if (_gesture?.Kind == GestureKind.Fly && _gesture.Cell == cellIndex)
        {
            SetSpeed(cam.Speed * Math.Pow(1.15, notches));
            _options.RequestFrame();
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

    private ActiveGesture StartGesture(GestureKind kind, int cell, UiPointerEvent e) => new()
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
        StartSpeed = _defaultSpeed,
    };

    private async Task PollHoverAsync(int cellIndex, double x, double y)
    {
        try
        {
            ulong[] over = (await PickAtAsync(cellIndex, x, y)).Entity is { } hit ? Outlined(Drawn([Reached(hit)])) : [];
            if (!over.AsSpan().SequenceEqual(_hovered))
            {
                _hovered = over;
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
        if (clickCount >= 2 && pick.Entity is { } part && App.LastIndex?.Promoted(part) is { } instance && instance != part)
            _entered = instance;
        var id = pick.Entity.HasValue ? ResolveSelectionId(pick.Entity.Value, pick.SceneId) : null;
        _options.Selection.Set(SelectionOps.Clicked(_options.Selection.Current, id, effectiveMods, StringComparer.Ordinal));
    }

    private async Task CompleteMarqueePickAsync(int cellIndex, double x0, double y0, double x1, double y1, InputModifier mods)
    {
        if (PixelsOf(cellIndex) is not { Width: > 0.0, Height: > 0.0 } pixels) return;
        var a = PixelAt(pixels, x0, y0);
        var b = PixelAt(pixels, x1, y1);
        // The part of the box that is in the picture.
        var (left, right) = (Math.Clamp(Math.Min(a.X, b.X), 0, (int)pixels.Width - 1), Math.Clamp(Math.Max(a.X, b.X), 0, (int)pixels.Width));
        var (top, bottom) = (Math.Clamp(Math.Min(a.Y, b.Y), 0, (int)pixels.Height - 1), Math.Clamp(Math.Max(a.Y, b.Y), 0, (int)pixels.Height));
        try
        {
            var raw = await App.CallAsync("render.pick_rect", new JsonObject
            {
                ["window"] = WindowOf(cellIndex),
                ["x"] = left,
                ["y"] = top,
                ["width"] = Math.Max(1, right - left),
                ["height"] = Math.Max(1, bottom - top),
            }) as JsonObject;
            var picked = new List<string>();
            if (raw?["entities"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is not JsonObject record) continue;
                    var (entity, sceneId) = ReadPickRecord(record);
                    if (entity is { } tree && App.LastIndex is { } index && index.IsPiece(index.Promoted(tree))) continue;
                    if (entity.HasValue) picked.Add(ResolveSelectionId(entity.Value, sceneId));
                }
            }
            var distinct = picked.Distinct(StringComparer.Ordinal).ToList();
            var effectiveMods = mods.HasFlag(InputModifier.Meta) ? mods | InputModifier.Control : mods;
            _options.Selection.Set(SelectionOps.Boxed(_options.Selection.Current, distinct, effectiveMods, StringComparer.Ordinal));
        }
        catch (Exception ex) { EditorAsync.ReportIfUnexpected("viewport.pick_rect", ex); }
    }

    /// <summary>What a click on <paramref name="entity"/> selects: the Scene Instance it is part of, unless that one is entered.</summary>
    private ulong Reached(ulong entity) =>
        App.LastIndex?.Promoted(entity) is { } instance && instance != _entered ? instance : entity;

    // Out of the Scene Instance once nothing of the Selection is in it.
    private void LeaveInstance()
    {
        if (_entered is null || App.LastIndex is not { } index) return;
        foreach (var e in Selected(_options.Selection.Current).Entities)
        {
            if (index.Promoted(e) == _entered) return;
        }
        _entered = null;
    }

    private string ResolveSelectionId(ulong entity, string? sceneId)
    {
        var reached = Reached(entity);
        if (reached == entity && sceneId is { Length: > 0 }) return sceneId;
        return App.LastIndex?.IdOf(reached) ?? SelectionIds.ForEntity(reached, null);
    }

    /// <summary>What draws <paramref name="entities"/>: each, and all parts of a Scene Instance.</summary>
    private ulong[] Drawn(IEnumerable<ulong> entities) =>
        App.LastIndex is { } index ? [.. entities.SelectMany(e => index.Derived(e).Prepend(e)).Distinct()] : [.. entities];

    /// <summary>What of <paramref name="drawn"/> gets an outline: no ground, or every blade of grass in front of it had one too.</summary>
    private ulong[] Outlined(ulong[] drawn) => App.LastIndex is { } index ? Array.FindAll(drawn, e => !index.IsPiece(e)) : drawn;

    // ---- Brush ----

    private Vector2? GroundAt(int cellIndex, double x, double y)
    {
        if (_cells[cellIndex].Camera is not { } cam || PictureOf(cellIndex) is not { Width: > 0, Height: > 0 } pic) return null;
        var (u, v) = ((x - pic.X) / pic.Width * 2.0 - 1.0, 1.0 - (y - pic.Y) / pic.Height * 2.0);
        return _brush?.Hit(CameraMath.RayOf(cam, u, v, pic.Width / pic.Height));
    }

    private void FollowBrush(double dt)
    {
        if (_brush is null) return;
        var active = IsPlaying || _options.Selection.Current.Active is not { } id ? null : ResolveSingleEntity(id);
        // What was just made is not in the index yet.
        var unknown = _options.Selection.Current.Active is not null && active is null && !IsPlaying;
        if (!_brush.Follow(App, active) && !unknown && !IsPlaying && _brushTools.Contains(_tool))
        {
            _tool = "move";
            Bump();
        }

        var at = Brushing && _pointer is { } p && (_gesture is null || _gesture.Kind == GestureKind.Brush) ? GroundAt(p.Cell, p.X, p.Y) : null;
        if (_brush.IsPainting)
        {
            if (at is { } spot) _brush.Go(spot, dt);
            _options.RequestFrame();
        }
        var ring = at is { } center ? _brush.RingAt(center, GizmoCenterColor) : null;
        for (var i = 0; i < _count && !IsPlaying; i++)
        {
            var layer = App.LeaseLayer(PanelIds.Viewport, BrushLayers[i]);
            if (ring is { } shown) layer.Draw(WindowsOfCell(i), in shown, GroundBrush.ShapesJson);
            else layer.Clear();
        }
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
        if (!_show.Gizmos || ActiveGizmoTool() is not { } gtool || _cachedGizmo.Targets.IsEmpty)
            return null;
        return TransformGizmo.Place(gtool, _space, _pivot, _cachedGizmo.Targets, _cachedBoxCenter);
    }

    private GizmoHandle? HitGizmoAt(int cellIndex, double x, double y)
    {
        var placement = CurrentGizmoPlacement();
        var lens = LensOf(cellIndex);
        var px = PixelIn(cellIndex, x, y);
        if (placement is null || !lens.HasValue || !px.HasValue) return null;
        var scale = _options.Surface()?.Tree.Scale ?? 1.0;
        return TransformGizmo.Hit(placement, lens.Value, px.Value.X, px.Value.Y, scale);
    }

    private void BeginGrab(
        int cellIndex,
        GizmoPlacement placement,
        GizmoHandle handle,
        GizmoLens lens,
        double px,
        double py,
        bool copyFirst)
    {
        var scale = _options.Surface()?.Tree.Scale ?? 1.0;
        if (TransformGizmo.StartDrag(placement, handle, lens, px, py, scale) is not { } gizmo) return;
        var labelKey = placement.Tool switch
        {
            GizmoTool.Move => "toolMove",
            GizmoTool.Rotate => "toolRotate",
            _ => "toolScale",
        };
        var app = App;
        var before = _options.Selection.Current;
        var copies = before;
        var grab = new ActiveGrab { Cell = cellIndex, Gizmo = gizmo, Moving = _cachedGizmo };

        // The copies belong to the drag's own group, and without them it has nothing to move.
        async Task<bool> CopyAsync(IUndoRecorder group)
        {
            var copied = await _registry!.RunInAsync(app.Undo, group, "entity.duplicate", null, CommandSource.Button);
            if (!copied.Ok) return false;
            copies = _options.Selection.Current;
            await app.CurrentAsync();
            grab.Moving = await ReadGizmoTargetsAsync(app, copies);
            return !grab.Moving.Entities.IsEmpty;
        }

        _hotHandle = handle;
        _hotCell = cellIndex;
        _grab = grab;
        grab.Drag = new UndoableDrag<GizmoChange>(new DragTarget<GizmoChange>(
            Label: m => m.Get("viewport", labelKey),
            Undo: app.Undo,
            Preview: (change, group) => app.ApplyAsync(MoveOps(grab.Moving, change), group),
            Write: (change, group) => app.ApplyAsync(MoveOps(grab.Moving, change), group),
            Revert: () =>
            {
                // The copies are about to go, unless something else is selected by now.
                if (!ReferenceEquals(copies, before) && SameSelection(copies, _options.Selection.Current)) _options.Selection.Set(before);
                // The next drag may have begun while this one was put back.
                if (ReferenceEquals(_grab, grab) && _gesture?.Kind == GestureKind.Gizmo) _gesture = null;
                InvalidateGizmoCache();
                Bump();
                return Task.CompletedTask;
            },
            Toast: toast => _registry?.CreateContext(CommandSource.Button, interactive: true).Toast(toast),
            Prepare: copyFirst && _registry is not null ? CopyAsync : null));
        _options.RequestFrame();
    }

    private static JsonArray MoveOps(GizmoTargets moving, GizmoChange change)
    {
        var ops = new JsonArray();
        for (var i = 0; i < moving.Entities.Length; i++)
        {
            if (moving.Nested[i]) continue;
            var pose = TransformGizmo.ApplyChange(change, moving.Targets[i]);
            ops.Add((JsonNode)new JsonObject
            {
                ["op"] = "mutate",
                ["entity"] = moving.Entities[i],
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
        return ops;
    }

    private void DragGrab(ActiveGrab grab, double x, double y, bool flipSnap)
    {
        if (LensOf(grab.Cell) is not { } lens || PixelsOf(grab.Cell) is not { } pixels) return;
        var px = PixelAt(pixels, x, y);
        var scale = _options.Surface()?.Tree.Scale ?? 1.0;
        var useMoveSnap = _snap.Enabled ^ flipSnap;
        var useAngleSnap = _angleSnap.Enabled ^ flipSnap;
        grab.Drag!.Move(TransformGizmo.DragChange(
            grab.Gizmo,
            lens,
            px.X,
            px.Y,
            moveSnap: useMoveSnap ? _snap.Step : null,
            angleSnapDeg: useAngleSnap ? _angleSnap.Step : null,
            scale: scale));
        _options.RequestFrame();
    }

    private void ReleaseGrab()
    {
        if (Grab is not { } grab) return;
        EditorAsync.Track(grab.Drag!.ReleaseAsync(), "viewport.release_grab");
        // Until the next read tells where they are, they are where the drag left them.
        var (moving, change) = (grab.Moving, grab.Gizmo.Change);
        _cachedGizmo = moving with
        {
            Targets = [.. moving.Targets.Select((t, i) => moving.Nested[i] ? t : t with { Local = TransformGizmo.ApplyChange(change, t) })],
        };
        if (_cachedBoxCenter is { } center) _cachedBoxCenter = Taken(center, change);
        InvalidateGizmoCache();
        _options.RequestFrame();
    }

    /// <summary>Where a drag took the middle of what it moves: a turn or scale is about it.</summary>
    private static Vec3D Taken(Vec3D middle, GizmoChange change) => change is MoveGizmoChange move ? middle + move.Delta : middle;

    private void LeaseGizmoLayers(double now, double dpr)
    {
        var sel = _options.Selection.Current;
        if (!SameSelection(sel, _cachedSelection))
        {
            _cachedSelection = sel;
            _lastGizmoRead = double.NegativeInfinity;
            _lastGizmoStamp = null;
            if (sel.Ids.Length == 0)
            {
                _cachedGizmo = GizmoTargets.None;
                _cachedBoxCenter = null;
            }
        }

        var gizmoVersion = App.ChangeVersion;
        var gizmoIdle = gizmoVersion.HasValue &&
            _lastGizmoStamp is { } gs &&
            ReferenceEquals(gs.App, App) &&
            gs.Version == gizmoVersion.Value;
        var gizmoVersionChanged = gizmoVersion.HasValue && !gizmoIdle;
        if (Grab is null && sel.Ids.Length > 0 && !_readingGizmo && !gizmoIdle &&
            (gizmoVersionChanged || now - _lastGizmoRead >= GizmoReadMs))
        {
            _lastGizmoRead = now;
            _readingGizmo = true;
            EditorAsync.Track(ReadSelectedTargetsAsync(App, gizmoVersion), "viewport.read_gizmo");
        }

        var grab = Grab;
        var placement = grab is not null
            ? grab.Gizmo.Gizmo with { Origin = Taken(grab.Gizmo.Gizmo.Origin, grab.Gizmo.Change) }
            : CurrentGizmoPlacement();
        var gizmoColors = _theme?.Color.Gizmo;

        for (var i = 0; i < _count; i++)
        {
            var layer = App.LeaseLayer(PanelIds.Viewport, IsPlaying ? PlayGizmoLayer : GizmoLayers[i]);
            if (placement is not null && gizmoColors is { } gc && !ShowsShot(i) && LensOf(i) is { } lens)
            {
                var hot = _hotCell == i ? _hotHandle : null;
                var drag = grab is not null && grab.Cell == i ? grab.Gizmo : null;
                var rotChange = drag?.Change as RotateGizmoChange;
                var hasSweep = rotChange is not null && drag!.From.HasValue;
                var gizmoKey = new GizmoKey(
                    placement.Tool,
                    placement.Origin,
                    placement.AxisX,
                    placement.AxisY,
                    placement.AxisZ,
                    CameraKey.From(lens.Camera),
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
                layer.Draw(WindowsOfCell(i), in gizmoKey, static k =>
                {
                    var placed = new GizmoPlacement(k.Tool, k.Origin, k.AxisX, k.AxisY, k.AxisZ);
                    var cam = k.Camera.ToCamera();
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
                    return TransformGizmo.ShapesJson(placed, new GizmoLens(cam, k.Width, k.Height), k.Scale, pal, k.Hot, sweep);
                });
            }
            else
            {
                layer.Clear();
            }
        }
    }

    private async Task ReadSelectedTargetsAsync(AppSession targetApp, long? versionBefore)
    {
        try
        {
            _cachedGizmo = await ReadGizmoTargetsAsync(targetApp, _options.Selection.Current);
            if (_cachedGizmo.Entities.IsEmpty)
            {
                _cachedBoxCenter = null;
                return;
            }

            var boundsArr = new JsonArray();
            foreach (var e in Drawn(_cachedGizmo.Entities)) boundsArr.Add((JsonNode?)JsonValue.Create(e));
            try
            {
                var bObj = await targetApp.CallAsync("render.bounds", new JsonObject { ["entities"] = boundsArr }) as JsonObject;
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

    private async Task<GizmoTargets> ReadGizmoTargetsAsync(AppSession app, Selection<string> sel)
    {
        var ids = ResolvedEntities(sel.Ids);
        // Place the active entity last to match TransformGizmo.Place semantics.
        if (sel.Active is { } activeId && ResolveSingleEntity(activeId) is { } active && ids.Remove(active))
            ids.Add(active);

        var idSet = new HashSet<ulong>(ids);
        var index = app.LastIndex;
        var entitiesBuilder = ImmutableArray.CreateBuilder<ulong>(ids.Count);
        var targetsBuilder = ImmutableArray.CreateBuilder<GizmoTarget>(ids.Count);
        var nestedBuilder = ImmutableArray.CreateBuilder<bool>(ids.Count);
        foreach (var ent in ids)
        {
            var info = await app.CallAsync("world.get_components", new JsonObject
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
                if (await app.PlaceAsync(parentEnt) is { } place) parentMat = Array.ConvertAll(place, static v => (double)v);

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
        return new GizmoTargets(entitiesBuilder.ToImmutable(), targetsBuilder.ToImmutable(), nestedBuilder.ToImmutable());
    }

    private async Task ObserveSchemaAsync(Task<JsonNode?> read)
    {
        var hasSound = (await read)?["components"]?[SoundGizmo.Source] is not null;
        if (!ReferenceEquals(read, _schemaRead) || hasSound == _hasSound) return;
        _hasSound = hasSound;
        Bump();
    }

    private void LeaseVolumeLayers()
    {
        var selected = Selected(_options.Selection.Current).Entities;
        if (_show.Gizmos)
        {
            var volumesVersion = App.ChangeVersion;
            var volumesIdle = volumesVersion.HasValue &&
                _lastVolumesStamp is { } vs &&
                ReferenceEquals(vs.App, App) &&
                ReferenceEquals(vs.Selected, selected) &&
                vs.Cutscene == (Looked?.Version ?? 0) &&
                vs.Version == volumesVersion.Value;
            if (!_volumesDisabled && !_readingVolumes && !volumesIdle &&
                (volumesVersion.HasValue || (_volumeFrameCounter++ % VolumePollStride) == 0))
            {
                _readingVolumes = true;
                EditorAsync.Track(PollVolumesAsync(App, volumesVersion, selected), "viewport.poll_volumes");
            }
        }

        var decals = _show.Gizmos ? SelectedDecals() : [];
        var shown = _show.Gizmos && (!_volumes.IsDefaultOrEmpty || decals.Length > 0 || _physics.Count > 0 || _sounds.Count > 0 || _shots.Count > 0);
        var key = shown ? new VolumesKey(_volumes.IsDefault ? [] : _volumes, selected, decals, _physics, _sounds, _shots) : default;
        for (var i = 0; i < _count; i++)
        {
            var layer = App.LeaseLayer(PanelIds.Viewport, IsPlaying ? PlayVolumeLayer : VolumeLayers[i]);
            if (shown && !ShowsShot(i))
                layer.Draw(WindowsOfCell(i), in key, static k =>
                {
                    var shapes = VolumeGizmo.ShapesJson(k.Volumes, new HashSet<ulong>(k.Selected));
                    foreach (var shape in VolumeGizmo.DecalShapesJson(k.Decals)) shapes.Add(shape!.DeepClone());
                    foreach (var shape in PhysicsGizmo.ShapesJson(k.Physics)) shapes.Add(shape!.DeepClone());
                    foreach (var shape in SoundGizmo.ShapesJson(k.Sounds)) shapes.Add(shape!.DeepClone());
                    foreach (var shape in ShotGizmo.ShapesJson(k.Shots)) shapes.Add(shape!.DeepClone());
                    return shapes;
                });
            else
                layer.Clear();
        }
    }

    /// <summary>The world matrices of the selected Decals, 12 numbers each, as the drag under way leaves them.</summary>
    private double[] SelectedDecals()
    {
        if (App.LastIndex is not { } index) return [];
        var grab = Grab;
        var selected = grab?.Moving ?? _cachedGizmo;
        var matrices = new List<double>();
        for (var i = 0; i < selected.Entities.Length; i++)
        {
            if (!index.ComponentsOf(selected.Entities[i]).Contains("icicle.Decal", StringComparer.Ordinal)) continue;
            var target = selected.Targets[i];
            if (grab is not null && !selected.Nested[i]) target = target with { Local = TransformGizmo.ApplyChange(grab.Gizmo.Change, target) };
            matrices.AddRange(TransformGizmo.WorldOf(target));
        }
        return [.. matrices];
    }

    private async Task PollVolumesAsync(AppSession targetApp, long? versionBefore, ulong[] selected)
    {
        try
        {
            var looked = Looked;
            var cutscene = looked?.Version ?? 0;
            var res = await targetApp.CallAsync("volume.list");
            if (!ReferenceEquals(targetApp, App)) return;
            // Drawing makes the App step, after which the Volumes are read again: only other Volumes may draw again.
            if (!JsonNode.DeepEquals(res, _volumesRead)) (_volumesRead, _volumes) = (res, VolumeGizmo.ParseList(res));
            var physics = await ReadSelectedAsync(targetApp, selected, PhysicsGizmo.ReadAsync);
            var sounds = await ReadSelectedAsync(targetApp, selected, SoundGizmo.ReadAsync);
            var shots = looked is null ? [] : await ReadSelectedAsync(targetApp, [], (app, _, _) => ShotGizmo.ReadAsync(app, looked));
            if (!ReferenceEquals(targetApp, App)) return;
            if (!JsonNode.DeepEquals(physics, _physics)) _physics = physics;
            if (!JsonNode.DeepEquals(sounds, _sounds)) _sounds = sounds;
            if (!JsonNode.DeepEquals(shots, _shots)) _shots = shots;
            if (versionBefore.HasValue)
                _lastVolumesStamp = (targetApp, versionBefore.Value, selected, cutscene);
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("viewport.poll_volumes", ex);
            if (!ReferenceEquals(targetApp, App)) return;
            _volumesDisabled = true;
            (_volumesRead, _volumes) = (null, []);
        }
        finally
        {
            _readingVolumes = false;
        }
    }

    private static async Task<JsonArray> ReadSelectedAsync(AppSession app, ulong[] selected, Func<AppSession, EntityIndex, IEnumerable<ulong>, Task<JsonArray>> read)
    {
        if (app.LastIndex is not { } index) return [];
        try
        {
            return await read(app, index, selected);
        }
        catch (Exception ex)
        {
            // An Entity that is gone by now leaves the Selection with the next index.
            EditorAsync.ReportIfUnexpected("viewport.poll_selected", ex);
            return [];
        }
    }

    private void LeaseHighlightLayers()
    {
        if (_theme is null) return;
        var vpColors = _theme.Color.Viewport;

        var windows = IsPlaying ? PlayWindows : FirstWindows[_count];
        // Lines around things are not in the picture that the player gets.
        var outline = _show.Outline && !ShowsShot(0);
        var (_, _, outlined, active) = Selected(_options.Selection.Current);
        // The ring says enough about the ground that is worked on.
        outline &= !Brushing;
        App.LeaseLayer(PanelIds.Viewport, "hover").Highlight(windows, outline ? _hovered : [], 0, vpColors.Hover);
        App.LeaseLayer(PanelIds.Viewport, "selection").Highlight(windows, outline ? outlined : [], 1, vpColors.Selection);
        App.LeaseLayer(PanelIds.Viewport, "active").Highlight(windows, outline ? active : [], 2, vpColors.Active);
    }

    /// <summary>The Entities <paramref name="sel"/> names, what draws them, and what of it and of the active one gets an outline; resolved once per selection or index change.</summary>
    private (ulong[] Entities, ulong[] Drawn, ulong[] Outlined, ulong[] Active) Selected(Selection<string> sel)
    {
        var (last, app, index, selected) = _selected;
        var current = App.LastIndex;
        if (ReferenceEquals(app, App) && ReferenceEquals(index, current) && SameSelection(sel, last))
            return selected;
        ulong[] entities = [.. ResolvedEntities(sel.Ids)];
        var drawn = Drawn(entities);
        selected = (entities, drawn, Outlined(drawn), Outlined(Drawn(sel.Active is { } id && ResolveSingleEntity(id) is { } active ? [active] : [])));
        _selected = (sel, App, current, selected);
        return selected;
    }

    private static bool SameSelection(Selection<string> a, Selection<string>? b) =>
        ReferenceEquals(a, b) || a.SequenceEquals(b, StringComparer.Ordinal);

    private void SyncStats(double now, bool visible)
    {
        var overlay = StatsOverlay;
        var other = IsPlaying ? _mainStats : _gameStats;
        other.Hide();

        overlay.Frame(now, _show.Stats && visible);
        // The tables fit the focused cell's last laid-out size; rebuild when it changes.
        var size = PictureOf(_focused) is { } r ? (r.Width, r.Height) : (0.0, 0.0);
        if (_show.Stats && size != _statsSize)
        {
            _statsSize = size;
            Bump();
        }
    }

    private void LeaseSplitWindows(bool visible)
    {
        if (IsPlaying)
        {
            WindowLeaseOf(0).Enable(visible);
            return;
        }
        // A split Window the Edit App never added stays absent until its cell is shown.
        for (var i = 1; i < Windows.Length; i++)
            WindowLeaseOf(i).Enable(i < _count);
    }

    // The Edit App's main exists from the start; split cells and the Play App's viewport Window are added.
    private WindowLease WindowLeaseOf(int cell) =>
        App.LeaseWindow(PanelIds.Viewport, WindowOf(cell), add: IsPlaying || cell > 0);

    private ImmutableArray<string> WindowsOfCell(int cell) => IsPlaying ? PlayWindows : CellWindows[cell];

    // ---- Camera Helpers ----

    private async Task ReadCameraAsync(int index, CellState cell)
    {
        var targetApp = App;
        try
        {
            // During Play the viewport Window has no view until it gets an override, so start from the game camera on main.
            var win = Windows[index];
            var res = await targetApp.CallAsync("render.view_info") as JsonObject;
            if (!ReferenceEquals(targetApp, App)) return;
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
                    var flat = JsonNodeHelpers.TryGetString(vo["path"], out var path) ? FlatRenderPaths.IndexOf(path) : -1;
                    var rank = flat >= 0 ? flat : FlatRenderPaths.Length;
                    if (rank > bestRank)
                    {
                        bestRank = rank;
                        bestTransform = transformMat;
                        bestProjection = projMat;
                        if (rank == FlatRenderPaths.Length) break;
                    }
                }
                // A hidden Game panel turns main off during Play, so fall back to the camera of the Edit cell in focus.
                var cam = bestTransform is not null && bestProjection is not null
                    ? CameraMath.FromTransform(bestTransform, bestProjection) with { Speed = _defaultSpeed }
                    : _edit is { } edit ? edit.Cells[edit.Focused].Camera : null;
                if (cam is not null)
                {
                    if (bestTransform is not null) _flat = bestRank < FlatRenderPaths.Length;
                    // During Play the camera was read from main, so the viewport Window still needs it sent.
                    if (!IsPlaying) WindowLeaseOf(index).AdoptView(cam);
                    cell.Camera = cam;
                    cell.Guessed = bestTransform is null;
                    Bump();
                }
            }
        }
        catch (Exception ex) { EditorAsync.ReportIfUnexpected("viewport.read_camera", ex); }
        finally
        {
            cell.ReadingCamera = false;
        }
    }

    /// <summary>The camera of the cell in focus; null until the App has shown something.</summary>
    public EditorCamera? FocusedCamera() => _cells[_focused].Camera;

    /// <summary>The Cutscene that the Timeline shows, while its Scene is edited.</summary>
    private CutsceneSession? Looked => !IsPlaying && _options.Cutscenes is { Player: not null, Data: not null } cutscenes ? cutscenes : null;

    /// <summary>Whether a cell shows what the Cutscene shows. That is the first, for the Camera of the Game draws to its Window.</summary>
    private bool ShowsShot(int cell) => cell == 0 && Looked is { Through: true, IsPreviewed: true };

    private void SetCamera(int index, EditorCamera camera, bool rebuild = true)
    {
        // Whoever moves the own camera wants to see through it.
        if (ShowsShot(index)) _options.Cutscenes!.Through = false;
        _cells[index].Camera = camera;
        _cells[index].Guessed = false;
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
            SetCamera(_focused, (cell.PerspectiveBackup ?? cam with { Projection = CameraProjection.Perspective }) with { Speed = cam.Speed });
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
        var res = await App.CallAsync("render.bounds", new JsonObject { ["entities"] = arr }) as JsonObject;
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

    // The Play App's single viewport cell starts from the game camera, in the View Mode of the cell in focus; the Edit cells wait for Stop.
    private void EnterPlay()
    {
        _edit = ([.. _cells], _count, _focused, _flat);
        _cells[0] = new CellState { Mode = _cells[_focused].Mode };
        (_count, _focused) = (1, 0);
        ForgetShownWorld();
        Bump();
    }

    private void LeavePlay()
    {
        if (_edit is not { } edit) return;
        _edit = null;
        edit.Cells.CopyTo(_cells, 0);
        (_count, _focused, _flat) = (edit.Count, edit.Focused, edit.Flat);
        ForgetShownWorld();
        // The fly speed is one for all, also when it was set during Play.
        SetSpeed(_defaultSpeed);
        Bump();
    }

    private void ForgetShownWorld()
    {
        (_volumesRead, _volumes, _physics, _sounds) = (null, [], [], []);
        _volumesDisabled = false;
        _lastVolumesStamp = null;
        _hovered = [];
        _entered = null;
        _hotHandle = null;
        _hotCell = -1;
        _brush?.Forget();
        _cachedGizmo = GizmoTargets.None;
        _cachedBoxCenter = null;
        InvalidateGizmoCache();
    }

    private void HandleAppReplaced(AppSession session)
    {
        if (!ReferenceEquals(session, App)) return;
        ForgetShownWorld();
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

    /// <summary>The cell's picture in screen pixels; its size is that of the cell's Window.</summary>
    private DeviceRect? PixelsOf(int cellIndex) =>
        _options.Surface() is { } s && PictureOf(cellIndex) is { } r ? UiPaint.SnapRect(r.X, r.Y, r.Width, r.Height, s.Tree.Scale) : null;

    /// <summary>The pixel of the picture <paramref name="picture"/> a logical window point is on, or how far outside it is.</summary>
    private (int X, int Y) PixelAt(DeviceRect picture, double x, double y)
    {
        var scale = _options.Surface()!.Tree.Scale;
        // A whole pixel divided by the scale and multiplied again may end just below itself.
        int On(double at, double origin) => (int)(Math.Floor(at * scale + 1e-6) - origin);
        return (On(x, picture.X), On(y, picture.Y));
    }

    /// <summary>Like <see cref="PixelAt"/>, and nothing outside the cell's picture.</summary>
    private (int X, int Y)? PixelIn(int cellIndex, double x, double y) =>
        PixelsOf(cellIndex) is { } picture && PixelAt(picture, x, y) is var px &&
        px.X >= 0 && px.Y >= 0 && px.X < picture.Width && px.Y < picture.Height ? px : null;

    private GizmoLens? LensOf(int cellIndex) =>
        _cells[cellIndex].Camera is { } cam && PixelsOf(cellIndex) is { Width: > 0.0, Height: > 0.0 } picture
            ? new GizmoLens(cam, picture.Width, picture.Height)
            : null;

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
        return App.LastIndex?.EntityOf(id);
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
        _stored[key] = value.DeepClone();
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

    private bool GetShowFlag(string flag) => ShownIn(_show, flag);

    private static bool DefaultShow(string flag) => ShownIn(new ShowState(), flag);

    private static bool ShownIn(ShowState show, string flag) => flag switch
    {
        "grid" => show.Grid,
        "gizmos" => show.Gizmos,
        "outline" => show.Outline,
        _ => show.Stats,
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

    /// <summary>Bumps the panel's version and asks the shell to rebuild, for example when the status feed it draws changed.</summary>
    public void Invalidate() => Bump();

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

    private void SetSpeed(double speed)
    {
        _defaultSpeed = ClampSpeed(speed);
        foreach (var cell in _cells)
        {
            if (cell.Camera is { } cam) cell.Camera = cam with { Speed = _defaultSpeed };
        }
    }

    private static string FormatNumber(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string FeedSignature(IStatusFeedSnapshot feed) =>
        $"{feed.Gpu?.Software}|{feed.Gpu?.Name}|{feed.MissingUpscaler}";

    private static (ulong? Entity, string? SceneId) ReadPickRecord(JsonObject record) =>
        (ReadOptionalEntity(record["entity"]), JsonNodeHelpers.TryGetString(record["sceneId"], out var sid) ? sid : null);

    private static ulong? ReadOptionalEntity(JsonNode? node) =>
        ValueCodec.TryDecodeEntityId(node, out var entity) ? entity.Raw : null;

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

    private static WorldBox? ReadBox(JsonObject? obj)
    {
        if (obj is null) return null;
        var min = ReadVec3(obj["min"]);
        var max = ReadVec3(obj["max"]);
        return min.HasValue && max.HasValue ? new WorldBox(min.Value, max.Value) : null;
    }

}
