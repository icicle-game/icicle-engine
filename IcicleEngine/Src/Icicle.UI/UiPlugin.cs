using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render;
using Icicle.Text;
using Icicle.Text.Fonts;

namespace Icicle.UI;

/// <summary>Registration descriptor for an interactive 3D world-space UI quad panel.</summary>
public sealed record WorldUiSurfaceOptions
{
    /// <summary>Offscreen <c>icicle.image:&lt;image&gt;</c> channel whose UI, bound via <see cref="UiRuntime.SetImageUi"/>, it shows.</summary>
    public required int Image { get; init; }
    /// <summary>Entity carrying <c>icicle.GlobalTransform</c> for the 3D panel (or supply <see cref="Transform"/>).</summary>
    public Entity? Entity { get; init; }
    /// <summary>Explicit row-major 3x4 affine world transform used when <see cref="Entity"/> is omitted.</summary>
    public IReadOnlyList<double>? Transform { get; init; }
    /// <summary>Quad width in world meters.</summary>
    public required double Width { get; init; }
    /// <summary>Quad height in world meters.</summary>
    public required double Height { get; init; }
    /// <summary>Window whose 3D <see cref="CameraView"/> casts rays onto this panel; defaults to <c>"main"</c>.</summary>
    public string Window { get; init; } = "main";
    /// <summary>Specific 3D camera entity to raycast from; defaults to the window's first non-UI view.</summary>
    public Entity? Camera { get; init; }
    /// <summary>Whether rays hitting the back (-Z) face are accepted; defaults to <see langword="false"/>.</summary>
    public bool DoubleSided { get; init; }
}

/// <summary>Configuration for <see cref="UiRuntime"/>.</summary>
public sealed record UiRuntimeOptions
{
    public required GlyphAtlas Atlas { get; init; }
    public IHostInput? HostInput { get; init; }
    public InputFrameStore? InputFrame { get; init; }
    /// <summary>Windows' presentation targets whose <see cref="IPresentationTarget.ScaleFactor"/> UI follows.</summary>
    public IReadOnlyDictionary<string, IPresentationTarget>? PresentationTargets { get; init; }
    public World? World { get; init; }
    /// <summary>Optional Host clock returning milliseconds.</summary>
    public Func<double?>? Now { get; init; }
    /// <summary>Optional cross-app Window Texture resolver passed to <see cref="UiRenderer"/>.</summary>
    public Func<string, string, IGpuTexture?>? WindowTextures { get; init; }
}

/// <summary>Summary snapshot for one bound window or image UI surface.</summary>
public sealed record UiSurfaceSummary(
    string Id,
    double Width,
    double Height,
    double Scale,
    int NodeCount,
    string? HoveredId,
    string? ActiveId,
    string? FocusedId,
    bool FocusVisible,
    UiInputModality Modality,
    (double X, double Y)? Pointer,
    bool Dragging);

/// <summary>Summary snapshot for one offscreen <c>icicle.image:&lt;image&gt;</c> UI surface.</summary>
public sealed record UiImageSurfaceSummary(
    int Image,
    UiSurfaceSummary Summary);

/// <summary>Summary snapshot for one registered 3D world-space UI quad panel.</summary>
public sealed record UiWorldPanelSummary(
    string Id,
    int Image,
    string Window,
    double Width,
    double Height,
    ulong? Entity = null);

/// <summary>Structured snapshot returned by <see cref="UiRuntime.DescribeSurfaces"/> and <c>ui.surfaces</c>.</summary>
public sealed record UiSurfacesReport(
    IReadOnlyList<UiSurfaceSummary> Windows,
    IReadOnlyList<UiImageSurfaceSummary> Images,
    IReadOnlyList<UiWorldPanelSummary> WorldPanels)
{
    public JsonObject ToJsonObject()
    {
        var windows = new JsonArray();
        for (var i = 0; i < Windows.Count; i++)
        {
            windows.Add((JsonNode)SerializeSurface(Windows[i], image: null));
        }
        var images = new JsonArray();
        for (var i = 0; i < Images.Count; i++)
        {
            images.Add((JsonNode)SerializeSurface(Images[i].Summary, Images[i].Image));
        }
        var worldPanels = new JsonArray();
        for (var i = 0; i < WorldPanels.Count; i++)
        {
            var p = WorldPanels[i];
            var po = new JsonObject
            {
                ["id"] = p.Id,
                ["image"] = p.Image,
                ["window"] = p.Window,
                ["width"] = p.Width,
                ["height"] = p.Height,
            };
            if (p.Entity is { } entity)
            {
                po["entity"] = entity;
            }
            worldPanels.Add((JsonNode)po);
        }
        return new JsonObject
        {
            ["windows"] = windows,
            ["images"] = images,
            ["worldPanels"] = worldPanels,
        };
    }

    private static JsonObject SerializeSurface(UiSurfaceSummary s, int? image)
    {
        var obj = new JsonObject
        {
            ["id"] = s.Id,
            ["width"] = s.Width,
            ["height"] = s.Height,
            ["scale"] = s.Scale,
            ["nodeCount"] = s.NodeCount,
            ["hoveredId"] = s.HoveredId,
            ["activeId"] = s.ActiveId,
            ["focusedId"] = s.FocusedId,
            ["focusVisible"] = s.FocusVisible,
            ["modality"] = s.Modality == UiInputModality.Keyboard ? "keyboard" : "pointer",
            ["pointer"] = s.Pointer is { } pt
                ? new JsonArray(JsonValue.Create(pt.X), JsonValue.Create(pt.Y))
                : null,
            ["dragging"] = s.Dragging,
        };
        if (image is { } img)
        {
            obj["image"] = img;
        }
        return obj;
    }
}

/// <summary>
/// Runtime registry connecting UI Surfaces to window HUD cameras, offscreen image cameras, and Host Input:
/// routes each window's events to its HUD and 3D world panels, resolves cursor and IME ownership across
/// surfaces, and projects world-panel IME rectangles into window coordinates.
/// </summary>
public sealed class UiRuntime : IDisposable, IResource<UiRuntime>
{
    static ResourceDefinition<UiRuntime> IResource<UiRuntime>.Definition => Resource;

    public static ResourceDefinition<UiRuntime> Resource { get; } =
        ResourceDefinition.DefineObject<UiRuntime>("icicle.UiRuntime", state: false);

    private readonly record struct ShownPanel(WorldUiSurfaceOptions Reg, CameraView View, double[] Transform);

    private sealed class SurfaceOutput
    {
        public string Cursor = string.Empty;
        public HostImeState? Ime;
        public bool Locked;
    }

    private sealed class WindowOutput
    {
        public string Cursor = string.Empty;
        public HostImeState? Ime;
        public UiSurface? ImeOf;
        public bool Locked;
    }

    private sealed class SurfaceHostInput(UiRuntime owner, UiSurface surface, IHostInput host) : IHostInput
    {
        public IReadOnlyList<HostInputEvent> Drain() => [];

        public void SetCursor(string window, string cursor) =>
            owner.UpdateOutput(surface, this, o => o.Cursor = cursor, resendIme: false);

        public void SetImeState(string window, HostImeState? state) =>
            owner.UpdateOutput(surface, this, o => o.Ime = state, resendIme: state is not null);

        public void SetPointerLock(string window, bool locked) =>
            owner.UpdateOutput(surface, this, o => o.Locked = locked, resendIme: false);

        public Task<string> ReadClipboardAsync(CancellationToken cancellationToken = default) =>
            host.ReadClipboardAsync(cancellationToken);

        public Task WriteClipboardAsync(string text, CancellationToken cancellationToken = default) =>
            host.WriteClipboardAsync(text, cancellationToken);
    }

    private readonly Dictionary<string, UiSurface> _windowSurfaces = new(StringComparer.Ordinal);
    private readonly Dictionary<int, UiSurface> _imageSurfaces = [];
    private readonly Dictionary<string, WorldUiSurfaceOptions> _worldSurfaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UiSurface> _worldPointers = new(StringComparer.Ordinal);
    private readonly Dictionary<UiSurface, IHostInput> _inputs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<UiSurface, SurfaceOutput> _outputs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, WindowOutput> _shown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _undrawn = new(StringComparer.Ordinal);
    private readonly List<HostInputEvent> _queued = [];
    private readonly IHostInput? _hostInput;
    private readonly InputFrameStore? _inputFrame;
    private readonly IReadOnlyDictionary<string, IPresentationTarget>? _targets;
    private readonly World? _world;
    private readonly Func<double?>? _now;
    private readonly Action _stopFaces;
    private double? _elapsed;
    private double? _wall;
    private bool _disposed;

    public GlyphAtlas Atlas { get; }
    public UiRenderer? Renderer { get; private set; }
    public Func<string, string, IGpuTexture?>? WindowTextures { get; set; }

    /// <summary>
    /// Frame clock UI transitions advance by, in seconds; <see langword="null"/> snaps transitions immediately
    /// after a frame where neither step time nor host wall clock advanced.
    /// </summary>
    public double? Time { get; set; } = 0.0;

    public UiRuntime(UiRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Atlas);

        Atlas = options.Atlas;
        _hostInput = options.HostInput;
        _inputFrame = options.InputFrame;
        _targets = options.PresentationTargets;
        _world = options.World;
        _now = options.Now;
        WindowTextures = options.WindowTextures;

        // A paused App redraws text with a newly loaded fallback font once available.
        _stopFaces = Atlas.Engine.OnFacesChanged(RequestRedraw);
    }

    /// <summary>Milliseconds of the UI frame clock used by input timers.</summary>
    public double Clock() => (Time ?? 0.0) * 1000.0;

    /// <summary>
    /// Advances <see cref="Time"/> once per step or redraw: by step elapsed time while simulation time moves
    /// (keeping Play deterministic), or by the host wall clock while paused / in edit mode.
    /// </summary>
    public void Tick(double elapsed)
    {
        var wall = _now?.Invoke();
        var last = _elapsed;
        var lastWall = _wall;
        var clock = Time ?? 0.0;
        if (last.HasValue && elapsed != last.Value)
        {
            Time = clock + (elapsed - last.Value);
        }
        else if (wall.HasValue && lastWall.HasValue)
        {
            Time = clock + (wall.Value - lastWall.Value) / 1000.0;
        }
        else if (last.HasValue)
        {
            Time = null;
        }
        _elapsed = elapsed;
        _wall = wall;
    }

    /// <summary>Replaces the active GPU <see cref="UiRenderer"/>, destroying the previous renderer and atlas texture; null leaves none.</summary>
    public void SetRenderer(UiRenderer? renderer)
    {
        Renderer?.Destroy();
        // Its texture belongs to the previous GPU session.
        Atlas.Destroy();
        Renderer = renderer;
    }

    /// <summary>Binds a UI tree to window <paramref name="windowId"/>.</summary>
    public UiSurface SetWindowUi(string windowId, UiTree tree, UiSurfaceOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(windowId);
        ArgumentNullException.ThrowIfNull(tree);
        var surface = new UiSurface(
            tree,
            new UiSurfaceOptions(
                WindowId: windowId,
                Now: Clock,
                SeparateOutput: options?.SeparateOutput,
                PublishOverlay: options?.PublishOverlay ?? false,
                HandlerContext: options?.HandlerContext));
        RemoveWindowUi(windowId);
        _windowSurfaces[windowId] = surface;
        return surface;
    }

    /// <summary>
    /// Shows <paramref name="root"/> over the window, in place of what was there. For a score or a hint this is all it takes: call it
    /// whenever the text changes, or every Step. Nodes with the same <see cref="UiNode.Key"/> stay the same ones.
    /// </summary>
    public void SetWindowUi(string windowId, UiNode root)
    {
        if (WindowSurface(windowId) is { Tree.IsBuilt: false } surface) surface.Tree.Root = root;
        else SetWindowUi(windowId, new UiTree(root));
    }

    /// <summary>Says once when the UI of a window has had no camera to draw it for a second: nothing else would tell why it is missing.</summary>
    internal void WarnOfUndrawn(SystemLogger log)
    {
        if (Renderer is null || Time is not { } now || TryGetObjectResource<RenderViews>(_world, RenderViews.Resource) is not { } views) return;
        foreach (var window in _windowSurfaces.Keys)
        {
            // One that shows nothing at all now, such as a hidden Panel of the Editor, lacks no camera.
            if (!views.Targets.Windows.ContainsKey(window)) continue;
            var isDrawn = false;
            for (var i = 0; i < views.Views.Count && !isDrawn; i++) isDrawn = views.Views[i].Window == window && views.Views[i].Path.Id == UiRenderer.PathId;
            if (isDrawn) _undrawn.Remove(window);
            // What still loads may be the Scene with the camera, so the second begins when nothing does.
            else if (!_undrawn.TryGetValue(window, out var since) || (since <= now && AssetStore.Of(_world!) is { HasPendingWork: true })) _undrawn[window] = now;
            else if (now - since >= 1.0)
            {
                _undrawn[window] = double.PositiveInfinity;
                log.Warn($"The UI of window \"{window}\" is not drawn, because no camera draws it. Add an Entity with a Camera to the Scene, with the path \"{UiRenderer.PathId}\", clear \"none\" and an order above the other cameras.");
            }
        }
    }

    /// <summary>Binds a UI tree to offscreen image channel <c>icicle.image:&lt;image&gt;</c> for 3D world-space UI.</summary>
    public UiSurface SetImageUi(int image, UiTree tree)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(image);
        ArgumentNullException.ThrowIfNull(tree);
        var surface = new UiSurface(tree, new UiSurfaceOptions(Now: Clock));
        RemoveImageUi(image);
        _imageSurfaces[image] = surface;
        return surface;
    }

    /// <summary>The UI that a window shows; null when it has none.</summary>
    public UiSurface? WindowSurface(string windowId) =>
        _windowSurfaces.TryGetValue(windowId, out var surface) ? surface : null;

    /// <summary>The UI that is drawn into this image, as for a screen in the world; null when it has none.</summary>
    public UiSurface? ImageSurface(int image) =>
        _imageSurfaces.TryGetValue(image, out var surface) ? surface : null;

    /// <summary>Takes the UI off the window; nothing happens when it has none.</summary>
    public void RemoveWindowUi(string windowId)
    {
        if (_windowSurfaces.Remove(windowId, out var surface))
        {
            Forget(surface);
        }
    }

    public void RemoveImageUi(int image)
    {
        if (_imageSurfaces.Remove(image, out var surface))
        {
            Forget(surface);
        }
    }

    /// <summary>
    /// Registers an interactive 3D world-space UI quad panel so unconsumed pointer, wheel, and drop events
    /// are raycasted and forwarded to its bound image surface.
    /// </summary>
    public void RegisterWorldSurface(string id, WorldUiSurfaceOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(options);
        _worldSurfaces[id] = options;
    }

    public bool UnregisterWorldSurface(string id) => _worldSurfaces.Remove(id);

    /// <summary>Resolves the bound UI surface for <paramref name="view"/> (window HUD, else offscreen image).</summary>
    public UiSurface? SurfaceFor(CameraView view, Func<Entity, int?> resolveImage)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(resolveImage);
        if (view.Window is not null)
        {
            // Only main has Cameras, so an interface in another window without a UI is that of main.
            return WindowSurface(view.Window) ?? WindowSurface("main");
        }
        var image = resolveImage(view.Camera);
        return image.HasValue ? ImageSurface(image.Value) : null;
    }

    /// <summary>Unprojects a window pixel coordinate through <paramref name="view"/> into a normalized world-space ray.</summary>
    public static ((double X, double Y, double Z) Origin, (double X, double Y, double Z) Dir)? UnprojectWindowRay(
        CameraView view,
        double x,
        double y)
    {
        ArgumentNullException.ThrowIfNull(view);
        var (vx, vy, vw, vh) = view.Viewport;
        if (vw <= 0 || vh <= 0 || x < vx || x > vx + vw || y < vy || y > vy + vh)
        {
            return null;
        }
        var ndcX = ((x - vx) / vw) * 2.0 - 1.0;
        var ndcY = 1.0 - ((y - vy) / vh) * 2.0;
        var p = view.Projection;
        double p0 = p.Length > 0 ? p[0] : 1.0;
        double p5 = p.Length > 5 ? p[5] : 1.0;
        if (Math.Abs(p0) < 1e-9 || Math.Abs(p5) < 1e-9)
        {
            return null;
        }

        double ox = 0.0, oy = 0.0, oz = 0.0;
        double dx = 0.0, dy = 0.0;
        const double dz = -1.0;
        if ((p.Length > 11 ? p[11] : 0f) == -1f)
        {
            dx = (ndcX + (p.Length > 8 ? p[8] : 0.0)) / p0;
            dy = (ndcY + (p.Length > 9 ? p[9] : 0.0)) / p5;
        }
        else
        {
            ox = (ndcX - (p.Length > 12 ? p[12] : 0.0)) / p0;
            oy = (ndcY - (p.Length > 13 ? p[13] : 0.0)) / p5;
            oz = 0.0;
        }

        var m = view.Transform;
        if (m.Length < 12)
        {
            return null;
        }
        double m0 = m[0], m1 = m[1], m2 = m[2], tx = m[3];
        double m4 = m[4], m5 = m[5], m6 = m[6], ty = m[7];
        double m8 = m[8], m9 = m[9], m10 = m[10], tz = m[11];

        var worldOx = m0 * ox + m1 * oy + m2 * oz + tx;
        var worldOy = m4 * ox + m5 * oy + m6 * oz + ty;
        var worldOz = m8 * ox + m9 * oy + m10 * oz + tz;

        var rdx = m0 * dx + m1 * dy + m2 * dz;
        var rdy = m4 * dx + m5 * dy + m6 * dz;
        var rdz = m8 * dx + m9 * dy + m10 * dz;
        var len = Math.Sqrt(rdx * rdx + rdy * rdy + rdz * rdz);
        if (len < 1e-9)
        {
            return null;
        }
        return ((worldOx, worldOy, worldOz), (rdx / len, rdy / len, rdz / len));
    }

    /// <summary>Dispatches the step's Host input events to bound 2D HUD and 3D world UI surfaces.</summary>
    public void DrainHostInput(InputFrameStore? frame = null)
    {
        foreach (var (window, surface) in _windowSurfaces)
        {
            double factor = _targets is not null && _targets.TryGetValue(window, out var target)
                ? target.ScaleFactor
                : 1.0;
            // A window of fewer pixels than the system scale keeps its UI readable.
            surface.Tree.SystemScale = Math.Max(1.0, factor);
        }

        var activeFrame = frame ?? _inputFrame;
        var sourceEvents = activeFrame is not null
            ? activeFrame.Events
            : _hostInput?.Drain() ?? [];
        var frameCount = activeFrame?.Events.Count ?? 0;

        var events = new List<HostInputEvent>(sourceEvents.Count + _queued.Count);
        for (var i = 0; i < sourceEvents.Count; i++) events.Add(sourceEvents[i]);
        if (_queued.Count > 0)
        {
            events.AddRange(_queued);
            _queued.Clear();
        }

        // Before each event, so that they are marked when a handler throws, too.
        void MarkTyped(int from)
        {
            for (var i = from; i < frameCount; i++)
                if (events[i] is KeyInputEvent key && (WindowSurface(key.Window)?.TakesText == true || FocusedPanel(key.Window)?.TakesText == true)) activeFrame!.MarkTyped(i);
        }

        for (var i = 0; i < events.Count; i++)
        {
            MarkTyped(i);
            if (i < frameCount && activeFrame!.IsTaken(i)) continue;
            var ev = events[i];
            var windowSurface = WindowSurface(ev.Window);
            var scale = windowSurface?.Tree.Scale ?? 1.0;
            var hudEvent = scale != 1.0 ? ScaleEvent(ev, scale) : ev;

            bool consumed;
            if (ev is KeyInputEvent keyEvent)
            {
                consumed = DispatchKey(keyEvent, windowSurface);
            }
            else
            {
                var used = windowSurface is not null && windowSurface.Dispatch(hudEvent, InputOf(windowSurface));
                consumed = used;
                if (ev is PointerInputEvent or WheelInputEvent or DropInputEvent)
                {
                    var hit = used ? null : WorldHit(ev);
                    var worldUsed = DispatchWorld(ev, hit);
                    consumed = consumed || worldUsed;
                }
                else if (!used)
                {
                    if (ev is FocusInputEvent)
                    {
                        foreach (var panelSurface in PanelsIn(ev.Window))
                        {
                            if (panelSurface.Dispatch(ev, InputOf(panelSurface))) consumed = true;
                        }
                    }
                    else if (FocusedPanel(ev.Window) is { } focused)
                    {
                        consumed = focused.Dispatch(ev, InputOf(focused));
                    }
                }
            }

            if (consumed && ev is not FocusInputEvent && activeFrame is not null && i < frameCount)
            {
                activeFrame.Consume(i);
            }
        }

        var waiting = false;
        foreach (var surface in _windowSurfaces.Values.ToArray())
        {
            if (surface.Update(InputOf(surface))) waiting = true;
        }
        foreach (var surface in _imageSurfaces.Values.ToArray())
        {
            if (surface.Update(InputOf(surface))) waiting = true;
        }
        Show();
        if (waiting)
        {
            RequestRedraw();
        }
    }

    /// <summary>Queues synthetic events for the next frame's dispatch and returns the waiting count.</summary>
    public int QueueInput(IReadOnlyList<HostInputEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (_inputFrame is not null)
        {
            return _inputFrame.Queue(events);
        }
        _queued.AddRange(events);
        return _queued.Count;
    }

    /// <summary>Summarizes every bound window HUD, offscreen image UI, and 3D world panel surface.</summary>
    public UiSurfacesReport DescribeSurfaces()
    {
        static UiSurfaceSummary Summarize(string id, UiSurface surface)
        {
            var s = surface.State;
            (double X, double Y)? pointer = double.IsFinite(s.PointerX) && double.IsFinite(s.PointerY)
                ? (s.PointerX, s.PointerY)
                : null;
            return new UiSurfaceSummary(
                Id: id,
                Width: surface.Tree.Width,
                Height: surface.Tree.Height,
                Scale: surface.Tree.Scale,
                NodeCount: surface.Tree.PaintList.Count,
                HoveredId: s.HoveredId,
                ActiveId: s.ActiveId,
                FocusedId: s.FocusedId,
                FocusVisible: s.FocusVisible,
                Modality: s.Modality,
                Pointer: pointer,
                Dragging: s.Drag is not null);
        }

        var windows = _windowSurfaces
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static kv => Summarize(kv.Key, kv.Value))
            .ToArray();
        var images = _imageSurfaces
            .OrderBy(static kv => kv.Key)
            .Select(static kv => new UiImageSurfaceSummary(kv.Key, Summarize($"image:{kv.Key}", kv.Value)))
            .ToArray();
        var worldPanels = _worldSurfaces
            .OrderBy(static kv => kv.Key, StringComparer.Ordinal)
            .Select(static kv => new UiWorldPanelSummary(
                Id: kv.Key,
                Image: kv.Value.Image,
                Window: kv.Value.Window,
                Width: kv.Value.Width,
                Height: kv.Value.Height,
                Entity: kv.Value.Entity?.Raw))
            .ToArray();

        return new UiSurfacesReport(windows, images, worldPanels);
    }

    public JsonObject DescribeSurfacesJson() => DescribeSurfaces().ToJsonObject();

    public void Destroy()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _stopFaces();
        Renderer?.Destroy();
        Renderer = null;
        Atlas.Destroy();
    }

    public void Dispose() => Destroy();

    private void RequestRedraw()
    {
        TryGetObjectResource<IRedrawRequest>(_world, CoreResources.RedrawRequest)?.Request();
    }

    private static T? TryGetObjectResource<T>(World? world, ResourceDefinition resource) where T : class
    {
        if (world is null)
        {
            return null;
        }
        try
        {
            return world.GetObjectResource<T>(resource);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private static HostInputEvent ScaleEvent(HostInputEvent ev, double scale) => ev switch
    {
        PointerInputEvent pe => pe with { X = pe.X / scale, Y = pe.Y / scale, Dx = pe.Dx / scale, Dy = pe.Dy / scale },
        WheelInputEvent we => we with { X = we.X / scale, Y = we.Y / scale },
        DropInputEvent de => de with { X = de.X / scale, Y = de.Y / scale },
        _ => ev,
    };

    private static HostInputEvent WithPosition(HostInputEvent ev, double x, double y) => ev switch
    {
        PointerInputEvent pe => pe with { X = x, Y = y },
        WheelInputEvent we => we with { X = x, Y = y },
        DropInputEvent de => de with { X = x, Y = y },
        _ => ev,
    };

    private static (double X, double Y) EventPosition(HostInputEvent ev) => ev switch
    {
        PointerInputEvent pe => (pe.X, pe.Y),
        WheelInputEvent we => (we.X, we.Y),
        DropInputEvent de => (de.X, de.Y),
        _ => (0.0, 0.0),
    };

    private void Forget(UiSurface surface)
    {
        _inputs.Remove(surface);
        _outputs.Remove(surface);
        List<string>? clearWindows = null;
        foreach (var (window, current) in _worldPointers)
        {
            if (ReferenceEquals(current, surface))
            {
                clearWindows ??= [];
                clearWindows.Add(window);
            }
        }
        if (clearWindows is not null)
        {
            for (var i = 0; i < clearWindows.Count; i++)
            {
                _worldPointers.Remove(clearWindows[i]);
            }
        }
    }

    private IHostInput? InputOf(UiSurface surface)
    {
        if (_hostInput is null)
        {
            return null;
        }
        if (!_inputs.TryGetValue(surface, out var input))
        {
            input = new SurfaceHostInput(this, surface, _hostInput);
            _inputs[surface] = input;
        }
        return input;
    }

    private void UpdateOutput(UiSurface surface, IHostInput sender, Action<SurfaceOutput> mutate, bool resendIme)
    {
        // A detached surface produces no further host output.
        if (!_inputs.TryGetValue(surface, out var current) || !ReferenceEquals(current, sender))
        {
            return;
        }
        if (!_outputs.TryGetValue(surface, out var output))
        {
            output = new SurfaceOutput();
            _outputs[surface] = output;
        }
        mutate(output);
        Show(resendIme ? surface : null);
    }

    private HashSet<UiSurface> PanelsIn(string window)
    {
        var set = new HashSet<UiSurface>(ReferenceEqualityComparer.Instance);
        foreach (var reg in _worldSurfaces.Values)
        {
            if (string.Equals(reg.Window, window, StringComparison.Ordinal) &&
                _imageSurfaces.TryGetValue(reg.Image, out var surface))
            {
                set.Add(surface);
            }
        }
        return set;
    }

    private UiSurface? FocusedPanel(string window)
    {
        UiSurface? last = null;
        var best = 0L;
        foreach (var surface in PanelsIn(window))
        {
            if (surface.FocusedAt > best)
            {
                best = surface.FocusedAt;
                last = surface;
            }
        }
        return last;
    }

    private WorldUiSurfaceOptions? PanelOf(UiSurface surface)
    {
        foreach (var reg in _worldSurfaces.Values)
        {
            if (_imageSurfaces.TryGetValue(reg.Image, out var bound) && ReferenceEquals(bound, surface))
            {
                return reg;
            }
        }
        return null;
    }

    private SurfaceOutput? OutputOf(UiSurface? surface) =>
        surface is not null && _outputs.TryGetValue(surface, out var output) ? output : null;

    private void Show(UiSurface? again = null)
    {
        var host = _hostInput;
        if (host is null)
        {
            return;
        }
        var windows = new HashSet<string>(_shown.Keys, StringComparer.Ordinal);
        foreach (var w in _windowSurfaces.Keys) windows.Add(w);
        foreach (var reg in _worldSurfaces.Values) windows.Add(reg.Window);

        foreach (var window in windows)
        {
            if (!_shown.TryGetValue(window, out var shown))
            {
                shown = new WindowOutput();
                _shown[window] = shown;
            }
            var hud = WindowSurface(window);
            _worldPointers.TryGetValue(window, out var panel);

            var locked = (OutputOf(hud)?.Locked ?? false) || (OutputOf(panel)?.Locked ?? false);
            if (locked != shown.Locked)
            {
                host.SetPointerLock(window, locked);
            }
            shown.Locked = locked;

            var askedCursor = OutputOf(panel ?? hud)?.Cursor;
            var cursor = !string.IsNullOrEmpty(askedCursor)
                ? askedCursor
                : string.IsNullOrEmpty(shown.Cursor) ? string.Empty : "default";
            if (!string.Equals(cursor, shown.Cursor, StringComparison.Ordinal))
            {
                host.SetCursor(window, cursor);
            }
            shown.Cursor = cursor;

            UiSurface? imeOf = null;
            HostImeState? state = null;
            UiSurface?[] candidates = [hud, FocusedPanel(window)];
            for (var i = 0; i < candidates.Length; i++)
            {
                var surface = candidates[i];
                var asked = OutputOf(surface)?.Ime;
                if (surface is null || asked is null)
                {
                    continue;
                }
                var reg = ReferenceEquals(surface, hud) ? null : PanelOf(surface);
                if (reg is not null && !string.Equals(reg.Window, window, StringComparison.Ordinal))
                {
                    continue;
                }
                imeOf = surface;
                var shownPanel = reg is not null ? ResolveShownPanel(reg) : null;
                state = shownPanel is { } at
                    ? asked with { Rect = PanelRectInWindow(at, surface.Tree, asked.Rect) }
                    : asked;
                break;
            }

            // End an active composition when IME ownership moves between surfaces.
            if (shown.ImeOf is not null && imeOf is not null && !ReferenceEquals(imeOf, shown.ImeOf))
            {
                host.SetImeState(window, null);
            }
            if (!Equals(state, shown.Ime) ||
                (imeOf is not null && (ReferenceEquals(imeOf, again) || !ReferenceEquals(imeOf, shown.ImeOf))))
            {
                host.SetImeState(window, state);
            }
            shown.Ime = state;
            shown.ImeOf = imeOf;
        }
    }

    private bool DispatchKey(KeyInputEvent ev, UiSurface? hud)
    {
        var all = PanelsIn(ev.Window);
        var panel = FocusedPanel(ev.Window);
        var focused = new List<UiSurface>(all.Count);
        if (ev.Phase == KeyPhase.Up)
        {
            focused.AddRange(all);
        }
        else if (panel is not null)
        {
            focused.Add(panel);
        }

        var order = new List<UiSurface>(focused.Count + 1);
        if (hud is { HoldsKeys: false })
        {
            order.AddRange(focused);
            order.Add(hud);
        }
        else
        {
            if (hud is not null) order.Add(hud);
            order.AddRange(focused);
        }

        var used = false;
        for (var i = 0; i < order.Count; i++)
        {
            var surface = order[i];
            if (used) surface.FollowKey(ev, used: true);
            else used = surface.Dispatch(ev, InputOf(surface));
        }
        foreach (var surface in all)
        {
            if (!focused.Contains(surface))
            {
                surface.FollowKey(ev, used: true);
            }
        }
        return used;
    }

    private (UiRayHit Hit, UiSurface Surface)? WorldHit(HostInputEvent ev)
    {
        var (x, y) = EventPosition(ev);
        (UiRayHit Hit, UiSurface Surface)? best = null;
        foreach (var reg in _worldSurfaces.Values)
        {
            if (!string.Equals(reg.Window, ev.Window, StringComparison.Ordinal))
            {
                continue;
            }
            if (!_imageSurfaces.TryGetValue(reg.Image, out var surface))
            {
                continue;
            }
            if (ResolveShownPanel(reg) is not { } panel)
            {
                continue;
            }
            if (UnprojectWindowRay(panel.View, x, y) is not { } ray)
            {
                continue;
            }
            var hit = UiQuadRaycaster.Raycast(
                ray.Origin,
                ray.Dir,
                panel.Transform,
                reg.Width,
                reg.Height,
                surface.Tree.Width,
                surface.Tree.Height,
                reg.DoubleSided);
            if (hit is { } h && (!best.HasValue || h.Distance < best.Value.Hit.Distance))
            {
                best = (h, surface);
            }
        }
        return best;
    }

    private ShownPanel? ResolveShownPanel(WorldUiSurfaceOptions reg)
    {
        double[]? transform = null;
        if (reg.Entity is { } entity)
        {
            if (_world is not null && _world.Alive(entity))
            {
                var gt = _world.Get(entity, CoreComponents.GlobalTransform);
                if (gt is not null && gt.TryGetValue("matrix", out var raw) && raw is float[] mat && mat.Length >= 12)
                {
                    var placed = TransformMath.CurrentGlobalMatrix(_world, entity, mat);
                    transform = new double[12];
                    for (var i = 0; i < 12; i++) transform[i] = placed[i];
                }
            }
        }
        else if (reg.Transform is { Count: >= 12 } explicitMat)
        {
            transform = new double[12];
            for (var i = 0; i < 12; i++) transform[i] = explicitMat[i];
        }
        if (transform is null)
        {
            return null;
        }

        var views = TryGetObjectResource<RenderViews>(_world, RenderViews.Resource)?.Views;
        if (views is null)
        {
            return null;
        }
        CameraView? matched = null;
        for (var i = 0; i < views.Count; i++)
        {
            var v = views[i];
            if (!string.Equals(v.Window, reg.Window, StringComparison.Ordinal))
            {
                continue;
            }
            var ok = reg.Camera is { } cam
                ? v.Camera == cam
                : !string.Equals(v.Path.Id, UiRenderer.PathId, StringComparison.Ordinal);
            if (ok)
            {
                matched = v;
                break;
            }
        }
        return matched is not null ? new ShownPanel(reg, matched, transform) : null;
    }

    private bool DispatchWorld(HostInputEvent ev, (UiRayHit Hit, UiSurface Surface)? over)
    {
        if (ev is PointerInputEvent pe)
        {
            if (_worldPointers.TryGetValue(ev.Window, out var on) &&
                !ReferenceEquals(on, over?.Surface))
            {
                // Keep an active gesture off-panel until buttons are released or cancelled.
                if (on.HoldsPointer && pe.Buttons != 0 && pe.Phase != PointerPhase.Cancel)
                {
                    return true;
                }
                _worldPointers.Remove(ev.Window);
                var cancel = pe with
                {
                    Phase = PointerPhase.Cancel,
                    X = on.State.PointerX,
                    Y = on.State.PointerY,
                };
                on.Dispatch(cancel, InputOf(on));
            }
            if (over is { } target)
            {
                _worldPointers[ev.Window] = target.Surface;
            }
        }
        if (over is not { } hit)
        {
            return false;
        }
        if (hit.Surface.Tree.PaintList.Count == 0)
        {
            hit.Surface.Tree.Layout(Atlas.Engine);
        }
        return hit.Surface.Dispatch(WithPosition(ev, hit.Hit.Pixel.X, hit.Hit.Pixel.Y), InputOf(hit.Surface));
    }

    private static (float X, float Y, float Width, float Height) PanelRectInWindow(
        ShownPanel shown,
        UiTree tree,
        (float X, float Y, float Width, float Height) rect)
    {
        var (vx, vy, vw, vh) = shown.View.Viewport;
        if (tree.Scale <= 0.0 || tree.Width <= 0.0 || tree.Height <= 0.0 || shown.View.Transform.Length < 12)
        {
            return (vx, vy, 1f, 1f);
        }

        Span<double> viewMat = stackalloc double[12];
        for (var i = 0; i < 12; i++) viewMat[i] = shown.View.Transform[i];
        var worldToView = UiQuadRaycaster.InvertLinear(viewMat);
        if (worldToView is null)
        {
            return (vx, vy, 1f, 1f);
        }

        var transform = shown.Transform;
        var proj = shown.View.Projection;
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        var count = 0;

        for (var corner = 0; corner < 4; corner++)
        {
            var u = (rect.X + ((corner & 1) != 0 ? rect.Width : 0.0)) / tree.Scale / tree.Width;
            var v = (rect.Y + ((corner & 2) != 0 ? rect.Height : 0.0)) / tree.Scale / tree.Height;
            var lx = (u - 0.5) * shown.Reg.Width;
            var ly = (0.5 - v) * shown.Reg.Height;

            var wx = transform[0] * lx + transform[1] * ly + transform[3] - viewMat[3];
            var wy = transform[4] * lx + transform[5] * ly + transform[7] - viewMat[7];
            var wz = transform[8] * lx + transform[9] * ly + transform[11] - viewMat[11];
            var p = UiQuadRaycaster.ApplyLinear(worldToView, (wx, wy, wz));

            var cw = proj[3] * p.X + proj[7] * p.Y + proj[11] * p.Z + proj[15];
            if (cw <= 0.0)
            {
                continue;
            }
            var cx = proj[0] * p.X + proj[4] * p.Y + proj[8] * p.Z + proj[12];
            var cy = proj[1] * p.X + proj[5] * p.Y + proj[9] * p.Z + proj[13];
            var sx = vx + (cx / cw * 0.5 + 0.5) * vw;
            var sy = vy + (0.5 - cy / cw * 0.5) * vh;
            if (sx < minX) minX = sx;
            if (sy < minY) minY = sy;
            if (sx > maxX) maxX = sx;
            if (sy > maxY) maxY = sy;
            count++;
        }

        if (count == 0)
        {
            return (vx, vy, 1f, 1f);
        }
        return ((float)minX, (float)minY, (float)(maxX - minX), (float)(maxY - minY));
    }
}

/// <summary>
/// Registers the GPU UI system: <c>icicle.ui</c> Render Path, <c>icicle.ui.render</c> Render Feature,
/// <see cref="UiRuntime"/> resource, <c>icicle.ui.input</c> consumption system, and <c>ui.*</c> RPCs.
/// </summary>
public static class UiPlugin
{
    public const string PluginId = "icicle.ui";
    public const string InputSystemId = "icicle.ui.input";

    /// <summary>Returns component initializers for a screen-space 2D HUD camera rendered at native resolution.</summary>
    public static ComponentInit[] UiHudCamera(IReadOnlyDictionary<string, object?>? cameraFields = null)
    {
        var cam = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["target"] = "window",
            ["order"] = 100,
            ["clear"] = "none",
            ["path"] = UiRenderer.PathId,
        };
        if (cameraFields is not null)
        {
            foreach (var (k, v) in cameraFields) cam[k] = v;
        }
        return
        [
            new ComponentInit(CameraComponents.Camera, cam),
            new ComponentInit(CameraComponents.Projection, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["kind"] = "orthographic",
                ["near"] = -1f,
                ["far"] = 1f,
            }),
        ];
    }

    /// <summary>Returns component initializers for an offscreen 3D world-space UI camera targeting <c>icicle.image:&lt;image&gt;</c>.</summary>
    public static ComponentInit[] UiWorldCamera(
        int image,
        int width,
        int height,
        IReadOnlyDictionary<string, object?>? cameraFields = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(image);
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);

        var cam = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["target"] = "image",
            ["image"] = (uint)image,
            ["width"] = (uint)width,
            ["height"] = (uint)height,
            ["clear"] = "color",
            ["clearColor"] = new float[] { 0f, 0f, 0f, 0f },
            ["path"] = UiRenderer.PathId,
        };
        if (cameraFields is not null)
        {
            foreach (var (k, v) in cameraFields) cam[k] = v;
        }
        return
        [
            new ComponentInit(CameraComponents.Camera, cam),
            new ComponentInit(CameraComponents.Projection, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["kind"] = "orthographic",
                ["near"] = -1f,
                ["far"] = 1f,
            }),
        ];
    }

    public static SystemDefinition DrainUiInputSystem { get; } = SystemDefinition.Define(
        InputSystemId,
        on: CoreSchedules.First,
        @in: [HostInputPlugin.ConsumeSetId],
        after: [HostInputPlugin.DrainSystemId],
        edit: EditPolicy.Run,
        paramsMap: new() { ["world"] = SystemParam.World(), ["log"] = SystemParam.Log() },
        run: static ctx =>
        {
            var world = ctx.World;
            var runtime = world.GetObjectResource<UiRuntime>(UiRuntime.Resource);
            if (runtime is null)
            {
                return;
            }
            runtime.Tick(world.GetObjectResource<GameClock>(CoreResources.Clock)!.UnscaledElapsed);
            runtime.DrainHostInput(world.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame));
            runtime.WarnOfUndrawn(ctx.Logger);
        });

    public static InspectionMethodDefinition FontsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "ui.fonts",
        "Reports Text Engine versions and digest, loaded font faces, instance count, Glyph Atlas statistics, and up to 64 recently missing code points.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["engine"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["freetype"] = new JsonObject { ["type"] = "string" },
                        ["harfbuzz"] = new JsonObject { ["type"] = "string" },
                        ["wasmSha256"] = new JsonObject { ["type"] = "string" },
                    },
                },
                ["faces"] = new JsonObject { ["type"] = "array" },
                ["instances"] = new JsonObject { ["type"] = "integer" },
                ["atlas"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["pages"] = new JsonObject { ["type"] = "integer" },
                        ["glyphs"] = new JsonObject { ["type"] = "integer" },
                        ["evictions"] = new JsonObject { ["type"] = "integer" },
                    },
                },
                ["missing"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" } },
            },
        },
        static (_, ctx) =>
        {
            var runtime = RequireRuntime(ctx.App);
            var atlas = runtime.Atlas;
            var report = atlas.Engine.Report();

            var faces = new JsonArray();
            for (var i = 0; i < report.Faces.Count; i++)
            {
                var face = report.Faces[i];
                var axes = new JsonObject();
                foreach (var (tag, range) in face.Axes)
                {
                    axes[tag] = new JsonObject
                    {
                        ["min"] = range.Min,
                        ["default"] = range.Default,
                        ["max"] = range.Max,
                    };
                }
                var fo = new JsonObject
                {
                    ["family"] = face.Family,
                    ["name"] = face.Name,
                    ["source"] = face.Source switch
                    {
                        FaceSource.Bundled => "bundled",
                        FaceSource.System => "system",
                        FaceSource.Project => "project",
                        _ => "bundled",
                    },
                    ["sha256"] = face.Sha256,
                    ["axes"] = axes,
                };
                if (face.Path is not null)
                {
                    fo["path"] = face.Path;
                }
                faces.Add((JsonNode)fo);
            }

            var missing = new JsonArray();
            for (var i = 0; i < report.Missing.Count; i++)
            {
                missing.Add((JsonNode?)JsonValue.Create(report.Missing[i]));
            }

            return new JsonObject
            {
                ["engine"] = new JsonObject
                {
                    ["freetype"] = report.Engine.Freetype,
                    ["harfbuzz"] = report.Engine.Harfbuzz,
                    ["wasmSha256"] = report.Engine.BackendSha256,
                },
                ["faces"] = faces,
                ["instances"] = report.Instances,
                ["atlas"] = new JsonObject
                {
                    ["pages"] = atlas.Pages,
                    ["glyphs"] = atlas.Glyphs,
                    ["evictions"] = atlas.Evictions,
                },
                ["missing"] = missing,
            };
        });

    public static InspectionMethodDefinition SurfacesMethod { get; } = InspectionMethodDefinition.DefineSync(
        "ui.surfaces",
        "Lists bound GPU UI surfaces (2D window HUDs, offscreen image UIs, and 3D world-space panels) with viewport size, scale, and live focus/hover/drag state.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) => RequireRuntime(ctx.App).DescribeSurfacesJson());

    public static InspectionMethodDefinition TreeMethod { get; } = InspectionMethodDefinition.DefineSync(
        "ui.tree",
        "Returns the laid-out GPU UI node tree (ids, roles, names, rects, states, tooltips, layers) for a window HUD (default \"main\") or offscreen image surface.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["window"] = new JsonObject { ["type"] = "string", ["default"] = "main" },
                ["image"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                ["root"] = new JsonObject { ["type"] = "string" },
                ["depth"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["surface"] = new JsonObject { ["type"] = "string" },
                ["scale"] = new JsonObject { ["type"] = "number" },
                ["nodes"] = new JsonObject { ["type"] = "array" },
            },
        },
        static (args, ctx) =>
        {
            var runtime = RequireRuntime(ctx.App);
            var image = args.IntegerOrNull("image");
            var root = args.StringOrNull("root");
            var label = image is null ? args.String("window") : $"image:{image}";
            var surface = image is null ? runtime.WindowSurface(label) : runtime.ImageSurface(image.Value);
            if (surface is null)
            {
                throw new IcicleError(IcicleErrorCodes.UnknownName, $"No GPU UI surface is bound to \"{label}\".");
            }
            if (surface.Tree.PaintList.Count == 0)
            {
                surface.Tree.Layout(runtime.Atlas.Engine);
            }
            var payload = UiTreeInfo.DescribeUiTreeJson(surface, root, args.IntegerOrNull("depth"), label);
            if (payload is null)
            {
                throw new IcicleError(
                    IcicleErrorCodes.UnknownName,
                    $"No UI node with id \"{root}\" exists in surface \"{label}\".");
            }
            return payload;
        });

    /// <summary>
    /// Brings <see cref="UiRuntime"/>, whose UI a camera with the fields of <see cref="UiHudCamera"/> draws; a Project turns it
    /// on with <c>[plugins."icicle.ui"]</c> in <c>project.icicle</c>.
    /// </summary>
    public static PluginDefinition Plugin { get; } = new(
        PluginId,
        icon: "layout",
        requires: [RenderPlugin.Plugin, HostInputPlugin.Instance],
        register:
        [
            UiRuntime.Resource,
            new RenderPathEntry(UiRenderer.UiRenderPath),
            RenderFeatureEntry.Define(UiRenderer.FeatureId, static ctx =>
            {
                var runtime = ctx.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)
                    ?? throw new InvalidOperationException("UiPlugin has not initialized UiRuntime.");
                var renderer = runtime.Renderer
                    ?? throw new InvalidOperationException("UiPlugin did not initialize a UI renderer for the active GPU Session.");
                return renderer.Feature;
            }),
            DrainUiInputSystem,
            FontsMethod,
            SurfacesMethod,
            TreeMethod,
        ],
        start: static async (ctx, _, _) =>
        {
            var world = ctx.World;
            var host = ctx.Host;
            var renderHost = host as IRenderHost;

            BuiltInFonts.Register();
            var engine = await TextEngine.LoadAsync().ConfigureAwait(false);
            if (renderHost?.FallbackFontAsync is { } fallback)
            {
                engine.UseFallback(cp => fallback(char.ConvertFromUtf32((int)cp)));
            }

            var atlas = new GlyphAtlas(engine);
            var runtime = new UiRuntime(new UiRuntimeOptions
            {
                Atlas = atlas,
                HostInput = host.Input,
                InputFrame = world.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame),
                PresentationTargets = renderHost?.PresentationTargets,
                World = world,
                Now = host.Now,
            });
            world.InsertObjectResource(UiRuntime.Resource, runtime);

            var renderer = world.GetObjectResource<Renderer>(Renderer.Resource);
            if (renderer is not null)
            {
                await renderer.OnSession(r =>
                {
                    var uiRenderer = new UiRenderer(new UiRendererOptions
                    {
                        Session = r.Session,
                        Atlas = runtime.Atlas,
                        WindowTextures = (appId, winId) => runtime.WindowTextures?.Invoke(appId, winId),
                        Time = () => runtime.Time,
                        OnAnimating = () => world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request(),
                        SurfaceFor = view => runtime.SurfaceFor(view, camera =>
                        {
                            if (!world.Alive(camera))
                            {
                                return null;
                            }
                            var cam = world.Get(camera, CameraComponents.Camera);
                            if (cam is not null &&
                                cam.TryGetValue("target", out var target) &&
                                string.Equals(target as string, "image", StringComparison.Ordinal) &&
                                cam.TryGetValue("image", out var img) &&
                                img is uint imgId)
                            {
                                return (int)imgId;
                            }
                            return null;
                        }),
                    });
                    runtime.SetRenderer(uiRenderer);
                    r.Session.OnDispose(() => runtime.SetRenderer(null));
                }).ConfigureAwait(false);
            }
        },
        disposeSync: static (ctx, _) => ctx.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)?.Destroy());

    private static UiRuntime RequireRuntime(App app) =>
        app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)
        ?? throw new IcicleError(IcicleErrorCodes.BadState, "UiPlugin has not started.");
}
