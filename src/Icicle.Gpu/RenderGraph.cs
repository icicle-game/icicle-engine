using System.Buffers;
using System.Globalization;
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

public readonly record struct GraphAccess(GraphResource Resource, string Usage)
{
    public static GraphAccess Read(GraphTexture texture, GraphTextureUsage usage) =>
        new(texture, ToUsageName(usage));
    public static GraphAccess Write(GraphTexture texture, GraphTextureUsage usage) =>
        new(texture, ToUsageName(usage));
    public static GraphAccess Read(GraphBuffer buffer, GraphBufferUsage usage) =>
        new(buffer, ToUsageName(usage));
    public static GraphAccess Write(GraphBuffer buffer, GraphBufferUsage usage) =>
        new(buffer, ToUsageName(usage));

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

public sealed record RenderPath(
    string Id,
    IReadOnlyList<string> Features,
    IReadOnlyDictionary<string, object?>? Options = null);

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
        public required string Name { get; init; }
        public required GraphResourceType Type { get; init; }
        public required GraphResourceKind Kind { get; init; }
        public HistoryRef? History { get; init; }
        public GpuTextureFormat? Format { get; init; }
        public required ulong[] Size { get; init; }
        public uint? MipLevelCount { get; init; }
        public GpuColor? ClearColor { get; init; }
        public float? ClearDepth { get; init; }
        public ulong Usage { get; init; }
        public bool Output { get; set; }
        public object? Object { get; init; }
    }

    private sealed class PassNode
    {
        public required string Id { get; init; }
        public required PassKind Kind { get; init; }
        public required string Feature { get; init; }
        public required string View { get; init; }
        public required AccessNode[] Accesses { get; init; }
        public required int[] Color { get; init; }
        public int? Depth { get; init; }
        public bool DepthReadOnly { get; init; }
        public required Action<object?, IPassResources> Execute { get; init; }
    }

    private sealed class FrameData
    {
        public string[] FrameFeatures { get; set; } = [];
        public List<SnapshotView> Views { get; } = [];
        public List<ResourceNode> Resources { get; } = [];
        public List<PassNode> Passes { get; } = [];
        public Dictionary<string, object?> States { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Kept { get; } = new(StringComparer.Ordinal);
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
        bool DepthReadOnly);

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

    private FrameShape? _cachedShape;
    private Compiled? _cachedCompiled;
    private Compiled? _lastCompiled;
    private PassCount[]? _lastCounts;

    public RenderGraph(GpuSession session, RenderGraphOptions options)
    {
        _session = session;
        _device = session.Device;
        _validate = options.Validate;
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
        if (_cachedShape is null || _cachedCompiled is null || !FramesEqual(_cachedShape, frame))
        {
            var hash = ComputeFrameHash(frame);
            _cachedShape = CaptureShape(frame);
            _cachedCompiled = Compile(frame, hash);
        }

        _lastCompiled = _cachedCompiled;
        _lastCounts = Execute(frame, _cachedCompiled, advances, options);
    }

    public GraphSnapshot Snapshot()
    {
        if (_lastCompiled is null || _lastCounts is null)
            throw new InvalidOperationException("No frame has been rendered yet");

        var baseSnap = _lastCompiled.SnapshotBase;
        var passes = new SnapshotPass[baseSnap.Passes.Count];
        for (var i = 0; i < passes.Length; i++)
        {
            var p = baseSnap.Passes[i];
            var c = _lastCounts[i];
            IReadOnlyDictionary<string, int>? buckets = c.Buckets is not null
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
    }

    private FrameData Build(IReadOnlyList<RenderView> views, bool advances)
    {
        var frame = new FrameData();
        var publishedIn = new Dictionary<string, Dictionary<string, GraphResource>>(views.Count + 1, StringComparer.Ordinal);
        var enabledIn = new Dictionary<string, List<IRenderFeature>>(views.Count + 1, StringComparer.Ordinal);
        var pendingIn = new Dictionary<string, HashSet<IRenderFeature>>(views.Count + 1, StringComparer.Ordinal);

        var frameEnabled = new List<IRenderFeature>();
        for (var i = 0; i < _features.Count; i++)
        {
            var f = _features[i];
            if (!_disabled.Contains(f.Id) && f is IFrameFeature)
                frameEnabled.Add(f);
        }
        enabledIn["frame"] = frameEnabled;
        pendingIn["frame"] = new HashSet<IRenderFeature>(frameEnabled);

        for (var v = 0; v < views.Count; v++)
        {
            var view = views[v];
            var list = new List<IRenderFeature>();
            for (var i = 0; i < _features.Count; i++)
            {
                var f = _features[i];
                if (_disabled.Contains(f.Id) || f is not IViewFeature) continue;
                if (ContainsOrdinal(view.Path.Features, f.Id))
                    list.Add(f);
            }
            enabledIn[view.Id] = list;
            pendingIn[view.Id] = new HashSet<IRenderFeature>(list);
        }

        string[] RunScope(string scopeId, ViewContext? context)
        {
            var publishedHere = new Dictionary<string, GraphResource>(StringComparer.Ordinal);
            publishedIn[scopeId] = publishedHere;
            var enabled = enabledIn[scopeId];
            var pending = pendingIn[scopeId];
            var ids = new string[enabled.Count];

            for (var i = 0; i < enabled.Count; i++)
            {
                var feature = enabled[i];
                ids[i] = feature.Id;
                pending.Remove(feature);
                var builder = new GraphBuilderImpl(
                    this, frame, scopeId, context, feature, advances, publishedHere, publishedIn, enabledIn, pendingIn);
                if (feature is IFrameFeature ff)
                    ff.Setup(builder);
                else if (feature is IViewFeature vf)
                    vf.Setup(builder, context!);
            }
            return ids;
        }

        frame.FrameFeatures = RunScope("frame", null);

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
            frame.Resources.Add(new ResourceNode
            {
                Name = $"{view.Id}/target",
                Type = GraphResourceType.Texture,
                Kind = GraphResourceKind.Imported,
                Format = view.Target.Format,
                Size = [view.Target.Width, view.Target.Height],
                Usage = (ulong)view.Target.Usage,
                Output = true,
                ClearColor = view.Clear,
                Object = view.Target,
            });
            var context = new ViewContext(
                view.Id,
                view,
                view.Target.Width,
                view.Target.Height,
                new GraphTexture(targetIdx),
                view.Path.Options ?? EmptyOptions);

            var ranIds = RunScope(view.Id, context);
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
            for (var a = 0; a < accesses.Length; a++)
            {
                if (accesses[a].Write && needed[accesses[a].Resource])
                {
                    writesNeeded = true;
                    break;
                }
            }
            if (!writesNeeded) continue;
            live[i] = true;
            for (var a = 0; a < accesses.Length; a++)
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
            for (var a = 0; a < p.Accesses.Length; a++)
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
        for (var i = 0; i < passCount; i++)
        {
            var p = passes[i];
            var attCount = p.Color.Length + (p.Depth.HasValue ? 1 : 0);
            var passOps = new AttachmentOp?[attCount];
            for (var c = 0; c < p.Color.Length; c++)
            {
                var ri = p.Color[c];
                var node = resources[ri];
                var clears = first[ri] == i && (node.Kind != GraphResourceKind.Imported || node.ClearColor.HasValue);
                var keeps = lastUse[ri] > i || node.Output || node.Kind != GraphResourceKind.Transient;
                passOps[c] = new AttachmentOp(clears ? GpuLoadOp.Clear : GpuLoadOp.Load, keeps ? GpuStoreOp.Store : GpuStoreOp.Discard);
            }
            if (p.Depth is { } di)
            {
                if (p.DepthReadOnly)
                {
                    passOps[p.Color.Length] = null;
                }
                else
                {
                    var node = resources[di];
                    var clears = first[di] == i && (node.Kind != GraphResourceKind.Imported || node.ClearDepth.HasValue || node.ClearColor.HasValue);
                    var keeps = lastUse[di] > i || node.Output || node.Kind != GraphResourceKind.Transient;
                    passOps[p.Color.Length] = new AttachmentOp(clears ? GpuLoadOp.Clear : GpuLoadOp.Load, keeps ? GpuStoreOp.Store : GpuStoreOp.Discard);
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
            var attIndex = 0;
            var snapAccesses = new SnapshotAccess[p.Accesses.Length];
            for (var a = 0; a < p.Accesses.Length; a++)
            {
                var acc = p.Accesses[a];
                AttachmentOp? op = null;
                if (acc.Usage == "attachment" && live[i])
                    op = ops[i][attIndex++];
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
                [.. r.Size],
                FlagNames(usage[i], r.Type == GraphResourceType.Texture ? TextureFlagNames : BufferFlagNames),
                r.Output,
                lifetime,
                poolKey[i] is null ? null : nextGlobalSlot++);
        }

        var snapBase = new GraphSnapshot(
            hash,
            _session.Tier.ToString(),
            _session.Generation,
            frame.FrameFeatures,
            [.. frame.Views],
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

    private PassCount[] Execute(FrameData frame, Compiled compiled, bool advances, RenderFrameOptions? timing)
    {
        var used = new Dictionary<string, int>(StringComparer.Ordinal);

        object CreateResource(ResourceNode r, string label, ulong resUsage) =>
            r.Type == GraphResourceType.Texture
                ? _session.CreateTexture(new GpuTextureDescriptor
                {
                    Label = label,
                    Format = r.Format!.Value,
                    Size = new GpuExtent3D(
                        (uint)r.Size[0],
                        r.Size.Length > 1 ? (uint)r.Size[1] : 1u,
                        r.Size.Length > 2 ? (uint)r.Size[2] : 1u),
                    MipLevelCount = r.MipLevelCount ?? 1u,
                    Usage = (GpuTextureUsage)resUsage,
                })
                : _session.CreateBuffer(new GpuBufferDescriptor
                {
                    Label = label,
                    Size = r.Size[0],
                    Usage = (GpuBufferUsage)resUsage,
                });

        object CreateHistoryResource(ResourceNode r, string label, ulong resUsage)
        {
            var copyBits = r.Type == GraphResourceType.Texture
                ? (ulong)(GpuTextureUsage.CopySrc | GpuTextureUsage.CopyDst)
                : (ulong)(GpuBufferUsage.CopySrc | GpuBufferUsage.CopyDst);
            return CreateResource(r, label, resUsage | copyBits);
        }

        object[] CreatePair(ResourceNode r, string name, ulong resUsage) =>
            [CreateHistoryResource(r, $"{name}#0", resUsage), CreateHistoryResource(r, $"{name}#1", resUsage)];

        object Pooled(string key, int slot, Func<object> make)
        {
            if (!_pool.TryGetValue(key, out var list))
            {
                list = [];
                _pool[key] = list;
            }
            used.TryGetValue(key, out var prev);
            if (slot + 1 > prev) used[key] = slot + 1;
            while (list.Count <= slot) list.Add(null!);
            return list[slot] ??= make();
        }

        object HistoryObject(ResourceNode r, HistoryRef h, ulong resUsage)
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
                used.TryGetValue(redrawKey, out var slot);
                return Pooled(redrawKey, slot, () => CreateHistoryResource(r, r.Name, resUsage));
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

        var objects = new object?[frame.Resources.Count];
        for (var i = 0; i < frame.Resources.Count; i++)
        {
            var r = frame.Resources[i];
            var resUsage = compiled.Usage[i];
            if (r.History is { } h)
            {
                objects[i] = HistoryObject(r, h, resUsage);
                continue;
            }
            var key = compiled.PoolKey[i];
            objects[i] = key is null
                ? r.Object
                : Pooled(key, compiled.PoolSlot[i], () => CreateResource(r, r.Name, resUsage));
        }

        var counts = new PassCount[frame.Passes.Count];
        for (var i = 0; i < counts.Length; i++)
            counts[i] = new PassCount();

        var encoder = _device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "render graph" });
        var transients = new List<IDisposable>();

        IGpuCommandEncoder Encode(Func<TimedPassInfo, GpuPassTimestampWrites?>? passTiming)
        {
            for (var i = 0; i < frame.Passes.Count; i++)
            {
                if (!compiled.Live[i]) continue;
                var p = frame.Passes[i];
                var count = counts[i];
                var passResources = new PassResourcesImpl(_device, p, frame.Resources, objects, count, transients, _validate);

                if (p.Kind == PassKind.Copy)
                {
                    p.Execute(new CountingCommandEncoder(encoder, count), passResources);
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
                    p.Execute(null, passResources);
                    encoder = _device.CreateCommandEncoder(new GpuCommandEncoderDescriptor { Label = "render graph" });
                    continue;
                }

                var tw = passTiming?.Invoke(new TimedPassInfo(p.Id, p.Feature, p.View));
                if (p.Kind == PassKind.Raster)
                {
                    var rpDesc = BuildRenderPassDescriptor(p, frame.Resources, objects, compiled.Ops[i], tw, transients);
                    using var pass = encoder.BeginRenderPass(rpDesc);
                    p.Execute(new CountingRenderPassEncoder(pass, count), passResources);
                    pass.End();
                }
                else
                {
                    using var pass = encoder.BeginComputePass(new GpuComputePassDescriptor
                    {
                        Label = p.Id,
                        TimestampWrites = tw,
                    });
                    p.Execute(new CountingComputePassEncoder(pass, count), passResources);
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
                for (var i = 0; i < frame.Passes.Count; i++)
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
        }

        List<string>? emptyPoolKeys = null;
        foreach (var (key, list) in _pool)
        {
            used.TryGetValue(key, out var activeCount);
            if (activeCount < list.Count)
            {
                for (var i = activeCount; i < list.Count; i++)
                    DestroyObject(list[i]);
                list.RemoveRange(activeCount, list.Count - activeCount);
            }
            if (list.Count == 0)
            {
                emptyPoolKeys ??= [];
                emptyPoolKeys.Add(key);
            }
        }
        if (emptyPoolKeys is not null)
        {
            for (var i = 0; i < emptyPoolKeys.Count; i++)
                _pool.Remove(emptyPoolKeys[i]);
        }

        if (!advances) return counts;

        for (var i = 0; i < frame.Passes.Count; i++)
        {
            if (!counts[i].Recorded) continue;
            var accesses = frame.Passes[i].Accesses;
            for (var a = 0; a < accesses.Length; a++)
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

        List<string>? staleHistories = null;
        foreach (var (name, pair) in _histories)
        {
            if (pair.HasNext) continue;
            DestroyObjects(pair.Objects);
            staleHistories ??= [];
            staleHistories.Add(name);
        }
        if (staleHistories is not null)
        {
            for (var i = 0; i < staleHistories.Count; i++)
                _histories.Remove(staleHistories[i]);
        }

        List<string>? staleKept = null;
        foreach (var (name, obj) in _kept)
        {
            if (frame.Kept.Contains(name)) continue;
            obj.Dispose();
            staleKept ??= [];
            staleKept.Add(name);
        }
        if (staleKept is not null)
        {
            for (var i = 0; i < staleKept.Count; i++)
                _kept.Remove(staleKept[i]);
        }

        return counts;
    }

    private static GpuRenderPassDescriptor BuildRenderPassDescriptor(
        PassNode p,
        List<ResourceNode> resources,
        object?[] objects,
        AttachmentOp?[] ops,
        GpuPassTimestampWrites? timestampWrites,
        List<IDisposable> transients)
    {
        var colors = new GpuRenderPassColorAttachment[p.Color.Length];
        for (var k = 0; k < p.Color.Length; k++)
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
            var view = (node.MipLevelCount ?? 1u) > 1u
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
                var op = ops[p.Color.Length]!.Value;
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
        var width = r.Size.Length > 0 ? (uint)r.Size[0] : 1u;
        var height = r.Size.Length > 1 ? (uint)r.Size[1] : 1u;
        var layers = r.Size.Length > 2 ? (uint)r.Size[2] : 1u;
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
        for (var i = 0; i < accesses.Length; i++)
        {
            var res = accesses[i].Resource;
            var count = 0;
            var hasWrite = false;
            for (var j = 0; j < accesses.Length; j++)
            {
                if (accesses[j].Resource != res) continue;
                count++;
                if (accesses[j].Write) hasWrite = true;
            }
            if (count > 1 && hasWrite)
            {
                var uses = new List<string>(count);
                for (var j = 0; j < accesses.Length; j++)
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
                !UlongArrayEqual(ra.Size, rb.Size))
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
                pa.Accesses.Length != pb.Accesses.Length ||
                !IntArrayEqual(pa.Color, pb.Color))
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
            views[i] = v.Ties is not null ? v with { Ties = [.. v.Ties] } : v;
        }
        var resources = new ResourceShape[frame.Resources.Count];
        for (var i = 0; i < resources.Length; i++)
        {
            var r = frame.Resources[i];
            resources[i] = new ResourceShape(
                r.Name, r.Type, r.Kind, r.History, r.Format, [.. r.Size],
                r.MipLevelCount, r.ClearColor, r.ClearDepth, r.Usage, r.Output);
        }
        var passes = new PassShape[frame.Passes.Count];
        for (var i = 0; i < passes.Length; i++)
        {
            var p = frame.Passes[i];
            passes[i] = new PassShape(
                p.Id, p.Kind, p.Feature, p.View, p.Accesses, p.Color, p.Depth, p.DepthReadOnly);
        }
        return new FrameShape
        {
            FrameFeatures = frame.FrameFeatures,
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
            foreach (var s in r.Size) w.WriteNumberValue(s);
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

    private static string BuildHistoryKey(ResourceNode r) =>
        $"{(int)r.Type}|{(r.Format.HasValue ? r.Format.Value.ToWebGpuString() : "")}|{string.Join(',', r.Size)}|{r.MipLevelCount ?? 1u}";

    private static string BuildPoolKey(ResourceNode r, ulong usage) =>
        $"{(int)r.Type}|{(r.Format.HasValue ? r.Format.Value.ToWebGpuString() : "")}|{string.Join(',', r.Size)}|{usage}|{r.MipLevelCount ?? 1u}";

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

    private static void DestroyObjects(object[] objects)
    {
        for (var i = 0; i < objects.Length; i++)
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

    private static bool IntArrayEqual(int[] a, int[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static bool NullableFloatEqual(float? a, float? b) =>
        a.HasValue == b.HasValue && (!a.HasValue || BitConverter.SingleToInt32Bits(a.Value) == BitConverter.SingleToInt32Bits(b!.Value));

    private sealed class GraphBuilderImpl(
        RenderGraph owner,
        FrameData frame,
        string scopeId,
        ViewContext? context,
        IRenderFeature feature,
        bool advances,
        Dictionary<string, GraphResource> publishedHere,
        Dictionary<string, Dictionary<string, GraphResource>> publishedIn,
        Dictionary<string, List<IRenderFeature>> enabledIn,
        Dictionary<string, HashSet<IRenderFeature>> pendingIn) : IGraphBuilder
    {
        public bool Advances => advances;

        public GraphTexture CreateTexture(string name, GraphTextureDescriptor descriptor)
        {
            var idx = frame.Resources.Count;
            frame.Resources.Add(MakeOwnedTexture(name, descriptor, GraphResourceKind.Transient, null, output: false));
            return new GraphTexture(idx);
        }

        public GraphBuffer CreateBuffer(string name, GraphBufferDescriptor descriptor)
        {
            var idx = frame.Resources.Count;
            frame.Resources.Add(MakeOwnedBuffer(name, descriptor, GraphResourceKind.Transient, null, output: false));
            return new GraphBuffer(idx);
        }

        public GraphBuffer UploadBuffer(string name, ReadOnlyMemory<byte> data)
        {
            var uploaded = CreateBuffer(name, new GraphBufferDescriptor((ulong)data.Length));
            CopyPass(name, new PassDeclaration { Writes = [GraphAccess.Write(uploaded, GraphBufferUsage.CopyDst)] },
                (_, r) => owner._device.Queue.WriteBuffer(r.Buffer(uploaded), 0, data.Span));
            return uploaded;
        }

        public GraphTexture ImportTexture(string name, IGpuTexture texture)
        {
            var idx = frame.Resources.Count;
            frame.Resources.Add(new ResourceNode
            {
                Name = $"{scopeId}/{name}",
                Type = GraphResourceType.Texture,
                Kind = GraphResourceKind.Imported,
                Format = texture.Format,
                Size = [texture.Width, texture.Height],
                Usage = (ulong)texture.Usage,
                Object = texture,
            });
            return new GraphTexture(idx);
        }

        public GraphBuffer ImportBuffer(string name, IGpuBuffer buffer)
        {
            var idx = frame.Resources.Count;
            frame.Resources.Add(new ResourceNode
            {
                Name = $"{scopeId}/{name}",
                Type = GraphResourceType.Buffer,
                Kind = GraphResourceKind.Imported,
                Size = [buffer.Size],
                Usage = (ulong)buffer.Usage,
                Object = buffer,
            });
            return new GraphBuffer(idx);
        }

        public History<GraphTexture, TState> History<TState>(string name, GraphTextureDescriptor descriptor, TState state)
        {
            var fullName = $"{scopeId}/{name}";
            var prevNode = MakeOwnedTexture($"{name} (previous)", descriptor, GraphResourceKind.History, new HistoryRef(fullName, true), output: false);
            var currNode = MakeOwnedTexture(name, descriptor, GraphResourceKind.History, new HistoryRef(fullName, false), output: true);
            var key = BuildHistoryKey(currNode);
            frame.States[fullName] = state;

            var prevIdx = frame.Resources.Count;
            frame.Resources.Add(prevNode);
            var currIdx = frame.Resources.Count;
            frame.Resources.Add(currNode);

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
            var fullName = $"{scopeId}/{name}";
            var prevNode = MakeOwnedBuffer($"{name} (previous)", descriptor, GraphResourceKind.History, new HistoryRef(fullName, true), output: false);
            var currNode = MakeOwnedBuffer(name, descriptor, GraphResourceKind.History, new HistoryRef(fullName, false), output: true);
            var key = BuildHistoryKey(currNode);
            frame.States[fullName] = state;

            var prevIdx = frame.Resources.Count;
            frame.Resources.Add(prevNode);
            var currIdx = frame.Resources.Count;
            frame.Resources.Add(currNode);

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
            var key = $"{scopeId}/{feature.Id}/{name}";
            if (!owner._kept.TryGetValue(key, out var existing))
            {
                existing = create();
                owner._kept[key] = existing;
            }
            frame.Kept.Add(key);
            return (T)existing;
        }

        public void Output(GraphResource resource) => frame.Resources[resource.Index].Output = true;

        public void Publish(string name, GraphResource resource)
        {
            if (!ContainsOrdinal(feature.Publishes, name))
            {
                throw new InvalidOperationException(
                    $"Render Feature \"{feature.Id}\" publishes \"{name}\" without declaring it in `Publishes`");
            }
            publishedHere[name] = resource;
        }

        public GraphResource? TryPublished(string name, string? view = null)
        {
            var fromScope = view ?? scopeId;
            if (publishedIn.TryGetValue(fromScope, out var scopeMap) && scopeMap.TryGetValue(name, out var res))
                return res;
            if (string.Equals(fromScope, scopeId, StringComparison.Ordinal) &&
                publishedIn.TryGetValue("frame", out var frameMap) &&
                frameMap.TryGetValue(name, out var frameRes))
            {
                return frameRes;
            }

            if (pendingIn.TryGetValue(fromScope, out var pending))
            {
                foreach (var later in pending)
                {
                    if (!ContainsOrdinal(later.Publishes, name)) continue;
                    var reads = $"Render Feature \"{feature.Id}\" reads \"{name}\"";
                    throw new InvalidOperationException(
                        string.Equals(fromScope, scopeId, StringComparison.Ordinal)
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
            var fromScope = view ?? scopeId;
            var res = TryPublished(name, fromScope);
            if (res.HasValue) return res.Value;

            var reads = $"Render Feature \"{feature.Id}\" reads \"{name}\"";
            IRenderFeature? firstPublisher = null;
            for (var i = 0; i < owner._features.Count; i++)
            {
                var f = owner._features[i];
                if (!ContainsOrdinal(f.Publishes, name)) continue;
                firstPublisher ??= f;
                var fScope = f is IFrameFeature ? "frame" : fromScope;
                if (!ReferenceEquals(f, feature) &&
                    enabledIn.TryGetValue(fScope, out var enabled) &&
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
            AddPass(name, PassKind.Raster, declaration, (enc, r) => execute((IGpuRenderPassEncoder)enc!, r));

        public void ComputePass(string name, PassDeclaration declaration, Action<IGpuComputePassEncoder, IPassResources> execute) =>
            AddPass(name, PassKind.Compute, declaration, (enc, r) => execute((IGpuComputePassEncoder)enc!, r));

        public void CopyPass(string name, PassDeclaration declaration, Action<IGpuCommandEncoder, IPassResources> execute) =>
            AddPass(name, PassKind.Copy, declaration, (enc, r) => execute((IGpuCommandEncoder)enc!, r));

        public void ExternalPass(string name, PassDeclaration declaration, Action<IPassResources> execute) =>
            AddPass(name, PassKind.External, declaration, (_, r) => execute(r));

        private void AddPass(string name, PassKind kind, PassDeclaration d, Action<object?, IPassResources> execute)
        {
            var rd = d as RasterPassDeclaration;
            var colorCount = rd?.Color?.Count ?? 0;
            var color = colorCount > 0 ? new int[colorCount] : [];
            var hasDepth = rd?.Depth.HasValue ?? false;
            var depthReadOnly = hasDepth && rd!.DepthReadOnly;
            var readsCount = d.Reads?.Count ?? 0;
            var writesCount = d.Writes?.Count ?? 0;
            var accesses = new AccessNode[colorCount + (hasDepth ? 1 : 0) + readsCount + writesCount];
            var idx = 0;

            for (var i = 0; i < colorCount; i++)
            {
                var h = rd!.Color![i].Index;
                color[i] = h;
                accesses[idx++] = new AccessNode(h, "attachment", Write: true);
            }
            if (hasDepth)
            {
                accesses[idx++] = new AccessNode(rd!.Depth!.Value.Index, "attachment", Write: !depthReadOnly);
            }
            if (d.Reads is { } reads)
            {
                for (var i = 0; i < reads.Count; i++)
                    accesses[idx++] = new AccessNode(reads[i].Resource.Index, reads[i].Usage, Write: false);
            }
            if (d.Writes is { } writes)
            {
                for (var i = 0; i < writes.Count; i++)
                    accesses[idx++] = new AccessNode(writes[i].Resource.Index, writes[i].Usage, Write: true);
            }

            frame.Passes.Add(new PassNode
            {
                Id = $"{scopeId}/{name}",
                Kind = kind,
                Feature = feature.Id,
                View = scopeId,
                Accesses = accesses,
                Color = color,
                Depth = hasDepth ? rd!.Depth!.Value.Index : null,
                DepthReadOnly = depthReadOnly,
                Execute = execute,
            });
        }

        private ResourceNode MakeOwnedTexture(
            string name,
            GraphTextureDescriptor d,
            GraphResourceKind kind,
            HistoryRef? history,
            bool output)
        {
            ulong[] size;
            if (d.Size is { Length: > 0 } s)
            {
                size = new ulong[s.Length];
                for (var i = 0; i < s.Length; i++) size[i] = s[i];
            }
            else if (context is not null)
            {
                size = [context.Width, context.Height];
            }
            else
            {
                throw new InvalidOperationException($"Texture \"{scopeId}/{name}\" needs a size outside a View");
            }

            return new ResourceNode
            {
                Name = $"{scopeId}/{name}",
                Type = GraphResourceType.Texture,
                Kind = kind,
                History = history,
                Format = d.Format,
                Size = size,
                MipLevelCount = d.MipLevelCount is > 1u ? d.MipLevelCount : null,
                ClearColor = d.ClearColor,
                ClearDepth = d.ClearDepth,
                Output = output,
            };
        }

        private ResourceNode MakeOwnedBuffer(
            string name,
            GraphBufferDescriptor d,
            GraphResourceKind kind,
            HistoryRef? history,
            bool output) => new()
        {
            Name = $"{scopeId}/{name}",
            Type = GraphResourceType.Buffer,
            Kind = kind,
            History = history,
            Size = [d.Size],
            Output = output,
        };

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

    private sealed class PassResourcesImpl(
        IGpuDevice device,
        PassNode pass,
        List<ResourceNode> resources,
        object?[] objects,
        PassCount count,
        List<IDisposable> transients,
        bool validate) : IPassResources
    {
        public IGpuDevice Device => device;

        public IGpuTexture Texture(GraphTexture handle) => (IGpuTexture)Get(handle.Index)!;
        public IGpuBuffer Buffer(GraphBuffer handle) => (IGpuBuffer)Get(handle.Index)!;

        public T TrackTransient<T>(T resource) where T : IDisposable
        {
            transients.Add(resource);
            return resource;
        }

        public void DrawBucket(string key)
        {
            if (count.Drew || count.Bucket is null)
            {
                count.Bucket = [key];
            }
            else
            {
                count.Bucket.Add(key);
            }
            count.Drew = false;
            count.Buckets ??= new Dictionary<string, int>(StringComparer.Ordinal);
            count.Buckets.TryAdd(key, 0);
        }

        private object? Get(int index)
        {
            if (validate && !IsDeclared(index))
                throw new InvalidOperationException($"Pass \"{pass.Id}\" uses \"{resources[index].Name}\" without declaring it");
            return objects[index];
        }

        private bool IsDeclared(int index)
        {
            var accesses = pass.Accesses;
            for (var i = 0; i < accesses.Length; i++)
            {
                if (accesses[i].Resource == index) return true;
            }
            return false;
        }
    }

    private sealed class CountingRenderPassEncoder(IGpuRenderPassEncoder inner, PassCount count)
        : IGpuRenderPassEncoder, IGpuUnwrappable
    {
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }

        public void SetPipeline(IGpuRenderPipeline pipeline) => inner.SetPipeline(pipeline);
        public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default) =>
            inner.SetBindGroup(index, bindGroup, dynamicOffsets);
        public void SetVertexBuffer(uint slot, IGpuBuffer buffer, ulong offset = 0, ulong? size = null) =>
            inner.SetVertexBuffer(slot, buffer, offset, size);
        public void SetIndexBuffer(IGpuBuffer buffer, GpuIndexFormat indexFormat, ulong offset = 0, ulong? size = null) =>
            inner.SetIndexBuffer(buffer, indexFormat, offset, size);
        public void SetViewport(float x, float y, float width, float height, float minDepth, float maxDepth) =>
            inner.SetViewport(x, y, width, height, minDepth, maxDepth);
        public void SetScissorRect(uint x, uint y, uint width, uint height) =>
            inner.SetScissorRect(x, y, width, height);
        public void SetBlendConstant(GpuColor color) => inner.SetBlendConstant(color);
        public void SetStencilReference(uint reference) => inner.SetStencilReference(reference);
        public void BeginOcclusionQuery(uint queryIndex) => inner.BeginOcclusionQuery(queryIndex);
        public void EndOcclusionQuery() => inner.EndOcclusionQuery();
        public void End() => inner.End();
        public void Dispose() => inner.Dispose();

        public void Draw(uint vertexCount, uint instanceCount = 1, uint firstVertex = 0, uint firstInstance = 0)
        {
            count.RecordDraw();
            inner.Draw(vertexCount, instanceCount, firstVertex, firstInstance);
        }

        public void DrawIndexed(uint indexCount, uint instanceCount = 1, uint firstIndex = 0, int baseVertex = 0, uint firstInstance = 0)
        {
            count.RecordDraw();
            inner.DrawIndexed(indexCount, instanceCount, firstIndex, baseVertex, firstInstance);
        }

        public void DrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
        {
            count.RecordDraw();
            inner.DrawIndirect(indirectBuffer, indirectOffset);
        }

        public void DrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
        {
            count.RecordDraw();
            inner.DrawIndexedIndirect(indirectBuffer, indirectOffset);
        }

        public void MultiDrawIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0)
        {
            count.RecordDraw();
            inner.MultiDrawIndirect(indirectBuffer, indirectOffset, maxDrawCount, drawCountBuffer, drawCountBufferOffset);
        }

        public void MultiDrawIndexedIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset, uint maxDrawCount, IGpuBuffer? drawCountBuffer = null, ulong drawCountBufferOffset = 0)
        {
            count.RecordDraw();
            inner.MultiDrawIndexedIndirect(indirectBuffer, indirectOffset, maxDrawCount, drawCountBuffer, drawCountBufferOffset);
        }

        public void ExecuteBundles(ReadOnlySpan<IGpuRenderBundle> bundles)
        {
            count.Recorded = true;
            inner.ExecuteBundles(bundles);
        }
    }

    private sealed class CountingComputePassEncoder(IGpuComputePassEncoder inner, PassCount count)
        : IGpuComputePassEncoder, IGpuUnwrappable
    {
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }

        public void SetPipeline(IGpuComputePipeline pipeline) => inner.SetPipeline(pipeline);
        public void SetBindGroup(uint index, IGpuBindGroup bindGroup, ReadOnlySpan<uint> dynamicOffsets = default) =>
            inner.SetBindGroup(index, bindGroup, dynamicOffsets);
        public void End() => inner.End();
        public void Dispose() => inner.Dispose();

        public void DispatchWorkgroups(uint workgroupCountX, uint workgroupCountY = 1, uint workgroupCountZ = 1)
        {
            count.Recorded = true;
            count.Dispatches++;
            inner.DispatchWorkgroups(workgroupCountX, workgroupCountY, workgroupCountZ);
        }

        public void DispatchWorkgroupsIndirect(IGpuBuffer indirectBuffer, ulong indirectOffset)
        {
            count.Recorded = true;
            count.Dispatches++;
            inner.DispatchWorkgroupsIndirect(indirectBuffer, indirectOffset);
        }
    }

    private sealed class CountingCommandEncoder(IGpuCommandEncoder inner, PassCount count)
        : INativeGpuCommandEncoder, IGpuUnwrappable
    {
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }

        public IGpuRenderPassEncoder BeginRenderPass(GpuRenderPassDescriptor descriptor) => inner.BeginRenderPass(descriptor);
        public IGpuComputePassEncoder BeginComputePass(GpuComputePassDescriptor? descriptor = null) => inner.BeginComputePass(descriptor);
        public void ResolveQuerySet(IGpuQuerySet querySet, uint firstQuery, uint queryCount, IGpuBuffer destination, ulong destinationOffset) =>
            inner.ResolveQuerySet(querySet, firstQuery, queryCount, destination, destinationOffset);
        public void PushDebugGroup(string groupLabel) => inner.PushDebugGroup(groupLabel);
        public void PopDebugGroup() => inner.PopDebugGroup();
        public void InsertDebugMarker(string markerLabel) => inner.InsertDebugMarker(markerLabel);
        public IGpuCommandBuffer Finish(GpuCommandBufferDescriptor? descriptor = null) => inner.Finish(descriptor);
        public void Dispose() => inner.Dispose();

        public void TransitionTextures(ReadOnlySpan<IGpuTexture> reads, ReadOnlySpan<IGpuTexture> writes)
        {
            if (inner is INativeGpuCommandEncoder native)
                native.TransitionTextures(reads, writes);
        }

        public void CopyBufferToBuffer(IGpuBuffer source, ulong sourceOffset, IGpuBuffer destination, ulong destinationOffset, ulong size)
        {
            count.Recorded = true;
            inner.CopyBufferToBuffer(source, sourceOffset, destination, destinationOffset, size);
        }

        public void CopyBufferToTexture(in GpuTexelCopyBufferInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize)
        {
            count.Recorded = true;
            inner.CopyBufferToTexture(source, destination, copySize);
        }

        public void CopyTextureToBuffer(in GpuTexelCopyTextureInfo source, in GpuTexelCopyBufferInfo destination, GpuExtent3D copySize)
        {
            count.Recorded = true;
            inner.CopyTextureToBuffer(source, destination, copySize);
        }

        public void CopyTextureToTexture(in GpuTexelCopyTextureInfo source, in GpuTexelCopyTextureInfo destination, GpuExtent3D copySize)
        {
            count.Recorded = true;
            inner.CopyTextureToTexture(source, destination, copySize);
        }

        public void ClearBuffer(IGpuBuffer buffer, ulong offset = 0, ulong? size = null)
        {
            count.Recorded = true;
            inner.ClearBuffer(buffer, offset, size);
        }
    }
}
