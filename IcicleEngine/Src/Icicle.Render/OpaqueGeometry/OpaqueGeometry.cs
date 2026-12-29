using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Deform;
using Icicle.Render.Decals;
using Icicle.Render.Extract;
using Icicle.Render.Features;
using Icicle.Render.Fog;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;
using Icicle.Render.VisibilityBuffer;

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
    /// <summary>How the sun casts shadows where the scene has no Directional Light.</summary>
    public SunShadowSettings SunShadow { get; init; } = new();
    public VirtualGeometryOptions? VirtualGeometry { get; init; }
    public IPageFeedbackSink? FeedbackSink { get; init; }
}

public sealed record OpaquePathFeatures(
    string Cull,
    string Shadow,
    string Raster,
    string Shade,
    string Outline,
    string Transparent);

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
    /// <summary>Whether the sun's shadow can have <see cref="SunPages"/>: the depth of the scene is known before anything looks shadows up.</summary>
    public bool ShadowPages { get; init; }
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
    public static readonly MaterialPass TransparentPass = new() { Id = "icicle.transparent", AlphaModes = AlphaModeMask.Blend };

    public static readonly IReadOnlyList<MaterialPass> MaterialPasses = [PrepassPass, ShadowPass, OpaquePass, OutlinePass, TransparentPass];

    private const int OffsetAlignment = 256;
    private const int ShadowPassIndex = 1;
    private const int TransparentPassIndex = 4;
    private const int LocalShadowViewStride = (ViewUniform.Bytes + OffsetAlignment - 1) / OffsetAlignment * OffsetAlignment;
    private const GpuTextureFormat SurfaceFormat = GpuTextureFormat.Rgba32Uint;

    private static readonly GpuBlendState PremulBlend = new()
    {
        Color = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha),
        Alpha = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha),
    };

    private static readonly GpuBlendState AdditiveBlend = new()
    {
        Color = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.One),
        Alpha = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.Zero, GpuBlendFactor.One),
    };

    private static readonly GpuBlendState ReactiveMaxBlend = new()
    {
        Color = new GpuBlendComponent(GpuBlendOperation.Max, GpuBlendFactor.One, GpuBlendFactor.One),
        Alpha = new GpuBlendComponent(GpuBlendOperation.Max, GpuBlendFactor.One, GpuBlendFactor.One),
    };

    private readonly record struct SortedTransparent(InstancePick Pick, int Bucket, float ViewZ);
    private readonly record struct ShadowCandidate(InstancePick Pick, int Bucket);
    private readonly record struct LocalShadowTilePlan(LocalShadowAtlas.Tile Tile, Range Runs);

    /// <summary>The <c>@group(0)</c> of a geometry draw: a View, the pools, the (slot, cluster) pairs, and on T0 where in them to start.</summary>
    private readonly record struct DrawInputs(
        GraphBuffer View, GraphBuffer Geometry, GraphBuffer Instances, GraphBuffer Materials, GraphBuffer Visible, GraphBuffer? Bucket)
    {
        public static DrawInputs Of(IGraphBuilder graph, GraphBuffer view, GraphBuffer visible, GraphBuffer? bucket) => new(
            view,
            graph.Published<GraphBuffer>(PublishedResources.GeometryPool),
            graph.Published<GraphBuffer>(PublishedResources.InstancePool),
            graph.Published<GraphBuffer>(PublishedResources.Materials),
            visible,
            bucket);

        public List<GraphAccess> Reads()
        {
            List<GraphAccess> reads =
            [
                GraphAccess.Read(View, GraphBufferUsage.Uniform),
                GraphAccess.Read(Geometry, GraphBufferUsage.Storage),
                GraphAccess.Read(Instances, GraphBufferUsage.Storage),
                GraphAccess.Read(Materials, GraphBufferUsage.Storage),
                GraphAccess.Read(Visible, GraphBufferUsage.Storage),
            ];
            if (Bucket is { } bucket) reads.Add(GraphAccess.Read(bucket, GraphBufferUsage.Uniform));
            return reads;
        }

        public IGpuBindGroup Bind(IGpuDevice device, IGpuBindGroupLayout layout, IPassResources r, params ReadOnlySpan<GpuBindGroupEntry> more)
        {
            List<GpuBindGroupEntry> entries =
            [
                GpuBindGroupEntry.FromBuffer(0, r.Buffer(View), 0, ViewUniform.Bytes),
                GpuBindGroupEntry.FromBuffer(1, r.Buffer(Geometry)),
                GpuBindGroupEntry.FromBuffer(2, r.Buffer(Instances)),
                GpuBindGroupEntry.FromBuffer(3, r.Buffer(Materials)),
                GpuBindGroupEntry.FromBuffer(4, r.Buffer(Visible)),
            ];
            if (Bucket is { } bucket) entries.Add(GpuBindGroupEntry.FromBuffer(5, r.Buffer(bucket), 0, 16));
            entries.AddRange(more);
            return r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor { Layout = layout, Entries = entries }));
        }
    }

    private sealed class SharedLights(GrowableBuffer buf, byte[]? lastRef) : IDisposable
    {
        public readonly GrowableBuffer Buffer = buf;
        public byte[]? LastRef = lastRef;
        public void Dispose() => Buffer.Dispose();
    }

    private static readonly SharedKey<SharedLights> SharedLightsKey = new(static s =>
    {
        var buf = new GrowableBuffer(s, PublishedResources.Lights, GpuBufferUsage.Storage | GpuBufferUsage.CopyDst);
        buf.Grow((ulong)SceneLightingResources.EmptyLightsBuffer.Length);
        s.Device.Queue.WriteBuffer(buf.Buffer, 0, SceneLightingResources.EmptyLightsBuffer);
        return new SharedLights(buf, SceneLightingResources.EmptyLightsBuffer);
    });

    private sealed record BucketDraw(string? Entries, GpuTextureFormat[] Formats, IReadOnlyDictionary<string, bool>? Conditions);

    /// <summary>The visibility buffer that <see cref="TextureFeedback"/> looks at on a path that has none of its own.</summary>
    private static readonly BucketDraw FeedbackDraw = new(
        "icicle_draw::vis_raster", [GpuTextureFormat.R32Uint], new Dictionary<string, bool>(StringComparer.Ordinal) { ["icicle_vis_id"] = true });
    private static readonly Dictionary<string, bool> FeedbackConditions = new(StringComparer.Ordinal) { [TexturePages.FeedbackCondition] = true };

    private sealed record CulledView(ViewCullFrame Frame, ViewCullState State, ViewMatrices Matrices, SunPages? Pages, GraphTexture? PageMap, bool Air);

    private readonly GpuSession _session;
    private readonly GeometryPool _geometry;
    private readonly InstancePool _instances;
    private readonly TextureTable _textures;
    private readonly TexturePages _pages;
    private readonly RenderViews _views;
    private readonly IFrameInputs _frame;
    private readonly OpaquePath _path;
    private readonly int _shadowMapSize;
    private readonly SunShadowSettings _defaultSunShadow;
    private readonly Dictionary<string, ShadingModelDefinition> _models = new(StringComparer.Ordinal);
    private readonly ShaderLibraries _libraries = new();
    private readonly IGpuBindGroupLayout _drawLayout;
    private readonly SunShadow _sunShadow;
    private readonly DdgiBindResources _gi;
    private readonly IGpuPipelineLayout _shadedLayout;
    private readonly IGpuBindGroupLayout _transparentDrawLayout;
    private readonly IGpuPipelineLayout _transparentLayout;
    private readonly IGpuBindGroupLayout _glassDrawLayout;
    private readonly IGpuPipelineLayout _glassLayout;
    private readonly ClusterCuller _culler;
    private readonly TextureFeedback _feedback;
    private readonly VirtualShadow? _virtual;
    private readonly IGpuBindGroupLayout? _pageDrawLayout;
    private readonly IGpuPipelineLayout? _pageRasterLayout;
    private readonly ConditionalWeakTable<ViewContext, CulledView> _culled = new();
    private readonly Dictionary<string, BucketDraw> _drawn;
    private readonly Dictionary<string, CachedPipeline<IGpuRenderPipeline>> _pipelines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedPipeline<IGpuRenderPipeline>> _localShadowPipelines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedPipeline<IGpuRenderPipeline>> _pagePipelines = new(StringComparer.Ordinal);
    private readonly GrowableBuffer _bases;
    private readonly IGpuBuffer? _zeroBucket;
    private readonly SharedLights _sharedLights;
    private readonly EnvMapCache _envCache;
    private readonly List<(int Slot, int Bucket)> _transparentSlots = [];
    private readonly List<SortedTransparent> _sortedTransparent = [];
    private readonly List<ShadowCandidate> _shadowCandidates = [];
    private readonly List<ShadowCandidate> _casterCandidates = [];
    private readonly List<ShadowCandidate> _tileSurviving = [];
    private readonly List<LocalShadowTilePlan> _localShadowPlans = [];
    private readonly List<LocalShadowAtlas.Tile> _localShadowTiles = [];
    private readonly PickedDraws _picked = new();
    private readonly PickedDraws _pickedGlass = new();
    private IGpuBindGroupLayout? _localShadowDrawLayout;
    private IGpuPipelineLayout? _localShadowRasterLayout;
    private readonly byte[] _decalBlock = new byte[DecalTiles.Bytes];
    private readonly float[] _localShadowUniforms = new float[LocalShadowAtlas.UniformBytes / 4];
    private float[] _localShadowViewsScratch = [];
    private ShaderSource? _errorColor;
    private int[] _drawOrder = [];
    private int[] _shadowOrder = [];
    private readonly List<(int Bucket, CachedPipeline<IGpuRenderPipeline> Pipe)> _pendingOpaque = [];
    private int[] _cachedCapacities = [];
    private int _cachedInstancesVersion = -1;
    private int _cachedMaterialsVersion = -1;
    private int _basesTotal;
    private int _primaryTotal;
    private int _transparentTotal;
    private int _shadowLists = 1;
    private bool _basesDirty = true;
    private bool _drawsSurfaces;

    public MaterialTable Materials { get; }
    public IGpuPipelineLayout RasterLayout { get; }
    public IReadOnlyList<IGpuBindGroupLayout> ShadingLayouts { get; }
    public IViewFeature CullFeature { get; }
    public IViewFeature ShadowFeature { get; }
    public IViewFeature RasterFeature { get; }
    public IViewFeature OutlineFeature { get; }
    public IViewFeature TransparentFeature { get; }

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
        _defaultSunShadow = options.SunShadow;

        _models[BuiltInShadingModels.PositionOnly.Id] = BuiltInShadingModels.PositionOnly;
        foreach (var m in options.Models) _models[m.Id] = m;

        var modelList = _models.Values.ToArray();
        Materials = options.Materials ?? new MaterialTable(modelList, MaterialPasses, _textures);
        _instances.IsTransparentMaterial = mat => Materials.DrawBucketOf(mat, TransparentPassIndex) is not null;

        _libraries.Add(BuiltInShadingModels.IcicleLibrary);
        _libraries.Add(GeometryPool.Library);
        _libraries.Add(ViewUniform.Library);
        _libraries.Add(InstancePool.Library);
        _libraries.Add(MaterialTable.Library);
        _libraries.Add(_pages.Library);
        _libraries.Add(Barycentrics.Library);
        foreach (var lib in path.Libraries(modelList)) _libraries.Add(lib);
        _libraries.Add(DrawShaders.BuildLibrary(modelList));
        _libraries.Add(VirtualShadow.Library);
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
        GpuBindGroupLayoutEntry[] transparentEntries =
        [
            .. drawEntries,
            new() { Binding = 6, Visibility = GpuShaderStage.Fragment, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float, ViewDimension = GpuTextureViewDimension.D2Array } },
            new() { Binding = 7, Visibility = GpuShaderStage.Fragment, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering } },
        ];
        _transparentDrawLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor { Label = $"{path.Name}.transparentDraw", Entries = transparentEntries });
        _glassDrawLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = $"{path.Name}.glassDraw",
            Entries =
            [
                .. transparentEntries,
                new() { Binding = 8, Visibility = GpuShaderStage.Fragment, Texture = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Float } },
                new() { Binding = 9, Visibility = GpuShaderStage.Fragment, Sampler = new GpuSamplerBindingLayout { Type = GpuSamplerBindingType.Filtering } },
            ],
        });
        _sunShadow = new SunShadow(_session, $"{path.Name}.shadow", path.ShadowStages);
        _gi = DdgiBinding.GetResources(_session);
        ShadingLayouts = [_pages.Layout, _sunShadow.Layout, _gi.Layout];
        RasterLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_drawLayout, _pages.Layout] });
        _shadedLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_drawLayout, _pages.Layout, _sunShadow.Layout, _gi.Layout] });
        _transparentLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_transparentDrawLayout, _pages.Layout, _sunShadow.Layout, _gi.Layout] });
        _glassLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_glassDrawLayout, _pages.Layout, _sunShadow.Layout, _gi.Layout] });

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

        if (path.ShadowPages && VirtualShadow.Fits(_session, _shadowMapSize))
        {
            _virtual = new VirtualShadow(_session, _geometry, _instances, options.VirtualGeometry ?? new(), _shadowMapSize);
            _pageDrawLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
            {
                Label = $"{path.Name}.shadowPageDraw",
                Entries =
                [
                    .. drawEntries,
                    new() { Binding = 6, Visibility = GpuShaderStage.Vertex, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
                ],
            });
            _pageRasterLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_pageDrawLayout, _pages.Layout] });
        }

        _feedback = new TextureFeedback(
            _session,
            _pages,
            _textures,
            Materials,
            bin => LinkModel("icicle_draw::sampled_pages", bin.ModelId, bin.Switches, FeedbackConditions, VisibilityBufferRenderer.ResolveConstants));

        _drawn = new Dictionary<string, BucketDraw>(StringComparer.Ordinal)
        {
            [PrepassPass.Id] = new(path.Raster.Entries, path.Raster.Targets.Select(kv => kv.Value).ToArray(), path.Raster.Conditions),
            [ShadowPass.Id] = new("icicle_draw::shadow", [], null),
            [OpaquePass.Id] = new(path.OpaqueEntries, [GpuTextureFormat.Rgba16Float], null),
            [OutlinePass.Id] = new("icicle_draw::outline", [GpuTextureFormat.Rgba16Float, GpuTextureFormat.R32Uint], null),
            [TransparentPass.Id] = new("icicle_draw::transparent", [GpuTextureFormat.Rgba16Float], null),
        };

        _bases = new GrowableBuffer(_session, $"{path.Name}.bases", GpuBufferUsage.Uniform | GpuBufferUsage.Storage | GpuBufferUsage.CopyDst);
        _bases.Grow(2 * OffsetAlignment);
        if (tier == CapabilityTier.T0)
        {
            _zeroBucket = _session.CreateBuffer(new GpuBufferDescriptor
            {
                Label = $"{path.Name}.zeroBucket",
                Size = 16,
                Usage = GpuBufferUsage.Uniform,
            });
        }

        _sharedLights = _session.Shared(SharedLightsKey);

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
                PublishedResources.ReflectionProbes,
                PublishedResources.Decals,
            ],
            setup: SetupCull);

        ShadowFeature = new DelegateViewFeature(
            path.Features.Shadow,
            after: [path.Features.Cull],
            publishes: [PublishedResources.ShadowMap, PublishedResources.LocalShadows],
            setup: SetupShadow);

        RasterFeature = new DelegateViewFeature(
            path.Features.Raster,
            after: [path.Features.Shadow],
            publishes: [.. path.Raster.Targets.Select(kv => kv.Key), PublishedResources.SceneDepth, PublishedResources.Hzb, PublishedResources.ShadowPages],
            setup: SetupRaster);

        OutlineFeature = new DelegateViewFeature(
            path.Features.Outline,
            after: [path.Features.Shade],
            before: ["icicle.tonemap"],
            setup: SetupOutline);

        TransparentFeature = new DelegateViewFeature(
            path.Features.Transparent,
            after: [path.Features.Shade, path.Features.Outline, "icicle.ssao", "icicle.sky", "icicle.motion_vectors"],
            before: ["icicle.particles.render", "icicle.upscale", "icicle.tonemap"],
            setup: SetupTransparent);
    }

    public ViewMode GetViewMode(string viewId) => _views.ModeOf(viewId);

    public ShaderSource Link(
        string root,
        IReadOnlyDictionary<string, bool>? conditions = null,
        IReadOnlyDictionary<string, int>? constants = null) =>
        _libraries.Link(
            root,
            _session.Tier,
            _session.Device.Features,
            new Dictionary<string, bool>(conditions ?? new Dictionary<string, bool>(), StringComparer.Ordinal) { [SunPages.Condition] = _virtual is not null },
            constants ?? DrawShaders.DrawConstants);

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
        foreach (var (name, on) in model.ConditionsOf(switches)) merged[name] = on;
        return Link($"{module}::{snake}", merged, constants);
    }

    /// <summary>Whether a Draw Bucket of the transparent pass shows the picture behind it.</summary>
    private static bool IsGlass(DrawBucketSpec spec) => spec.Switches.Contains(ShadingModelPart.Transmission, StringComparer.Ordinal);

    private static bool IsShaded(string passId) =>
        passId == OpaquePass.Id || passId == OutlinePass.Id || passId == TransparentPass.Id;

    private static string ShortPassName(string featureId) =>
        featureId.StartsWith("icicle.", StringComparison.Ordinal) ? featureId[7..] : featureId;

    private CachedPipeline<IGpuRenderPipeline>? PipelineOf(DrawBucketSpec spec, bool withReactive = false, bool withSurface = false, bool forFeedback = false)
    {
        var bd = forFeedback ? FeedbackDraw : _drawn.GetValueOrDefault(spec.PassId);
        if (bd?.Entries is null) return null;
        var isTransparent = spec.PassId == TransparentPass.Id;
        var isGlass = isTransparent && IsGlass(spec);
        var reactive = isTransparent && withReactive;
        var key = $"{_path.KeyPrefix}{spec.Key}{(reactive ? "/reactive" : withSurface ? "/surface" : forFeedback ? "/feedback" : "")}";
        if (_pipelines.TryGetValue(key, out var cached)) return cached;

        var isOpaque = spec.PassId == OpaquePass.Id;
        var isOutline = spec.PassId == OutlinePass.Id;
        if (isOpaque) _errorColor ??= LinkModel(bd.Entries, BuiltInShadingModels.PositionOnly.Id);

        GpuColorTargetState[] targets;
        if (isTransparent)
        {
            var colorBlend = spec.Additive ? AdditiveBlend : PremulBlend;
            targets = reactive
                ? [
                    new GpuColorTargetState { Format = GpuTextureFormat.Rgba16Float, Blend = colorBlend },
                    new GpuColorTargetState { Format = GpuTextureFormat.R8Unorm, Blend = ReactiveMaxBlend },
                ]
                : [new GpuColorTargetState { Format = GpuTextureFormat.Rgba16Float, Blend = colorBlend }];
        }
        else
        {
            GpuTextureFormat[] formats = withSurface ? [.. bd.Formats, SurfaceFormat] : bd.Formats;
            targets = new GpuColorTargetState[formats.Length];
            for (var i = 0; i < formats.Length; i++) targets[i] = new GpuColorTargetState { Format = formats[i] };
        }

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
                    if (isTransparent) cond["icicle_alpha_blend"] = spec.AlphaMode == AlphaMode.Blend;
                    if (isGlass) cond["icicle_see_through"] = true;
                    return LinkModel(bd.Entries, spec.ModelId, spec.Switches, cond);
                },
                new RenderPipelineState
                {
                    Label = key,
                    Layout = isGlass ? _glassLayout : isTransparent ? _transparentLayout : IsShaded(spec.PassId) ? _shadedLayout : RasterLayout,
                    Vertex = new VertexStageState { EntryPoint = "vs" },
                    Fragment = new FragmentStageState { EntryPoint = reactive ? "fs_reactive" : withSurface ? "fs_surface" : "fs", Targets = targets },
                    Primitive = new GpuPrimitiveState
                    {
                        CullMode = isOutline ? GpuCullMode.Front : spec.DoubleSided ? GpuCullMode.None : GpuCullMode.Back,
                    },
                    DepthStencil = new GpuDepthStencilState
                    {
                        Format = GpuTextureFormat.Depth32Float,
                        DepthWriteEnabled = isGlass || !(isOpaque || isTransparent),
                        DepthCompare = isOpaque
                            ? GpuCompareFunction.Equal
                            : isOutline || isTransparent
                                ? GpuCompareFunction.GreaterEqual
                                : GpuCompareFunction.Greater,
                    },
                },
                Fallback: isOpaque ? _errorColor : null));
        _pipelines[key] = cached;
        return cached;
    }

    private void EnsureLocalShadowLayouts()
    {
        if (_localShadowDrawLayout is not null) return;
        var device = _session.Device;
        const GpuShaderStage vf = GpuShaderStage.Vertex | GpuShaderStage.Fragment;
        var entries = new List<GpuBindGroupLayoutEntry>
        {
            new() { Binding = 0, Visibility = vf, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform, HasDynamicOffset = true } },
            new() { Binding = 1, Visibility = vf, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
            new() { Binding = 2, Visibility = vf, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
            new() { Binding = 3, Visibility = vf, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
            new() { Binding = 4, Visibility = vf, Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage } },
        };
        if (_session.Tier == CapabilityTier.T0)
        {
            entries.Add(new GpuBindGroupLayoutEntry
            {
                Binding = 5,
                Visibility = GpuShaderStage.Vertex,
                Buffer = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform },
            });
        }
        _localShadowDrawLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = $"{_path.Name}.localShadowDraw",
            Entries = entries,
        });
        _localShadowRasterLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor
        {
            BindGroupLayouts = [_localShadowDrawLayout, _pages.Layout],
        });
    }

    private CachedPipeline<IGpuRenderPipeline> LocalShadowPipelineOf(DrawBucketSpec spec)
    {
        var key = $"{_path.KeyPrefix}local/{spec.Key}";
        if (_localShadowPipelines.TryGetValue(key, out var cached)) return cached;
        EnsureLocalShadowLayouts();
        cached = _session.Pipelines.Render(
            $"{key}/{_session.Tier}",
            new RenderPipelineRequest(
                () =>
                {
                    var cond = new Dictionary<string, bool>(StringComparer.Ordinal)
                    {
                        ["icicle_alpha_mask"] = spec.AlphaMode == AlphaMode.Mask,
                    };
                    return LinkModel("icicle_draw::shadow", spec.ModelId, spec.Switches, cond);
                },
                new RenderPipelineState
                {
                    Label = key,
                    Layout = _localShadowRasterLayout!,
                    Vertex = new VertexStageState { EntryPoint = "vs_picked" },
                    Fragment = new FragmentStageState { EntryPoint = "fs", Targets = [] },
                    Primitive = new GpuPrimitiveState
                    {
                        CullMode = spec.DoubleSided ? GpuCullMode.None : GpuCullMode.Back,
                    },
                    DepthStencil = new GpuDepthStencilState
                    {
                        Format = GpuTextureFormat.Depth32Float,
                        DepthWriteEnabled = true,
                        DepthCompare = GpuCompareFunction.Greater,
                    },
                }));
        _localShadowPipelines[key] = cached;
        return cached;
    }

    private CachedPipeline<IGpuRenderPipeline> PagePipelineOf(DrawBucketSpec spec)
    {
        if (_pagePipelines.TryGetValue(spec.Key, out var cached)) return cached;
        var key = $"{_path.KeyPrefix}page/{spec.Key}";
        return _pagePipelines[spec.Key] = _session.Pipelines.Render(
            $"{key}/{_session.Tier}",
            new RenderPipelineRequest(
                () => LinkModel("icicle_draw::shadow", spec.ModelId, spec.Switches, new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    ["icicle_alpha_mask"] = spec.AlphaMode == AlphaMode.Mask,
                    ["icicle_shadow_pages"] = true,
                }),
                new RenderPipelineState
                {
                    Label = key,
                    Layout = _pageRasterLayout!,
                    Vertex = new VertexStageState { EntryPoint = "vs_page" },
                    Fragment = new FragmentStageState { EntryPoint = "fs", Targets = [] },
                    Primitive = new GpuPrimitiveState { CullMode = spec.DoubleSided ? GpuCullMode.None : GpuCullMode.Back },
                    DepthStencil = new GpuDepthStencilState
                    {
                        Format = GpuTextureFormat.Depth32Float,
                        DepthWriteEnabled = true,
                        DepthCompare = GpuCompareFunction.Greater,
                    },
                }));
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
        var hasTransparent = false;
        _instances.ForEachMaterialClusters((slot, clusters) =>
        {
            for (var p = 0; p < MaterialPasses.Count; p++)
            {
                if (((drawnMask >> p) & 1u) == 0u) continue;
                if (Materials.DrawBucketOf(slot, p) is int b)
                {
                    room[b] += clusters;
                    if (p == TransparentPassIndex && clusters > 0) hasTransparent = true;
                }
            }
        });
        _transparentSlots.Clear();
        if (hasTransparent)
        {
            for (var s = 0; s < _instances.Length; s++)
            {
                if (_instances.TryPick(s, out var pick) && Materials.DrawBucketOf(pick.Material, TransparentPassIndex) is int b)
                    _transparentSlots.Add((s, b));
            }
        }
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
            _pendingOpaque.Clear();
            var groups = new List<(CachedPipeline<IGpuRenderPipeline>? Pipe, List<int> Buckets)>();
            for (var b = 0; b < count; b++)
            {
                var pipe = PipelineOf(specs[b]);
                if (specs[b].PassId == OpaquePass.Id)
                {
                    if (pipe is { Pipeline: null }) _pendingOpaque.Add((b, pipe));
                    if (_drawsSurfaces && PipelineOf(specs[b], withSurface: true) is { Pipeline: null } recording) _pendingOpaque.Add((b, recording));
                }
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
            _shadowOrder = [.. order.Where(b => specs[b].PassId == ShadowPass.Id)];
            _basesDirty = true;
        }

        if (_pendingOpaque.RemoveAll(static b => b.Pipe.Pipeline is not null) != 0)
            _basesDirty = true;
        var room = Capacities();
        if (ShadowCascades != _shadowLists)
        {
            _shadowLists = ShadowCascades;
            _basesDirty = true;
        }
        if (!_basesDirty) return;

        // One set of lists for all passes, one for what the second culling pass reveals, and one for each further square of the sun's shadow.
        var size = OffsetAlignment * Math.Max(2, count * (1 + _shadowLists));
        if (_bases.Size < (ulong)size) _bases.Grow((ulong)size);
        var words = new uint[size / 4];
        const int stride = OffsetAlignment / 4;
        uint total = 0;
        uint primary = 0;
        uint transparent = 0;
        for (var b = 0; b < count; b++)
        {
            words[stride * b] = total;
            if (specs[b].PassId != TransparentPass.Id)
                total += (uint)room[b];
            else
                transparent += (uint)room[b];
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
        for (var list = 2; list <= _shadowLists; list++)
        {
            for (var b = 0; b < count; b++)
            {
                words[stride * (list * count + b)] = total;
                if (specs[b].PassId == ShadowPass.Id) total += (uint)room[b];
            }
        }
        for (var slot = 0; slot < _drawOrder.Length; slot++)
        {
            for (var list = 0; list <= _shadowLists; list++)
                words[stride * (list * count + _drawOrder[slot]) + 1] = (uint)(list * count + slot);
        }
        for (var i = 0; i < _shadowOrder.Length; i++) words[stride * _shadowOrder[i] + 3] = (uint)i;
        // The position-only prepass can be shared by ready and still-compiling materials.
        // Mark the color bucket so culling can omit just the latter from the shared draw.
        foreach (var (bucket, _) in _pendingOpaque)
            words[stride * bucket + 2] = 1u;
        _session.Device.Queue.WriteBuffer(_bases.Buffer, 0, MemoryMarshal.AsBytes(words.AsSpan()));
        _basesTotal = (int)total;
        _primaryTotal = (int)primary;
        _transparentTotal = (int)transparent;
        _basesDirty = false;
    }

    private int ShadowCascades => Math.Clamp((_frame.SunShadow ?? _defaultSunShadow).Cascades, 1, SunCascades.Most);

    private ViewMatrices MatricesOf(CameraView view) =>
        ViewUniform.ComputeMatrices(view, _frame.Lighting.SunDirection, _frame.SunShadow ?? _defaultSunShadow, _shadowMapSize);

    private void SetupCull(IGraphBuilder graph, ViewContext context)
    {
        var view = CameraView.FromContext(context);
        WriteBases();
        var lighting = _frame.Lighting;
        var matrices = MatricesOf(view);
        var (envHandle, envMaxMip, envIntensity) = _envCache.Resolve(_frame);
        float envRotCos = 1f;
        float envRotSin = 0f;
        if (_frame.Sky is { Mode: SkyMode.Hdri, ResolvedEnvMap: not null } sky)
            (envRotSin, envRotCos) = MathF.SinCos(sky.EnvRotation);
        var postDisabled = context.Options.TryGetValue("postProcess", out var pp) && pp is false;
        var post = postDisabled ? null : _frame.PostProcess;
        var suppressProbes = context.Options.TryGetValue("suppressReflectionProbes", out var sp) && sp is true;
        var fogVolumeRange = VolumetricFog.RangeOf(_session, view, _frame, post, GetViewMode(view.Id));
        var placed = suppressProbes ? null : PlacePages(graph, view);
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
                envIntensity: envIntensity,
                envRotCos: envRotCos,
                envRotSin: envRotSin,
                postProcess: post,
                fogVolumeRange: fogVolumeRange,
                pages: placed?.Pages));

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
        if (_frame.Decals is { Count: > 0 } decals && DecalTiles.Pack(decals, matrices.ClipFromWorld, matrices.CameraPlanes, w, h, _decalBlock))
            graph.Publish(PublishedResources.Decals, graph.UploadBuffer(PublishedResources.Decals, (ReadOnlySpan<byte>)_decalBlock));

        var cullFrame = new ViewCullFrame
        {
            ViewId = view.Id,
            Width = w,
            Height = h,
            ViewFromWorld = matrices.ViewFromWorld,
            Projection = view.Projection,
            CameraPos = [view.Transform[3], view.Transform[7], view.Transform[11]],
            CameraPlanes = matrices.CameraPlanes,
            Cascades = _frame.CastShadows && placed is null ? matrices.Sun.All : [],
            SunDirection = lighting.SunDirection,
            BucketCount = _drawOrder.Length,
            TotalCapacity = _basesTotal,
            PrimaryCapacity = _primaryTotal,
            ExtraCullClusters = _transparentTotal,
            BasesBuffer = _bases.Buffer,
            InstanceBuffer = instBuf,
            MaterialBuffer = matBuf,
            GeometryBuffer = geomBuf,
        };
        var state = _culler.SetupPass1(graph, cullFrame);
        _culled.AddOrUpdate(context, new CulledView(cullFrame, state, matrices, placed?.Pages, placed?.Map, fogVolumeRange > 0f));

        GraphBuffer? reflProbesBuf = null;
        if (!suppressProbes && _frame.ReflectionProbeStore is { } probeStore)
        {
            var (probeBytes, probeCount) = probeStore.SyncAndPack(_frame.ReflectionProbes, _pages, _textures);
            if (probeCount > 0 && probeBytes is not null)
                reflProbesBuf = graph.UploadBuffer(PublishedResources.ReflectionProbes, probeBytes);
        }

        graph.Publish(PublishedResources.View, uniforms);
        graph.Publish(PublishedResources.Lights, lightsBuf);
        graph.Publish(PublishedResources.GeometryPool, geomBuf);
        graph.Publish(PublishedResources.InstancePool, instBuf);
        graph.Publish(PublishedResources.PrevWorlds, state.PrevWorlds);
        graph.Publish(PublishedResources.Materials, matBuf);
        graph.Publish(PublishedResources.TexturePages, graph.ImportBuffer(PublishedResources.TexturePages, _textures.Upload(_session)));
        graph.Publish(PublishedResources.DrawBuckets, state.Draws);
        graph.Publish(PublishedResources.VisibleClusters, state.Visible);
        if (reflProbesBuf is { } rpb)
            graph.Publish(PublishedResources.ReflectionProbes, rpb);
    }

    private List<int> SampledImages(ViewContext context, MaterialPass pass, float[]? planes = null)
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

        planes ??= MatricesOf(CameraView.FromContext(context)).CameraPlanes;
        foreach (var slot in _instances.MaterialsInside(planes, samplingSlots))
        {
            if (Materials.Images.TryGetValue(slot, out var imgs)) result.AddRange(imgs);
        }
        return result;
    }

    public ShadingBinding ShadingOf(IGraphBuilder graph, ViewContext context, MaterialPass pass) =>
        ShadingOf(graph, context, pass, SampledImages(context, pass));

    private ShadingBinding ShadingOf(IGraphBuilder graph, ViewContext context, MaterialPass pass, List<int> images)
    {
        var table = graph.Published<GraphBuffer>(PublishedResources.TexturePages);
        var reads = new List<GraphAccess> { GraphAccess.Read(table, GraphBufferUsage.Storage) };
        reads.AddRange(ImageTargets.ImageReads(
            graph,
            context.Id,
            images,
            _views.Views,
            _views.Targets.Images,
            _textures.HandleOf,
            shadow: pass.Id == ShadowPass.Id));

        if (!IsShaded(pass.Id))
        {
            return new ShadingBinding(reads, (enc, r) => enc.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(table))));
        }

        var map = graph.Published<GraphTexture>(PublishedResources.ShadowMap);
        var lights = graph.TryPublished<GraphBuffer>(PublishedResources.Lights);
        var localShadows = graph.TryPublished<GraphBuffer>(PublishedResources.LocalShadows);
        var decals = graph.TryPublished<GraphBuffer>(PublishedResources.Decals);
        var giBind = DdgiBinding.GraphBinding(graph, _session.Device, _gi, $"{_path.Name}.ddgi");
        var pages = SunShadow.PagesOf(graph, _session);
        reads.Add(GraphAccess.Read(map, GraphTextureUsage.Sampled));
        reads.Add(GraphAccess.Read(pages, GraphTextureUsage.Sampled));
        if (lights is { } lb) reads.Add(GraphAccess.Read(lb, GraphBufferUsage.Storage));
        if (localShadows is { } lsb) reads.Add(GraphAccess.Read(lsb, GraphBufferUsage.Uniform));
        if (decals is { } db) reads.Add(GraphAccess.Read(db, GraphBufferUsage.Uniform));
        reads.AddRange(giBind.Reads);

        return new ShadingBinding(reads, (enc, r) =>
        {
            enc.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(table)));
            enc.SetBindGroup(2, _sunShadow.CreateBindGroup(r, map, pages, lights, localShadows, decals));
            enc.SetBindGroup(3, giBind.BindGroup(r));
        });
    }

    public ComputeShadingBinding ShadingComputeOf(IGraphBuilder graph, ViewContext context)
    {
        var table = graph.Published<GraphBuffer>(PublishedResources.TexturePages);
        var map = graph.Published<GraphTexture>(PublishedResources.ShadowMap);
        var lights = graph.TryPublished<GraphBuffer>(PublishedResources.Lights);
        var localShadows = graph.TryPublished<GraphBuffer>(PublishedResources.LocalShadows);
        var decals = graph.TryPublished<GraphBuffer>(PublishedResources.Decals);
        var giBind = DdgiBinding.GraphBinding(graph, _session.Device, _gi, $"{_path.Name}.ddgi");
        var reads = new List<GraphAccess> { GraphAccess.Read(table, GraphBufferUsage.Storage) };
        reads.AddRange(ImageTargets.ImageReads(
            graph,
            context.Id,
            SampledImages(context, OpaquePass),
            _views.Views,
            _views.Targets.Images,
            _textures.HandleOf));
        var pages = SunShadow.PagesOf(graph, _session);
        reads.Add(GraphAccess.Read(map, GraphTextureUsage.Sampled));
        reads.Add(GraphAccess.Read(pages, GraphTextureUsage.Sampled));
        if (lights is { } lb) reads.Add(GraphAccess.Read(lb, GraphBufferUsage.Storage));
        if (localShadows is { } lsb) reads.Add(GraphAccess.Read(lsb, GraphBufferUsage.Uniform));
        if (decals is { } db) reads.Add(GraphAccess.Read(db, GraphBufferUsage.Uniform));
        reads.AddRange(giBind.Reads);
        return new ComputeShadingBinding(reads, (enc, r) =>
        {
            enc.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(table)));
            enc.SetBindGroup(2, _sunShadow.CreateBindGroup(r, map, pages, lights, localShadows, decals));
            enc.SetBindGroup(3, giBind.BindGroup(r));
        });
    }

    /// <summary>
    /// Makes and publishes the target the opaque pass records surfaces in; null when no screen-space effect of the View reads it,
    /// and while the pipelines that record are still compiling, so that the materials already on screen stay there.
    /// </summary>
    public GraphTexture? SurfaceOf(IGraphBuilder graph, ViewContext context)
    {
        var view = CameraView.FromContext(context);
        var postDisabled = context.Options.TryGetValue("postProcess", out var pp) && pp is false;
        var post = postDisabled ? null : _frame.PostProcess;
        var mode = GetViewMode(view.Id);
        if (!ScreenReflections.IsOn(view, post, mode) && !ScreenLight.IsOn(view, post, mode)) return null;
        if (_path.OpaqueEntries is not null && !_drawsSurfaces)
        {
            var ready = true;
            foreach (var spec in Materials.DrawBucketSpecs)
            {
                if (spec.PassId == OpaquePass.Id) ready &= PipelineOf(spec, withSurface: true) is not { Status: PipelineStatus.Pending };
            }
            if (!ready) return null;
            _drawsSurfaces = true;
        }
        var (width, height) = ViewSizeOf(view);
        var surface = graph.CreateTexture(PublishedResources.SceneSurface, new GraphTextureDescriptor { Format = SurfaceFormat, Size = [width, height] });
        graph.Publish(PublishedResources.SceneSurface, surface);
        return surface;
    }

    public void Draw(
        IGraphBuilder graph,
        ViewContext context,
        string name,
        MaterialPass pass,
        GraphTexture depth,
        IReadOnlyList<GraphTexture>? color = null,
        CachedPipeline<IGpuRenderPipeline>? pipelineOverride = null,
        bool revealed = false) =>
        Draw(
            graph, name, pass, new RasterPassDeclaration { Color = color, Depth = depth }, graph.Published<GraphBuffer>(PublishedResources.View),
            ShadingOf(graph, context, pass), revealed ? 1 : 0, pipelineOverride is null ? null : _ => pipelineOverride);

    /// <summary>Draws one set of the culled lists: 0 what the first culling pass found, 1 what the second revealed, from 2 on the further squares of the sun's shadow.</summary>
    private void Draw(
        IGraphBuilder graph,
        string name,
        MaterialPass pass,
        RasterPassDeclaration targets,
        GraphBuffer view,
        ShadingBinding shading,
        int list,
        Func<DrawBucketSpec, CachedPipeline<IGpuRenderPipeline>?>? pipelines = null)
    {
        var drawsBuf = graph.Published<GraphBuffer>(PublishedResources.DrawBuckets);
        var tier = _session.Tier;
        GraphBuffer? offsetsBuf = tier == CapabilityTier.T0 ? graph.ImportBuffer($"{name}.bases", _bases.Buffer) : null;
        var inputs = DrawInputs.Of(
            graph,
            view,
            graph.Published<GraphBuffer>(PublishedResources.VisibleClusters),
            offsetsBuf);
        var withSurface = pass.Id == OpaquePass.Id && targets.Color is { Count: > 1 };

        var reads = inputs.Reads();
        reads.Add(GraphAccess.Read(drawsBuf, GraphBufferUsage.Indirect));
        reads.AddRange(shading.Reads);

        var device = _session.Device;
        graph.RasterPass(
            name,
            targets with { Reads = reads },
            (enc, r) =>
            {
                var group0 = inputs.Bind(device, _drawLayout, r);
                shading.Bind(enc, r);

                var order = _drawOrder;
                var specs = Materials.DrawBucketSpecs;
                var first = list * order.Length;
                var ready = new IGpuRenderPipeline?[order.Length];
                for (var s = 0; s < order.Length; s++)
                {
                    var spec = specs[order[s]];
                    if (spec.PassId == pass.Id)
                        ready[s] = (pipelines is null ? PipelineOf(spec, withSurface: withSurface) : pipelines(spec))?.Pipeline;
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
        var casters = _frame.LocalShadowCasters;
        var uSpan = _localShadowUniforms.AsSpan();
        var pageMap = _culled.TryGetValue(context, out var culled) ? culled.PageMap : null;
        var sunLayers = pageMap is not null ? SunPages.Layers : _frame.CastShadows ? ShadowCascades : 1;
        var totalTiles = LocalShadowAtlas.Layout(casters, _shadowMapSize, sunLayers, uSpan, _localShadowTiles);
        var hasLocal = totalTiles > 0;

        var depth = pageMap ?? graph.CreateTexture(PublishedResources.ShadowMap, new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.Depth32Float,
            Size = [(uint)_shadowMapSize, (uint)_shadowMapSize, (uint)(sunLayers + (hasLocal ? 1 : 0))],
            ClearDepth = 0f,
        });
        var name = ShortPassName(_path.Features.Shadow);
        if (!_frame.CastShadows)
            graph.RasterPass(name, new RasterPassDeclaration { Depth = depth }, static (_, _) => { });
        else if (pageMap is null)
            DrawSunShadow(graph, context, name, depth);

        if (!hasLocal)
        {
            graph.Publish(PublishedResources.ShadowMap, depth);
            graph.Publish(PublishedResources.LocalShadows, graph.ImportBuffer(PublishedResources.LocalShadows, _sunShadow.FallbackLocalShadows));
            return;
        }

        const int viewStrideFloats = LocalShadowViewStride / 4;
        var neededViewFloats = totalTiles * viewStrideFloats;
        if (_localShadowViewsScratch.Length < neededViewFloats)
            _localShadowViewsScratch = new float[neededViewFloats];
        var vSpan = _localShadowViewsScratch.AsSpan(0, neededViewFloats);

        _shadowCandidates.Clear();
        for (var s = 0; s < _instances.Length; s++)
        {
            if (_instances.TryPick(s, out var pick) && Materials.DrawBucketOf(pick.Material, ShadowPassIndex) is int bucket)
                _shadowCandidates.Add(new ShadowCandidate(pick, bucket));
        }

        _picked.Clear();
        var images = new List<int>();
        _localShadowPlans.Clear();
        var specs = Materials.DrawBucketSpecs;
        Span<float> planes = stackalloc float[24];
        var lastCaster = -1;
        foreach (var tile in _localShadowTiles)
        {
            var light = casters[tile.Caster].Light;
            if (tile.Caster != lastCaster)
            {
                lastCaster = tile.Caster;
                _casterCandidates.Clear();
                foreach (var cand in _shadowCandidates)
                {
                    if (cand.Pick.MayTouch(light.Position, light.Range)) _casterCandidates.Add(cand);
                }
            }
            ViewUniform.PackShadow(vSpan.Slice(tile.Index * viewStrideFloats, ViewUniform.Words), tile.ClipFromWorld, light.Position, _frame.Time);

            ViewMath.FrustumPlanes(tile.ClipFromWorld, planes);
            _tileSurviving.Clear();
            foreach (var cand in _casterCandidates)
            {
                if (cand.Pick.MayTouch(planes)) _tileSurviving.Add(cand);
            }
            _tileSurviving.Sort(static (a, b) => a.Bucket.CompareTo(b.Bucket));
            foreach (var cand in _tileSurviving)
            {
                var spec = specs[cand.Bucket];
                _picked.Add(cand.Pick, LocalShadowPipelineOf(spec), spec.Key);
                if (!spec.PositionOnly && Materials.Images.TryGetValue(cand.Pick.Material, out var sampled)) images.AddRange(sampled);
            }
            if (_tileSurviving.Count > 0) _localShadowPlans.Add(new LocalShadowTilePlan(tile, _picked.EndGroup()));
        }

        var localShadowsBuf = graph.UploadBuffer<float>(PublishedResources.LocalShadows, uSpan);
        var localPassName = name.StartsWith("vis", StringComparison.Ordinal) ? "visLocalShadow" : "localShadow";

        if (_localShadowPlans.Count == 0)
        {
            graph.RasterPass(
                localPassName,
                new RasterPassDeclaration { Depth = depth, DepthArrayLayer = (uint)sunLayers },
                (enc, _) => EmptyKept(enc));
        }
        else
        {
            EnsureLocalShadowLayouts();
            var plans = _localShadowPlans.ToArray();
            var runs = _picked.ToRuns();
            var inputs = DrawInputs.Of(
                graph,
                graph.UploadBuffer<float>("icicle.localShadowViews", vSpan),
                graph.UploadBuffer("icicle.localShadowVisible", _picked.Visible),
                _zeroBucket is not null ? graph.ImportBuffer($"{localPassName}.zeroBucket", _zeroBucket) : null);
            var shading = ShadingOf(graph, context, ShadowPass, images);
            var reads = inputs.Reads();
            reads.AddRange(shading.Reads);

            var device = _session.Device;
            var drawLayout = _localShadowDrawLayout!;
            graph.RasterPass(
                localPassName,
                new RasterPassDeclaration { Depth = depth, DepthArrayLayer = (uint)sunLayers, Reads = reads },
                (enc, r) =>
                {
                    EmptyKept(enc);
                    var group0 = inputs.Bind(device, drawLayout, r);
                    shading.Bind(enc, r);
                    foreach (var (tile, tileRuns) in plans)
                    {
                        enc.SetViewport(tile.X, tile.Y, tile.Size, tile.Size, 0f, 1f);
                        enc.SetScissorRect(tile.X, tile.Y, tile.Size, tile.Size);
                        enc.SetBindGroup(0, group0, [(uint)(tile.Index * LocalShadowViewStride)]);
                        PickedDraws.Draw(enc, r, runs.AsSpan(tileRuns));
                    }
                });
        }

        graph.Publish(PublishedResources.ShadowMap, depth);
        graph.Publish(PublishedResources.LocalShadows, localShadowsBuf);

        void EmptyKept(IGpuRenderPassEncoder pass)
        {
            if (pageMap is not null) _virtual!.EmptyLayer(pass);
        }
    }

    /// <summary>The pages of the sun's shadow of a View; null when it has squares, or none.</summary>
    private (SunPages Pages, GraphTexture Map)? PlacePages(IGraphBuilder graph, CameraView view)
    {
        var settings = _frame.SunShadow ?? _defaultSunShadow;
        if (_virtual is null || !settings.Virtual || !_frame.CastShadows) return null;
        // Only then the table tells what changed in it.
        _textures.Upload(_session);
        var specs = Materials.DrawBucketSpecs;
        var ready = 0;
        var images = 0;
        foreach (var bucket in _shadowOrder)
        {
            if (PagePipelineOf(specs[bucket]).Pipeline is not null) ready++;
            if (specs[bucket].PositionOnly) continue;
            // Holes come from Textures, whose details come and go, and may move.
            images = _models[specs[bucket].ModelId].AsksForTime ? HashCode.Combine(images, _frame.Time) : HashCode.Combine(images, _textures.Revision, _textures.WholeRevision);
        }
        foreach (var (slot, _) in Materials.Images)
        {
            // Or from what a Camera draws.
            if (Materials.DrawBucketOf(slot, ShadowPassIndex) is int bucket && !specs[bucket].PositionOnly) images = HashCode.Combine(images, _pages.Revision);
        }
        return _virtual.Place(graph, view, new(_frame.Lighting.SunDirection), settings, _frame.LocalShadowCasters.Count > 0, (ready, Materials.ShapesVersion, images));
    }

    /// <summary>Draws the pages of the sun's shadow that the View needs and does not have.</summary>
    private void DrawPages(IGraphBuilder graph, ViewContext context, GraphTexture depth, (uint Width, uint Height) size)
    {
        if (_virtual is null || !_culled.TryGetValue(context, out var culled) || culled.PageMap is not { } map) return;
        var air = culled.Air || _transparentSlots.Count > 0 || graph.TryPublished<GraphBuffer>(PublishedResources.ParticlePool) is not null;
        var lists = _virtual.Setup(
            graph, context.Id, depth, size, culled.Matrices.ClipFromWorld, air, ShadowPassIndex, _shadowOrder.Length, _primaryTotal + _transparentTotal, _bases.Buffer);
        var view = graph.Published<GraphBuffer>(PublishedResources.View);
        var inputs = DrawInputs.Of(graph, view, lists.Visible, bucket: null);
        // What is in the pages can be anywhere around the camera.
        float[] everywhere = [.. Enumerable.Repeat<float[]>([0f, 0f, 0f, 1f], 6).SelectMany(static p => p)];
        var shading = ShadingOf(graph, context, ShadowPass, SampledImages(context, ShadowPass, everywhere));
        List<GraphAccess> reads =
        [
            .. inputs.Reads(),
            .. shading.Reads,
            GraphAccess.Read(lists.Slots, GraphBufferUsage.Storage),
            GraphAccess.Read(lists.Work, GraphBufferUsage.Storage),
            GraphAccess.Read(lists.Draws, GraphBufferUsage.Indirect),
            GraphAccess.Read(lists.Args, GraphBufferUsage.Indirect),
        ];
        var specs = Materials.DrawBucketSpecs;
        var order = _shadowOrder;
        for (var layer = 0; layer < SunPages.Layers; layer++)
        {
            var into = layer;
            graph.RasterPass(
                $"visShadowPages{layer + 1}",
                new RasterPassDeclaration { Depth = map, DepthArrayLayer = (uint)layer, Reads = reads },
                (enc, r) =>
                {
                    _virtual.Empty(enc, r, lists, view, into);
                    enc.SetBindGroup(0, inputs.Bind(_session.Device, _pageDrawLayout!, r, GpuBindGroupEntry.FromBuffer(6, r.Buffer(lists.Slots))));
                    shading.Bind(enc, r);
                    for (var i = 0; i < order.Length; i++)
                    {
                        if (PagePipelineOf(specs[order[i]]).Pipeline is not { } pipeline) continue;
                        r.DrawBucket(specs[order[i]].Key);
                        enc.SetPipeline(pipeline);
                        enc.DrawIndirect(r.Buffer(lists.Draws), (ulong)(16 * (into * order.Length + i)));
                    }
                    if (into == SunPages.Layers - 1) _virtual.Drew(context.Id);
                });
        }
        _virtual.Publish(graph, lists, map);
    }

    private void DrawSunShadow(IGraphBuilder graph, ViewContext context, string name, GraphTexture depth)
    {
        var view = CameraView.FromContext(context);
        var cascades = MatricesOf(view).Sun.All;
        for (var i = 0; i < cascades.Count; i++)
        {
            GraphBuffer from;
            if (i == 0)
            {
                from = graph.Published<GraphBuffer>(PublishedResources.View);
            }
            else
            {
                var words = new float[ViewUniform.Words];
                ViewUniform.PackShadow(words, cascades[i].ClipFromWorld, new(view.Transform[3], view.Transform[7], view.Transform[11]), _frame.Time);
                from = graph.UploadBuffer<float>($"icicle.sunShadowView{i + 1}", words);
            }
            Draw(
                graph, i == 0 ? name : $"{name}_{i + 1}", ShadowPass, new RasterPassDeclaration { Depth = depth, DepthArrayLayer = (uint)i }, from,
                ShadingOf(graph, context, ShadowPass, SampledImages(context, ShadowPass, cascades[i].Planes)), i == 0 ? 0 : i + 1);
        }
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
        DrawPages(graph, context, depth, (w, h));
        SetupTextureFeedback(graph, context, (w, h));
    }

    private void SetupTextureFeedback(IGraphBuilder graph, ViewContext context, (uint Width, uint Height) size)
    {
        var own = graph.TryPublished<GraphTexture>(PublishedResources.VisBuffer);
        // As in the feedback pass itself, nothing is noted while part of it would be missing.
        if (own is null && _pages.Streamer.Asks &&
            Materials.DrawBucketSpecs.Any(spec => spec.PassId == PrepassPass.Id && PipelineOf(spec, forFeedback: true) is { Status: PipelineStatus.Pending })) return;
        if (_feedback.BufferFor(context.Id) is not { } wanted) return;
        if (own is not { } visBuffer)
        {
            uint[] small = [(size.Width + TextureFeedback.Step - 1) / TextureFeedback.Step, (size.Height + TextureFeedback.Step - 1) / TextureFeedback.Step];
            visBuffer = graph.CreateTexture("icicle.textureFeedbackVis", new GraphTextureDescriptor { Format = GpuTextureFormat.R32Uint, Size = small });
            var depth = graph.CreateTexture("icicle.textureFeedbackDepth", new GraphTextureDescriptor
            {
                Format = GpuTextureFormat.Depth32Float,
                Size = small,
                ClearDepth = 0f,
            });
            for (var list = 0; list < 2; list++)
            {
                Draw(
                    graph, $"textureFeedbackVis{list}", PrepassPass, new RasterPassDeclaration { Color = [visBuffer], Depth = depth },
                    graph.Published<GraphBuffer>(PublishedResources.View), ShadingOf(graph, context, PrepassPass), list,
                    spec => PipelineOf(spec, forFeedback: true));
            }
        }
        _feedback.Setup(graph, wanted, visBuffer, size, everyPixel: own is not null);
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

    private void SetupTransparent(IGraphBuilder graph, ViewContext context)
    {
        Capacities();
        if (_transparentSlots.Count == 0) return;

        var viewMode = GetViewMode(context.Id);
        if (viewMode is not (ViewMode.Lit or ViewMode.Unlit or ViewMode.Lighting or ViewMode.LitWireframe or ViewMode.ReactiveMask))
            return;

        if (graph.TryPublished<GraphTexture>(PublishedResources.SceneColor) is not { } sceneColor ||
            graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth) is not { } sceneDepth)
            return;

        float[] planes;
        float[] vfw;
        if (_culled.TryGetValue(context, out var culled))
        {
            planes = culled.Frame.CameraPlanes;
            vfw = culled.Frame.ViewFromWorld;
        }
        else
        {
            var matrices = MatricesOf(CameraView.FromContext(context));
            planes = matrices.CameraPlanes;
            vfw = matrices.ViewFromWorld;
        }

        _sortedTransparent.Clear();
        foreach (var (slot, bucket) in _transparentSlots)
        {
            if (!_instances.TryPick(slot, out var pick) || !pick.MayTouch(planes)) continue;
            var viewZ = vfw[2] * pick.Center.X + vfw[6] * pick.Center.Y + vfw[10] * pick.Center.Z + vfw[14];
            if (float.IsNaN(viewZ)) viewZ = 0f;
            _sortedTransparent.Add(new SortedTransparent(pick, bucket, viewZ));
        }
        if (_sortedTransparent.Count == 0) return;

        _sortedTransparent.Sort(static (a, b) =>
        {
            var cmp = a.ViewZ.CompareTo(b.ViewZ);
            return cmp != 0 ? cmp : a.Pick.Slot.CompareTo(b.Pick.Slot);
        });

        var reactiveMask = graph.TryPublished<GraphTexture>(PublishedResources.ReactiveMask);
        var withReactive = reactiveMask is not null;
        var specs = Materials.DrawBucketSpecs;

        _picked.Clear();
        _pickedGlass.Clear();
        var images = new List<int>();
        foreach (var (pick, bucket, _) in _sortedTransparent)
        {
            if (PipelineOf(specs[bucket], withReactive) is not { } pipe) continue;
            (IsGlass(specs[bucket]) ? _pickedGlass : _picked).Add(pick, pipe, specs[bucket].Key);
            if (Materials.Images.TryGetValue(pick.Material, out var sampled)) images.AddRange(sampled);
        }

        var name = ShortPassName(_path.Features.Transparent);
        // Of glass only the nearest counts, so it hides by depth, but only other glass: what blends stays in view behind it.
        if (_pickedGlass.ToRuns() is { Length: > 0 } glass)
        {
            var (width, height) = ViewSizeOf(CameraView.FromContext(context));
            var behind = PictureBehind.Add(graph, _session, sceneColor, sceneDepth, width, height);
            var glassDepth = graph.CreateTexture("icicle.glassDepth", new GraphTextureDescriptor { Format = GpuTextureFormat.Depth32Float, Size = [width, height] });
            graph.CopyPass(
                $"{name}Depth",
                new PassDeclaration { Reads = [GraphAccess.Read(sceneDepth, GraphTextureUsage.CopySrc)], Writes = [GraphAccess.Write(glassDepth, GraphTextureUsage.CopyDst)] },
                (encoder, r) => encoder.CopyTextureToTexture(
                    new GpuTexelCopyTextureInfo { Texture = r.Texture(sceneDepth) },
                    new GpuTexelCopyTextureInfo { Texture = r.Texture(glassDepth) },
                    new GpuExtent3D(width, height, 1)));
            DrawPicked($"{name}Glass", _pickedGlass, glass, glassDepth, behind);
        }
        if (_picked.ToRuns() is { Length: > 0 } runs) DrawPicked(name, _picked, runs, sceneDepth, behind: null);

        void DrawPicked(string passName, PickedDraws picked, PickedDraws.Run[] runs, GraphTexture depth, GraphTexture? behind)
        {
            var inputs = DrawInputs.Of(
                graph,
                graph.Published<GraphBuffer>(PublishedResources.View),
                graph.UploadBuffer(behind is null ? "icicle.transparentVisible" : "icicle.glassVisible", picked.Visible),
                _zeroBucket is not null ? graph.ImportBuffer($"{passName}.zeroBucket", _zeroBucket) : null);
            var shading = ShadingOf(graph, context, TransparentPass, images);
            var froxels = VolumetricFog.Froxels(graph, _session);
            var reads = inputs.Reads();
            reads.AddRange(shading.Reads);
            reads.Add(froxels.Access!.Value);
            if (behind is not null) reads.Add(GraphAccess.Read(behind.Value, GraphTextureUsage.Sampled));

            var device = _session.Device;
            graph.RasterPass(
                passName,
                new RasterPassDeclaration
                {
                    Color = reactiveMask is { } rm ? [sceneColor, rm] : [sceneColor],
                    Depth = depth,
                    DepthReadOnly = behind is null,
                    Reads = reads,
                },
                (enc, r) =>
                {
                    List<GpuBindGroupEntry> more = [froxels.Entry(r, 6), GpuBindGroupEntry.FromSampler(7, CompositeFeature.LinearSampler(_session))];
                    if (behind is not null)
                        more.AddRange([GpuBindGroupEntry.FromTextureView(8, r.Texture(behind.Value).CreateView()), GpuBindGroupEntry.FromSampler(9, BlurLevels.Sampler(_session))]);
                    var group = inputs.Bind(device, behind is null ? _transparentDrawLayout : _glassDrawLayout, r, [.. more]);
                    enc.SetBindGroup(0, group, inputs.Bucket is null ? [] : [0u]);
                    shading.Bind(enc, r);
                    PickedDraws.Draw(enc, r, runs);
                });
        }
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

    public async Task<ClusterStats> ReadClusterStatsAsync(string viewId)
    {
        var stats = await _culler.ReadStatsAsync(viewId).ConfigureAwait(false);
        return _virtual is null ? stats : stats with { ShadowPages = await _virtual.ReadStatsAsync(viewId).ConfigureAwait(false) };
    }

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
        if (_zeroBucket is not null)
        {
            _zeroBucket.Destroy();
            _zeroBucket.Dispose();
        }
        _feedback.Dispose();
        _virtual?.Dispose();
        _pageRasterLayout?.Dispose();
        _pageDrawLayout?.Dispose();
        _sunShadow.Dispose();
        _drawLayout.Dispose();
        _localShadowDrawLayout?.Dispose();
        _localShadowRasterLayout?.Dispose();
        RasterLayout.Dispose();
        _shadedLayout.Dispose();
        _transparentDrawLayout.Dispose();
        _transparentLayout.Dispose();
        _glassDrawLayout.Dispose();
        _glassLayout.Dispose();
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
