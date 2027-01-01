using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Textures;

namespace Icicle.Render;

public readonly record struct WindowSize(int Width, int Height);

/// <summary>Ring-buffered GPU frame profile sink queried by <c>render.gpu_profiles</c>.</summary>
public sealed class GpuProfileLog : IFrameProfileSink
{
    public bool PassTiming { get; set; }
    public RingFeed<GpuFrameProfile> Kept { get; } = new(300);
    public void Keep(GpuFrameProfile profile) => Kept.Push(profile);
}

/// <summary>One render window: backed by an <see cref="IPresentationTarget"/> or an offscreen <c>rgba8unorm</c> texture.</summary>
public sealed class RenderWindow
{
    public required string Id { get; init; }
    public WindowSize Size { get; set; }
    public WindowSize? PendingResize { get; set; }
    public bool Enabled { get; set; } = true;
    public IPresentationTarget? Presented { get; init; }
    public IGpuTexture? OwnTexture { get; set; }
    public IGpuTexture? LastTarget { get; set; }

    public IGpuTexture? TryEnsureTexture(GpuSession session) => EnsureTextureCore(session, allowSkip: true);

    public IGpuTexture EnsureTexture(GpuSession session) => EnsureTextureCore(session, allowSkip: false)!;

    private IGpuTexture? EnsureTextureCore(GpuSession session, bool allowSkip)
    {
        if (PendingResize is { } r)
        {
            Size = r;
            PendingResize = null;
            Presented?.RequestResize((uint)Math.Max(1, r.Width), (uint)Math.Max(1, r.Height));
        }
        if (Presented is not null)
        {
            var tex = allowSkip ? Presented.TryGetCurrentTexture() : Presented.GetCurrentTexture();
            if (tex is null)
            {
                LastTarget = null;
                return null;
            }
            if (Presented.Width > 0 && Presented.Height > 0)
                Size = new WindowSize((int)Presented.Width, (int)Presented.Height);
            LastTarget = tex;
            return tex;
        }
        return EnsureOffscreenTexture(session);
    }

    private IGpuTexture EnsureOffscreenTexture(GpuSession session)
    {
        var w = (uint)Math.Max(1, Size.Width);
        var h = (uint)Math.Max(1, Size.Height);
        if (OwnTexture is null || OwnTexture.Width != w || OwnTexture.Height != h)
        {
            OwnTexture?.Destroy();
            OwnTexture?.Dispose();
            OwnTexture = session.CreateTexture(new GpuTextureDescriptor
            {
                Label = $"icicle.window.{Id}",
                Format = GpuTextureFormat.Rgba8Unorm,
                Size = new GpuExtent3D(w, h, 1),
                Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst | GpuTextureUsage.TextureBinding,
            });
        }
        LastTarget = OwnTexture;
        return OwnTexture;
    }

    public void DisposeTexture()
    {
        OwnTexture?.Destroy();
        OwnTexture?.Dispose();
        OwnTexture = null;
        LastTarget = null;
    }
}

/// <summary>Multi-window container enforcing window limit (default 4) and owning offscreen textures.</summary>
public sealed class WindowManager
{
    public const int MaxWindows = 4;

    private readonly OrderedDictionary<string, RenderWindow> _windows = new(StringComparer.Ordinal);

    public int Count => _windows.Count;
    public IEnumerable<string> Ids => _windows.Keys;
    public IEnumerable<RenderWindow> All => _windows.Values;

    public bool TryGet(string id, out RenderWindow window) =>
        _windows.TryGetValue(id, out window!);

    public RenderWindow GetOrThrow(string id)
    {
        if (_windows.TryGetValue(id, out var w)) return w;
        throw IcicleError.UnknownName("Window", id, _windows.Keys, "window");
    }

    public RenderWindow Add(string id, WindowSize size, IPresentationTarget? presented = null)
    {
        if (_windows.ContainsKey(id))
            throw IcicleError.Conflict("id", $"Window \"{id}\" already exists");
        if (_windows.Count >= MaxWindows)
            throw new IcicleError(IcicleErrorCodes.BadState, $"At most {MaxWindows} Windows are supported.");
        var win = new RenderWindow
        {
            Id = id,
            Size = size,
            Presented = presented,
        };
        _windows.Add(id, win);
        return win;
    }

    public void Remove(string id)
    {
        if (id == "main")
            throw IcicleError.InvalidParams("id", "cannot remove the \"main\" Window");
        if (!_windows.TryGetValue(id, out var win))
            throw IcicleError.UnknownName("Window", id, _windows.Keys, "id");
        win.DisposeTexture();
        _windows.Remove(id);
    }

    public IReadOnlyDictionary<string, WindowSummary> Summaries()
    {
        var map = new Dictionary<string, WindowSummary>(_windows.Count, StringComparer.Ordinal);
        foreach (var (id, w) in _windows)
            map[id] = new WindowSummary(w.Size.Width, w.Size.Height, w.Enabled, w.Presented is not null);
        return map;
    }

    public void DisposeOwnTextures()
    {
        foreach (var w in _windows.Values) w.DisposeTexture();
    }
}

/// <summary>Callback invoked when the GPU session starts and after each device-loss rebuild.</summary>
public delegate ValueTask SessionSetup(Renderer renderer);

/// <summary>
/// Public render-side state for the active <see cref="GpuSession"/>.
/// Device loss replaces this resource with a fresh session and replays all <see cref="OnSession"/> setups without discarding the World.
/// </summary>
public sealed class Renderer : IResource<Renderer>
{
    static ResourceDefinition<Renderer> IResource<Renderer>.Definition => Resource;

    public static ResourceDefinition<Renderer> Resource { get; } =
        ResourceDefinition.DefineObject<Renderer>("icicle.Renderer", state: false);

    private static readonly ConditionalWeakTable<Renderer, RendererState> States = new();

    private readonly World _world;
    private readonly Func<SessionSetup, Task> _addSetup;

    internal Renderer(
        World world,
        GpuSession session,
        TexturePages pages,
        TextureTable textures,
        RendererState state,
        Func<SessionSetup, Task> addSetup)
    {
        _world = world;
        Session = session;
        Pages = pages;
        Textures = textures;
        _addSetup = addSetup;
        States.Add(this, state);
    }

    public GpuSession Session { get; }
    public TexturePages Pages { get; }
    public TextureTable Textures { get; }
    public IReadOnlyDictionary<string, RenderPath> Paths => StateOf(this).Paths;
    public bool Enabled => StateOf(this).Enabled;
    public bool Rebuilding => StateOf(this).Rebuilding;
    public int Frames => StateOf(this).Frames;

    /// <summary>
    /// Registers a setup callback, runs it now on this session, and replays it on every device-loss rebuild. What it builds
    /// belongs to the session it runs on: register it with <see cref="Own{T}"/> or <see cref="GpuSession.OnDispose"/>.
    /// </summary>
    public Task OnSession(SessionSetup setup) => _addSetup(setup);

    /// <summary>Registers a synchronous setup callback.</summary>
    public Task OnSession(Action<Renderer> setup) => _addSetup(r =>
    {
        setup(r);
        return ValueTask.CompletedTask;
    });

    /// <summary>
    /// Puts <paramref name="value"/> in World resource <paramref name="resource"/> for this GPU Session. When the session ends
    /// (device loss, handled on the frame thread, or App dispose), the resource is cleared and the value disposed if it is
    /// <see cref="IDisposable"/>, in reverse order with the session's other objects (<see cref="GpuSession.OnDispose"/>,
    /// <see cref="GpuSession.Shared{T}"/>) and before its device goes.
    /// </summary>
    public T Own<T>(ResourceDefinition resource, T value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        _world.InsertObjectResource(resource, value);
        Session.OnDispose(() =>
        {
            _world.InsertObjectResource<T?>(resource, null);
            (value as IDisposable)?.Dispose();
        });
        return value;
    }

    internal static RendererState StateOf(Renderer renderer) =>
        States.TryGetValue(renderer, out var state)
            ? state
            : throw new IcicleError(IcicleErrorCodes.BadState, "The App renders nothing: its Host has no GPU.");

    public static Renderer Of(App app) =>
        app.World.GetObjectResource<Renderer>(Resource)
        ?? throw new IcicleError(IcicleErrorCodes.BadState, "The App renders nothing: its Host has no GPU.");

    internal static RendererState StateOf(App app) => StateOf(Of(app));

    public static Renderer LiveOf(App app)
    {
        var state = StateOf(app);
        if (state.IsDown) throw state.LostError();
        return state.Renderer;
    }

    public static Renderer RenderingOf(App app)
    {
        var state = StateOf(LiveOf(app));
        if (!state.Enabled)
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                "Rendering is disabled.",
                hint: "Call render.set_enabled {\"enabled\": true}, then app.step.");
        }
        return state.Renderer;
    }

    /// <summary>Lets every Render Path of that kind run the Render Feature too, also those of the game.</summary>
    public static void EnableFeatureOnPaths(Renderer renderer, RenderPathKind kind, string featureId)
    {
        var paths = StateOf(renderer).Paths;
        foreach (var (id, path) in paths.ToArray())
        {
            if (path.Kind == kind && !path.Features.Contains(featureId, StringComparer.Ordinal))
                paths[id] = path with { Features = [.. path.Features, featureId] };
        }
    }

    public static IcicleError NoFrameYet() =>
        new(IcicleErrorCodes.BadState, "No Step has rendered a frame yet.", hint: "Call app.step first.");
}

internal sealed class RendererState : IDisposable
{
    private readonly Func<RenderGraph> _createGraph;
    private RenderGraph? _graph;
    private readonly Dictionary<int, IGpuTexture> _images = [];
    private bool _disposed;

    public Renderer Renderer { get; internal set; } = null!;
    public GpuSession Session { get; }
    public TexturePages Pages { get; }
    public TextureTable Textures { get; }
    public bool Rebuilding { get; set; }
    public string? Failed { get; set; }
    public bool Enabled { get; set; } = true;
    public int Frames { get; set; }
    public int Draws { get; set; }
    public int Dispatches { get; set; }
    public int Passes { get; set; }
    public FrameStatsCollector FrameStats { get; }
    public GpuProfileLog GpuProfiles { get; }
    public List<(LogLevel Level, string Message, JsonNode? Data)> Notices { get; } = [];
    public Dictionary<string, RenderPath> Paths { get; }
    public WindowManager Windows { get; }
    public IReadOnlyList<string> Features { get; }
    public ScreenOverlay? ScreenOverlay { get; set; }
    /// <summary>The first picture of a published Game, while something in it is missing.</summary>
    public FirstPicture? FirstPicture { get; set; }
    /// <summary>What covers a published Game until its first picture is whole, and then fades over it.</summary>
    public SplashScreen? SplashScreen { get; set; }
    public Func<bool>? IsStale { get; set; }
    public Dictionary<string, ScreenLayout> ScreenLayouts { get; }
    public IReadOnlyDictionary<int, IGpuTexture> Images => _images;
    public ThumbnailTextureCache ThumbnailTextures { get; } = new();

    public bool IsDown => Rebuilding || Failed is not null;
    public RenderGraph Graph => _graph ??= _createGraph();

    public RendererState(
        GpuSession session,
        TexturePages pages,
        TextureTable textures,
        FrameStatsCollector frameStats,
        GpuProfileLog gpuProfiles,
        Dictionary<string, RenderPath> paths,
        WindowManager windows,
        IReadOnlyList<string> features,
        Func<RenderGraph> createGraph,
        Dictionary<string, ScreenLayout> screenLayouts)
    {
        Session = session;
        Pages = pages;
        Textures = textures;
        FrameStats = frameStats;
        GpuProfiles = gpuProfiles;
        Paths = paths;
        Windows = windows;
        Features = features;
        _createGraph = createGraph;
        ScreenLayouts = screenLayouts;
    }

    public IcicleError LostError() =>
        Failed is null
            ? new IcicleError(
                IcicleErrorCodes.Busy,
                "The GPU device was lost; the render side is rebuilding on a new one.",
                hint: "Step the App until render.graph_snapshot answers, then try again.")
            : new IcicleError(
                IcicleErrorCodes.BadState,
                $"The GPU device was lost and rebuilding the render side failed: {Failed}");

    public Dictionary<int, IGpuTexture> PlaceImages(IReadOnlyDictionary<int, (uint Width, uint Height)> sizes)
    {
        var toRemove = _images.Keys.Where(k => !sizes.ContainsKey(k)).ToArray();
        foreach (var k in toRemove)
        {
            _images[k].Destroy();
            _images[k].Dispose();
            _images.Remove(k);
        }
        var orderedIds = sizes.Keys.Order().ToArray();
        var sizeList = new (uint Width, uint Height)[orderedIds.Length];
        for (var i = 0; i < orderedIds.Length; i++)
        {
            var id = orderedIds[i];
            var (w, h) = sizes[id];
            sizeList[i] = (w, h);
            if (!_images.TryGetValue(id, out var existing) || existing.Width != w || existing.Height != h)
            {
                existing?.Destroy();
                existing?.Dispose();
                _images[id] = Session.CreateTexture(new GpuTextureDescriptor
                {
                    Label = $"icicle.image.{id}",
                    Format = GpuTextureFormat.Rgba8UnormSrgb,
                    Size = new GpuExtent3D(w, h, 1),
                    Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst | GpuTextureUsage.TextureBinding,
                });
            }
        }
        if (orderedIds.Length > 0)
        {
            var entries = Pages.PlaceImages(sizeList);
            for (var i = 0; i < orderedIds.Length; i++)
                Textures.Place($"icicle.image:{orderedIds[i]}", entries[i]);
        }
        return new Dictionary<int, IGpuTexture>(_images);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ScreenOverlay?.Dispose();
        SplashScreen?.Dispose();
        foreach (var tex in _images.Values)
        {
            tex.Destroy();
            tex.Dispose();
        }
        _images.Clear();
        ThumbnailTextures.Dispose();
        Windows.DisposeOwnTextures();
        _graph?.Dispose();
        Session.Dispose();
    }
}
