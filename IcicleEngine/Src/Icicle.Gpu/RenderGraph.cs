using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Icicle.Gpu;

public enum GraphResourceType
{
    Texture,
    Buffer,
}

public enum GraphResourceKind
{
    Transient,
    Imported,
    History,
}

public enum PassKind
{
    Raster,
    Compute,
    Copy,
    External,
}

public enum GraphTextureUsage
{
    Sampled,
    Storage,
    CopySrc,
    CopyDst,
    Attachment,
}

public enum GraphBufferUsage
{
    Uniform,
    Storage,
    Vertex,
    Index,
    Indirect,
    CopySrc,
    CopyDst,
}

/// <summary>An opaque, unversioned handle to a resource inside one frame's Render Graph.</summary>
public readonly record struct GraphResource(GraphResourceType Type, int Index);

/// <summary>An opaque, unversioned handle to a texture in one frame's Render Graph.</summary>
public readonly record struct GraphTexture(int Index)
{
    public GraphResource AsResource() => new(GraphResourceType.Texture, Index);
    public static implicit operator GraphResource(GraphTexture handle) => handle.AsResource();
}

/// <summary>An opaque, unversioned handle to a buffer in one frame's Render Graph.</summary>
public readonly record struct GraphBuffer(int Index)
{
    public GraphResource AsResource() => new(GraphResourceType.Buffer, Index);
    public static implicit operator GraphResource(GraphBuffer handle) => handle.AsResource();
}

public readonly record struct GraphAccess(GraphResource Resource, string Usage, bool Writes = false)
{
    public static GraphAccess Read(GraphTexture texture, GraphTextureUsage usage) =>
        new(texture, ToUsageName(usage));
    public static GraphAccess Write(GraphTexture texture, GraphTextureUsage usage) =>
        new(texture, ToUsageName(usage), Writes: true);
    public static GraphAccess Read(GraphBuffer buffer, GraphBufferUsage usage) =>
        new(buffer, ToUsageName(usage));
    public static GraphAccess Write(GraphBuffer buffer, GraphBufferUsage usage) =>
        new(buffer, ToUsageName(usage), Writes: true);

    internal static string ToUsageName(GraphTextureUsage usage) => usage switch
    {
        GraphTextureUsage.Sampled => "sampled",
        GraphTextureUsage.Storage => "storage",
        GraphTextureUsage.CopySrc => "copy-src",
        GraphTextureUsage.CopyDst => "copy-dst",
        GraphTextureUsage.Attachment => "attachment",
        _ => "sampled",
    };

    internal static string ToUsageName(GraphBufferUsage usage) => usage switch
    {
        GraphBufferUsage.Uniform => "uniform",
        GraphBufferUsage.Storage => "storage",
        GraphBufferUsage.Vertex => "vertex",
        GraphBufferUsage.Index => "index",
        GraphBufferUsage.Indirect => "indirect",
        GraphBufferUsage.CopySrc => "copy-src",
        GraphBufferUsage.CopyDst => "copy-dst",
        _ => "storage",
    };
}

public sealed record GraphTextureDescriptor
{
    public required GpuTextureFormat Format { get; init; }
    /// <summary>Texture width, height, and optional array layer count. Defaults to the View's size.</summary>
    public uint[]? Size { get; init; }
    public uint? MipLevelCount { get; init; }
    public GpuColor? ClearColor { get; init; }
    public float? ClearDepth { get; init; }
}

public readonly record struct GraphBufferDescriptor(ulong Size);

public record PassDeclaration
{
    public IReadOnlyList<GraphAccess>? Reads { get; init; }
    public IReadOnlyList<GraphAccess>? Writes { get; init; }
}

public sealed record RasterPassDeclaration : PassDeclaration
{
    public IReadOnlyList<GraphTexture>? Color { get; init; }
    public GraphTexture? Depth { get; init; }
    public bool DepthReadOnly { get; init; }
    public uint? DepthArrayLayer { get; init; }
}

public interface IPassResources
{
    IGpuDevice Device { get; }
    IGpuTexture Texture(GraphTexture handle);
    IGpuBuffer Buffer(GraphBuffer handle);
    /// <summary>
    /// Counts subsequent draw calls in the Graph Snapshot under <paramref name="key"/>.
    /// Consecutive calls with no draw between share the next draws.
    /// </summary>
    void DrawBucket(string key);
    /// <summary>Tracks a transient GPU resource created during this pass and disposes it after frame submission.</summary>
    T TrackTransient<T>(T resource) where T : IDisposable;
}

public sealed record ViewContext(
    string Id,
    RenderView View,
    uint Width,
    uint Height,
    GraphTexture Target,
    IReadOnlyDictionary<string, object?> Options);

public readonly record struct History<TResource, TState>(
    TResource Previous,
    TResource Current,
    TState? State,
    bool HasState);

public interface IGraphBuilder
{
    bool Advances { get; }
    GraphTexture CreateTexture(string name, GraphTextureDescriptor descriptor);
    GraphBuffer CreateBuffer(string name, GraphBufferDescriptor descriptor);
    GraphBuffer UploadBuffer(string name, ReadOnlyMemory<byte> data);
    GraphBuffer UploadBuffer(string name, ReadOnlySpan<byte> data);
    GraphBuffer UploadBuffer<T>(string name, ReadOnlySpan<T> data) where T : unmanaged;
    GraphTexture ImportTexture(string name, IGpuTexture texture);
    GraphBuffer ImportBuffer(string name, IGpuBuffer buffer);
    History<GraphTexture, TState> History<TState>(string name, GraphTextureDescriptor descriptor, TState state);
    History<GraphTexture, bool> History(string name, GraphTextureDescriptor descriptor);
    History<GraphBuffer, TState> History<TState>(string name, GraphBufferDescriptor descriptor, TState state);
    History<GraphBuffer, bool> History(string name, GraphBufferDescriptor descriptor);
    T PerView<T>(string name, Func<T> create) where T : class, IDisposable;
    void Output(GraphResource resource);
    void Publish(string name, GraphResource resource);
    GraphResource Published(string name, string? view = null);
    T Published<T>(string name, string? view = null) where T : struct;
    GraphResource? TryPublished(string name, string? view = null);
    T? TryPublished<T>(string name, string? view = null) where T : struct;
    void RasterPass(string name, RasterPassDeclaration declaration, Action<IGpuRenderPassEncoder, IPassResources> execute);
    void ComputePass(string name, PassDeclaration declaration, Action<IGpuComputePassEncoder, IPassResources> execute);
    void CopyPass(string name, PassDeclaration declaration, Action<IGpuCommandEncoder, IPassResources> execute);
    void ExternalPass(string name, PassDeclaration declaration, Action<IPassResources> execute);
}

public interface IRenderFeature : IAnchoredFeature
{
    IReadOnlyList<string>? Publishes => null;
}

public interface IViewFeature : IRenderFeature
{
    void Setup(IGraphBuilder graph, ViewContext view);
}

public interface IFrameFeature : IRenderFeature
{
    void Setup(IGraphBuilder graph);
}

/// <summary>What a Render Path draws. Of several Views of a window, the one with the lowest shows the Scene.</summary>
public enum RenderPathKind
{
    /// <summary>The Scene in 3D. All that is made for 3D, such as particles, water, plants and upscaling, comes with it.</summary>
    Scene3D,
    /// <summary>The Scene in 2D.</summary>
    Scene2D,
    /// <summary>An interface over the Scene.</summary>
    Interface,
}

/// <summary>How a View is drawn.</summary>
/// <param name="Id">What <c>Camera.Path</c> names it by.</param>
/// <param name="Features">The ids of the Render Features that run; the order in which they do comes from their points and anchors.</param>
/// <param name="Options">What the Render Features read; null without any.</param>
/// <param name="Kind">What it draws.</param>
public sealed record RenderPath(
    string Id,
    IReadOnlyList<string> Features,
    IReadOnlyDictionary<string, object?>? Options = null,
    RenderPathKind Kind = RenderPathKind.Scene3D);

public sealed record RenderView(
    string Id,
    RenderPath Path,
    IGpuTexture Target,
    GpuColor? Clear = null,
    IReadOnlyList<string>? Ties = null);

public sealed record RenderGraphOptions
{
    public required IReadOnlyList<IRenderFeature> Features { get; init; }
    public IReadOnlyList<string>? Disable { get; init; }
    public bool Validate { get; init; } = true;
}

public sealed record RenderFrameOptions
{
    public FrameStatsCollector? Stats { get; init; }
    public int? Step { get; init; }
    public bool Advances { get; init; } = true;
}

public sealed record SnapshotAccess(
    string Resource,
    string Usage,
    string Access,
    GpuLoadOp? Load = null,
    GpuStoreOp? Store = null);

public sealed record SnapshotPass(
    string Id,
    PassKind Kind,
    string Feature,
    string View,
    string? Culled,
    IReadOnlyList<SnapshotAccess> Accesses,
    int Draws,
    int Dispatches,
    IReadOnlyDictionary<string, int>? DrawBuckets = null);

public readonly record struct SnapshotResourceLifetime(string First, string Last);

public sealed record SnapshotResource(
    string Name,
    GraphResourceKind Kind,
    GraphResourceType Type,
    GpuTextureFormat? Format,
    IReadOnlyList<ulong> Size,
    IReadOnlyList<string> Usage,
    bool Output,
    SnapshotResourceLifetime? Lifetime,
    int? PoolSlot);

public sealed record SnapshotView(
    string Id,
    string Path,
    IReadOnlyList<string> Features,
    IReadOnlyList<string>? Ties = null);

public sealed record SnapshotPipeline(
    PipelineStatus Status,
    IReadOnlyList<ShaderDiagnostic>? Diagnostics = null);

public sealed record GraphSnapshot(
    string Hash,
    string Tier,
    int Generation,
    IReadOnlyList<string> FrameFeatures,
    IReadOnlyList<SnapshotView> Views,
    IReadOnlyList<SnapshotPass> Passes,
    IReadOnlyList<SnapshotResource> Resources,
    IReadOnlyDictionary<string, SnapshotPipeline> Pipelines);

/// <summary>
/// Builds, compiles (with allocation-free steady-state structural caching), and executes per-frame
/// GPU passes across frame features and views, managing transient pools and double-buffered history.
/// </summary>
public sealed class RenderGraph : IDisposable
{
    private const string CulledReason = "no Graph Output depends on its writes";

    private static readonly IReadOnlyDictionary<string, object?> EmptyOptions =
        new Dictionary<string, object?>(StringComparer.Ordinal);

    private static readonly string[] TextureFlagNames =
    [
        "COPY_SRC",
        "COPY_DST",
        "TEXTURE_BINDING",
        "STORAGE_BINDING",
        "RENDER_ATTACHMENT",
        "TRANSIENT_ATTACHMENT",
    ];

    private static readonly string[] BufferFlagNames =
    [
        "MAP_READ",
        "MAP_WRITE",
        "COPY_SRC",
        "COPY_DST",
        "INDEX",
        "VERTEX",
        "UNIFORM",
        "STORAGE",
        "INDIRECT",
        "QUERY_RESOLVE",
    ];

    private readonly record struct HistoryRef(string Name, bool Previous);
    private readonly record struct AccessNode(int Resource, string Usage, bool Write);
    private readonly record struct AttachmentOp(GpuLoadOp Load, GpuStoreOp Store);

    private sealed class ResourceNode
    {
        public string Name = string.Empty;
        public GraphResourceType Type;
        public GraphResourceKind Kind;
        public HistoryRef? History;
        public GpuTextureFormat? Format;
        public ulong Size0;
        public ulong Size1;
        public ulong Size2;
        public int SizeLength;
        public ulong[]? ExtraSize;
        public uint? MipLevelCount;
        public GpuColor? ClearColor;
        public float? ClearDepth;
        public ulong Usage;
        public bool Output;
        public object? Object;

        public void SetSize(ulong s0)
        {
            Size0 = s0; Size1 = 0; Size2 = 0; SizeLength = 1; ExtraSize = null;
        }

        public void SetSize(ulong s0, ulong s1)
        {
            Size0 = s0; Size1 = s1; Size2 = 0; SizeLength = 2; ExtraSize = null;
        }

        public void SetSize(ulong s0, ulong s1, ulong s2)
        {
            Size0 = s0; Size1 = s1; Size2 = s2; SizeLength = 3; ExtraSize = null;
        }

        public void SetSize(uint[] src)
        {
            SizeLength = src.Length;
            if (src.Length <= 3)
            {
                ExtraSize = null;
                Size0 = src.Length > 0 ? src[0] : 0;
                Size1 = src.Length > 1 ? src[1] : 0;
                Size2 = src.Length > 2 ? src[2] : 0;
                return;
            }
            var arr = new ulong[src.Length];
            for (var i = 0; i < src.Length; i++) arr[i] = src[i];
            ExtraSize = arr;
        }

        public ulong SizeAt(int index) => ExtraSize is not null
            ? ExtraSize[index]
            : index switch { 0 => Size0, 1 => Size1, _ => Size2 };

        public ulong[] CopySize()
        {
            if (ExtraSize is not null) return [.. ExtraSize];
            return SizeLength switch
            {
                0 => [],
                1 => [Size0],
                2 => [Size0, Size1],
                _ => [Size0, Size1, Size2],
            };
        }

        public bool SizeEquals(ulong[] other)
        {
            if (other.Length != SizeLength) return false;
            if (ExtraSize is not null) return UlongArrayEqual(other, ExtraSize);
            return SizeLength switch
            {
                0 => true,
                1 => other[0] == Size0,
                2 => other[0] == Size0 && other[1] == Size1,
                _ => other[0] == Size0 && other[1] == Size1 && other[2] == Size2,
            };
        }
    }

    private sealed class PassNode
    {
        public string Id = string.Empty;
        public PassKind Kind;
        public string Feature = string.Empty;
        public string View = string.Empty;
        public readonly List<AccessNode> Accesses = [];
        public readonly List<int> Color = [];
        public int? Depth;
        public bool DepthReadOnly;
        public uint? DepthArrayLayer;
        public Delegate? Execute;
        public int UploadTarget = -1;
        public int UploadStart;
        public int UploadLength = -1;
    }

    private sealed class FrameData
    {
        public readonly List<string> FrameFeatures = [];
        public readonly List<SnapshotView> Views = [];
        public readonly List<ResourceNode> Resources = [];
        public readonly List<PassNode> Passes = [];
        public readonly Dictionary<string, object?> States = new(StringComparer.Ordinal);
        public readonly HashSet<string> Kept = new(StringComparer.Ordinal);

        public void Clear()
        {
            FrameFeatures.Clear();
            Views.Clear();
            Resources.Clear();
            Passes.Clear();
            States.Clear();
            Kept.Clear();
        }
    }

    private sealed class FrameShape
    {
        public required string[] FrameFeatures { get; init; }
        public required SnapshotView[] Views { get; init; }
        public required ResourceShape[] Resources { get; init; }
        public required PassShape[] Passes { get; init; }
    }

    private readonly record struct ResourceShape(
        string Name,
        GraphResourceType Type,
        GraphResourceKind Kind,
        HistoryRef? History,
        GpuTextureFormat? Format,
        ulong[] Size,
        uint? MipLevelCount,
        GpuColor? ClearColor,
        float? ClearDepth,
        ulong Usage,
        bool Output);

    private readonly record struct PassShape(
        string Id,
        PassKind Kind,
        string Feature,
        string View,
        AccessNode[] Accesses,
        int[] Color,
        int? Depth,
        bool DepthReadOnly,
        uint? DepthArrayLayer);

    private sealed class HistoryPair
    {
        public required string Key { get; init; }
        public ulong Usage { get; set; }
        public required object[] Objects { get; set; }
        public int Flip { get; set; }
        public object? State { get; set; }
        public bool HasState { get; set; }
        public bool HasNext { get; set; }
        public object? NextState { get; set; }
        public bool NextValid { get; set; }
    }

    private sealed class Compiled
    {
        public required bool[] Live { get; init; }
        public required ulong[] Usage { get; init; }
        public required AttachmentOp?[][] Ops { get; init; }
        public required string?[] PoolKey { get; init; }
        public required int[] PoolSlot { get; init; }
        public required GraphSnapshot SnapshotBase { get; init; }
    }

    private sealed class PassCount
    {
        public int Draws;
        public int Dispatches;
        public bool Recorded;
        public List<string>? Bucket;
        public bool Drew;
        public Dictionary<string, int>? Buckets;

        public void Reset()
        {
            Draws = 0;
            Dispatches = 0;
            Recorded = false;
            Drew = false;
            Bucket?.Clear();
            Buckets?.Clear();
        }

        public void RecordDraw()
        {
            Recorded = true;
            Draws++;
            Drew = true;
            if (Bucket is null || Buckets is null) return;
            for (var i = 0; i < Bucket.Count; i++)
            {
                var name = Bucket[i];
                Buckets.TryGetValue(name, out var prev);
                Buckets[name] = prev + 1;
            }
        }
    }

    private readonly GpuSession _session;
    private readonly IGpuDevice _device;
    private readonly bool _validate;
    private readonly List<IRenderFeature> _features;
    private readonly HashSet<string> _disabled;
    private readonly Dictionary<string, List<object>> _pool = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HistoryPair> _histories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IDisposable> _kept = new(StringComparer.Ordinal);
    private readonly ArrayBufferWriter<byte> _hashScratch = new(1024);

    // Reusable per-frame builder/executor state (cleared each frame without dropping capacity).
    private readonly FrameData _frame = new();
    private readonly List<ResourceNode> _resourcePool = [];
    private readonly List<PassNode> _passPool = [];
    private readonly Dictionary<string, Dictionary<string, GraphResource>> _publishedIn = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<IRenderFeature>> _enabledIn = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<IRenderFeature>> _pendingIn = new(StringComparer.Ordinal);
    private readonly List<Dictionary<string, GraphResource>> _publishedMapPool = [];
    private readonly List<List<IRenderFeature>> _enabledListPool = [];
    private readonly List<HashSet<IRenderFeature>> _pendingSetPool = [];
    private readonly List<List<string>> _viewFeatureIdPool = [];
    private readonly Dictionary<string, int> _usedPool = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _transients = [];
    private readonly List<PassCount> _passCounts = [];
    private readonly List<PassCount> _capturePassCounts = [];
    private readonly List<string> _staleKeys = [];
    private readonly GraphBuilderImpl _builder;
    private readonly PassResourcesImpl _passResources = new();
    private readonly CountingRenderPassEncoder _countingRender = new();
    private readonly CountingComputePassEncoder _countingCompute = new();
    private readonly CountingCommandEncoder _countingCopy = new();
    private object?[] _frameObjects = [];
    private byte[] _uploadArena = [];
    private int _uploadArenaUsed;

    private (FrameShape Shape, Compiled Plan)? _cache;
    private (FrameShape Shape, Compiled Plan)? _captureCache;
    private Compiled? _lastCompiled;
    private int _lastPassCount = -1;

    public RenderGraph(GpuSession session, RenderGraphOptions options)
    {
        _session = session;
        _device = session.Device;
        _validate = options.Validate;
        _builder = new GraphBuilderImpl(this);
        _features = FeatureOrder.Sort(options.Features);
        _disabled = options.Disable is { } d
            ? new HashSet<string>(d, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        foreach (var id in _disabled)
        {
            var exists = false;
            for (var i = 0; i < _features.Count; i++)
            {
                if (string.Equals(_features[i].Id, id, StringComparison.Ordinal))
                {
                    exists = true;
                    break;
                }
            }
            if (!exists)
                throw new InvalidOperationException($"No Render Feature \"{id}\" is registered");
        }
    }

    /// <summary>
    /// Renders a window frame: an Advancing Frame, or a Redraw of the last one when <see cref="RenderFrameOptions.Advances"/> is false.
    /// It replaces the Graph Snapshot and counts and frees pooled transients it did not use.
    /// </summary>
    public void Render(IReadOnlyList<RenderView> views, RenderFrameOptions? options = null)
    {
        var advances = options?.Advances ?? true;
        if (advances)
        {
            foreach (var pair in _histories.Values)
            {
                if (!pair.HasNext) continue;
                pair.Flip = 1 - pair.Flip;
                pair.State = pair.NextState;
                pair.HasState = pair.NextValid;
                pair.HasNext = false;
                pair.NextState = null;
                pair.NextValid = false;
            }
        }

        var frame = Build(views, advances);
        _lastCompiled = Plan(ref _cache, frame);
        Execute(frame, _lastCompiled, advances, window: true, options);
        _lastPassCount = frame.Passes.Count;
    }

    /// <summary>
    /// Renders <paramref name="views"/> outside the window frames, such as a screenshot, a pick or a probe face. Like a Redraw it
    /// reads the history of the last Advancing Frame and keeps none of its own writes; unlike one it leaves the window frames'
    /// compiled plan, Graph Snapshot, counts and pooled transients as they were.
    /// </summary>
    public void Capture(IReadOnlyList<RenderView> views)
    {
        var frame = Build(views, advances: false);
        Execute(frame, Plan(ref _captureCache, frame), advances: false, window: false, timing: null);
    }

    private Compiled Plan(ref (FrameShape Shape, Compiled Plan)? cache, FrameData frame)
    {
        if (cache is not { } hit || !FramesEqual(hit.Shape, frame))
        {
            hit = (CaptureShape(frame), Compile(frame, ComputeFrameHash(frame)));
            cache = hit;
        }
        return hit.Plan;
    }

    /// <summary>Total draw calls recorded by the last window frame; the sum of its Graph Snapshot pass draws.</summary>
    public int DrawCount
    {
        get
        {
            var total = 0;
            for (var i = 0; i < _lastPassCount; i++) total += _passCounts[i].Draws;
            return total;
        }
    }

    /// <summary>Total compute dispatches recorded by the last window frame.</summary>
    public int DispatchCount
    {
        get
        {
            var total = 0;
            for (var i = 0; i < _lastPassCount; i++) total += _passCounts[i].Dispatches;
            return total;
        }
    }

    /// <summary>Passes the last window frame recorded; culled passes are not counted.</summary>
    public int RecordedPassCount
    {
        get
        {
            var total = 0;
            for (var i = 0; i < _lastPassCount; i++)
                if (_passCounts[i].Recorded) total++;
            return total;
        }
    }

    public GraphSnapshot Snapshot()
    {
        if (_lastCompiled is null || _lastPassCount < 0)
            throw new InvalidOperationException("No frame has been rendered yet");

        var baseSnap = _lastCompiled.SnapshotBase;
        var passes = new SnapshotPass[baseSnap.Passes.Count];
        for (var i = 0; i < passes.Length; i++)
        {
            var p = baseSnap.Passes[i];
            var c = _passCounts[i];
            IReadOnlyDictionary<string, int>? buckets = c.Buckets is { Count: > 0 }
                ? new Dictionary<string, int>(c.Buckets, StringComparer.Ordinal)
                : null;
            passes[i] = p with { Draws = c.Draws, Dispatches = c.Dispatches, DrawBuckets = buckets };
        }

        var entries = _session.Pipelines.Entries();
        var pipelines = new Dictionary<string, SnapshotPipeline>(entries.Count, StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            var (key, info) = entries[i];
            pipelines[key] = info.Diagnostics.Count > 0
                ? new SnapshotPipeline(info.Status, info.Diagnostics)
                : new SnapshotPipeline(info.Status);
        }

        return baseSnap with { Passes = passes, Pipelines = pipelines };
    }

    public void Dispose()
    {
        foreach (var item in _kept.Values)
            item.Dispose();
        _kept.Clear();
        foreach (var pair in _histories.Values)
            DestroyObjects(pair.Objects);
        _histories.Clear();
        foreach (var resources in _pool.Values)
            DestroyObjects(resources);
        _pool.Clear();
    }

    private int StageUpload(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return 0;
        var start = (_uploadArenaUsed + 3) & ~3;
        var end = checked(start + data.Length);
        if (end > _uploadArena.Length)
        {
            var grown = new byte[Math.Max(end, Math.Max(4096, _uploadArena.Length * 2))];
            if (_uploadArenaUsed > 0)
                Buffer.BlockCopy(_uploadArena, 0, grown, 0, _uploadArenaUsed);
            _uploadArena = grown;
        }
        data.CopyTo(_uploadArena.AsSpan(start, data.Length));
        _uploadArenaUsed = end;
        return start;
    }

    private ResourceNode RentResource()
    {
        var idx = _frame.Resources.Count;
        ResourceNode node;
        if (idx < _resourcePool.Count)
        {
            node = _resourcePool[idx];
        }
        else
        {
            node = new ResourceNode();
            _resourcePool.Add(node);
        }
        node.History = null;
        node.Format = null;
        node.MipLevelCount = null;
        node.ClearColor = null;
        node.ClearDepth = null;
        node.Usage = 0;
        node.Output = false;
        node.Object = null;
        node.ExtraSize = null;
        _frame.Resources.Add(node);
        return node;
    }

    private PassNode RentPass()
    {
        var idx = _frame.Passes.Count;
        PassNode node;
        if (idx < _passPool.Count)
        {
            node = _passPool[idx];
            node.Accesses.Clear();
            node.Color.Clear();
        }
        else
        {
            node = new PassNode();
            _passPool.Add(node);
        }
        node.Depth = null;
        node.DepthReadOnly = false;
        node.DepthArrayLayer = null;
        node.Execute = null;
        node.UploadTarget = -1;
        node.UploadStart = 0;
        node.UploadLength = -1;
        _frame.Passes.Add(node);
        return node;
    }

    private FrameData Build(IReadOnlyList<RenderView> views, bool advances)
    {
        var frame = _frame;
        frame.Clear();
        _uploadArenaUsed = 0;
        _publishedIn.Clear();
        _enabledIn.Clear();
        _pendingIn.Clear();

        var scopeCount = views.Count + 1;
        while (_publishedMapPool.Count < scopeCount) _publishedMapPool.Add(new Dictionary<string, GraphResource>(StringComparer.Ordinal));
        while (_enabledListPool.Count < scopeCount) _enabledListPool.Add([]);
        while (_pendingSetPool.Count < scopeCount) _pendingSetPool.Add([]);
        while (_viewFeatureIdPool.Count < views.Count) _viewFeatureIdPool.Add([]);

        var frameEnabled = _enabledListPool[0];
        var framePending = _pendingSetPool[0];
        frameEnabled.Clear();
        framePending.Clear();
        for (var i = 0; i < _features.Count; i++)
        {
            var f = _features[i];
            if (!_disabled.Contains(f.Id) && f is IFrameFeature)
            {
                frameEnabled.Add(f);
                framePending.Add(f);
            }
        }
        _enabledIn["frame"] = frameEnabled;
        _pendingIn["frame"] = framePending;

        for (var v = 0; v < views.Count; v++)
        {
            var view = views[v];
            var list = _enabledListPool[v + 1];
            var set = _pendingSetPool[v + 1];
            list.Clear();
            set.Clear();
            for (var i = 0; i < _features.Count; i++)
            {
                var f = _features[i];
                if (_disabled.Contains(f.Id) || f is not IViewFeature) continue;
                if (ContainsOrdinal(view.Path.Features, f.Id))
                {
                    list.Add(f);
                    set.Add(f);
                }
            }
            _enabledIn[view.Id] = list;
            _pendingIn[view.Id] = set;
        }

        void RunScope(int poolSlot, string scopeId, ViewContext? context, List<string> ids)
        {
            var publishedHere = _publishedMapPool[poolSlot];
            publishedHere.Clear();
            _publishedIn[scopeId] = publishedHere;
            var enabled = _enabledIn[scopeId];
            var pending = _pendingIn[scopeId];
            ids.Clear();

            for (var i = 0; i < enabled.Count; i++)
            {
                var feature = enabled[i];
                ids.Add(feature.Id);
                pending.Remove(feature);
                _builder.Reset(frame, scopeId, context, feature, advances, publishedHere, _publishedIn, _enabledIn, _pendingIn);
                if (feature is IFrameFeature ff)
                    ff.Setup(_builder);
                else if (feature is IViewFeature vf)
                    vf.Setup(_builder, context!);
            }
        }

        RunScope(0, "frame", null, frame.FrameFeatures);

        for (var v = 0; v < views.Count; v++)
        {
            var view = views[v];
            if (string.Equals(view.Id, "frame", StringComparison.Ordinal))
                throw new InvalidOperationException("\"frame\" is reserved and cannot be a View id");

            for (var fi = 0; fi < view.Path.Features.Count; fi++)
            {
                var fid = view.Path.Features[fi];
                var found = false;
                for (var j = 0; j < _features.Count; j++)
                {
                    if (string.Equals(_features[j].Id, fid, StringComparison.Ordinal))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    throw new InvalidOperationException(
                        $"Render Path \"{view.Path.Id}\" names unregistered Render Feature \"{fid}\"");
                }
            }

            var targetIdx = frame.Resources.Count;
            var targetNode = RentResource();
            targetNode.Name = $"{view.Id}/target";
            targetNode.Type = GraphResourceType.Texture;
            targetNode.Kind = GraphResourceKind.Imported;
            targetNode.Format = view.Target.Format;
            targetNode.SetSize(view.Target.Width, view.Target.Height);
            targetNode.Usage = (ulong)view.Target.Usage;
            targetNode.Output = true;
            targetNode.ClearColor = view.Clear;
            targetNode.Object = view.Target;

            var context = new ViewContext(
                view.Id,
                view,
                view.Target.Width,
                view.Target.Height,
                new GraphTexture(targetIdx),
                view.Path.Options ?? EmptyOptions);

            var ranIds = _viewFeatureIdPool[v];
            RunScope(v + 1, view.Id, context, ranIds);
            frame.Views.Add(new SnapshotView(view.Id, view.Path.Id, ranIds, view.Ties));
        }

        return frame;
    }

    private Compiled Compile(FrameData frame, string hash)
    {
        var resources = frame.Resources;
        var passes = frame.Passes;
        var resCount = resources.Count;
        var passCount = passes.Count;

        var needed = new bool[resCount];
        for (var i = 0; i < resCount; i++)
            needed[i] = resources[i].Output;

        var live = new bool[passCount];
        for (var i = passCount - 1; i >= 0; i--)
        {
            var accesses = passes[i].Accesses;
            var writesNeeded = false;
            for (var a = 0; a < accesses.Count; a++)
            {
                if (accesses[a].Write && needed[accesses[a].Resource])
                {
                    writesNeeded = true;
                    break;
                }
            }
            if (!writesNeeded) continue;
            live[i] = true;
            for (var a = 0; a < accesses.Count; a++)
                needed[accesses[a].Resource] = true;
        }

        var first = new int[resCount];
        var lastUse = new int[resCount];
        Array.Fill(first, -1);
        Array.Fill(lastUse, -1);
        var usage = new ulong[resCount];
        for (var i = 0; i < resCount; i++)
            usage[i] = resources[i].Usage;

        for (var i = 0; i < passCount; i++)
        {
            if (!live[i]) continue;
            var p = passes[i];
            for (var a = 0; a < p.Accesses.Count; a++)
            {
                var acc = p.Accesses[a];
                var r = resources[acc.Resource];
                if (first[acc.Resource] < 0) first[acc.Resource] = i;
                lastUse[acc.Resource] = i;
                var flag = r.Type == GraphResourceType.Texture
                    ? TextureFlagOf(acc.Usage)
                    : BufferFlagOf(acc.Usage);
                if (r.Kind != GraphResourceKind.Imported)
                {
                    usage[acc.Resource] |= flag;
                }
                else if (_validate && (r.Usage & flag) == 0)
                {
                    var names = r.Type == GraphResourceType.Texture ? TextureFlagNames : BufferFlagNames;
                    var missing = FlagNames(flag, names);
                    throw new InvalidOperationException(
                        $"Pass \"{p.Id}\" uses \"{r.Name}\" as {acc.Usage}, but it was created without {(missing.Length > 0 ? missing[0] : flag.ToString(CultureInfo.InvariantCulture))}");
                }
            }

            if (_validate && p.Kind != PassKind.Compute && p.Kind != PassKind.External)
            {
                CheckUsageScope(p, resources);
            }
        }

        var historyUsage = new Dictionary<string, ulong>(StringComparer.Ordinal);
        for (var i = 0; i < resCount; i++)
        {
            if (resources[i].History is { } h)
            {
                historyUsage.TryGetValue(h.Name, out var prev);
                historyUsage[h.Name] = prev | usage[i];
            }
        }
        for (var i = 0; i < resCount; i++)
        {
            if (resources[i].History is { } h)
                usage[i] = historyUsage[h.Name];
        }

        var ops = new AttachmentOp?[passCount][];
        HashSet<(int Resource, uint Layer)>? seenDepthLayer = null;
        bool[]? nonDepthTouched = null;
        for (var i = 0; i < passCount; i++)
        {
            var p = passes[i];
            var attCount = p.Color.Count + (p.Depth.HasValue ? 1 : 0);
            var passOps = new AttachmentOp?[attCount];
            for (var c = 0; c < p.Color.Count; c++)
            {
                var ri = p.Color[c];
                var node = resources[ri];
                var clears = first[ri] == i && (node.Kind != GraphResourceKind.Imported || node.ClearColor.HasValue);
                var keeps = lastUse[ri] > i || node.Output || node.Kind != GraphResourceKind.Transient;
                passOps[c] = new AttachmentOp(clears ? GpuLoadOp.Clear : GpuLoadOp.Load, keeps ? GpuStoreOp.Store : GpuStoreOp.Discard);
            }
            if (p.Depth is { } di)
            {
                var node = resources[di];
                var multiLayer = p.DepthArrayLayer.HasValue || (node.SizeLength > 2 && node.Size2 > 1);
                if (p.DepthReadOnly)
                {
                    passOps[p.Color.Count] = null;
                }
                else
                {
                    var isFirstDepth = false;
                    if (live[i])
                    {
                        if (multiLayer)
                        {
                            seenDepthLayer ??= [];
                            var touchedWhole = nonDepthTouched is not null && nonDepthTouched[di];
                            isFirstDepth = seenDepthLayer.Add((di, p.DepthArrayLayer ?? 0u)) && !touchedWhole;
                        }
                        else
                        {
                            isFirstDepth = first[di] == i;
                        }
                    }
                    var clears = isFirstDepth && (node.Kind != GraphResourceKind.Imported || node.ClearDepth.HasValue || node.ClearColor.HasValue);
                    var keeps = lastUse[di] > i || node.Output || node.Kind != GraphResourceKind.Transient;
                    passOps[p.Color.Count] = new AttachmentOp(clears ? GpuLoadOp.Clear : GpuLoadOp.Load, keeps ? GpuStoreOp.Store : GpuStoreOp.Discard);
                }
            }
            if (live[i])
            {
                for (var a = 0; a < p.Accesses.Count; a++)
                {
                    var acc = p.Accesses[a];
                    if (!acc.Write) continue;
                    if (p.Depth == acc.Resource && acc.Usage == "attachment") continue;
                    var r = resources[acc.Resource];
                    if (r.Type == GraphResourceType.Texture && r.Format is { } rf && rf.HasDepth())
                    {
                        nonDepthTouched ??= new bool[resCount];
                        nonDepthTouched[acc.Resource] = true;
                    }
                }
            }
            ops[i] = passOps;
        }

        for (var i = 0; i < resCount; i++)
        {
            var r = resources[i];
            if (r.Kind == GraphResourceKind.Transient &&
                !r.Output &&
                r.Type == GraphResourceType.Texture &&
                usage[i] == (ulong)GpuTextureUsage.RenderAttachment &&
                first[i] >= 0 &&
                first[i] == lastUse[i])
            {
                usage[i] = (ulong)(GpuTextureUsage.RenderAttachment | GpuTextureUsage.TransientAttachment);
            }
        }

        var poolKey = new string?[resCount];
        var poolSlot = new int[resCount];
        var perKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < resCount; i++)
        {
            var r = resources[i];
            if (r.Kind == GraphResourceKind.Transient && first[i] >= 0)
            {
                var key = BuildPoolKey(r, usage[i]);
                poolKey[i] = key;
                perKey.TryGetValue(key, out var slot);
                poolSlot[i] = slot;
                perKey[key] = slot + 1;
            }
            else
            {
                poolSlot[i] = -1;
            }
        }

        var snapPasses = new SnapshotPass[passCount];
        for (var i = 0; i < passCount; i++)
        {
            var p = passes[i];
            var snapAccesses = new SnapshotAccess[p.Accesses.Count];
            for (var a = 0; a < p.Accesses.Count; a++)
            {
                var acc = p.Accesses[a];
                AttachmentOp? op = null;
                // Raster color/depth attachments come first in Accesses; other passes may also declare
                // attachment usage (to request the usage flag) without having load/store ops.
                if (acc.Usage == "attachment" && live[i] && a < ops[i].Length)
                    op = ops[i][a];
                snapAccesses[a] = new SnapshotAccess(
                    resources[acc.Resource].Name,
                    acc.Usage,
                    acc.Write ? "write" : "read",
                    op?.Load,
                    op?.Store);
            }
            snapPasses[i] = new SnapshotPass(
                p.Id,
                p.Kind,
                p.Feature,
                p.View,
                live[i] ? null : CulledReason,
                snapAccesses,
                0,
                0);
        }

        var snapResources = new SnapshotResource[resCount];
        var nextGlobalSlot = 0;
        for (var i = 0; i < resCount; i++)
        {
            var r = resources[i];
            SnapshotResourceLifetime? lifetime = first[i] < 0
                ? null
                : new SnapshotResourceLifetime(passes[first[i]].Id, passes[lastUse[i]].Id);
            snapResources[i] = new SnapshotResource(
                r.Name,
                r.Kind,
                r.Type,
                r.Format,
                r.CopySize(),
                FlagNames(usage[i], r.Type == GraphResourceType.Texture ? TextureFlagNames : BufferFlagNames),
                r.Output,
                lifetime,
                poolKey[i] is null ? null : nextGlobalSlot++);
        }

        var snapViews = new SnapshotView[frame.Views.Count];
        for (var i = 0; i < snapViews.Length; i++)
        {
            var v = frame.Views[i];
            snapViews[i] = v with { Features = [.. v.Features], Ties = v.Ties is not null ? [.. v.Ties] : null };
        }

        var snapBase = new GraphSnapshot(
            hash,
            _session.Tier.ToString(),
            _session.Generation,
            [.. frame.FrameFeatures],
            snapViews,
            snapPasses,
            snapResources,
            new Dictionary<string, SnapshotPipeline>(StringComparer.Ordinal));

        return new Compiled
        {
            Live = live,
            Usage = usage,
            Ops = ops,
            PoolKey = poolKey,
            PoolSlot = poolSlot,
            SnapshotBase = snapBase,
        };
    }

    private object CreateResource(ResourceNode r, string label, ulong resUsage) =>
        r.Type == GraphResourceType.Texture
            ? _session.CreateTexture(new GpuTextureDescriptor
            {
                Label = label,
                Format = r.Format!.Value,
                Size = new GpuExtent3D(
                    (uint)r.SizeAt(0),
                    r.SizeLength > 1 ? (uint)r.SizeAt(1) : 1u,
                    r.SizeLength > 2 ? (uint)r.SizeAt(2) : 1u),
                MipLevelCount = r.MipLevelCount ?? 1u,
                Usage = (GpuTextureUsage)resUsage,
            })
            : _session.CreateBuffer(new GpuBufferDescriptor
            {
                Label = label,
                Size = r.SizeAt(0),
                Usage = (GpuBufferUsage)resUsage,
            });

    private object CreateHistoryResource(ResourceNode r, string label, ulong resUsage)
    {
        var copyBits = r.Type == GraphResourceType.Texture
            ? (ulong)(GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst)
            : (ulong)(GpuBufferUsage.CopySrc | GpuBufferUsage.CopyDst);
        return CreateResource(r, label, resUsage | copyBits);
    }

    private object[] CreatePair(ResourceNode r, string name, ulong resUsage) =>
        [CreateHistoryResource(r, $"{name}#0", resUsage), CreateHistoryResource(r, $"{name}#1", resUsage)];

    private object Pooled(string key, int slot, ResourceNode r, ulong resUsage, bool isHistory)
    {
        if (!_pool.TryGetValue(key, out var list))
        {
            list = [];
            _pool[key] = list;
        }
        _usedPool.TryGetValue(key, out var prev);
        if (slot + 1 > prev) _usedPool[key] = slot + 1;
        while (list.Count <= slot) list.Add(null!);
        return list[slot] ??= isHistory
            ? CreateHistoryResource(r, r.Name, resUsage)
            : CreateResource(r, r.Name, resUsage);
    }

    private object HistoryObject(ResourceNode r, HistoryRef h, ulong resUsage, bool advances)
    {
        var key = BuildHistoryKey(r);
        _histories.TryGetValue(h.Name, out var pair);
        if ((pair is null || !string.Equals(pair.Key, key, StringComparison.Ordinal)) && advances)
        {
            if (pair is not null) DestroyObjects(pair.Objects);
            pair = new HistoryPair
            {
                Key = key,
                Usage = resUsage,
                Objects = CreatePair(r, h.Name, resUsage),
            };
            _histories[h.Name] = pair;
        }

        if (pair is null || !string.Equals(pair.Key, key, StringComparison.Ordinal) || !(h.Previous || advances))
        {
            var redrawKey = $"redraw {resUsage} {key}";
            _usedPool.TryGetValue(redrawKey, out var slot);
            return Pooled(redrawKey, slot, r, resUsage, isHistory: true);
        }

        if ((resUsage & ~pair.Usage) != 0)
        {
            pair.Usage |= resUsage;
            var grown = CreatePair(r, h.Name, pair.Usage);
            using var copies = _device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "render graph history" });
            for (var k = 0; k < grown.Length; k++)
                CopyWhole(copies, r, pair.Objects[k], grown[k]);
            using var copyCmd = copies.Finish();
            _device.Queue.Submit([copyCmd]);
            DestroyObjects(pair.Objects);
            pair.Objects = grown;
        }

        if (advances)
        {
            pair.HasNext = true;
            pair.NextState = null;
            pair.NextValid = false;
        }

        return pair.Objects[h.Previous ? pair.Flip : 1 - pair.Flip];
    }

    private void Execute(FrameData frame, Compiled compiled, bool advances, bool window, RenderFrameOptions? timing)
    {
        _usedPool.Clear();
        var counts = window ? _passCounts : _capturePassCounts;

        var resCount = frame.Resources.Count;
        if (_frameObjects.Length < resCount)
            _frameObjects = new object?[Math.Max(resCount, Math.Max(16, _frameObjects.Length * 2))];
        var objects = _frameObjects;

        for (var i = 0; i < resCount; i++)
        {
            var r = frame.Resources[i];
            var resUsage = compiled.Usage[i];
            if (r.History is { } h)
            {
                objects[i] = HistoryObject(r, h, resUsage, advances);
                continue;
            }
            var key = compiled.PoolKey[i];
            objects[i] = key is null
                ? r.Object
                : Pooled(key, compiled.PoolSlot[i], r, resUsage, isHistory: false);
        }

        var passCount = frame.Passes.Count;
        while (counts.Count < passCount) counts.Add(new PassCount());
        for (var i = 0; i < passCount; i++)
            counts[i].Reset();

        var encoder = _device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "render graph" });
        var transients = _transients;
        transients.Clear();

        IGpuCommandEncoder Encode(Func<TimedPassInfo, GpuPassTimestampWrites?>? passTiming)
        {
            for (var i = 0; i < passCount; i++)
            {
                if (!compiled.Live[i]) continue;
                var p = frame.Passes[i];
                if (p.Kind == PassKind.Copy && p.UploadLength >= 0)
                {
                    _device.Queue.WriteBuffer(
                        (IGpuBuffer)objects[p.UploadTarget]!,
                        0,
                        _uploadArena.AsSpan(p.UploadStart, p.UploadLength));
                    continue;
                }

                var count = counts[i];
                _passResources.Reset(_device, p, frame.Resources, objects, count, transients, _validate);

                if (p.Kind == PassKind.Copy)
                {
                    _countingCopy.Reset(encoder, count);
                    ((Action<IGpuCommandEncoder, IPassResources>)p.Execute!)(_countingCopy, _passResources);
                    continue;
                }

                if (p.Kind == PassKind.External)
                {
                    count.Recorded = true;
                    using (var flushed = encoder.Finish())
                    {
                        _device.Queue.Submit([flushed]);
                    }
                    encoder.Dispose();
                    ((Action<IPassResources>)p.Execute!)(_passResources);
                    encoder = _device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "render graph" });
                    continue;
                }

                var tw = passTiming?.Invoke(new TimedPassInfo(p.Id, p.Feature, p.View));
                if (p.Kind == PassKind.Raster)
                {
                    var rpDesc = BuildRenderPassDescriptor(p, frame.Resources, objects, compiled.Ops[i], tw, transients);
                    using var pass = encoder.BeginRenderPass(rpDesc);
                    _countingRender.Reset(pass, count);
                    ((Action<IGpuRenderPassEncoder, IPassResources>)p.Execute!)(_countingRender, _passResources);
                    pass.End();
                }
                else
                {
                    using var pass = encoder.BeginComputePass(new GpuComputePassDescriptor
                    {
                        Label = p.Id,
                        TimestampWrites = tw,
                    });
                    _countingCompute.Reset(pass, count);
                    ((Action<IGpuComputePassEncoder, IPassResources>)p.Execute!)(_countingCompute, _passResources);
                    pass.End();
                }
            }
            return encoder;
        }

        void Submit()
        {
            using var cmd = encoder.Finish();
            _device.Queue.Submit([cmd]);
        }

        try
        {
            if (timing?.Stats is { } stats)
            {
                var timedCount = 0;
                for (var i = 0; i < passCount; i++)
                {
                    if (compiled.Live[i] && frame.Passes[i].Kind is not (PassKind.Copy or PassKind.External))
                        timedCount++;
                }
                stats.RecordFrame(encoder, timedCount, timing.Step, Encode, Submit);
            }
            else
            {
                Encode(null);
                Submit();
            }
        }
        finally
        {
            encoder.Dispose();
            for (var i = 0; i < transients.Count; i++)
                transients[i].Dispose();
            transients.Clear();
            Array.Clear(objects, 0, resCount);
            for (var i = 0; i < resCount; i++)
                frame.Resources[i].Object = null;
            for (var i = 0; i < passCount; i++)
                frame.Passes[i].Execute = null;
            _passResources.Clear();
            _countingRender.Clear();
            _countingCompute.Clear();
            _countingCopy.Clear();
        }

        // A capture keeps the pooled transients the window frames use between captures.
        if (window)
        {
            _staleKeys.Clear();
            foreach (var (key, list) in _pool)
            {
                _usedPool.TryGetValue(key, out var activeCount);
                if (activeCount < list.Count)
                {
                    for (var i = activeCount; i < list.Count; i++)
                        DestroyObject(list[i]);
                    list.RemoveRange(activeCount, list.Count - activeCount);
                }
                if (list.Count == 0) _staleKeys.Add(key);
            }
            for (var i = 0; i < _staleKeys.Count; i++)
                _pool.Remove(_staleKeys[i]);
        }

        if (!advances)
        {
            frame.States.Clear();
            return;
        }

        for (var i = 0; i < passCount; i++)
        {
            if (!counts[i].Recorded) continue;
            var accesses = frame.Passes[i].Accesses;
            for (var a = 0; a < accesses.Count; a++)
            {
                var acc = accesses[a];
                if (!acc.Write) continue;
                var h = frame.Resources[acc.Resource].History;
                if (h is { Previous: false } && _histories.TryGetValue(h.Value.Name, out var pair))
                {
                    pair.HasNext = true;
                    pair.NextValid = true;
                    pair.NextState = frame.States.GetValueOrDefault(h.Value.Name);
                }
            }
        }

        _staleKeys.Clear();
        foreach (var (name, pair) in _histories)
        {
            if (pair.HasNext) continue;
            DestroyObjects(pair.Objects);
            _staleKeys.Add(name);
        }
        for (var i = 0; i < _staleKeys.Count; i++)
            _histories.Remove(_staleKeys[i]);

        _staleKeys.Clear();
        foreach (var (name, obj) in _kept)
        {
            if (frame.Kept.Contains(name)) continue;
            obj.Dispose();
            _staleKeys.Add(name);
        }
        for (var i = 0; i < _staleKeys.Count; i++)
            _kept.Remove(_staleKeys[i]);
        _staleKeys.Clear();
        frame.States.Clear();
    }

    private static GpuRenderPassDescriptor BuildRenderPassDescriptor(
        PassNode p,
        List<ResourceNode> resources,
        object?[] objects,
        AttachmentOp?[] ops,
        GpuPassTimestampWrites? timestampWrites,
        List<IDisposable> transients)
    {
        var colors = new GpuRenderPassColorAttachment[p.Color.Count];
        for (var k = 0; k < p.Color.Count; k++)
        {
            var ri = p.Color[k];
            var op = ops[k]!.Value;
            var node = resources[ri];
            var tex = (IGpuTexture)objects[ri]!;
            var view = (node.MipLevelCount ?? 1u) > 1u
                ? tex.CreateView(new GpuTextureViewDescriptor { BaseMipLevel = 0, MipLevelCount = 1 })
                : tex.CreateView();
            transients.Add(view);
            colors[k] = new GpuRenderPassColorAttachment
            {
                View = view,
                LoadOp = op.Load,
                StoreOp = op.Store,
                ClearValue = op.Load == GpuLoadOp.Clear ? node.ClearColor : null,
            };
        }

        GpuRenderPassDepthStencilAttachment? depthAtt = null;
        if (p.Depth is { } di)
        {
            var node = resources[di];
            var tex = (IGpuTexture)objects[di]!;
            var fmt = node.Format!.Value;
            var isMultiLayer = p.DepthArrayLayer.HasValue || (node.SizeLength > 2 && node.Size2 > 1);
            var view = isMultiLayer
                ? tex.CreateView(new GpuTextureViewDescriptor
                {
                    Dimension = GpuTextureViewDimension.D2,
                    BaseMipLevel = 0,
                    MipLevelCount = 1,
                    BaseArrayLayer = p.DepthArrayLayer ?? 0u,
                    ArrayLayerCount = 1,
                })
                : (node.MipLevelCount ?? 1u) > 1u
                    ? tex.CreateView(new GpuTextureViewDescriptor { BaseMipLevel = 0, MipLevelCount = 1 })
                    : tex.CreateView();
            transients.Add(view);
            if (p.DepthReadOnly)
            {
                depthAtt = new GpuRenderPassDepthStencilAttachment
                {
                    View = view,
                    DepthReadOnly = fmt.HasDepth(),
                    StencilReadOnly = fmt.HasStencil(),
                };
            }
            else
            {
                var op = ops[p.Color.Count]!.Value;
                var depthClear = node.ClearDepth ?? 1f;
                depthAtt = new GpuRenderPassDepthStencilAttachment
                {
                    View = view,
                    DepthLoadOp = fmt.HasDepth() ? op.Load : null,
                    DepthStoreOp = fmt.HasDepth() ? op.Store : null,
                    DepthClearValue = fmt.HasDepth() && op.Load == GpuLoadOp.Clear ? depthClear : null,
                    StencilLoadOp = fmt.HasStencil() ? op.Load : null,
                    StencilStoreOp = fmt.HasStencil() ? op.Store : null,
                };
            }
        }

        return new GpuRenderPassDescriptor
        {
            Label = p.Id,
            ColorAttachments = colors,
            DepthStencilAttachment = depthAtt,
            TimestampWrites = timestampWrites,
        };
    }

    private static void CopyWhole(IGpuCommandEncoder encoder, ResourceNode r, object from, object to)
    {
        if (r.Type == GraphResourceType.Buffer)
        {
            var src = (IGpuBuffer)from;
            encoder.CopyBufferToBuffer(src, 0, (IGpuBuffer)to, 0, src.Size);
            return;
        }
        var width = r.SizeLength > 0 ? (uint)r.SizeAt(0) : 1u;
        var height = r.SizeLength > 1 ? (uint)r.SizeAt(1) : 1u;
        var layers = r.SizeLength > 2 ? (uint)r.SizeAt(2) : 1u;
        var mips = r.MipLevelCount ?? 1u;
        var srcTex = (IGpuTexture)from;
        var dstTex = (IGpuTexture)to;
        for (uint mip = 0; mip < mips; mip++)
        {
            encoder.CopyTextureToTexture(
                new GpuTexelCopyTextureInfo { Texture = srcTex, MipLevel = mip },
                new GpuTexelCopyTextureInfo { Texture = dstTex, MipLevel = mip },
                new GpuExtent3D(Math.Max(1u, width >> (int)mip), Math.Max(1u, height >> (int)mip), layers));
        }
    }

    private static void CheckUsageScope(PassNode p, List<ResourceNode> resources)
    {
        var accesses = p.Accesses;
        for (var i = 0; i < accesses.Count; i++)
        {
            var res = accesses[i].Resource;
            var count = 0;
            var hasWrite = false;
            for (var j = 0; j < accesses.Count; j++)
            {
                if (accesses[j].Resource != res) continue;
                count++;
                if (accesses[j].Write) hasWrite = true;
            }
            if (count > 1 && hasWrite)
            {
                var uses = new List<string>(count);
                for (var j = 0; j < accesses.Count; j++)
                {
                    if (accesses[j].Resource == res) uses.Add(accesses[j].Usage);
                }
                throw new InvalidOperationException(
                    $"Pass \"{p.Id}\" uses \"{resources[res].Name}\" as {string.Join(" and ", uses)} in one usage scope");
            }
        }
    }

    private static bool FramesEqual(FrameShape a, FrameData b)
    {
        if (!StringListEqual(a.FrameFeatures, b.FrameFeatures)) return false;
        if (a.Views.Length != b.Views.Count) return false;
        for (var i = 0; i < a.Views.Length; i++)
        {
            var va = a.Views[i];
            var vb = b.Views[i];
            if (!string.Equals(va.Id, vb.Id, StringComparison.Ordinal) ||
                !string.Equals(va.Path, vb.Path, StringComparison.Ordinal) ||
                !StringListEqual(va.Features, vb.Features) ||
                !StringListEqual(va.Ties, vb.Ties))
            {
                return false;
            }
        }

        if (a.Resources.Length != b.Resources.Count) return false;
        for (var i = 0; i < a.Resources.Length; i++)
        {
            var ra = a.Resources[i];
            var rb = b.Resources[i];
            if (!string.Equals(ra.Name, rb.Name, StringComparison.Ordinal) ||
                ra.Type != rb.Type ||
                ra.Kind != rb.Kind ||
                ra.Format != rb.Format ||
                ra.MipLevelCount != rb.MipLevelCount ||
                ra.Usage != rb.Usage ||
                ra.Output != rb.Output ||
                ra.History != rb.History ||
                ra.ClearColor != rb.ClearColor ||
                !NullableFloatEqual(ra.ClearDepth, rb.ClearDepth) ||
                !rb.SizeEquals(ra.Size))
            {
                return false;
            }
        }

        if (a.Passes.Length != b.Passes.Count) return false;
        for (var i = 0; i < a.Passes.Length; i++)
        {
            var pa = a.Passes[i];
            var pb = b.Passes[i];
            if (!string.Equals(pa.Id, pb.Id, StringComparison.Ordinal) ||
                pa.Kind != pb.Kind ||
                !string.Equals(pa.Feature, pb.Feature, StringComparison.Ordinal) ||
                !string.Equals(pa.View, pb.View, StringComparison.Ordinal) ||
                pa.Depth != pb.Depth ||
                pa.DepthReadOnly != pb.DepthReadOnly ||
                pa.DepthArrayLayer != pb.DepthArrayLayer ||
                pa.Accesses.Length != pb.Accesses.Count ||
                !IntListEqual(pa.Color, pb.Color))
            {
                return false;
            }
            for (var j = 0; j < pa.Accesses.Length; j++)
            {
                var aa = pa.Accesses[j];
                var ab = pb.Accesses[j];
                if (aa.Resource != ab.Resource ||
                    aa.Write != ab.Write ||
                    !string.Equals(aa.Usage, ab.Usage, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static FrameShape CaptureShape(FrameData frame)
    {
        var views = new SnapshotView[frame.Views.Count];
        for (var i = 0; i < views.Length; i++)
        {
            var v = frame.Views[i];
            views[i] = v with { Features = [.. v.Features], Ties = v.Ties is not null ? [.. v.Ties] : null };
        }
        var resources = new ResourceShape[frame.Resources.Count];
        for (var i = 0; i < resources.Length; i++)
        {
            var r = frame.Resources[i];
            resources[i] = new ResourceShape(
                r.Name, r.Type, r.Kind, r.History, r.Format, r.CopySize(),
                r.MipLevelCount, r.ClearColor, r.ClearDepth, r.Usage, r.Output);
        }
        var passes = new PassShape[frame.Passes.Count];
        for (var i = 0; i < passes.Length; i++)
        {
            var p = frame.Passes[i];
            passes[i] = new PassShape(
                p.Id, p.Kind, p.Feature, p.View, [.. p.Accesses], [.. p.Color], p.Depth, p.DepthReadOnly, p.DepthArrayLayer);
        }
        return new FrameShape
        {
            FrameFeatures = [.. frame.FrameFeatures],
            Views = views,
            Resources = resources,
            Passes = passes,
        };
    }

    private string ComputeFrameHash(FrameData frame)
    {
        _hashScratch.ResetWrittenCount();
        using var w = new Utf8JsonWriter(_hashScratch);
        w.WriteStartObject();
        w.WritePropertyName("frameFeatures");
        w.WriteStartArray();
        foreach (var ff in frame.FrameFeatures) w.WriteStringValue(ff);
        w.WriteEndArray();

        w.WritePropertyName("views");
        w.WriteStartArray();
        foreach (var v in frame.Views)
        {
            w.WriteStartObject();
            w.WriteString("id", v.Id);
            w.WriteString("path", v.Path);
            w.WritePropertyName("features");
            w.WriteStartArray();
            foreach (var f in v.Features) w.WriteStringValue(f);
            w.WriteEndArray();
            if (v.Ties is { } ties)
            {
                w.WritePropertyName("ties");
                w.WriteStartArray();
                foreach (var t in ties) w.WriteStringValue(t);
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WritePropertyName("resources");
        w.WriteStartArray();
        foreach (var r in frame.Resources)
        {
            w.WriteStartObject();
            w.WriteString("name", r.Name);
            w.WriteNumber("type", (int)r.Type);
            w.WriteNumber("kind", (int)r.Kind);
            if (r.History is { } h)
            {
                w.WriteString("historyName", h.Name);
                w.WriteBoolean("historyPrev", h.Previous);
            }
            if (r.Format is { } fmt) w.WriteString("format", fmt.ToWebGpuString());
            w.WritePropertyName("size");
            w.WriteStartArray();
            for (var si = 0; si < r.SizeLength; si++) w.WriteNumberValue(r.SizeAt(si));
            w.WriteEndArray();
            if (r.MipLevelCount is { } mips) w.WriteNumber("mipLevelCount", mips);
            if (r.ClearColor is { } cc)
            {
                w.WritePropertyName("clearColor");
                w.WriteStartArray();
                w.WriteNumberValue(cc.R);
                w.WriteNumberValue(cc.G);
                w.WriteNumberValue(cc.B);
                w.WriteNumberValue(cc.A);
                w.WriteEndArray();
            }
            if (r.ClearDepth is { } cd) w.WriteNumber("clearDepth", cd);
            w.WriteNumber("usage", r.Usage);
            w.WriteBoolean("output", r.Output);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WritePropertyName("passes");
        w.WriteStartArray();
        foreach (var p in frame.Passes)
        {
            w.WriteStartObject();
            w.WriteString("id", p.Id);
            w.WriteNumber("kind", (int)p.Kind);
            w.WriteString("feature", p.Feature);
            w.WriteString("view", p.View);
            w.WritePropertyName("accesses");
            w.WriteStartArray();
            foreach (var a in p.Accesses)
            {
                w.WriteStartObject();
                w.WriteNumber("resource", a.Resource);
                w.WriteString("usage", a.Usage);
                w.WriteBoolean("write", a.Write);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WritePropertyName("color");
            w.WriteStartArray();
            foreach (var c in p.Color) w.WriteNumberValue(c);
            w.WriteEndArray();
            if (p.Depth is { } d) w.WriteNumber("depth", d);
            if (p.DepthReadOnly) w.WriteBoolean("depthReadOnly", true);
            if (p.DepthArrayLayer is { } dal) w.WriteNumber("depthArrayLayer", dal);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
        w.Flush();

        return Fnv1aHex(_hashScratch.WrittenSpan);
    }

    internal static string Fnv1aHex(ReadOnlySpan<byte> data)
    {
        var hash = 0x811C9DC5u;
        for (var i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= 0x01000193u;
        }
        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }

    private static string FormatSize(ResourceNode r) => r.SizeLength switch
    {
        0 => string.Empty,
        1 => r.SizeAt(0).ToString(CultureInfo.InvariantCulture),
        2 => $"{r.SizeAt(0)},{r.SizeAt(1)}",
        3 => $"{r.SizeAt(0)},{r.SizeAt(1)},{r.SizeAt(2)}",
        _ => string.Join(',', r.ExtraSize!),
    };

    private static string BuildHistoryKey(ResourceNode r) =>
        $"{(int)r.Type}|{(r.Format.HasValue ? r.Format.Value.ToWebGpuString() : "")}|{FormatSize(r)}|{r.MipLevelCount ?? 1u}";

    private static string BuildPoolKey(ResourceNode r, ulong usage) =>
        $"{(int)r.Type}|{(r.Format.HasValue ? r.Format.Value.ToWebGpuString() : "")}|{FormatSize(r)}|{usage}|{r.MipLevelCount ?? 1u}";

    private static ulong TextureFlagOf(string usage) => usage switch
    {
        "copy-src" => (ulong)GpuTextureUsage.CopySrc,
        "copy-dst" => (ulong)GpuTextureUsage.CopyDst,
        "sampled" => (ulong)GpuTextureUsage.TextureBinding,
        "storage" => (ulong)GpuTextureUsage.StorageBinding,
        "attachment" => (ulong)GpuTextureUsage.RenderAttachment,
        _ => 0,
    };

    private static ulong BufferFlagOf(string usage) => usage switch
    {
        "copy-src" => (ulong)GpuBufferUsage.CopySrc,
        "copy-dst" => (ulong)GpuBufferUsage.CopyDst,
        "index" => (ulong)GpuBufferUsage.Index,
        "vertex" => (ulong)GpuBufferUsage.Vertex,
        "uniform" => (ulong)GpuBufferUsage.Uniform,
        "storage" => (ulong)GpuBufferUsage.Storage,
        "indirect" => (ulong)GpuBufferUsage.Indirect,
        _ => 0,
    };

    private static string[] FlagNames(ulong flags, string[] names)
    {
        var list = new List<string>(names.Length);
        for (var bit = 0; bit < names.Length; bit++)
        {
            if ((flags & (1UL << bit)) != 0)
                list.Add(names[bit]);
        }
        return [.. list];
    }

    private static void DestroyObjects(IReadOnlyList<object> objects)
    {
        for (var i = 0; i < objects.Count; i++)
            DestroyObject(objects[i]);
    }

    private static void DestroyObject(object obj)
    {
        if (obj is IGpuTexture tex)
        {
            tex.Destroy();
            tex.Dispose();
        }
        else if (obj is IGpuBuffer buf)
        {
            buf.Destroy();
            buf.Dispose();
        }
    }

    private static bool ContainsOrdinal(IReadOnlyList<string>? list, string value)
    {
        if (list is null) return false;
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], value, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool StringListEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool UlongArrayEqual(ulong[] a, ulong[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static bool IntListEqual(int[] a, List<int> b)
    {
        if (a.Length != b.Count) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static bool NullableFloatEqual(float? a, float? b) =>
        a.HasValue == b.HasValue && (!a.HasValue || BitConverter.SingleToInt32Bits(a.Value) == BitConverter.SingleToInt32Bits(b!.Value));

    private sealed class GraphBuilderImpl(RenderGraph owner) : IGraphBuilder
    {
        private FrameData _frame = null!;
        private string _scopeId = string.Empty;
        private ViewContext? _context;
        private IRenderFeature _feature = null!;
        private bool _advances;
        private Dictionary<string, GraphResource> _publishedHere = null!;
        private Dictionary<string, Dictionary<string, GraphResource>> _publishedIn = null!;
        private Dictionary<string, List<IRenderFeature>> _enabledIn = null!;
        private Dictionary<string, HashSet<IRenderFeature>> _pendingIn = null!;

        public void Reset(
            FrameData frame,
            string scopeId,
            ViewContext? context,
            IRenderFeature feature,
            bool advances,
            Dictionary<string, GraphResource> publishedHere,
            Dictionary<string, Dictionary<string, GraphResource>> publishedIn,
            Dictionary<string, List<IRenderFeature>> enabledIn,
            Dictionary<string, HashSet<IRenderFeature>> pendingIn)
        {
            _frame = frame;
            _scopeId = scopeId;
            _context = context;
            _feature = feature;
            _advances = advances;
            _publishedHere = publishedHere;
            _publishedIn = publishedIn;
            _enabledIn = enabledIn;
            _pendingIn = pendingIn;
        }

        public bool Advances => _advances;

        public GraphTexture CreateTexture(string name, GraphTextureDescriptor descriptor)
        {
            var idx = _frame.Resources.Count;
            RentOwnedTexture(name, descriptor, GraphResourceKind.Transient, null, output: false);
            return new GraphTexture(idx);
        }

        public GraphBuffer CreateBuffer(string name, GraphBufferDescriptor descriptor)
        {
            var idx = _frame.Resources.Count;
            RentOwnedBuffer(name, descriptor, GraphResourceKind.Transient, null, output: false);
            return new GraphBuffer(idx);
        }

        public GraphBuffer UploadBuffer(string name, ReadOnlyMemory<byte> data) =>
            UploadBuffer(name, data.Span);

        public GraphBuffer UploadBuffer(string name, ReadOnlySpan<byte> data)
        {
            var uploaded = CreateBuffer(name, new GraphBufferDescriptor((ulong)data.Length));
            var start = owner.StageUpload(data);
            var pass = owner.RentPass();
            pass.Id = $"{_scopeId}/{name}";
            pass.Kind = PassKind.Copy;
            pass.Feature = _feature.Id;
            pass.View = _scopeId;
            pass.Accesses.Add(new AccessNode(uploaded.Index, "copy-dst", Write: true));
            pass.UploadTarget = uploaded.Index;
            pass.UploadStart = start;
            pass.UploadLength = data.Length;
            return uploaded;
        }

        public GraphBuffer UploadBuffer<T>(string name, ReadOnlySpan<T> data) where T : unmanaged =>
            UploadBuffer(name, MemoryMarshal.AsBytes(data));

        public GraphTexture ImportTexture(string name, IGpuTexture texture)
        {
            var idx = _frame.Resources.Count;
            var node = owner.RentResource();
            node.Name = $"{_scopeId}/{name}";
            node.Type = GraphResourceType.Texture;
            node.Kind = GraphResourceKind.Imported;
            node.Format = texture.Format;
            if (texture.DepthOrArrayLayers > 1)
                node.SetSize(texture.Width, texture.Height, texture.DepthOrArrayLayers);
            else
                node.SetSize(texture.Width, texture.Height);
            node.Usage = (ulong)texture.Usage;
            node.Object = texture;
            return new GraphTexture(idx);
        }

        public GraphBuffer ImportBuffer(string name, IGpuBuffer buffer)
        {
            var idx = _frame.Resources.Count;
            var node = owner.RentResource();
            node.Name = $"{_scopeId}/{name}";
            node.Type = GraphResourceType.Buffer;
            node.Kind = GraphResourceKind.Imported;
            node.SetSize(buffer.Size);
            node.Usage = (ulong)buffer.Usage;
            node.Object = buffer;
            return new GraphBuffer(idx);
        }

        public History<GraphTexture, TState> History<TState>(string name, GraphTextureDescriptor descriptor, TState state)
        {
            var fullName = $"{_scopeId}/{name}";
            var prevIdx = _frame.Resources.Count;
            RentOwnedTexture($"{name} (previous)", descriptor, GraphResourceKind.History, new HistoryRef(fullName, true), output: false);
            var currIdx = _frame.Resources.Count;
            var currNode = RentOwnedTexture(name, descriptor, GraphResourceKind.History, new HistoryRef(fullName, false), output: true);
            var key = BuildHistoryKey(currNode);
            _frame.States[fullName] = state;

            var hasState = owner._histories.TryGetValue(fullName, out var pair) &&
                           string.Equals(pair.Key, key, StringComparison.Ordinal) &&
                           pair.HasState;
            return new History<GraphTexture, TState>(
                new GraphTexture(prevIdx),
                new GraphTexture(currIdx),
                hasState ? (TState?)pair!.State : default,
                hasState);
        }

        public History<GraphTexture, bool> History(string name, GraphTextureDescriptor descriptor) =>
            History(name, descriptor, true);

        public History<GraphBuffer, TState> History<TState>(string name, GraphBufferDescriptor descriptor, TState state)
        {
            var fullName = $"{_scopeId}/{name}";
            var prevIdx = _frame.Resources.Count;
            RentOwnedBuffer($"{name} (previous)", descriptor, GraphResourceKind.History, new HistoryRef(fullName, true), output: false);
            var currIdx = _frame.Resources.Count;
            var currNode = RentOwnedBuffer(name, descriptor, GraphResourceKind.History, new HistoryRef(fullName, false), output: true);
            var key = BuildHistoryKey(currNode);
            _frame.States[fullName] = state;

            var hasState = owner._histories.TryGetValue(fullName, out var pair) &&
                           string.Equals(pair.Key, key, StringComparison.Ordinal) &&
                           pair.HasState;
            return new History<GraphBuffer, TState>(
                new GraphBuffer(prevIdx),
                new GraphBuffer(currIdx),
                hasState ? (TState?)pair!.State : default,
                hasState);
        }

        public History<GraphBuffer, bool> History(string name, GraphBufferDescriptor descriptor) =>
            History(name, descriptor, true);

        public T PerView<T>(string name, Func<T> create) where T : class, IDisposable
        {
            var key = $"{_scopeId}/{_feature.Id}/{name}";
            if (!owner._kept.TryGetValue(key, out var existing))
            {
                existing = create();
                owner._kept[key] = existing;
            }
            _frame.Kept.Add(key);
            return (T)existing;
        }

        public void Output(GraphResource resource) => _frame.Resources[resource.Index].Output = true;

        public void Publish(string name, GraphResource resource)
        {
            if (!ContainsOrdinal(_feature.Publishes, name))
            {
                throw new InvalidOperationException(
                    $"Render Feature \"{_feature.Id}\" publishes \"{name}\" without declaring it in `Publishes`");
            }
            _publishedHere[name] = resource;
        }

        public GraphResource? TryPublished(string name, string? view = null)
        {
            var fromScope = view ?? _scopeId;
            if (_publishedIn.TryGetValue(fromScope, out var scopeMap) && scopeMap.TryGetValue(name, out var res))
                return res;
            if (string.Equals(fromScope, _scopeId, StringComparison.Ordinal) &&
                _publishedIn.TryGetValue("frame", out var frameMap) &&
                frameMap.TryGetValue(name, out var frameRes))
            {
                return frameRes;
            }

            if (_pendingIn.TryGetValue(fromScope, out var pending))
            {
                foreach (var later in pending)
                {
                    if (!ContainsOrdinal(later.Publishes, name)) continue;
                    var reads = $"Render Feature \"{_feature.Id}\" reads \"{name}\"";
                    throw new InvalidOperationException(
                        string.Equals(fromScope, _scopeId, StringComparison.Ordinal)
                            ? $"{reads} before \"{later.Id}\" publishes it; anchor it after \"{later.Id}\""
                            : $"{reads} of View \"{fromScope}\" before \"{later.Id}\" publishes it there; render View \"{fromScope}\" earlier");
                }
            }
            return null;
        }

        public T? TryPublished<T>(string name, string? view = null) where T : struct
        {
            var res = TryPublished(name, view);
            if (!res.HasValue) return null;
            return CastHandle<T>(name, res.Value);
        }

        public GraphResource Published(string name, string? view = null)
        {
            var fromScope = view ?? _scopeId;
            var res = TryPublished(name, fromScope);
            if (res.HasValue) return res.Value;

            var reads = $"Render Feature \"{_feature.Id}\" reads \"{name}\"";
            IRenderFeature? firstPublisher = null;
            for (var i = 0; i < owner._features.Count; i++)
            {
                var f = owner._features[i];
                if (!ContainsOrdinal(f.Publishes, name)) continue;
                firstPublisher ??= f;
                var fScope = f is IFrameFeature ? "frame" : fromScope;
                if (!ReferenceEquals(f, _feature) &&
                    _enabledIn.TryGetValue(fScope, out var enabled) &&
                    enabled.Contains(f))
                {
                    throw new InvalidOperationException(
                        $"{reads}, which \"{f.Id}\" did not publish in View \"{fScope}\" this frame");
                }
            }

            if (firstPublisher is null)
                throw new InvalidOperationException($"{reads}, which no Render Feature publishes");

            var pubScope = firstPublisher is IFrameFeature ? "frame" : fromScope;
            throw new InvalidOperationException(
                $"{reads}, but \"{firstPublisher.Id}\", which publishes it, is disabled in View \"{pubScope}\"");
        }

        public T Published<T>(string name, string? view = null) where T : struct =>
            CastHandle<T>(name, Published(name, view));

        public void RasterPass(string name, RasterPassDeclaration declaration, Action<IGpuRenderPassEncoder, IPassResources> execute) =>
            AddPass(name, PassKind.Raster, declaration, execute);

        public void ComputePass(string name, PassDeclaration declaration, Action<IGpuComputePassEncoder, IPassResources> execute) =>
            AddPass(name, PassKind.Compute, declaration, execute);

        public void CopyPass(string name, PassDeclaration declaration, Action<IGpuCommandEncoder, IPassResources> execute) =>
            AddPass(name, PassKind.Copy, declaration, execute);

        public void ExternalPass(string name, PassDeclaration declaration, Action<IPassResources> execute) =>
            AddPass(name, PassKind.External, declaration, execute);

        private void AddPass(string name, PassKind kind, PassDeclaration d, Delegate execute)
        {
            var rd = d as RasterPassDeclaration;
            var colorCount = rd?.Color?.Count ?? 0;
            var hasDepth = rd?.Depth.HasValue ?? false;
            var depthReadOnly = hasDepth && rd!.DepthReadOnly;

            var pass = owner.RentPass();
            pass.Id = $"{_scopeId}/{name}";
            pass.Kind = kind;
            pass.Feature = _feature.Id;
            pass.View = _scopeId;
            pass.Depth = hasDepth ? rd!.Depth!.Value.Index : null;
            pass.DepthReadOnly = depthReadOnly;
            pass.DepthArrayLayer = hasDepth ? rd!.DepthArrayLayer : null;
            pass.Execute = execute;

            for (var i = 0; i < colorCount; i++)
            {
                var h = rd!.Color![i].Index;
                pass.Color.Add(h);
                pass.Accesses.Add(new AccessNode(h, "attachment", Write: true));
            }
            if (hasDepth)
            {
                pass.Accesses.Add(new AccessNode(rd!.Depth!.Value.Index, "attachment", Write: !depthReadOnly));
            }
            if (d.Reads is { } reads)
            {
                for (var i = 0; i < reads.Count; i++)
                    pass.Accesses.Add(new AccessNode(reads[i].Resource.Index, reads[i].Usage, Write: false));
            }
            if (d.Writes is { } writes)
            {
                for (var i = 0; i < writes.Count; i++)
                    pass.Accesses.Add(new AccessNode(writes[i].Resource.Index, writes[i].Usage, Write: true));
            }
        }

        private ResourceNode RentOwnedTexture(
            string name,
            GraphTextureDescriptor d,
            GraphResourceKind kind,
            HistoryRef? history,
            bool output)
        {
            var hasExplicit = d.Size is { Length: > 0 };
            if (!hasExplicit && _context is null)
                throw new InvalidOperationException($"Texture \"{_scopeId}/{name}\" needs a size outside a View");

            var node = owner.RentResource();
            node.Name = $"{_scopeId}/{name}";
            node.Type = GraphResourceType.Texture;
            node.Kind = kind;
            node.History = history;
            node.Format = d.Format;
            if (hasExplicit) node.SetSize(d.Size!);
            else node.SetSize(_context!.Width, _context.Height);
            node.MipLevelCount = d.MipLevelCount is > 1u ? d.MipLevelCount : null;
            node.ClearColor = d.ClearColor;
            node.ClearDepth = d.ClearDepth;
            node.Output = output;
            return node;
        }

        private ResourceNode RentOwnedBuffer(
            string name,
            GraphBufferDescriptor d,
            GraphResourceKind kind,
            HistoryRef? history,
            bool output)
        {
            var node = owner.RentResource();
            node.Name = $"{_scopeId}/{name}";
            node.Type = GraphResourceType.Buffer;
            node.Kind = kind;
            node.History = history;
            node.SetSize(d.Size);
            node.Output = output;
            return node;
        }

        private static T CastHandle<T>(string name, GraphResource res) where T : struct
        {
            if (typeof(T) == typeof(GraphResource))
                return (T)(object)res;
            if (typeof(T) == typeof(GraphTexture))
            {
                if (res.Type != GraphResourceType.Texture)
                    throw new InvalidOperationException($"Published resource \"{name}\" is a buffer, not a texture");
                return (T)(object)new GraphTexture(res.Index);
            }
            if (typeof(T) == typeof(GraphBuffer))
            {
                if (res.Type != GraphResourceType.Buffer)
                    throw new InvalidOperationException($"Published resource \"{name}\" is a texture, not a buffer");
                return (T)(object)new GraphBuffer(res.Index);
            }
            throw new InvalidOperationException($"Unsupported GraphResource handle type {typeof(T).Name}");
        }
    }

    private sealed class PassResourcesImpl : IPassResources
    {
        private IGpuDevice _device = null!;
        private PassNode _pass = null!;
        private List<ResourceNode> _resources = null!;
        private object?[] _objects = null!;
        private PassCount _count = null!;
        private List<IDisposable> _transients = null!;
        private bool _validate;

        public void Reset(
            IGpuDevice device,
            PassNode pass,
            List<ResourceNode> resources,
            object?[] objects,
            PassCount count,
            List<IDisposable> transients,
            bool validate)
        {
            _device = device;
            _pass = pass;
            _resources = resources;
            _objects = objects;
            _count = count;
            _transients = transients;
            _validate = validate;
        }

        public void Clear()
        {
            _device = null!;
            _pass = null!;
            _resources = null!;
            _objects = null!;
            _count = null!;
            _transients = null!;
        }

        public IGpuDevice Device => _device;

        public IGpuTexture Texture(GraphTexture handle) => (IGpuTexture)Get(handle.Index)!;
        public IGpuBuffer Buffer(GraphBuffer handle) => (IGpuBuffer)Get(handle.Index)!;

        public T TrackTransient<T>(T resource) where T : IDisposable
        {
            _transients.Add(resource);
            return resource;
        }

        public void DrawBucket(string key)
        {
            if (_count.Bucket is null)
            {
                _count.Bucket = [key];
            }
            else if (_count.Drew)
            {
                _count.Bucket.Clear();
                _count.Bucket.Add(key);
            }
            else
            {
                _count.Bucket.Add(key);
            }
            _count.Drew = false;
            _count.Buckets ??= new Dictionary<string, int>(StringComparer.Ordinal);
            _count.Buckets.TryAdd(key, 0);
        }

        private object? Get(int index)
        {
            if (_validate && !IsDeclared(index))
                throw new InvalidOperationException($"Pass \"{_pass.Id}\" uses \"{_resources[index].Name}\" without declaring it");
            return _objects[index];
        }

        private bool IsDeclared(int index)
        {
            var accesses = _pass.Accesses;
            for (var i = 0; i < accesses.Count; i++)
            {
                if (accesses[i].Resource == index) return true;
            }
            return false;
        }
    }

    private sealed class CountingRenderPassEncoder : IGpuRenderPassEncoder, IGpuUnwrappable
    {
        private IGpuRenderPassEncoder _inner = null!;
        private PassCount _count = null!;

        public void Reset(IGpuRenderPassEncoder inner, PassCount count) { _inner = inner; _count = count; }
        public void Clear() { _inner = null!; _count = null!; }

        public object Inner => _inner;
        public string Label { get => _inner.Label; set => _inner.Label = value; }

        public void SetPipeline(IGpuRenderPipeline pipeline) => _inner.SetPipeline(pipeline);
        public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default) =>
            _inner.SetBindGroup(index, bindGroup, dynamicOffsets);
        public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null) =>
            _inner.SetVertexBuffer(slot, buffer, offset, size);
        public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null) =>
            _inner.SetIndexBuffer(buffer, indexFormat, offset, size);
        public void SetViewport(float x, float y, float width, float height, float minDepth, float maxDepth) =>
            _inner.SetViewport(x, y, width, height, minDepth, maxDepth);
        public void SetScissorRect(uint x, uint y, uint width, uint height) =>
            _inner.SetScissorRect(x, y, width, height);
        public void SetBlendConstant(GpuColor color) => _inner.SetBlendConstant(color);
        public void SetStencilReference(uint reference) => _inner.SetStencilReference(reference);
        public void BeginOcclusionQuery(uint queryIndex) => _inner.BeginOcclusionQuery(queryIndex);
        public void EndOcclusionQuery() => _inner.EndOcclusionQuery();
        public void End() => _inner.End();
        public void Dispose() => _inner.Dispose();

        public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0)
        {
            _count.RecordDraw();
            _inner.Draw(vertexCount, instanceCount, firstVertex, firstInstance);
        }

        public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0)
        {
            _count.RecordDraw();
            _inner.DrawIndexed(indexCount, instanceCount, firstIndex, baseVertex, firstInstance);
        }

        public void DrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
        {
            _count.RecordDraw();
            _inner.DrawIndirect(indirectBuffer, indirectOffset);
        }

        public void DrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
        {
            _count.RecordDraw();
            _inner.DrawIndexedIndirect(indirectBuffer, indirectOffset);
        }

        public void MultiDrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0)
        {
            _count.RecordDraw();
            _inner.MultiDrawIndirect(indirectBuffer, indirectOffset, maxDrawCount, drawCountBuffer, drawCountBufferOffset);
        }

        public void MultiDrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0)
        {
            _count.RecordDraw();
            _inner.MultiDrawIndexedIndirect(indirectBuffer, indirectOffset, maxDrawCount, drawCountBuffer, drawCountBufferOffset);
        }

        public void ExecuteBundles(ReadOnlySpan<IGpuRenderBundle> bundles)
        {
            _count.Recorded = true;
            _inner.ExecuteBundles(bundles);
        }
    }

    private sealed class CountingComputePassEncoder : IGpuComputePassEncoder, IGpuUnwrappable
    {
        private IGpuComputePassEncoder _inner = null!;
        private PassCount _count = null!;

        public void Reset(IGpuComputePassEncoder inner, PassCount count) { _inner = inner; _count = count; }
        public void Clear() { _inner = null!; _count = null!; }

        public object Inner => _inner;
        public string Label { get => _inner.Label; set => _inner.Label = value; }

        public void SetPipeline(IGpuComputePipeline pipeline) => _inner.SetPipeline(pipeline);
        public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default) =>
            _inner.SetBindGroup(index, bindGroup, dynamicOffsets);
        public void End() => _inner.End();
        public void Dispose() => _inner.Dispose();

        public void DispatchWorkgroups(uint workgroupCountX, uint workgroupCountY = 1, uint workgroupCountZ = 1)
        {
            _count.Recorded = true;
            _count.Dispatches++;
            _inner.DispatchWorkgroups(workgroupCountX, workgroupCountY, workgroupCountZ);
        }

        public void DispatchWorkgroupsIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
        {
            _count.Recorded = true;
            _count.Dispatches++;
            _inner.DispatchWorkgroupsIndirect(indirectBuffer, indirectOffset);
        }
    }

    private sealed class CountingCommandEncoder : INativeGpuCommandEncoder, IGpuUnwrappable
    {
        private IGpuCommandEncoder _inner = null!;
        private PassCount _count = null!;

        public void Reset(IGpuCommandEncoder inner, PassCount count) { _inner = inner; _count = count; }
        public void Clear() { _inner = null!; _count = null!; }

        public object Inner => _inner;
        public string Label { get => _inner.Label; set => _inner.Label = value; }

        public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor) => _inner.BeginRenderPass(descriptor);
        public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null) => _inner.BeginComputePass(descriptor);
        public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset) =>
            _inner.ResolveQuerySet(querySet, firstQuery, queryCount, destination, destinationOffset);
        public void PushDebugGroup(string groupLabel) => _inner.PushDebugGroup(groupLabel);
        public void PopDebugGroup() => _inner.PopDebugGroup();
        public void InsertDebugMarker(string markerLabel) => _inner.InsertDebugMarker(markerLabel);
        public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null) => _inner.Finish(descriptor);
        public void Dispose() => _inner.Dispose();

        public void TransitionTextures(ReadOnlySpan<IGpuTexture> reads, ReadOnlySpan<IGpuTexture> writes)
        {
            if (_inner is INativeGpuCommandEncoder native)
                native.TransitionTextures(reads, writes);
        }

        public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size)
        {
            _count.Recorded = true;
            _inner.CopyBufferToBuffer(source, sourceOffset, destination, destinationOffset, size);
        }

        public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize)
        {
            _count.Recorded = true;
            _inner.CopyBufferToTexture(source, destination, copySize);
        }

        public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize)
        {
            _count.Recorded = true;
            _inner.CopyTextureToBuffer(source, destination, copySize);
        }

        public void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize)
        {
            _count.Recorded = true;
            _inner.CopyTextureToTexture(source, destination, copySize);
        }

        public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null)
        {
            _count.Recorded = true;
            _inner.ClearBuffer(buffer, offset, size);
        }
    }
}
