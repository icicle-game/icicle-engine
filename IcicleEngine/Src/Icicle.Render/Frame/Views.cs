using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Upscale;
using Icicle.Render.Deferred;

namespace Icicle.Render;

public sealed record WindowSummary(int Width, int Height, bool Enabled, bool Presented);

/// <summary>What the Cameras show in each window, and how: the way it is drawn and the scaling.</summary>
public sealed class RenderViews : IResource<RenderViews>, IGoesBack
{
    static ResourceDefinition<RenderViews> IResource<RenderViews>.Definition => Resource;

    public static ResourceDefinition<RenderViews> Resource { get; } =
        ResourceDefinition.DefineObject<RenderViews>("icicle.RenderViews", state: false);

    private sealed record RenderedView(
        int FrameIndex,
        float[] Transform,
        float[] Projection,
        (uint Width, uint Height) RenderSize,
        (uint Width, uint Height) DisplaySize,
        UpscaleKind? Backend,
        Entity Camera,
        bool Overridden,
        uint Cut);

    private ViewTargets _targets;
    private List<CameraView> _extracted = [];
    private List<CameraView> _views = [];
    private readonly Dictionary<string, ResolvedViewOverride> _overrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ViewMode> _windowModes = new(StringComparer.Ordinal);
    private readonly Dictionary<Entity, ViewMode> _cameraModes = [];
    private readonly Dictionary<string, ViewMode> _resolvedModes = new(StringComparer.Ordinal);
    private bool _inspectingVisibility;
    private bool _editing;
    private MainCameras _main = MainCameras.None;
    private readonly HashSet<string> _overriddenIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GridSettings> _grids = new(StringComparer.Ordinal);
    private ConsoleValues? _console;
    private int _consoleRevisionSeen;
    // What was asked of a Window: null keeps it at full size, and one that is not here goes by what the Project says.
    private readonly Dictionary<string, UpscalingSettings?> _windowUpscaling = new(StringComparer.Ordinal);
    private readonly Dictionary<Entity, UpscalingSettings> _cameraUpscaling = [];
    private readonly Dictionary<string, RenderedView> _rendered = new(StringComparer.Ordinal);
    private long _lastRenderedStep = long.MinValue;
    private int _lastRenderedRevision = -1;
    private int _framesSinceChange;
    private int _convergeFrames;
    private int _inputsChanged;
    private int _revisionAtStepStart;
    private uint _tickAfterFrame;
    private long _assetChangesSeen;
    private int _replacements;

    public Func<IReadOnlyDictionary<string, WindowSummary>>? WindowSummariesProvider { get; set; }
    public INativeUpscaler? NativeUpscaler { get; set; }
    public GpuAdapterInfo? AdapterInfo { get; set; }

    public void SetDirectViews(IReadOnlyList<CameraView> views)
    {
        _views = [.. views];
    }

    public RenderViews(ViewTargets? initialTargets = null)
    {
        _targets = initialTargets ?? new ViewTargets(new Dictionary<string, IGpuTexture>(StringComparer.Ordinal), []);
    }

    /// <summary>The pictures that the Cameras draw into, such as that of the window <c>main</c>.</summary>
    public ViewTargets Targets
    {
        get => _targets;
        set
        {
            _targets = value;
            Resolve();
        }
    }

    public bool Enabled { get; set; } = true;
    /// <summary>
    /// What each Camera shows, in the order in which they are drawn; a System that runs before Extract sees those of the last
    /// frame.
    /// </summary>
    public IReadOnlyList<CameraView> Views => _views;

    // Where the pointer is in the World goes by the View it was over.
    bool IGoesBack.IsLocal => true;

    object IGoesBack.Capture() => (_extracted, _views);

    void IGoesBack.GoBack(object image) => (_extracted, _views) = ((List<CameraView>, List<CameraView>))image;

    public IReadOnlyDictionary<string, ViewMode> Modes => _resolvedModes;
    public IReadOnlyDictionary<string, GridSettings> Grids => _grids;

    public IReadOnlyDictionary<string, WindowSummary> Windows
    {
        get
        {
            if (WindowSummariesProvider is not null) return WindowSummariesProvider();
            var map = new Dictionary<string, WindowSummary>(_targets.Windows.Count, StringComparer.Ordinal);
            foreach (var (id, tex) in _targets.Windows)
                map[id] = new WindowSummary((int)tex.Width, (int)tex.Height, true, false);
            return map;
        }
    }

    public string KnownWindow(string id)
    {
        if (Windows.ContainsKey(id)) return id;
        throw IcicleError.UnknownName("Window", id, Windows.Keys, "window");
    }

    public void Extract(World world) => Extract(world, false);

    internal void Extract(World world, bool editing)
    {
        if (!Enabled) return;
        _editing = editing;
        _console = world.FindObjectResource<ConsoleValues>(ConsoleValues.Resource);
        var hidden = world.FindObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        _inspectingVisibility = hidden is { Only: true } or { Entities.Count: > 0 };
        _extracted = CameraComponents.ExtractViews(world, _targets, out _main);

        if (_replacements != world.Replacements)
        {
            _replacements = world.Replacements;
            _rendered.Clear();
        }
        if (world.Shown is not null)
        {
            // Only what draws runs in a past Step, and a Camera made after it is still there in the present.
            StepStarted(world);
            Resolve();
            return;
        }

        // What was set for a Camera goes with it, so an Entity given a Camera again starts fresh.
        foreach (var camera in _cameraModes.Keys)
            if (!HasCamera(world, camera)) _cameraModes.Remove(camera);
        foreach (var camera in _cameraUpscaling.Keys)
            if (!HasCamera(world, camera)) _cameraUpscaling.Remove(camera);
        foreach (var (window, ov) in _overrides)
            if (ov.Camera is { } camera && !HasCamera(world, camera)) _overrides.Remove(window);
        Resolve();
    }

    internal static bool HasCamera(World world, Entity entity) =>
        world.Alive(entity) && world.Get(entity, CameraComponents.Camera) is not null;

    public void SetOverride(string window, ResolvedViewOverride? @override)
    {
        if (@override is null) _overrides.Remove(window);
        else _overrides[window] = @override;
        Resolve();
    }

    public bool HasOverride(string window) => _overrides.ContainsKey(window);

    /// <summary>
    /// Shows the window in another way, such as lighting only, or just the View of <paramref name="camera"/>, which only "main" has;
    /// <see cref="ViewMode.Lit"/> goes back to normal.
    /// </summary>
    public void SetMode(string window, ViewMode mode, Entity? camera = null)
    {
        RequireCameras(window, camera);
        if (camera is { } c)
        {
            if (mode == ViewMode.Lit) _cameraModes.Remove(c);
            else _cameraModes[c] = mode;
        }
        else
        {
            if (mode == ViewMode.Lit) _windowModes.Remove(window);
            else _windowModes[window] = mode;
        }
        Resolve();
    }

    public void SetGrid(string window, GridSettings? grid)
    {
        if (grid is null) _grids.Remove(window);
        else _grids[window] = grid;
    }

    /// <summary>
    /// Draws the 3D picture of the window, or just that of <paramref name="camera"/>, which only "main" has, smaller and scales it
    /// up, in place of what the Project says; null draws it at full size. Throws when the GPU has no such upscaler.
    /// </summary>
    public void SetUpscaling(string window, UpscalingSettings? settings, Entity? camera = null)
    {
        RequireCameras(window, camera);
        if (settings is not null && settings.Backend != "none") RequireUpscaler(settings.Backend);
        if (camera is { } c)
        {
            if (settings is null || settings.Backend == "none") _cameraUpscaling.Remove(c);
            else _cameraUpscaling[c] = settings;
        }
        else
        {
            _windowUpscaling[window] = settings is null || settings.Backend == "none" ? null : settings;
        }
        Resolve();
    }

    private static void RequireCameras(string window, Entity? camera)
    {
        if (camera is not null && window != "main")
            throw new ArgumentException($"A camera cannot be named for Window \"{window}\": only main has Cameras.", nameof(camera));
    }

    /// <summary>The upscaling that the Project gives every window; null without any.</summary>
    internal UpscalingSettings? ProjectUpscaling { get; set; }

    /// <summary>What <see cref="SetUpscaling"/> set for <paramref name="window"/>, or else what the Project says; null at full size.</summary>
    public UpscalingSettings? UpscalingSetting(string window) =>
        _windowUpscaling.TryGetValue(window, out var asked) ? asked : ProjectUpscaling;

    /// <summary><see cref="UpscalingSetting"/> under what the Dev Console has set.</summary>
    internal UpscalingSettings? UpscalingOf(string window) =>
        window == "main" && _console is { } values ? RenderViewsPlugin.Upscaling(UpscalingSetting(window), values) : UpscalingSetting(window);

    /// <summary>What <see cref="SetMode"/> set for <paramref name="window"/>.</summary>
    public ViewMode WindowMode(string window) => _windowModes.GetValueOrDefault(window, ViewMode.Lit);

    /// <summary>Throws when the GPU has no upscaler <paramref name="backend"/>.</summary>
    internal void RequireUpscaler(string backend)
    {
        if (UpscaleSelection.ResolveRequestedBackend(backend, NativeUpscaler, AdapterInfo) is not null) return;
        var available = string.Join(", ", UpscaleSelection.AvailableBackends(NativeUpscaler, AdapterInfo));
        throw new IcicleError(
            IcicleErrorCodes.BadState,
            $"Upscaler \"{backend}\" is unavailable. Available backends: {available}.",
            path: "backend",
            hint: $"Choose one of: {available}, or \"auto\".");
    }

    public void RemoveWindow(string window)
    {
        _overrides.Remove(window);
        _windowModes.Remove(window);
        _grids.Remove(window);
        _windowUpscaling.Remove(window);
        Resolve();
    }

    public ViewMode ModeOf(string viewId) =>
        _resolvedModes.TryGetValue(viewId, out var m) ? m : ViewMode.Lit;

    public bool IsOverridden(string viewId) => _overriddenIds.Contains(viewId);

    /// <summary>
    /// Whether what is laid over a Window, such as its grid and gizmos, goes into this View: into all of the Window's, but
    /// where a View Override takes one over, only into that one.
    /// </summary>
    public bool TakesOverlays(CameraView view) => view.Window is { } window && (!HasOverride(window) || IsOverridden(view.Id));

    public bool Redraws(World world)
    {
        var step = world.GetObjectResource<StepNumber>(CoreResources.StepNumber)?.Value ?? -1;
        return step == _lastRenderedStep && world.Revision == _lastRenderedRevision;
    }

    /// <summary>Keeps frames coming until this many frames have advanced since the last input change; asked again every frame.</summary>
    public void NeedsFramesToConverge(int frames) => _convergeFrames = Math.Max(_convergeFrames, frames);

    /// <summary>Marks something outside the World, the views and the Asset Store (a compiled pipeline, a streamed upload) as changed. Thread-safe.</summary>
    public void InputsChanged() => Volatile.Write(ref _inputsChanged, 1);

    /// <summary>Records an advanced frame and returns whether a history-accumulating effect still needs another one to converge.</summary>
    public bool FrameRendered(World world)
    {
        // A System that writes a resource on every Step would move Revision every frame, so writes are judged by
        // the Revision a Step started with and by component ticks written during it.
        var assetChanges = world.GetObjectResource<AssetStore>(CoreResources.Assets)?.Changes.End ?? 0;
        var consoleRevision = _console?.Revision ?? 0;
        var changed = Interlocked.Exchange(ref _inputsChanged, 0) == 1 ||
                      _revisionAtStepStart != _lastRenderedRevision ||
                      assetChanges != _assetChangesSeen ||
                      consoleRevision != _consoleRevisionSeen;
        _assetChangesSeen = assetChanges;
        _consoleRevisionSeen = consoleRevision;
        _lastRenderedStep = world.GetObjectResource<StepNumber>(CoreResources.StepNumber)?.Value ?? -1;
        _lastRenderedRevision = world.Revision;
        foreach (var v in _views)
        {
            var prev = _rendered.GetValueOrDefault(v.Id);
            changed |= v.ResetHistory ||
                       prev is null ||
                       !prev.Transform.AsSpan().SequenceEqual(v.Transform) ||
                       !prev.Projection.AsSpan().SequenceEqual(v.Projection);
            if (v.Upscaling?.Temporal == true) NeedsFramesToConverge(v.Upscaling.JitterPhaseCount);
            var display = ((uint)v.Viewport.Width, (uint)v.Viewport.Height);
            var render = v.RenderSize ?? display;
            var frameIndex = prev?.FrameIndex ?? 0;
            _rendered[v.Id] = new RenderedView(
                v.Upscaling?.Temporal == true ? frameIndex + 1 : frameIndex,
                (float[])v.Transform.Clone(),
                (float[])v.Projection.Clone(),
                render,
                display,
                v.Upscaling?.Backend,
                v.Camera,
                _overriddenIds.Contains(v.Id),
                v.Shown?.Cut ?? 0);
        }
        if (!changed && _convergeFrames > 0) changed = ComponentsWrittenSince(world, _tickAfterFrame);
        _tickAfterFrame = world.Tick;
        _framesSinceChange = changed ? 0 : Math.Min(_framesSinceChange + 1, int.MaxValue - 1);
        var more = _framesSinceChange < _convergeFrames;
        _convergeFrames = 0;
        return more;
    }

    public void StepStarted(World world) => _revisionAtStepStart = world.Revision;

    private static bool ComponentsWrittenSince(World world, uint tick)
    {
        foreach (var arch in world.Archetypes)
        {
            foreach (var chunk in arch.Chunks)
            {
                foreach (var t in chunk.Ticks)
                {
                    if (unchecked((int)(t - tick)) > 0) return true;
                }
            }
        }
        return false;
    }

    private void Resolve()
    {
        _resolvedModes.Clear();
        _overriddenIds.Clear();
        var next = new List<CameraView>(_extracted.Count + _overrides.Count);

        // For window-level overrides (ov.Camera is null), prefer 3D > icicle.2d > any view (e.g. icicle.ui).
        Dictionary<string, (int Index, int Rank)>? defaultTargets = null;
        if (_overrides.Count > 0)
        {
            defaultTargets = new Dictionary<string, (int Index, int Rank)>(StringComparer.Ordinal);
            for (var i = 0; i < _extracted.Count; i++)
            {
                var raw = _extracted[i];
                if (raw.Window is null || !_overrides.TryGetValue(raw.Window, out var ov) || ov.Camera is not null)
                    continue;
                var rank = raw.Path.Id switch
                {
                    "icicle.ui" => 0,
                    "icicle.2d" => 1,
                    _ => 2,
                };
                if (!defaultTargets.TryGetValue(raw.Window, out var best) || rank > best.Rank)
                    defaultTargets[raw.Window] = (i, rank);
            }
        }

        var appliedOverrides = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < _extracted.Count; i++)
        {
            var v = _extracted[i];
            if (v.Window is not null && _overrides.TryGetValue(v.Window, out var ov))
            {
                var matches = ov.Camera is not null
                    ? ov.Camera.Value == v.Camera
                    : defaultTargets is not null && defaultTargets.TryGetValue(v.Window, out var chosen) && chosen.Index == i;
                if (matches)
                {
                    v = ApplyOverride(v, ov);
                    _overriddenIds.Add(v.Id);
                    appliedOverrides.Add(v.Window!);
                }
            }
            next.Add(v);
        }

        // Cameraless synthetic views for windows that have a ViewOverride without matching cameras.
        var scenePath = _main.Scene?.Path;
        var defaultPath = scenePath?.Id == "icicle.2d" || scenePath?.Options?.ContainsKey("scenePath") == true
            ? scenePath
            : _targets.Paths.FirstOrDefault(p => p.Id == ForwardPlusRenderer.PathId);
        if (defaultPath is not null)
        {
            foreach (var (winId, ov) in _overrides)
            {
                if (appliedOverrides.Contains(winId)) continue;
                if (ov.Camera is not null) continue;
                if (!_targets.Windows.TryGetValue(winId, out var tex)) continue;
                var id = winId == "main" ? "view-override" : $"view-override:{winId}";
                var synthetic = new CameraView
                {
                    Id = id,
                    Camera = CameraView.NoCamera,
                    Window = winId,
                    Path = defaultPath,
                    Target = tex,
                    Order = 0,
                    Viewport = (0, 0, (int)tex.Width, (int)tex.Height),
                    ClearColor = _main.Scene?.ClearColor ?? [0f, 0f, 0f, 1f],
                    Projection = [.. ViewMath.Identity4x4],
                    Transform = [.. ViewMath.Identity3x4],
                };
                synthetic = ApplyOverride(synthetic, ov);
                _overriddenIds.Add(id);
                next.Add(synthetic);
                // While a game is edited, main shows its interface, and the other cells of the Viewport are for the Scene alone.
                if (!_editing) next.AddRange(_main.Interfaces.Select(camera => InterfaceIn(winId, tex, camera)));
            }
        }

        // Track lowest-order 3D view per window for window-level upscaling defaults.
        var lowest3dByWindow = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var v in next)
        {
            if (v.Window is null || v.Path.Id == "icicle.2d") continue;
            if (!lowest3dByWindow.ContainsKey(v.Window)) lowest3dByWindow[v.Window] = v.Id;
        }

        // Populate modes, upscaling, jitter, and temporal history metadata.
        for (var i = 0; i < next.Count; i++)
        {
            var v = next[i];
            ViewMode mode = ViewMode.Lit;
            if (!v.Camera.IsNone && _cameraModes.TryGetValue(v.Camera, out var cm))
                mode = cm;
            else if (v.Window is not null && _windowModes.TryGetValue(v.Window, out var wm))
                mode = wm;
            if (mode != ViewMode.Lit) _resolvedModes[v.Id] = mode;
            var path = ResolvePath(v, mode);
            if (path != v.Path) v = v with { Path = path };

            UpscalingSettings? upSetting = null;
            if (v.Path.Id != "icicle.2d")
            {
                if (!v.Camera.IsNone && _cameraUpscaling.TryGetValue(v.Camera, out var cu))
                    upSetting = cu;
                else if (v.Window is not null &&
                         lowest3dByWindow.TryGetValue(v.Window, out var lid) &&
                         lid == v.Id)
                    upSetting = UpscalingOf(v.Window);
            }
            var resolved = UpscaleSelection.ResolveFor(
                upSetting,
                v.Viewport.Width,
                v.Viewport.Height,
                NativeUpscaler,
                AdapterInfo);

            var prev = _rendered.GetValueOrDefault(v.Id);
            var display = ((uint)v.Viewport.Width, (uint)v.Viewport.Height);
            var effRender = resolved?.RenderSize ?? display;
            var jumped = prev is not null && prev.Cut != (v.Shown?.Cut ?? 0);
            var reset = prev is null ||
                        jumped ||
                        prev.DisplaySize != display ||
                        prev.RenderSize != effRender ||
                        prev.Backend != resolved?.Upscaling.Backend ||
                        prev.Camera != v.Camera ||
                        prev.Overridden != _overriddenIds.Contains(v.Id);

            (float X, float Y)? jitterPx = null;
            float[]? jitteredProj = null;
            if (resolved is { Upscaling.Temporal: true } res)
            {
                var (jx, jy) = UpscaleMath.HaltonJitterPx(prev?.FrameIndex ?? 0, res.Upscaling.JitterPhaseCount);
                jitterPx = ((float)jx, (float)jy);
                jitteredProj = UpscaleMath.ApplyProjectionJitter(
                    v.Projection,
                    (jx, jy),
                    ((int)res.RenderSize.Width, (int)res.RenderSize.Height));
            }

            // Last, and whatever the Render Path, also one of the game's own.
            if (v.Shown is not null) path = path with { Features = [.. path.Features, CoverFeature.FeatureId] };
            next[i] = v with
            {
                Path = path,
                RenderSize = resolved?.RenderSize,
                Upscaling = resolved?.Upscaling,
                JitterPx = jitterPx,
                JitteredProjection = jitteredProj,
                PrevTransform = jumped ? v.Transform : prev?.Transform ?? v.Transform,
                PrevProjection = jumped ? v.Projection : prev?.Projection ?? v.Projection,
                ResetHistory = reset,
            };
        }

        _views = next;
    }

    /// <summary>An interface of main in another window. While main shows it as well, it stays as it is laid out there, and is made to fit.</summary>
    private CameraView InterfaceIn(string window, IGpuTexture target, MainCamera camera)
    {
        var main = _targets.Windows.GetValueOrDefault("main");
        var (width, height) = main is null ? (target.Width, target.Height) : (main.Width, main.Height);
        var part = camera.PartOf(width, height);
        var fit = Math.Min((float)target.Width / width, (float)target.Height / height);
        int Across(int x) => (int)MathF.Round((target.Width - width * fit) / 2f + x * fit);
        int Down(int y) => (int)MathF.Round((target.Height - height * fit) / 2f + y * fit);
        var (left, top) = (Across(part.X), Down(part.Y));
        return new CameraView
        {
            Id = $"camera-{camera.Entity.Raw}:{window}",
            Camera = CameraView.NoCamera,
            Window = window,
            Path = camera.Path,
            Target = target,
            Order = camera.Order,
            Viewport = (left, top, Across(part.X + part.Width) - left, Down(part.Y + part.Height) - top),
            LaidOutFor = main is null ? null : (part.Width, part.Height),
            ClearColor = camera.ClearColor,
            Projection = [.. ViewMath.Identity4x4],
            Transform = [.. ViewMath.Identity3x4],
        };
    }

    private RenderPath ResolvePath(CameraView view, ViewMode mode)
    {
        var path = view.Path;
        var scene = (_editing && view.Window is not null) || IsOverridden(view.Id);
        if (path.Options is { } options && (scene || mode != ViewMode.Lit || _inspectingVisibility))
        {
            // Perspective Scene cameras can keep custom lighting alongside editor picking and overlays.
            var useScene = scene && mode == ViewMode.Lit && !_inspectingVisibility &&
                           view.Projection[15] == 0 && options.ContainsKey("scenePath");
            if (options.TryGetValue(useScene ? "scenePath" : "inspectionPath", out var value) && value is string id)
                path = _targets.Paths.FirstOrDefault(p => p.Id == id) ?? path;
        }
        // Forward+ doesn't rasterize per-pixel triangle IDs. Use the shared geometry pools
        // for this view only, leaving the authored camera path and sibling views unchanged.
        if (mode is ViewMode.Triangles or ViewMode.Clusters or ViewMode.Lod && path.Id == ForwardPlusRenderer.PathId)
            return _targets.Paths.FirstOrDefault(p => p.Id == DeferredRenderer.PathId) ?? path;
        return path;
    }

    private static CameraView ApplyOverride(CameraView view, ResolvedViewOverride ov)
    {
        var (_, _, width, height) = view.Viewport;
        var proj = CameraComponents.ProjectionMatrix(new ProjectionData
        {
            Kind = ov.Projection.Kind,
            FovY = ov.Projection.FovY ?? MathF.PI / 4f,
            Height = ov.Projection.Height ?? 10f,
            Near = ov.Projection.Near,
            Far = ov.Projection.Far,
            Scaling = "fixedHeight",
        }, width, height);
        var tr = ov.Transform;
        var world = TransformMath.GlobalMatrix(new Transform(
            new Vector3(tr.Translation[0], tr.Translation[1], tr.Translation[2]),
            new Quaternion(tr.Rotation[0], tr.Rotation[1], tr.Rotation[2], tr.Rotation[3]),
            Vector3.One));
        return view with { Transform = world, Projection = proj, Shown = null };
    }
}

public static class RenderViewsPlugin
{
    public static RenderViews ViewsOf(App app) =>
        app.World.GetObjectResource<RenderViews>(RenderViews.Resource)
        ?? throw new IcicleError(IcicleErrorCodes.BadState, "RenderViews resource is not initialized.");

    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.views.extract",
        on: CoreSchedules.Extract,
        pinned: true,
        paramsMap: new() { ["world"] = SystemParam.World() },
        run: static ctx =>
        {
            ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource)?.Extract(ctx.World, ctx.IsEditMode);
        });

    public static SystemDefinition StepStartSystem { get; } = SystemDefinition.Define(
        "icicle.views.stepStart",
        on: CoreSchedules.First,
        pinned: true,
        paramsMap: new() { ["world"] = SystemParam.World() },
        run: static ctx =>
        {
            ctx.World.GetObjectResource<RenderViews>(RenderViews.Resource)?.StepStarted(ctx.World);
        });

    /// <summary>The optional <c>window</c> param of the methods that act on one Window; <c>main</c> by default.</summary>
    private static string WindowOf(RenderViews views, JsonFields parameters) => views.KnownWindow(parameters.String("window"));

    /// <summary>The Camera that <c>camera</c> of <paramref name="fields"/> names for a View of <paramref name="window"/>: only <c>main</c> has Cameras, and the Entity must have one.</summary>
    private static Entity? CameraOf(World world, string window, JsonFields fields)
    {
        if (!fields.Has("camera")) return null;
        if (window != "main")
            throw fields.Invalid("camera", $"must be left out for Window \"{window}\": only main has Cameras");
        var entity = fields.Entity(world, "camera");
        return RenderViews.HasCamera(world, entity)
            ? entity
            : throw fields.Invalid("camera", $"is Entity {entity.Raw}, which has no Camera");
    }

    private static JsonObject OrNull(JsonObject objectSchema)
    {
        objectSchema["type"] = new JsonArray("object", "null");
        return objectSchema;
    }

    private static JsonObject NumbersSchema(int length) => new()
    {
        ["type"] = "array",
        ["items"] = JsonSchemaValidator.NumberSchema(),
        ["minItems"] = length,
        ["maxItems"] = length,
    };

    public static InspectionMethodDefinition ViewInfoMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.view_info",
        "Returns the current Windows, each with the Ground Grid and the upscaling asked of it, and Views, each with its View Mode and the upscaler it runs.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "string" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (parameters, ctx) =>
        {
            var rv = ViewsOf(ctx.App);
            var filterWin = parameters.StringOrNull("window");
            if (filterWin is not null) rv.KnownWindow(filterWin);

            var windowsArr = new JsonArray();
            foreach (var (id, summary) in rv.Windows)
            {
                if (filterWin is not null && id != filterWin) continue;
                var wObj = new JsonObject
                {
                    ["id"] = id,
                    ["width"] = summary.Width,
                    ["height"] = summary.Height,
                    ["enabled"] = summary.Enabled,
                    ["presented"] = summary.Presented,
                    ["overridden"] = rv.HasOverride(id),
                };
                wObj["grid"] = rv.Grids.GetValueOrDefault(id) is { } g
                    ? new JsonObject { ["plane"] = g.Plane, ["cell"] = g.Cell, ["subdivisions"] = g.Subdivisions }
                    : null;
                var asked = rv.UpscalingSetting(id);
                var up = asked ?? new UpscalingSettings();
                var upscaling = new JsonObject
                {
                    ["enabled"] = asked is not null,
                    ["backend"] = up.Backend,
                    ["quality"] = up.Quality.ToWireName(),
                    ["sharpness"] = up.Sharpness,
                };
                if (up.RenderScale is { } askedScale) upscaling["renderScale"] = askedScale;
                wObj["upscaling"] = upscaling;
                windowsArr.Add((JsonNode?)wObj);
            }

            var viewsArr = new JsonArray();
            foreach (var v in rv.Views)
            {
                if (filterWin is not null && v.Window != filterWin) continue;
                var vObj = new JsonObject
                {
                    ["id"] = v.Id,
                    ["camera"] = v.Camera.IsNone ? null : ValueCodec.EncodeEntityId(v.Camera),
                    ["window"] = v.Window is null ? null : JsonValue.Create(v.Window),
                    ["path"] = v.Path.Id,
                    ["order"] = v.Order,
                    ["viewport"] = RenderJson.Array(
                        JsonValue.Create(v.Viewport.X),
                        JsonValue.Create(v.Viewport.Y),
                        JsonValue.Create(v.Viewport.Width),
                        JsonValue.Create(v.Viewport.Height)),
                    ["mode"] = rv.ModeOf(v.Id).ToWireName(),
                    ["overridden"] = rv.IsOverridden(v.Id),
                    ["transform"] = RenderJson.Floats(v.Transform),
                    ["projection"] = RenderJson.Floats(v.Projection),
                };
                if (v.Upscaling is { } running)
                {
                    vObj["upscaler"] = new JsonObject
                    {
                        ["backend"] = running.Backend.ToWireName(),
                        ["requestedBackend"] = running.RequestedBackend,
                        ["quality"] = running.Quality.ToWireName(),
                        ["renderScale"] = running.RenderScale,
                        ["sharpness"] = running.Sharpness,
                    };
                }
                viewsArr.Add((JsonNode?)vObj);
            }

            return new JsonObject
            {
                ["enabled"] = rv.Enabled,
                ["windows"] = windowsArr,
                ["views"] = viewsArr,
            };
        });

    public static InspectionMethodDefinition SetViewOverrideMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_view_override",
        "Sets or, with null, clears a Window's View Override: one View's pose and projection, the Window's lowest-order View's unless camera names a Camera, which only the main Window has. A Window without Cameras gets a View of its own for it.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["window"] = JsonSchemaValidator.StringSchema().WithDefault("main"),
            ["override"] = OrNull(JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["camera"] = ValueCodec.EntityRefSchema,
                ["transform"] = JsonSchemaValidator.ObjectSchema(
                    new Dictionary<string, JsonObject> { ["translation"] = NumbersSchema(3), ["rotation"] = NumbersSchema(4) },
                    ["translation", "rotation"]),
                ["projection"] = JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
                {
                    ["kind"] = JsonSchemaValidator.EnumSchema("perspective", "orthographic"),
                    ["fovY"] = JsonSchemaValidator.NumberSchema(),
                    ["height"] = JsonSchemaValidator.NumberSchema(),
                    ["near"] = JsonSchemaValidator.NumberSchema(),
                    ["far"] = JsonSchemaValidator.NumberSchema(),
                }, ["kind", "near", "far"]),
            }, ["transform", "projection"])),
        }, ["override"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (parameters, ctx) =>
        {
            var rv = ViewsOf(ctx.App);
            var win = WindowOf(rv, parameters);
            if (parameters.ObjectOrNull("override") is not { } ov)
            {
                rv.SetOverride(win, null);
                return new JsonObject();
            }
            var camera = CameraOf(ctx.App.World, win, ov);
            var transform = ov.Object("transform");
            var projection = ov.Object("projection");
            var near = projection.Float("near");
            var far = projection.Float("far");
            if (far <= near) throw projection.Invalid("far", "must exceed near");
            rv.SetOverride(win, new ResolvedViewOverride(
                new ViewOverrideTransform(
                    transform.Floats("translation", 3),
                    transform.Floats("rotation", 4)),
                new ViewOverrideProjection(
                    projection.String("kind"),
                    near,
                    far,
                    projection.FloatOrNull("fovY"),
                    projection.FloatOrNull("height")),
                camera));
            return new JsonObject();
        });

    public static InspectionMethodDefinition SetViewModeMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_view_mode",
        "Sets the View Mode of a Window, or of the Camera that camera names, which only the main Window has; lit clears it.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["window"] = JsonSchemaValidator.StringSchema().WithDefault("main"),
            ["camera"] = ValueCodec.EntityRefSchema,
            ["mode"] = JsonSchemaValidator.EnumSchema([.. ViewModeExtensions.WireNames]),
        }, ["mode"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (parameters, ctx) =>
        {
            var rv = ViewsOf(ctx.App);
            var win = WindowOf(rv, parameters);
            rv.SetMode(
                win,
                ViewModeExtensions.Parse(parameters.String("mode")),
                CameraOf(ctx.App.World, win, parameters));
            return new JsonObject();
        });

    public static InspectionMethodDefinition SetGridMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_grid",
        "Sets or, with null, clears a Window's Ground Grid: lines on a world plane through the origin every cell meters and every cell·subdivisions^k.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["window"] = JsonSchemaValidator.StringSchema().WithDefault("main"),
            ["grid"] = OrNull(JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["plane"] = JsonSchemaValidator.EnumSchema("xz", "xy", "yz"),
                ["cell"] = new JsonObject { ["type"] = "number", ["minimum"] = 0.001, ["default"] = 1 },
                ["subdivisions"] = JsonSchemaValidator.IntegerSchema(2).WithDefault(10),
            }, ["plane"])),
        }, ["grid"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (parameters, ctx) =>
        {
            var rv = ViewsOf(ctx.App);
            rv.SetGrid(WindowOf(rv, parameters), parameters.ObjectOrNull("grid") is { } grid
                ? new GridSettings(grid.String("plane"), grid.Float("cell"), grid.Integer("subdivisions"))
                : null);
            return new JsonObject();
        });

    private static readonly UpscalingSettings UpscalingDefaults = new();

    public static InspectionMethodDefinition SetUpscalingMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_upscaling",
        "Turns upscaling on or off for a Window's lowest-order 3D View, or for the Camera that camera names, which only the main Window has.",
        InspectionEffect.Control,
        JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["window"] = JsonSchemaValidator.StringSchema().WithDefault("main"),
            ["camera"] = ValueCodec.EntityRefSchema,
            ["enabled"] = JsonSchemaValidator.BoolSchema(),
            ["backend"] = JsonSchemaValidator.EnumSchema([.. UpscaleMath.PreferenceNames]).WithDefault(UpscalingDefaults.Backend),
            ["quality"] = JsonSchemaValidator.EnumSchema([.. UpscaleMath.QualityNames]).WithDefault(UpscalingDefaults.Quality.ToWireName()),
            ["renderScale"] = new JsonObject { ["type"] = "number", ["minimum"] = 0.1, ["maximum"] = 1 },
            ["sharpness"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1, ["default"] = UpscalingDefaults.Sharpness },
        }, ["enabled"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (parameters, ctx) =>
        {
            var rv = ViewsOf(ctx.App);
            var win = WindowOf(rv, parameters);
            var camera = CameraOf(ctx.App.World, win, parameters);
            var backend = parameters.String("backend");
            if (!parameters.Bool("enabled") || backend == "none")
            {
                rv.SetUpscaling(win, null, camera);
                return new JsonObject();
            }
            rv.SetUpscaling(
                win,
                new UpscalingSettings(
                    backend,
                    UpscaleMath.ParseQuality(parameters.String("quality")),
                    parameters.Float("sharpness"),
                    parameters.FloatOrNull("renderScale")),
                camera);
            return new JsonObject();
        });

    // shortcut: the main Window only, name the Window too when a game with several needs it.
    private static ConsoleVariable OfMainWindow(
        string id, FieldSchema field, string description, Func<RenderViews, object> read,
        Action<RenderViews, object>? write = null, Action<RenderViews, object>? check = null)
    {
        static RenderViews Of(World world) => world.GetObjectResource<RenderViews>(RenderViews.Resource)!;
        return new(
            id, field, description,
            world => read(Of(world)),
            write is null ? null : (world, value) => write(Of(world), value),
            check is null ? null : (world, value) => check(Of(world), value));
    }

    private static readonly ConsoleVariable Upscaler = OfMainWindow(
        "render.upscaler", FieldSchema.EnumOf([.. UpscaleMath.PreferenceNames]).Default("none"), "What turns fewer drawn pixels into those of the main Window.",
        static views => views.UpscalingSetting("main")?.Backend ?? "none",
        check: static (views, backend) => { if ((string)backend != "none") views.RequireUpscaler((string)backend); });

    private static readonly ConsoleVariable UpscaleQualityName = OfMainWindow(
        "render.upscaleQuality", FieldSchema.EnumOf([.. UpscaleMath.QualityNames]).Default(UpscalingDefaults.Quality.ToWireName()),
        "How many pixels are drawn while render.upscaler is not none.",
        static views => (views.UpscalingSetting("main") ?? UpscalingDefaults).Quality.ToWireName());

    private static readonly ConsoleVariable RenderScale = OfMainWindow(
        "render.renderScale", FieldSchema.F32.Default(1f).Bounds(0.1, 1),
        "The part of the width and height that is drawn while render.upscaler is not none, in place of render.upscaleQuality.",
        static views => views.UpscalingOf("main") is { } up ? up.RenderScale ?? (float)(1.0 / UpscaleMath.DefaultScaleDivisor(up.Quality)) : 1f);

    private static readonly ConsoleVariable[] Console =
    [
        OfMainWindow("render.viewMode", FieldSchema.EnumOf(ViewModeExtensions.WireNames), "What the 3D Views of the main Window show.",
            static views => views.WindowMode("main").ToWireName(), static (views, mode) => views.SetMode("main", ViewModeExtensions.Parse((string)mode))),
        Upscaler, UpscaleQualityName, RenderScale,
    ];

    /// <summary><paramref name="setting"/> of the main Window under what the Dev Console has set.</summary>
    internal static UpscalingSettings? Upscaling(UpscalingSettings? setting, ConsoleValues console)
    {
        var up = setting ?? UpscalingDefaults with { Backend = "none" };
        if (console.TryGet<string>(Upscaler, out var backend)) up = up with { Backend = backend };
        if (console.TryGet<string>(UpscaleQualityName, out var quality)) up = up with { Quality = UpscaleMath.ParseQuality(quality), RenderScale = null };
        if (console.TryGet<float>(RenderScale, out var scale)) up = up with { RenderScale = scale };
        return up.Backend == "none" ? null : up;
    }

    public static PluginDefinition Plugin { get; } = new(
        "icicle.renderViews",
        requires: [CameraPlugin.Plugin],
        register:
        [
            RenderViews.Resource,
            StepStartSystem,
            ExtractSystem,
            ViewInfoMethod,
            SetViewOverrideMethod,
            SetViewModeMethod,
            SetGridMethod,
            SetUpscalingMethod,
            .. Console,
        ],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(RenderViews.Resource, new RenderViews());
        });
}
