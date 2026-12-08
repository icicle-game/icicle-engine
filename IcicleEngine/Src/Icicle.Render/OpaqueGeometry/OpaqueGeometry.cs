using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Extract;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Render.OpaqueGeometry;

public sealed record OpaqueGeometryOptions
{
    public required GpuSession Session { get; init; }
    public required IEnumerable<ShadingModelDefinition> Models { get; init; }
    public required GeometryPool Geometry { get; init; }
    public required InstancePool Instances { get; init; }
    public required TextureTable Textures { get; init; }
    public required TexturePages Pages { get; init; }
    public MaterialTable? Materials { get; init; }
    public required RenderViews Views { get; init; }
    public required IFrameInputs Frame { get; init; }
    public int ShadowMapSize { get; init; } = 2048;
    public float ShadowDistance { get; init; } = 50f;
    public VirtualGeometryOptions? VirtualGeometry { get; init; }
    public IPageFeedbackSink? FeedbackSink { get; init; }
}

public sealed record OpaquePathFeatures(string Cull, string Shadow, string Raster, string Shade, string Outline);

public sealed record OpaqueRasterSpec(
    string Entries,
    IReadOnlyList<KeyValuePair<string, GpuTextureFormat>> Targets,
    IReadOnlyDictionary<string, bool>? Conditions = null);

public sealed record OpaquePath
{
    public required string Name { get; init; }
    public required string KeyPrefix { get; init; }
    public required OpaquePathFeatures Features { get; init; }
    public required Func<IReadOnlyList<ShadingModelDefinition>, IReadOnlyList<ShaderLibrary>> Libraries { get; init; }
    public required OpaqueRasterSpec Raster { get; init; }
    public string? OpaqueEntries { get; init; }
    public GpuShaderStage ShadowStages { get; init; } = GpuShaderStage.Fragment;
}

public sealed record DrawBucketState(
    string DrawBucket,
    PipelineStatus Status,
    IReadOnlyList<ShaderDiagnostic> Diagnostics,
    int Capacity);

public readonly record struct ShadingBinding(
    IReadOnlyList<GraphAccess> Reads,
    Action<IGpuRenderPassEncoder, IPassResources> Bind);

public readonly record struct ComputeShadingBinding(
    IReadOnlyList<GraphAccess> Reads,
    Action<IGpuComputePassEncoder, IPassResources> Bind);

/// <summary>
/// Shared opaque geometry pipeline orchestrating <c>icicle.prepass</c>, <c>icicle.shadow</c>,
/// <c>icicle.opaque</c>, and <c>icicle.outline</c> Material Passes, dynamic bucket bases (T0/T1/T2),
/// error-color fallback (<c>icicle.positionOnly</c>), and <c>@group(3)</c> DDGI dummy/live bindings.
/// </summary>
public sealed class OpaqueGeometry : IDisposable
{
    public static readonly MaterialPass PrepassPass = new() { Id = "icicle.prepass", PositionOnly = true };
    public static readonly MaterialPass ShadowPass = new() { Id = "icicle.shadow", PositionOnly = true };
    public static readonly MaterialPass OpaquePass = new() { Id = "icicle.opaque" };
    public static readonly MaterialPass OutlinePass = new() { Id = "icicle.outline", Requires = ["outline_extent", "outline_color"] };

    public static readonly IReadOnlyList<MaterialPass> MaterialPasses = [PrepassPass, ShadowPass, OpaquePass, OutlinePass];

    private const int OffsetAlignment = 256;

    private sealed class SharedLights(GrowableBuffer buf, byte[]? lastRef)
    {
        public readonly GrowableBuffer Buffer = buf;
        public byte[]? LastRef = lastRef;
    }

    private static readonly ConditionalWeakTable<GpuSession, SharedLights> SharedLightsBySession = new();

    private sealed record BucketDraw(string? Entries, GpuTextureFormat[] Formats, IReadOnlyDictionary<string, bool>? Conditions);
    private sealed record CulledView(ViewCullFrame Frame, ViewCullState State);

    private readonly GpuSession _session;
    private readonly GeometryPool _geometry;
    private readonly InstancePool _instances;
    private readonly TextureTable _textures;
    private readonly TexturePages _pages;
    private readonly RenderViews _views;
    private readonly IFrameInputs _frame;
    private readonly OpaquePath _path;
    private readonly int _shadowMapSize;
    private readonly float _shadowDistance;
    private readonly Dictionary<string, ShadingModelDefinition> _models = new(StringComparer.Ordinal);
    private readonly ShaderLibraries _libraries = new();
    private readonly IGpuBindGroupLayout _drawLayout;
    private readonly SunShadow _sunShadow;
    private readonly DdgiBindResources _gi;
    private readonly IGpuPipelineLayout _shadedLayout;
    private readonly ClusterCuller _culler;
    private readonly ConditionalWeakTable<ViewContext, CulledView> _culled = new();
    private readonly Dictionary<string, BucketDraw> _drawn;
    private readonly Dictionary<string, CachedPipeline<IGpuRenderPipeline>> _pipelines = new(StringComparer.Ordinal);
    private readonly GrowableBuffer _bases;
    private readonly SharedLights _sharedLights;
    private readonly EnvMapCache _envCache;
    private ShaderSource? _errorColor;
    private int[] _drawOrder = [];
    private int[] _cachedCapacities = [];
    private int _cachedInstancesVersion = -1;
    private int _cachedMaterialsVersion = -1;
    private int _basesTotal;
    private int _primaryTotal;
    private bool _basesDirty = true;

    public MaterialTable Materials { get; }
    public IGpuPipelineLayout RasterLayout { get; }
    public IReadOnlyList<IGpuBindGroupLayout> ShadingLayouts { get; }
    public IViewFeature CullFeature { get; }
    public IViewFeature ShadowFeature { get; }
    public IViewFeature RasterFeature { get; }
    public IViewFeature OutlineFeature { get; }

    public static (uint Width, uint Height) ViewSizeOf(CameraView view) =>
        view.RenderSize ?? ((uint)view.Viewport.Width, (uint)view.Viewport.Height);

    public OpaqueGeometry(OpaqueGeometryOptions options, OpaquePath path)
    {
        _session = options.Session;
        _geometry = options.Geometry;
        _instances = options.Instances;
        _textures = options.Textures;
        _pages = options.Pages;
        _views = options.Views;
        _frame = options.Frame;
        _envCache = EnvMapCache.ForSession(_session, _pages, _textures);
        _path = path;
        _shadowMapSize = options.ShadowMapSize;
        _shadowDistance = options.ShadowDistance;

        _models[BuiltInShadingModels.PositionOnly.Id] = BuiltInShadingModels.PositionOnly;
        foreach (var m in options.Models) _models[m.Id] = m;

        var modelList = _models.Values.ToArray();
        Materials = options.Materials ?? new MaterialTable(modelList, MaterialPasses, _textures);

        _libraries.Add(BuiltInShadingModels.IcicleLibrary);
        _libraries.Add(GeometryPool.Library);
        _libraries.Add(ViewUniform.Library);
        _libraries.Add(InstancePool.Library);
        _libraries.Add(MaterialTable.Library);
        _libraries.Add(_pages.Library);
        foreach (var lib in path.Libraries(modelList)) _libraries.Add(lib);
        _libraries.Add(DrawShaders.BuildLibrary(modelList));
        foreach (var m in modelList)
        {
            _libraries.Add(m.ParamsLibrary);
            _libraries.Add(m.Shader.Library);
        }

        var device = _session.Device;
        var tier = _session.Tier;
        const GpuShaderStage vf = GpuShaderStage.Vertex | GpuShaderStage.Fragment;
        var drawEntries = new List<GpuBindGroupLayoutEntry>
        {
            new() { Binding = 0, Visibility = vf, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform } },
            new() { Binding = 1, Visibility = vf, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
            new() { Binding = 2, Visibility = vf, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
            new() { Binding = 3, Visibility = vf, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
            new() { Binding = 4, Visibility = vf, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
        };
        if (tier == CapabilityTier.T0)
        {
            drawEntries.Add(new GpuBindGroupLayoutEntry
            {
                Binding = 5,
                Visibility = GpuShaderStage.Vertex,
                Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform, HasDynamicOffset = true },
            });
        }
        _drawLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = $"{path.Name}.draw",
            Entries = drawEntries,
        });
        _sunShadow = new SunShadow(_session, $"{path.Name}.shadow", path.ShadowStages);
        _gi = DdgiBinding.GetResources(_session);
        ShadingLayouts = [_pages.Layout, _sunShadow.Layout, _gi.Layout];
        RasterLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_drawLayout, _pages.Layout] });
        _shadedLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_drawLayout, _pages.Layout, _sunShadow.Layout, _gi.Layout] });

        _culler = new ClusterCuller(
            _session,
            _geometry,
            _instances,
            new ClusterCullerPassConfig(
                MaterialPasses.Count,
                PrimaryPass: 0,
                ShadowPass: 1,
                SecondaryPassMask: path.OpaqueEntries is not null ? (1u << 2) : 0u,
                OutlinePass: 3),
            options.VirtualGeometry,
            options.FeedbackSink);

        _drawn = new Dictionary<string, BucketDraw>(StringComparer.Ordinal)
        {
            [PrepassPass.Id] = new(path.Raster.Entries, path.Raster.Targets.Select(kv => kv.Value).ToArray(), path.Raster.Conditions),
            [ShadowPass.Id] = new("icicle_draw::shadow", [], null),
            [OpaquePass.Id] = new(path.OpaqueEntries, [GpuTextureFormat.Rgba16Float], null),
            [OutlinePass.Id] = new("icicle_draw::outline", [GpuTextureFormat.Rgba16Float, GpuTextureFormat.R32Uint], null),
        };

        _bases = new GrowableBuffer(_session, $"{path.Name}.bases", GpuBufferUsage.Uniform | GpuBufferUsage.Storage | GpuBufferUsage.CopyDst);
        _bases.Grow(2 * OffsetAlignment);

        _sharedLights = SharedLightsBySession.GetValue(_session, static s =>
        {
            var buf = new GrowableBuffer(s, PublishedResources.Lights, GpuBufferUsage.Storage | GpuBufferUsage.CopyDst);
            buf.Grow((ulong)SceneLightingResources.EmptyLightsBuffer.Length);
            s.Device.Queue.WriteBuffer(buf.Buffer, 0, SceneLightingResources.EmptyLightsBuffer);
            return new SharedLights(buf, SceneLightingResources.EmptyLightsBuffer);
        });

        CullFeature = new DelegateViewFeature(
            path.Features.Cull,
            publishes:
            [
                PublishedResources.View,
                PublishedResources.Lights,
                PublishedResources.GeometryPool,
                PublishedResources.InstancePool,
                PublishedResources.PrevWorlds,
                PublishedResources.Materials,
                PublishedResources.TexturePages,
                PublishedResources.DrawBuckets,
                PublishedResources.VisibleClusters,
            ],
            setup: SetupCull);

        ShadowFeature = new DelegateViewFeature(
            path.Features.Shadow,
            after: [path.Features.Cull],
            publishes: [PublishedResources.ShadowMap],
            setup: SetupShadow);

        RasterFeature = new DelegateViewFeature(
            path.Features.Raster,
            after: [path.Features.Shadow],
            publishes: [.. path.Raster.Targets.Select(kv => kv.Key), PublishedResources.SceneDepth, PublishedResources.Hzb],
            setup: SetupRaster);

        OutlineFeature = new DelegateViewFeature(
            path.Features.Outline,
            after: [path.Features.Shade],
            before: ["icicle.tonemap"],
            setup: SetupOutline);
    }

    public ViewMode GetViewMode(string viewId) => _views.ModeOf(viewId);

    public ShaderSource Link(
        string root,
        IReadOnlyDictionary<string, bool>? conditions = null,
        IReadOnlyDictionary<string, int>? constants = null) =>
        _libraries.Link(root, _session.Tier, _session.Device.Features, conditions, constants ?? DrawShaders.DrawConstants);

    public ShaderSource LinkModel(
        string module,
        string modelId,
        IReadOnlyList<string>? switches = null,
        IReadOnlyDictionary<string, bool>? conditions = null,
        IReadOnlyDictionary<string, int>? constants = null)
    {
        var model = _models[modelId];
        var snake = MaterialSchema.SnakeCase(modelId);
        var merged = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (conditions is not null)
        {
            foreach (var (k, v) in conditions) merged[k] = v;
        }
        foreach (var sw in model.Switches)
            merged[$"{snake}_{MaterialSchema.SnakeCase(sw)}"] = switches is not null && switches.Contains(sw, StringComparer.Ordinal);
        return Link($"{module}::{snake}", merged, constants);
    }

    private static bool IsShaded(string passId) =>
        passId == OpaquePass.Id || passId == OutlinePass.Id;

    private static string ShortPassName(string featureId) =>
        featureId.StartsWith("icicle.", StringComparison.Ordinal) ? featureId[7..] : featureId;

    private CachedPipeline<IGpuRenderPipeline>? PipelineOf(DrawBucketSpec spec)
    {
        if (!_drawn.TryGetValue(spec.PassId, out var bd) || bd.Entries is null) return null;
        var key = $"{_path.KeyPrefix}{spec.Key}";
        if (_pipelines.TryGetValue(key, out var cached)) return cached;

        var isOpaque = spec.PassId == OpaquePass.Id;
        var isOutline = spec.PassId == OutlinePass.Id;
        if (isOpaque) _errorColor ??= LinkModel(bd.Entries, BuiltInShadingModels.PositionOnly.Id);

        var targets = new GpuColorTargetState[bd.Formats.Length];
        for (var i = 0; i < bd.Formats.Length; i++) targets[i] = new GpuColorTargetState { Format = bd.Formats[i] };

        cached = _session.Pipelines.Render(
            $"{key}/{_session.Tier}",
            new RenderPipelineRequest(
                () =>
                {
                    var cond = new Dictionary<string, bool>(StringComparer.Ordinal);
                    if (bd.Conditions is not null)
                    {
                        foreach (var (k, v) in bd.Conditions) cond[k] = v;
                    }
                    cond["icicle_alpha_mask"] = spec.AlphaMode == AlphaMode.Mask;
                    return LinkModel(bd.Entries, spec.ModelId, spec.Switches, cond);
                },
                new RenderPipelineState
                {
                    Label = key,
                    Layout = IsShaded(spec.PassId) ? _shadedLayout : RasterLayout,
                    Vertex = new VertexStageState { EntryPoint = "vs" },
                    Fragment = new FragmentStageState { EntryPoint = "fs", Targets = targets },
                    Primitive = new GpuPrimitiveState
                    {
                        CullMode = isOutline ? GpuCullMode.Front : spec.DoubleSided ? GpuCullMode.None : GpuCullMode.Back,
                    },
                    DepthStencil = new GpuDepthStencilState
                    {
                        Format = GpuTextureFormat.Depth32Float,
                        DepthWriteEnabled = !isOpaque,
                        DepthCompare = isOpaque
                            ? GpuCompareFunction.Equal
                            : isOutline
                                ? GpuCompareFunction.GreaterEqual
                                : GpuCompareFunction.Greater,
                    },
                },
                Fallback: isOpaque ? _errorColor : null));
        _pipelines[key] = cached;
        return cached;
    }

    private int[] Capacities()
    {
        if (_instances.ClustersVersion == _cachedInstancesVersion && Materials.BucketsVersion == _cachedMaterialsVersion)
            return _cachedCapacities;

        uint drawnMask = 0u;
        for (var p = 0; p < MaterialPasses.Count; p++)
        {
            if (_drawn.TryGetValue(MaterialPasses[p].Id, out var bd) && bd.Entries is not null)
                drawnMask |= 1u << p;
        }
        var room = new int[Materials.DrawBuckets.Count];
        _instances.ForEachMaterialClusters((slot, clusters) =>
        {
            for (var p = 0; p < MaterialPasses.Count; p++)
            {
                if (((drawnMask >> p) & 1u) == 0u) continue;
                if (Materials.DrawBucketOf(slot, p) is int b)
                    room[b] += clusters;
            }
        });
        _cachedCapacities = room;
        _cachedInstancesVersion = _instances.ClustersVersion;
        _cachedMaterialsVersion = Materials.BucketsVersion;
        _basesDirty = true;
        return room;
    }

    private void WriteBases()
    {
        var specs = Materials.DrawBucketSpecs;
        var count = specs.Count;
        if (count != _drawOrder.Length)
        {
            var groups = new List<(CachedPipeline<IGpuRenderPipeline>? Pipe, List<int> Buckets)>();
            for (var b = 0; b < count; b++)
            {
                var pipe = PipelineOf(specs[b]);
                var found = -1;
                for (var g = 0; g < groups.Count; g++)
                {
                    if (ReferenceEquals(groups[g].Pipe, pipe)) { found = g; break; }
                }
                if (found < 0) groups.Add((pipe, [b]));
                else groups[found].Buckets.Add(b);
            }
            var order = new int[count];
            var pos = 0;
            foreach (var (_, list) in groups)
            {
                foreach (var b in list) order[pos++] = b;
            }
            _drawOrder = order;
            _basesDirty = true;
        }

        var room = Capacities();
        if (!_basesDirty) return;

        var size = OffsetAlignment * Math.Max(2, count * 2);
        if (_bases.Size < (ulong)size) _bases.Grow((ulong)size);
        var words = new uint[size / 4];
        const int stride = OffsetAlignment / 4;
        uint total = 0;
        uint primary = 0;
        for (var b = 0; b < count; b++)
        {
            words[stride * b] = total;
            total += (uint)room[b];
        }
        for (var b = 0; b < count; b++)
        {
            words[stride * (count + b)] = total;
            if (specs[b].PassId == PrepassPass.Id)
            {
                primary += (uint)room[b];
                total += (uint)room[b];
            }
        }
        for (var slot = 0; slot < _drawOrder.Length; slot++)
        {
            var b = _drawOrder[slot];
            words[stride * b + 1] = (uint)slot;
            words[stride * (count + b) + 1] = (uint)(count + slot);
        }
        _session.Device.Queue.WriteBuffer(_bases.Buffer, 0, MemoryMarshal.AsBytes(words.AsSpan()));
        _basesTotal = (int)total;
        _primaryTotal = (int)primary;
        _basesDirty = false;
    }

    private ViewMatrices MatricesOf(CameraView view) =>
        ViewUniform.ComputeMatrices(view, _frame.Lighting.SunDirection, _frame.ShadowDistance ?? _shadowDistance, _shadowMapSize);

    private void SetupCull(IGraphBuilder graph, ViewContext context)
    {
        var view = CameraView.FromContext(context);
        WriteBases();
        var lighting = _frame.Lighting;
        var matrices = MatricesOf(view);
        uint envHandle = 0u;
        float envMaxMip = 0f;
        float envIntensity = 0f;
        if (_frame.Sky is { } sky)
        {
            (envHandle, envMaxMip, envIntensity) = _envCache.Resolve(sky, lighting);
        }
        else
        {
            _envCache.Release();
        }
        var uniforms = graph.UploadBuffer(
            PublishedResources.View,
            ViewUniform.Pack(
                view,
                matrices,
                lighting,
                GetViewMode(view.Id),
                _frame.Time,
                skipShadow: !_frame.CastShadows,
                envTextureHandle: envHandle,
                envMaxMip: envMaxMip,
                envIntensity: envIntensity));

        var lightsSrc = _frame.Lights ?? SceneLightingResources.EmptyLightsBuffer;
        if (!ReferenceEquals(lightsSrc, _sharedLights.LastRef))
        {
            if (_sharedLights.Buffer.Size < (ulong)lightsSrc.Length)
                _sharedLights.Buffer.Grow((ulong)lightsSrc.Length);
            _session.Device.Queue.WriteBuffer(_sharedLights.Buffer.Buffer, 0, lightsSrc);
            _sharedLights.LastRef = lightsSrc;
        }
        var lightsBuf = graph.ImportBuffer(PublishedResources.Lights, _sharedLights.Buffer.Buffer);
        var geomBuf = graph.ImportBuffer(PublishedResources.GeometryPool, _geometry.Buffer);
        var instBuf = graph.ImportBuffer(PublishedResources.InstancePool, _instances.Upload(_session));
        var matBuf = graph.ImportBuffer(PublishedResources.Materials, Materials.Upload(_session));
        var (w, h) = ViewSizeOf(view);

        var cullFrame = new ViewCullFrame
        {
            ViewId = view.Id,
            Width = w,
            Height = h,
            ViewFromWorld = matrices.ViewFromWorld,
            Projection = view.Projection,
            CameraPos = [view.Transform[3], view.Transform[7], view.Transform[11]],
            CameraPlanes = matrices.CameraPlanes,
            ShadowPlanes = matrices.ShadowPlanes,
            ShadowTexel = matrices.Cascade.Texel,
            SunDirection = lighting.SunDirection,
            BucketCount = _drawOrder.Length,
            TotalCapacity = _basesTotal,
            PrimaryCapacity = _primaryTotal,
            BasesBuffer = _bases.Buffer,
            InstanceBuffer = instBuf,
            MaterialBuffer = matBuf,
            GeometryBuffer = geomBuf,
        };
        var state = _culler.SetupPass1(graph, cullFrame);
        _culled.AddOrUpdate(context, new CulledView(cullFrame, state));

        graph.Publish(PublishedResources.View, uniforms);
        graph.Publish(PublishedResources.Lights, lightsBuf);
        graph.Publish(PublishedResources.GeometryPool, geomBuf);
        graph.Publish(PublishedResources.InstancePool, instBuf);
        graph.Publish(PublishedResources.PrevWorlds, state.PrevWorlds);
        graph.Publish(PublishedResources.Materials, matBuf);
        graph.Publish(PublishedResources.TexturePages, graph.ImportBuffer(PublishedResources.TexturePages, _textures.Upload(_session)));
        graph.Publish(PublishedResources.DrawBuckets, state.Draws);
        graph.Publish(PublishedResources.VisibleClusters, state.Visible);
    }

    private List<int> SampledImages(ViewContext context, MaterialPass pass)
    {
        var result = new List<int>();
        if (Materials.Images.Count == 0) return result;
        var passIndex = -1;
        for (var i = 0; i < MaterialPasses.Count; i++)
        {
            if (ReferenceEquals(MaterialPasses[i], pass) || MaterialPasses[i].Id == pass.Id) { passIndex = i; break; }
        }
        if (passIndex < 0) return result;

        var samplingSlots = new HashSet<int>();
        foreach (var (slot, _) in Materials.Images)
        {
            if (Materials.DrawBucketOf(slot, passIndex) is int b && !Materials.DrawBucketSpecs[b].PositionOnly)
                samplingSlots.Add(slot);
        }
        if (samplingSlots.Count == 0) return result;

        var matrices = MatricesOf(CameraView.FromContext(context));
        var planes = pass.Id == ShadowPass.Id ? matrices.ShadowPlanes : matrices.CameraPlanes;
        foreach (var slot in _instances.MaterialsInside(planes, samplingSlots))
        {
            if (Materials.Images.TryGetValue(slot, out var imgs)) result.AddRange(imgs);
        }
        return result;
    }

    public ShadingBinding ShadingOf(IGraphBuilder graph, ViewContext context, MaterialPass pass)
    {
        var table = graph.Published<GraphBuffer>(PublishedResources.TexturePages);
        var reads = new List<GraphAccess> { GraphAccess.Read(table, GraphBufferUsage.Storage) };
        reads.AddRange(ImageTargets.ImageReads(
            graph,
            context.Id,
            SampledImages(context, pass),
            _views.Views,
            _views.Targets.Images,
            _textures.HandleOf));

        if (!IsShaded(pass.Id))
        {
            return new ShadingBinding(reads, (enc, r) => enc.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(table))));
        }

        var map = graph.Published<GraphTexture>(PublishedResources.ShadowMap);
        var lights = graph.TryPublished<GraphBuffer>(PublishedResources.Lights);
        var giBind = DdgiBinding.GraphBinding(graph, _session.Device, _gi, $"{_path.Name}.ddgi");
        reads.Add(GraphAccess.Read(map, GraphTextureUsage.Sampled));
        if (lights is { } lb) reads.Add(GraphAccess.Read(lb, GraphBufferUsage.Storage));
        reads.AddRange(giBind.Reads);

        return new ShadingBinding(reads, (enc, r) =>
        {
            enc.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(table)));
            enc.SetBindGroup(2, _sunShadow.CreateBindGroup(r, map, lights));
            enc.SetBindGroup(3, giBind.BindGroup(r));
        });
    }

    public ComputeShadingBinding ShadingComputeOf(IGraphBuilder graph, ViewContext context)
    {
        var table = graph.Published<GraphBuffer>(PublishedResources.TexturePages);
        var map = graph.Published<GraphTexture>(PublishedResources.ShadowMap);
        var lights = graph.TryPublished<GraphBuffer>(PublishedResources.Lights);
        var giBind = DdgiBinding.GraphBinding(graph, _session.Device, _gi, $"{_path.Name}.ddgi");
        var reads = new List<GraphAccess> { GraphAccess.Read(table, GraphBufferUsage.Storage) };
        reads.AddRange(ImageTargets.ImageReads(
            graph,
            context.Id,
            SampledImages(context, OpaquePass),
            _views.Views,
            _views.Targets.Images,
            _textures.HandleOf));
        reads.Add(GraphAccess.Read(map, GraphTextureUsage.Sampled));
        if (lights is { } lb) reads.Add(GraphAccess.Read(lb, GraphBufferUsage.Storage));
        reads.AddRange(giBind.Reads);
        return new ComputeShadingBinding(reads, (enc, r) =>
        {
            enc.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(table)));
            enc.SetBindGroup(2, _sunShadow.CreateBindGroup(r, map, lights));
            enc.SetBindGroup(3, giBind.BindGroup(r));
        });
    }

    public void Draw(
        IGraphBuilder graph,
        ViewContext context,
        string name,
        MaterialPass pass,
        GraphTexture depth,
        IReadOnlyList<GraphTexture>? color = null,
        CachedPipeline<IGpuRenderPipeline>? pipelineOverride = null,
        bool revealed = false)
    {
        var viewBuf = graph.Published<GraphBuffer>(PublishedResources.View);
        var geomBuf = graph.Published<GraphBuffer>(PublishedResources.GeometryPool);
        var instBuf = graph.Published<GraphBuffer>(PublishedResources.InstancePool);
        var matBuf = graph.Published<GraphBuffer>(PublishedResources.Materials);
        var visBuf = graph.Published<GraphBuffer>(PublishedResources.VisibleClusters);
        var drawsBuf = graph.Published<GraphBuffer>(PublishedResources.DrawBuckets);
        var tier = _session.Tier;
        GraphBuffer? offsetsBuf = tier == CapabilityTier.T0 ? graph.ImportBuffer($"{name}.bases", _bases.Buffer) : null;
        var shading = ShadingOf(graph, context, pass);

        var reads = new List<GraphAccess>
        {
            GraphAccess.Read(viewBuf, GraphBufferUsage.Uniform),
            GraphAccess.Read(geomBuf, GraphBufferUsage.Storage),
            GraphAccess.Read(instBuf, GraphBufferUsage.Storage),
            GraphAccess.Read(matBuf, GraphBufferUsage.Storage),
            GraphAccess.Read(visBuf, GraphBufferUsage.Storage),
            GraphAccess.Read(drawsBuf, GraphBufferUsage.Indirect),
        };
        if (offsetsBuf is { } ob) reads.Add(GraphAccess.Read(ob, GraphBufferUsage.Uniform));
        reads.AddRange(shading.Reads);

        var device = _session.Device;
        graph.RasterPass(
            name,
            new RasterPassDeclaration { Color = color, Depth = depth, Reads = reads },
            (enc, r) =>
            {
                var bgEntries = new List<GpuBindGroupEntry>
                {
                    GpuBindGroupEntry.FromBuffer(0, r.Buffer(viewBuf)),
                    GpuBindGroupEntry.FromBuffer(1, r.Buffer(geomBuf)),
                    GpuBindGroupEntry.FromBuffer(2, r.Buffer(instBuf)),
                    GpuBindGroupEntry.FromBuffer(3, r.Buffer(matBuf)),
                    GpuBindGroupEntry.FromBuffer(4, r.Buffer(visBuf)),
                };
                if (offsetsBuf is { } ob2)
                    bgEntries.Add(GpuBindGroupEntry.FromBuffer(5, r.Buffer(ob2), 0, 16));
                var group0 = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor { Layout = _drawLayout, Entries = bgEntries }));
                shading.Bind(enc, r);

                var order = _drawOrder;
                var specs = Materials.DrawBucketSpecs;
                var first = revealed ? order.Length : 0;
                var ready = new IGpuRenderPipeline?[order.Length];
                for (var s = 0; s < order.Length; s++)
                {
                    var spec = specs[order[s]];
                    if (spec.PassId == pass.Id)
                        ready[s] = (pipelineOverride ?? PipelineOf(spec))?.Pipeline;
                }

                Span<uint> dynOff = stackalloc uint[1];
                for (var slot = 0; slot < order.Length;)
                {
                    var cur = ready[slot];
                    if (cur is null) { slot++; continue; }
                    var count = 1;
                    while (tier == CapabilityTier.T2 && slot + count < order.Length && ReferenceEquals(ready[slot + count], cur))
                        count++;
                    for (var k = 0; k < count; k++) r.DrawBucket(specs[order[slot + k]].Key);
                    enc.SetPipeline(cur);
                    if (offsetsBuf is not null)
                    {
                        dynOff[0] = (uint)(OffsetAlignment * (first + order[slot]));
                        enc.SetBindGroup(0, group0, dynOff);
                    }
                    else
                    {
                        enc.SetBindGroup(0, group0);
                    }
                    _session.MultiDrawIndirect(enc, r.Buffer(drawsBuf), (ulong)(16 * (first + slot)), (uint)count);
                    slot += count;
                }
            });
    }

    private void SetupShadow(IGraphBuilder graph, ViewContext context)
    {
        var depth = graph.CreateTexture(PublishedResources.ShadowMap, new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.Depth32Float,
            Size = [(uint)_shadowMapSize, (uint)_shadowMapSize],
            ClearDepth = 0f,
        });
        var name = ShortPassName(_path.Features.Shadow);
        if (!_frame.CastShadows)
            graph.RasterPass(name, new RasterPassDeclaration { Depth = depth }, static (_, _) => { });
        else
            Draw(graph, context, name, ShadowPass, depth);
        graph.Publish(PublishedResources.ShadowMap, depth);
    }

    private void SetupRaster(IGraphBuilder graph, ViewContext context)
    {
        var (w, h) = ViewSizeOf(CameraView.FromContext(context));
        uint[] size = [w, h];
        var depth = graph.CreateTexture(PublishedResources.SceneDepth, new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.Depth32Float,
            Size = size,
            ClearDepth = 0f,
        });
        var targets = new (string Name, GraphTexture Tex)[_path.Raster.Targets.Count];
        var colorList = new GraphTexture[targets.Length];
        for (var i = 0; i < targets.Length; i++)
        {
            var kv = _path.Raster.Targets[i];
            var tex = graph.CreateTexture(kv.Key, new GraphTextureDescriptor { Format = kv.Value, Size = size });
            targets[i] = (kv.Key, tex);
            colorList[i] = tex;
        }
        var name = ShortPassName(_path.Features.Raster);
        Draw(graph, context, name, PrepassPass, depth, colorList);
        if (_culled.TryGetValue(context, out var pass1))
        {
            _culler.SetupMidHzbAndPass2(graph, pass1.Frame, pass1.State, depth);
            Draw(graph, context, $"{name}_pass2", PrepassPass, depth, colorList, revealed: true);
            _culler.SetupFinalHzb(graph, pass1.State, depth);
            graph.Publish(PublishedResources.Hzb, pass1.State.CurrentHzb);
        }
        foreach (var (tName, tTex) in targets) graph.Publish(tName, tTex);
        graph.Publish(PublishedResources.SceneDepth, depth);
    }

    private void SetupOutline(IGraphBuilder graph, ViewContext context)
    {
        if (GetViewMode(context.Id) == ViewMode.Wireframe) return;
        Draw(
            graph,
            context,
            ShortPassName(_path.Features.Outline),
            OutlinePass,
            graph.Published<GraphTexture>(PublishedResources.SceneDepth),
            [
                graph.Published<GraphTexture>(PublishedResources.SceneColor),
                graph.Published<GraphTexture>(PublishedResources.SceneId),
            ]);
    }

    public DrawBucketState[] GetDrawBuckets()
    {
        var room = Capacities();
        var list = new List<DrawBucketState>(Materials.DrawBucketSpecs.Count);
        for (var b = 0; b < Materials.DrawBucketSpecs.Count; b++)
        {
            var spec = Materials.DrawBucketSpecs[b];
            var pipe = PipelineOf(spec);
            if (pipe is null) continue;
            list.Add(new DrawBucketState(spec.Key, pipe.Status, pipe.Diagnostics, b < room.Length ? room[b] : 0));
        }
        return [.. list];
    }

    public Task<ClusterStats> ReadClusterStatsAsync(string viewId) => _culler.ReadStatsAsync(viewId);
    public Task<uint[]> ReadPageFeedbackAsync(string viewId) => _culler.ReadPageFeedbackAsync(viewId);

    public async Task ReadyAsync()
    {
        GetDrawBuckets();
        await _culler.ReadyAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        _culler.Dispose();
        _bases.Dispose();
        _sunShadow.Dispose();
        _drawLayout.Dispose();
        RasterLayout.Dispose();
        _shadedLayout.Dispose();
    }
}

internal sealed class DelegateViewFeature(
    string id,
    Action<IGraphBuilder, ViewContext> setup,
    IReadOnlyList<string>? before = null,
    IReadOnlyList<string>? after = null,
    IReadOnlyList<string>? publishes = null) : IViewFeature
{
    public string Id { get; } = id;
    public IReadOnlyList<string>? Before { get; } = before;
    public IReadOnlyList<string>? After { get; } = after;
    public IReadOnlyList<string>? Publishes { get; } = publishes;
    public void Setup(IGraphBuilder graph, ViewContext view) => setup(graph, view);
}

internal sealed class DelegateFrameFeature(
    string id,
    Action<IGraphBuilder> setup,
    IReadOnlyList<string>? before = null,
    IReadOnlyList<string>? after = null,
    IReadOnlyList<string>? publishes = null) : IFrameFeature
{
    public string Id { get; } = id;
    public IReadOnlyList<string>? Before { get; } = before;
    public IReadOnlyList<string>? After { get; } = after;
    public IReadOnlyList<string>? Publishes { get; } = publishes;
    public void Setup(IGraphBuilder graph) => setup(graph);
}
