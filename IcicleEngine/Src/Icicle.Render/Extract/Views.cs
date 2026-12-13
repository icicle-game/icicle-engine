using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Upscale;
using Icicle.Render.VisibilityBuffer;

namespace Icicle.Render.Extract;

public sealed record WindowSummary(int Width, int Height, bool Enabled, bool Presented);

/// <summary>
/// Manages extracted <see cref="CameraView"/>s, per-Window <see cref="ResolvedViewOverride"/>s,
/// per-Window/per-Camera <see cref="ViewMode"/>s, Ground Grids, upscaling settings, and temporal history.
/// </summary>
public sealed class RenderViews
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<RenderViews>("icicle.RenderViews", state: false);

    private sealed record RenderedView(
        int FrameIndex,
        float[] Transform,
        float[] Projection,
        (uint Width, uint Height) RenderSize,
        (uint Width, uint Height) DisplaySize,
        UpscaleKind? Backend,
        Entity Camera,
        bool Overridden);

    private ViewTargets _targets;
    private List<CameraView> _extracted = [];
    private List<CameraView> _views = [];
    private readonly Dictionary<string, ResolvedViewOverride> _overrides = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ViewMode> _windowModes = new(StringComparer.Ordinal);
    private readonly Dictionary<Entity, ViewMode> _cameraModes = [];
    private readonly Dictionary<string, ViewMode> _resolvedModes = new(StringComparer.Ordinal);
    private bool _inspectingVisibility;
    private bool _editing;
    private RenderPath? _sceneSource;
    private readonly HashSet<string> _overriddenIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GridSettings> _grids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UpscalingSettings> _windowUpscaling = new(StringComparer.Ordinal);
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
    public IReadOnlyList<CameraView> Views => _views;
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
        var hidden = world.Registry.GetEntry(ResourceDefinition.Kind, VisibilityComponents.RenderHidden.Id) is null
            ? null : world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        _inspectingVisibility = hidden is { Only: true } or { Entities.Count: > 0 };
        _extracted = CameraComponents.ExtractViews(world, _targets, out _sceneSource);

        if (_cameraModes.Count > 0)
        {
            var alive = _cameraModes.Keys.Where(e => !world.Alive(e)).ToArray();
            foreach (var e in alive) _cameraModes.Remove(e);
        }
        if (_cameraUpscaling.Count > 0)
        {
            var alive = _cameraUpscaling.Keys.Where(e => !world.Alive(e)).ToArray();
            foreach (var e in alive) _cameraUpscaling.Remove(e);
        }
        Resolve();
    }

    public void SetOverride(string window, ResolvedViewOverride? @override)
    {
        if (@override is null) _overrides.Remove(window);
        else _overrides[window] = @override;
        Resolve();
    }

    public bool HasOverride(string window) => _overrides.ContainsKey(window);

    public void SetMode(string window, ViewMode mode, Entity? camera = null)
    {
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

    public void SetUpscaling(string window, UpscalingSettings? settings, Entity? camera = null)
    {
        if (camera is { } c)
        {
            if (settings is null || settings.Backend == "none") _cameraUpscaling.Remove(c);
            else _cameraUpscaling[c] = settings;
        }
        else
        {
            if (settings is null || settings.Backend == "none") _windowUpscaling.Remove(window);
            else _windowUpscaling[window] = settings;
        }
        Resolve();
    }

    public UpscalingSettings? UpscalingSetting(string window) =>
        _windowUpscaling.GetValueOrDefault(window);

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
        var changed = Interlocked.Exchange(ref _inputsChanged, 0) == 1 ||
                      _revisionAtStepStart != _lastRenderedRevision ||
                      assetChanges != _assetChangesSeen;
        _assetChangesSeen = assetChanges;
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
                _overriddenIds.Contains(v.Id));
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
        var defaultPath = _sceneSource?.Options?.ContainsKey("scenePath") == true
            ? _sceneSource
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
                    ClearColor = [0f, 0f, 0f, 1f],
                    Layers = 1u,
                    Projection = [.. ViewMath.Identity4x4],
                    Transform = [.. ViewMath.Identity3x4],
                };
                synthetic = ApplyOverride(synthetic, ov);
                _overriddenIds.Add(id);
                next.Add(synthetic);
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
                         lid == v.Id &&
                         _windowUpscaling.TryGetValue(v.Window, out var wu))
                    upSetting = wu;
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
            var reset = prev is null ||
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

            next[i] = v with
            {
                RenderSize = resolved?.RenderSize,
                Upscaling = resolved?.Upscaling,
                JitterPx = jitterPx,
                JitteredProjection = jitteredProj,
                PrevTransform = prev?.Transform ?? v.Transform,
                PrevProjection = prev?.Projection ?? v.Projection,
                ResetHistory = reset,
            };
        }

        _views = next;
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
            return _targets.Paths.FirstOrDefault(p => p.Id == VisibilityBufferRenderer.PathId) ?? path;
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
        var world = TransformMath.GlobalMatrix(new TransformData(
            new Vector3(tr.Translation[0], tr.Translation[1], tr.Translation[2]),
            new Vector4(tr.Rotation[0], tr.Rotation[1], tr.Rotation[2], tr.Rotation[3]),
            Vector3.One));
        return view with { Transform = world, Projection = proj };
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

    public static InspectionMethodDefinition ViewInfoMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.view_info",
        "Returns the current Windows, Views, active View Modes, overrides, and Ground Grids.",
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
            var filterWin = RenderJson.OptString(parameters, "window");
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
                if (rv.Grids.TryGetValue(id, out var g))
                {
                    wObj["grid"] = new JsonObject
                    {
                        ["plane"] = g.Plane,
                        ["spacing"] = g.Spacing,
                        ["major"] = g.Major,
                        ["extent"] = g.Extent,
                    };
                }
                if (rv.UpscalingSetting(id) is { } up)
                {
                    wObj["upscaling"] = new JsonObject
                    {
                        ["backend"] = up.Backend,
                        ["quality"] = up.Quality.ToString(),
                        ["sharpness"] = up.Sharpness,
                    };
                }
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
                    ["layers"] = v.Layers,
                    ["transform"] = RenderJson.Floats(v.Transform),
                    ["projection"] = RenderJson.Floats(v.Projection),
                };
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
        "Sets or clears a Window's render-side View Override (synthesizes a view when no Camera renders there).",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "string" },
                ["override"] = new JsonObject(),
                ["camera"] = ValueCodec.EntityRefSchema,
                ["transform"] = new JsonObject { ["type"] = "object" },
                ["projection"] = new JsonObject { ["type"] = "object" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (parameters, ctx) =>
        {
            var rv = ViewsOf(ctx.App);
            var win = rv.KnownWindow(RenderJson.OptString(parameters, "window") ?? "main");

            JsonObject? ovObj = null;
            if (parameters.TryGetPropertyValue("override", out var rawOv))
            {
                if (rawOv is null)
                {
                    rv.SetOverride(win, null);
                    return new JsonObject();
                }
                ovObj = rawOv as JsonObject ?? throw IcicleError.InvalidParams("override", "must be an object or null");
            }
            else if (parameters.ContainsKey("transform") || parameters.ContainsKey("projection"))
            {
                ovObj = parameters;
            }
            else
            {
                rv.SetOverride(win, null);
                return new JsonObject();
            }

            var trObj = ovObj["transform"] as JsonObject
                ?? throw IcicleError.InvalidParams("transform", "is required");
            var trans = RenderJson.OptFloatArray(trObj, "translation", 3)
                ?? throw IcicleError.InvalidParams("transform.translation", "must be a 3-number array");
            var rot = RenderJson.OptFloatArray(trObj, "rotation", 4)
                ?? throw IcicleError.InvalidParams("transform.rotation", "must be a 4-number quaternion array");

            var prObj = ovObj["projection"] as JsonObject
                ?? throw IcicleError.InvalidParams("projection", "is required");
            var kind = RenderJson.OptString(prObj, "kind") ?? "perspective";
            if (kind is not ("perspective" or "orthographic"))
                throw IcicleError.InvalidParams("projection.kind", "must be \"perspective\" or \"orthographic\"");
            var near = RenderJson.OptFloat(prObj, "near") ?? 0.1f;
            var far = RenderJson.OptFloat(prObj, "far") ?? 1000f;
            var fovY = RenderJson.OptFloat(prObj, "fovY");
            var height = RenderJson.OptFloat(prObj, "height");
            Entity? cam = ovObj.TryGetPropertyValue("camera", out var camNode) && camNode is not null
                ? ValueCodec.ResolveEntity(ctx.App.World, camNode, "camera")
                : null;

            rv.SetOverride(win, new ResolvedViewOverride(
                new ViewOverrideTransform(trans, rot),
                new ViewOverrideProjection(kind, near, far, fovY, height),
                cam));
            return new JsonObject();
        });

    public static InspectionMethodDefinition SetViewModeMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_view_mode",
        "Sets the debug View Mode for a Window or a specific Camera Entity.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = RenderJson.Strings(ViewModeExtensions.WireNames) },
                ["window"] = new JsonObject { ["type"] = "string" },
                ["camera"] = ValueCodec.EntityRefSchema,
            },
            ["required"] = RenderJson.Strings(["mode"]),
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (parameters, ctx) =>
        {
            var rv = ViewsOf(ctx.App);
            var win = rv.KnownWindow(RenderJson.OptString(parameters, "window") ?? "main");
            var mode = ViewModeExtensions.Parse(RenderJson.OptString(parameters, "mode") ?? "lit");
            Entity? cam = parameters.TryGetPropertyValue("camera", out var camNode) && camNode is not null
                ? ValueCodec.ResolveEntity(ctx.App.World, camNode, "camera")
                : null;
            rv.SetMode(win, mode, cam);
            return new JsonObject();
        });

    public static InspectionMethodDefinition SetGridMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_grid",
        "Shows, configures, or hides the infinite Ground Grid on a Window.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "string" },
                ["grid"] = new JsonObject(),
                ["plane"] = new JsonObject { ["type"] = "string", ["enum"] = RenderJson.Strings(["xz", "xy", "yz"]) },
                ["spacing"] = new JsonObject { ["type"] = "number", ["minimum"] = 0.001 },
                ["major"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                ["extent"] = new JsonObject { ["type"] = "number", ["minimum"] = 1 },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (parameters, ctx) =>
        {
            var rv = ViewsOf(ctx.App);
            var win = rv.KnownWindow(RenderJson.OptString(parameters, "window") ?? "main");
            JsonObject? gObj = null;
            if (parameters.TryGetPropertyValue("grid", out var raw))
            {
                if (raw is null || (raw is JsonValue bv && bv.TryGetValue<bool>(out var b) && !b))
                {
                    rv.SetGrid(win, null);
                    return new JsonObject();
                }
                gObj = raw as JsonObject ?? new JsonObject();
            }
            else if (parameters.ContainsKey("plane") || parameters.ContainsKey("spacing") ||
                     parameters.ContainsKey("major") || parameters.ContainsKey("extent"))
            {
                gObj = parameters;
            }
            else
            {
                rv.SetGrid(win, null);
                return new JsonObject();
            }
            var plane = RenderJson.OptString(gObj, "plane") ?? "xz";
            var spacing = RenderJson.OptFloat(gObj, "spacing") ?? 1f;
            var major = RenderJson.OptInt(gObj, "major") ?? 10;
            var extent = RenderJson.OptFloat(gObj, "extent") ?? 100f;
            rv.SetGrid(win, new GridSettings(plane, spacing, major, extent));
            return new JsonObject();
        });

    public static InspectionMethodDefinition SetUpscalingMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.set_upscaling",
        "Sets or clears upscaling configuration for a Window or Camera.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "string" },
                ["camera"] = ValueCodec.EntityRefSchema,
                ["enabled"] = new JsonObject { ["type"] = "boolean" },
                ["backend"] = new JsonObject { ["type"] = "string" },
                ["quality"] = new JsonObject { ["type"] = "string" },
                ["sharpness"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 },
                ["renderScale"] = new JsonObject { ["type"] = "number", ["minimum"] = 0.1, ["maximum"] = 1 },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (parameters, ctx) =>
        {
            var rv = ViewsOf(ctx.App);
            var win = rv.KnownWindow(RenderJson.OptString(parameters, "window") ?? "main");
            Entity? cam = parameters.TryGetPropertyValue("camera", out var cn) && cn is not null
                ? ValueCodec.ResolveEntity(ctx.App.World, cn, "camera")
                : null;
            var enabledOpt = RenderJson.OptBool(parameters, "enabled");
            var backendOpt = RenderJson.OptString(parameters, "backend");
            if (enabledOpt == false)
            {
                rv.SetUpscaling(win, null, cam);
                return new JsonObject();
            }
            var backend = backendOpt ?? (enabledOpt == true ? "auto" : "none");
            if (backend == "none")
            {
                rv.SetUpscaling(win, null, cam);
                return new JsonObject();
            }
            if (UpscaleSelection.ResolveRequestedBackend(backend, rv.NativeUpscaler, rv.AdapterInfo) is null)
            {
                var avail = string.Join(", ", UpscaleSelection.AvailableBackends(rv.NativeUpscaler, rv.AdapterInfo));
                throw new IcicleError(
                    IcicleErrorCodes.BadState,
                    $"Upscaler \"{backend}\" is unavailable. Available backends: {avail}.",
                    path: "backend",
                    hint: $"Choose one of: {avail}, or \"auto\".");
            }
            var qualityStr = RenderJson.OptString(parameters, "quality") ?? "quality";
            var quality = qualityStr.ToLowerInvariant() switch
            {
                "nativeaa" or "native_aa" => UpscaleQuality.NativeAA,
                "ultraquality" or "ultra_quality" => UpscaleQuality.UltraQuality,
                "balanced" => UpscaleQuality.Balanced,
                "performance" => UpscaleQuality.Performance,
                "ultraperformance" or "ultra_performance" => UpscaleQuality.UltraPerformance,
                _ => UpscaleQuality.Quality,
            };
            var sharpness = RenderJson.OptFloat(parameters, "sharpness") ?? 0.5f;
            var scale = RenderJson.OptFloat(parameters, "renderScale");
            rv.SetUpscaling(win, new UpscalingSettings(backend, quality, sharpness, scale), cam);
            return new JsonObject();
        });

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
        ],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(RenderViews.Resource, new RenderViews());
        });
}
