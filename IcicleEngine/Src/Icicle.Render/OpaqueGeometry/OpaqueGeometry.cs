using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Deform;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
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
    private const int LocalShadowViewStride = 512;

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

    private readonly record struct SortedTransparent(int Slot, int Bucket, uint FirstCluster, uint ClusterCount, float ViewZ);
    private readonly record struct TransparentRun(CachedPipeline<IGpuRenderPipeline> Pipe, string BucketKey, uint FirstEntry, uint ClusterCount);
    private readonly record struct ShadowCandidate(int Slot, int Bucket, uint FirstCluster, uint ClusterCount, float X, float Y, float Z, float Radius, bool IsDeformed);
    private readonly record struct LocalShadowRun(CachedPipeline<IGpuRenderPipeline> Pipe, string BucketKey, uint FirstEntry, uint ClusterCount);
    private readonly record struct LocalShadowTilePlan(uint X, uint Y, uint Size, uint ViewOffset, int RunStart, int RunCount);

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
    private readonly Dictionary<string, CachedPipeline<IGpuRenderPipeline>> _localShadowPipelines = new(StringComparer.Ordinal);
    private readonly GrowableBuffer _bases;
    private readonly IGpuBuffer? _zeroBucket;
    private readonly SharedLights _sharedLights;
    private readonly EnvMapCache _envCache;
    private readonly List<(int Slot, int Bucket)> _transparentSlots = [];
    private readonly List<SortedTransparent> _sortedTransparent = [];
    private readonly List<TransparentRun> _transparentRuns = [];
    private readonly List<uint> _transparentEntries = [];
    private readonly List<ShadowCandidate> _shadowCandidates = [];
    private readonly List<ShadowCandidate> _casterCandidates = [];
    private readonly List<ShadowCandidate> _tileSurviving = [];
    private readonly List<LocalShadowRun> _localShadowRuns = [];
    private readonly List<LocalShadowTilePlan> _localShadowPlans = [];
    private readonly List<uint> _localShadowEntries = [];
    private IGpuBindGroupLayout? _localShadowDrawLayout;
    private IGpuPipelineLayout? _localShadowRasterLayout;
    private float[] _localShadowUniformScratch = [];
    private float[] _localShadowViewsScratch = [];
    private ShaderSource? _errorColor;
    private int[] _drawOrder = [];
    private readonly List<(int Bucket, CachedPipeline<IGpuRenderPipeline> Pipe)> _pendingOpaque = [];
    private int[] _cachedCapacities = [];
    private int _cachedInstancesVersion = -1;
    private int _cachedMaterialsVersion = -1;
    private int _basesTotal;
    private int _primaryTotal;
    private int _transparentTotal;
    private bool _basesDirty = true;
    private bool _resolvedSky;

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
        _shadowDistance = options.ShadowDistance;

        _models[BuiltInShadingModels.PositionOnly.Id] = BuiltInShadingModels.PositionOnly;
        foreach (var m in options.Models) _models[m.Id] = m;

        var modelList = _models.Values.ToArray();
        Materials = options.Materials ?? new MaterialTable(modelList, MaterialPasses, _textures);
        Deformer.RegisterTransparentMaterialPredicate(_instances, mat => Materials.DrawBucketOf(mat, TransparentPassIndex) is not null);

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
                PublishedResources.ReflectionProbes,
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
            publishes: [.. path.Raster.Targets.Select(kv => kv.Key), PublishedResources.SceneDepth, PublishedResources.Hzb],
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
        passId == OpaquePass.Id || passId == OutlinePass.Id || passId == TransparentPass.Id;

    private static string ShortPassName(string featureId) =>
        featureId.StartsWith("icicle.", StringComparison.Ordinal) ? featureId[7..] : featureId;

    private CachedPipeline<IGpuRenderPipeline>? PipelineOf(DrawBucketSpec spec, bool withReactive = false)
    {
        if (!_drawn.TryGetValue(spec.PassId, out var bd) || bd.Entries is null) return null;
        var isTransparent = spec.PassId == TransparentPass.Id;
        var reactive = isTransparent && withReactive;
        var key = reactive ? $"{_path.KeyPrefix}{spec.Key}/reactive" : $"{_path.KeyPrefix}{spec.Key}";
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
            targets = new GpuColorTargetState[bd.Formats.Length];
            for (var i = 0; i < bd.Formats.Length; i++) targets[i] = new GpuColorTargetState { Format = bd.Formats[i] };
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
                    return LinkModel(bd.Entries, spec.ModelId, spec.Switches, cond);
                },
                new RenderPipelineState
                {
                    Label = key,
                    Layout = IsShaded(spec.PassId) ? _shadedLayout : RasterLayout,
                    Vertex = new VertexStageState { EntryPoint = "vs" },
                    Fragment = new FragmentStageState { EntryPoint = reactive ? "fs_reactive" : "fs", Targets = targets },
                    Primitive = new GpuPrimitiveState
                    {
                        CullMode = isOutline ? GpuCullMode.Front : spec.DoubleSided ? GpuCullMode.None : GpuCullMode.Back,
                    },
                    DepthStencil = new GpuDepthStencilState
                    {
                        Format = GpuTextureFormat.Depth32Float,
                        DepthWriteEnabled = !(isOpaque || isTransparent),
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
                    Vertex = new VertexStageState { EntryPoint = "vs" },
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
            var words = _instances.Words;
            var slotCount = _instances.Length;
            for (var s = 0; s < slotCount; s++)
            {
                var at = s * InstancePool.RecordWords;
                if (words[at + 17] == 0u) continue;
                var mat = (int)words[at + 18];
                if (Materials.DrawBucketOf(mat, TransparentPassIndex) is int b)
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
                if (specs[b].PassId == OpaquePass.Id && pipe is { Pipeline: null })
                    _pendingOpaque.Add((b, pipe));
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

        if (_pendingOpaque.RemoveAll(static b => b.Pipe.Pipeline is not null) != 0)
            _basesDirty = true;
        var room = Capacities();
        if (!_basesDirty) return;

        var size = OffsetAlignment * Math.Max(2, count * 2);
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
        for (var slot = 0; slot < _drawOrder.Length; slot++)
        {
            var b = _drawOrder[slot];
            words[stride * b + 1] = (uint)slot;
            words[stride * (count + b) + 1] = (uint)(count + slot);
        }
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
        float envRotCos = 1f;
        float envRotSin = 0f;
        if (_frame.Sky is { } sky)
        {
            (envHandle, envMaxMip, envIntensity) = _envCache.Resolve(sky, lighting);
            if (sky.Mode == SkyMode.Hdri && sky.ResolvedEnvMap is not null)
                (envRotSin, envRotCos) = MathF.SinCos(sky.EnvRotation);
            _resolvedSky = true;
        }
        else if (_resolvedSky)
        {
            // The cache is shared by the session; only a frame whose Sky went away releases it, never one that has none (a studio).
            _envCache.Release();
            _resolvedSky = false;
        }
        var postDisabled = context.Options.TryGetValue("postProcess", out var pp) && pp is false;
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
                postProcess: postDisabled ? null : _frame.PostProcess));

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
            ExtraCullClusters = _transparentTotal,
            BasesBuffer = _bases.Buffer,
            InstanceBuffer = instBuf,
            MaterialBuffer = matBuf,
            GeometryBuffer = geomBuf,
        };
        var state = _culler.SetupPass1(graph, cullFrame);
        _culled.AddOrUpdate(context, new CulledView(cullFrame, state));

        var suppressProbes = context.Options.TryGetValue("suppressReflectionProbes", out var sp) && sp is true;
        GraphBuffer? reflProbesBuf = null;
        if (!suppressProbes && _frame.ReflectionProbeStore is { } probeStore)
        {
            var (probeBytes, probeCount) = probeStore.SyncAndPack(_frame.ReflectionProbes, _session, _pages, _textures);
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
        var localShadows = graph.TryPublished<GraphBuffer>(PublishedResources.LocalShadows);
        var giBind = DdgiBinding.GraphBinding(graph, _session.Device, _gi, $"{_path.Name}.ddgi");
        reads.Add(GraphAccess.Read(map, GraphTextureUsage.Sampled));
        if (lights is { } lb) reads.Add(GraphAccess.Read(lb, GraphBufferUsage.Storage));
        if (localShadows is { } lsb) reads.Add(GraphAccess.Read(lsb, GraphBufferUsage.Uniform));
        reads.AddRange(giBind.Reads);

        return new ShadingBinding(reads, (enc, r) =>
        {
            enc.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(table)));
            enc.SetBindGroup(2, _sunShadow.CreateBindGroup(r, map, lights, localShadows));
            enc.SetBindGroup(3, giBind.BindGroup(r));
        });
    }

    public ComputeShadingBinding ShadingComputeOf(IGraphBuilder graph, ViewContext context)
    {
        var table = graph.Published<GraphBuffer>(PublishedResources.TexturePages);
        var map = graph.Published<GraphTexture>(PublishedResources.ShadowMap);
        var lights = graph.TryPublished<GraphBuffer>(PublishedResources.Lights);
        var localShadows = graph.TryPublished<GraphBuffer>(PublishedResources.LocalShadows);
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
        if (localShadows is { } lsb) reads.Add(GraphAccess.Read(lsb, GraphBufferUsage.Uniform));
        reads.AddRange(giBind.Reads);
        return new ComputeShadingBinding(reads, (enc, r) =>
        {
            enc.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(table)));
            enc.SetBindGroup(2, _sunShadow.CreateBindGroup(r, map, lights, localShadows));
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
        var casters = _frame.LocalShadowCasters;
        var totalTiles = 0;
        for (var i = 0; i < casters.Count; i++) totalTiles += casters[i].TileCount;
        totalTiles = Math.Min(totalTiles, SunShadow.MaxLocalShadowTiles);
        var hasLocal = totalTiles > 0;

        var depth = graph.CreateTexture(PublishedResources.ShadowMap, new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.Depth32Float,
            Size = hasLocal
                ? [(uint)_shadowMapSize, (uint)_shadowMapSize, 2u]
                : [(uint)_shadowMapSize, (uint)_shadowMapSize],
            ClearDepth = 0f,
        });
        var name = ShortPassName(_path.Features.Shadow);
        if (!_frame.CastShadows)
            graph.RasterPass(name, new RasterPassDeclaration { Depth = depth }, static (_, _) => { });
        else
            Draw(graph, context, name, ShadowPass, depth);

        if (!hasLocal)
        {
            graph.Publish(PublishedResources.ShadowMap, depth);
            graph.Publish(PublishedResources.LocalShadows, graph.ImportBuffer(PublishedResources.LocalShadows, _sunShadow.FallbackLocalShadows));
            return;
        }

        var gridDim = LightingComponents.AdaptiveLocalShadowGrid(totalTiles);
        var tilePx = Math.Max(1, _shadowMapSize / gridDim);
        var invAtlas = 1f / _shadowMapSize;
        var invTilePx = 1f / tilePx;
        var uSize = tilePx * invAtlas;

        const int uniformFloats = SunShadow.LocalShadowUniformBytes / 4;
        if (_localShadowUniformScratch.Length < uniformFloats)
            _localShadowUniformScratch = new float[uniformFloats];
        var uSpan = _localShadowUniformScratch.AsSpan(0, uniformFloats);
        uSpan.Clear();
        uSpan[0] = totalTiles;
        uSpan[1] = invAtlas;
        uSpan[2] = 1f;
        uSpan[3] = invTilePx;

        const int viewStrideFloats = LocalShadowViewStride / 4;
        var neededViewFloats = totalTiles * viewStrideFloats;
        if (_localShadowViewsScratch.Length < neededViewFloats)
            _localShadowViewsScratch = new float[neededViewFloats];
        var vSpan = _localShadowViewsScratch.AsSpan(0, neededViewFloats);
        vSpan.Clear();

        _shadowCandidates.Clear();
        var instWords = _instances.Words;
        var instF32 = MemoryMarshal.Cast<uint, float>(instWords);
        var slotCount = _instances.Length;
        for (var s = 0; s < slotCount; s++)
        {
            var at = s * InstancePool.RecordWords;
            var rawClusters = instWords[at + 17];
            if (rawClusters == 0u) continue;
            var mat = (int)instWords[at + 18];
            if (Materials.DrawBucketOf(mat, ShadowPassIndex) is not int bucket) continue;
            var isDeformed = (instWords[at + 19] & InstancePool.FlagDeformed) != 0u;
            var isStreamed = !isDeformed && instWords[at + 25] != GeometryPool.NoStreamingPageBase;
            var leafClusters = instWords[at + 23];
            var clusterCount = isStreamed || leafClusters == 0u ? rawClusters : leafClusters;
            var firstCluster = instWords[at + 16];

            var bx = instF32[at + 12];
            var by = instF32[at + 13];
            var bz = instF32[at + 14];
            var wx = instF32[at] * bx + instF32[at + 1] * by + instF32[at + 2] * bz + instF32[at + 3];
            var wy = instF32[at + 4] * bx + instF32[at + 5] * by + instF32[at + 6] * bz + instF32[at + 7];
            var wz = instF32[at + 8] * bx + instF32[at + 9] * by + instF32[at + 10] * bz + instF32[at + 11];
            var sx2 = instF32[at] * instF32[at] + instF32[at + 4] * instF32[at + 4] + instF32[at + 8] * instF32[at + 8];
            var sy2 = instF32[at + 1] * instF32[at + 1] + instF32[at + 5] * instF32[at + 5] + instF32[at + 9] * instF32[at + 9];
            var sz2 = instF32[at + 2] * instF32[at + 2] + instF32[at + 6] * instF32[at + 6] + instF32[at + 10] * instF32[at + 10];
            var radius = instF32[at + 15] * MathF.Sqrt(MathF.Max(sx2, MathF.Max(sy2, sz2)));
            _shadowCandidates.Add(new ShadowCandidate(s, bucket, firstCluster, clusterCount, wx, wy, wz, radius, isDeformed));
        }

        _localShadowEntries.Clear();
        _localShadowRuns.Clear();
        _localShadowPlans.Clear();
        var specs = Materials.DrawBucketSpecs;
        Span<float> planes = stackalloc float[24];
        var time = _frame.Time;

        for (var ci = 0; ci < casters.Count; ci++)
        {
            var caster = casters[ci];
            if (caster.TileBase >= SunShadow.MaxLocalShadowTiles) continue;

            _casterCandidates.Clear();
            var lx = caster.Position.X;
            var ly = caster.Position.Y;
            var lz = caster.Position.Z;
            var lRange = caster.Range;
            for (var i = 0; i < _shadowCandidates.Count; i++)
            {
                var cand = _shadowCandidates[i];
                if (!cand.IsDeformed && cand.Radius > 0f)
                {
                    var dx = cand.X - lx;
                    var dy = cand.Y - ly;
                    var dz = cand.Z - lz;
                    var maxR = lRange + cand.Radius;
                    if (dx * dx + dy * dy + dz * dz > maxR * maxR) continue;
                }
                _casterCandidates.Add(cand);
            }

            var faces = Math.Min(caster.TileCount, SunShadow.MaxLocalShadowTiles - caster.TileBase);
            for (var f = 0; f < faces; f++)
            {
                var tileIdx = caster.TileBase + f;
                var tx = (uint)((tileIdx % gridDim) * tilePx);
                var ty = (uint)((tileIdx / gridDim) * tilePx);
                var mat = caster.Kind == LightingComponents.KindPoint
                    ? LightingComponents.PointLightFaceClipFromWorld(caster.Position, caster.Range, f, tilePx)
                    : LightingComponents.SpotLightClipFromWorld(caster.Position, caster.Direction, caster.Range, caster.OuterAngle);

                var uAt = 4 + tileIdx * 20;
                mat.CopyTo(uSpan.Slice(uAt, 16));
                uSpan[uAt + 16] = tx * invAtlas;
                uSpan[uAt + 17] = ty * invAtlas;
                uSpan[uAt + 18] = uSize;
                uSpan[uAt + 19] = uSize;

                var vAt = tileIdx * viewStrideFloats;
                mat.CopyTo(vSpan.Slice(vAt + 32, 16));
                vSpan[vAt + 48] = lx;
                vSpan[vAt + 49] = ly;
                vSpan[vAt + 50] = lz;
                vSpan[vAt + 51] = 1f;
                vSpan[vAt + 75] = BitConverter.UInt32BitsToSingle(1u);
                vSpan[vAt + 76] = time;
                vSpan[vAt + 77] = 1f;
                vSpan[vAt + 78] = 1f;

                if (_casterCandidates.Count == 0) continue;

                ViewMath.FrustumPlanes(mat, planes);
                _tileSurviving.Clear();
                for (var i = 0; i < _casterCandidates.Count; i++)
                {
                    var cand = _casterCandidates[i];
                    if (!cand.IsDeformed && cand.Radius > 0f)
                    {
                        var inside = true;
                        for (var k = 0; k < 6; k++)
                        {
                            var p = 4 * k;
                            if (planes[p] * cand.X + planes[p + 1] * cand.Y + planes[p + 2] * cand.Z + planes[p + 3] < -cand.Radius)
                            {
                                inside = false;
                                break;
                            }
                        }
                        if (!inside) continue;
                    }
                    _tileSurviving.Add(cand);
                }
                if (_tileSurviving.Count == 0) continue;

                if (_tileSurviving.Count > 1)
                    _tileSurviving.Sort(static (a, b) => a.Bucket.CompareTo(b.Bucket));

                var runStart = _localShadowRuns.Count;
                for (var i = 0; i < _tileSurviving.Count; i++)
                {
                    var cand = _tileSurviving[i];
                    var spec = specs[cand.Bucket];
                    var pipe = LocalShadowPipelineOf(spec);
                    var firstEntry = (uint)(_localShadowEntries.Count / 2);
                    for (var c = 0u; c < cand.ClusterCount; c++)
                    {
                        _localShadowEntries.Add((uint)cand.Slot);
                        _localShadowEntries.Add(cand.FirstCluster + c);
                    }
                    if (_localShadowRuns.Count > runStart && ReferenceEquals(_localShadowRuns[^1].Pipe, pipe))
                    {
                        var prev = _localShadowRuns[^1];
                        _localShadowRuns[^1] = prev with { ClusterCount = prev.ClusterCount + cand.ClusterCount };
                    }
                    else
                    {
                        _localShadowRuns.Add(new LocalShadowRun(pipe, spec.Key, firstEntry, cand.ClusterCount));
                    }
                }
                var runCount = _localShadowRuns.Count - runStart;
                if (runCount > 0)
                    _localShadowPlans.Add(new LocalShadowTilePlan(tx, ty, (uint)tilePx, (uint)(tileIdx * LocalShadowViewStride), runStart, runCount));
            }
        }

        var localShadowsBuf = graph.UploadBuffer<float>(PublishedResources.LocalShadows, uSpan);
        var localPassName = name.StartsWith("vis", StringComparison.Ordinal) ? "visLocalShadow" : "localShadow";

        if (_localShadowPlans.Count == 0 || _localShadowEntries.Count == 0)
        {
            graph.RasterPass(
                localPassName,
                new RasterPassDeclaration { Depth = depth, DepthArrayLayer = 1u },
                static (_, _) => { });
        }
        else
        {
            EnsureLocalShadowLayouts();
            var plans = _localShadowPlans.ToArray();
            var runs = _localShadowRuns.ToArray();
            var localViewsBuf = graph.UploadBuffer<float>("icicle.localShadowViews", vSpan);
            var localVisBuf = graph.UploadBuffer<uint>("icicle.localShadowVisible", CollectionsMarshal.AsSpan(_localShadowEntries));
            var geomBuf = graph.Published<GraphBuffer>(PublishedResources.GeometryPool);
            var instBuf = graph.Published<GraphBuffer>(PublishedResources.InstancePool);
            var matBuf = graph.Published<GraphBuffer>(PublishedResources.Materials);
            var tableBuf = graph.Published<GraphBuffer>(PublishedResources.TexturePages);
            GraphBuffer? zeroBuf = _zeroBucket is not null ? graph.ImportBuffer($"{localPassName}.zeroBucket", _zeroBucket) : null;

            var reads = new List<GraphAccess>
            {
                GraphAccess.Read(localViewsBuf, GraphBufferUsage.Uniform),
                GraphAccess.Read(geomBuf, GraphBufferUsage.Storage),
                GraphAccess.Read(instBuf, GraphBufferUsage.Storage),
                GraphAccess.Read(matBuf, GraphBufferUsage.Storage),
                GraphAccess.Read(localVisBuf, GraphBufferUsage.Storage),
                GraphAccess.Read(tableBuf, GraphBufferUsage.Storage),
            };
            if (zeroBuf is { } zb) reads.Add(GraphAccess.Read(zb, GraphBufferUsage.Uniform));

            var device = _session.Device;
            var drawLayout = _localShadowDrawLayout!;
            graph.RasterPass(
                localPassName,
                new RasterPassDeclaration
                {
                    Depth = depth,
                    DepthArrayLayer = 1u,
                    Reads = reads,
                },
                (enc, r) =>
                {
                    var bgEntries = new List<GpuBindGroupEntry>
                    {
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(localViewsBuf), 0, (ulong)ViewUniform.Bytes),
                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(geomBuf)),
                        GpuBindGroupEntry.FromBuffer(2, r.Buffer(instBuf)),
                        GpuBindGroupEntry.FromBuffer(3, r.Buffer(matBuf)),
                        GpuBindGroupEntry.FromBuffer(4, r.Buffer(localVisBuf)),
                    };
                    if (zeroBuf is { } zb2)
                        bgEntries.Add(GpuBindGroupEntry.FromBuffer(5, r.Buffer(zb2), 0, 16));
                    var group0 = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                    {
                        Layout = drawLayout,
                        Entries = bgEntries,
                    }));
                    enc.SetBindGroup(1, _pages.GetBindGroup(r.Buffer(tableBuf)));

                    Span<uint> dynOff = stackalloc uint[1];
                    for (var p = 0; p < plans.Length; p++)
                    {
                        var plan = plans[p];
                        enc.SetViewport(plan.X, plan.Y, plan.Size, plan.Size, 0f, 1f);
                        enc.SetScissorRect(plan.X, plan.Y, plan.Size, plan.Size);
                        dynOff[0] = plan.ViewOffset;
                        enc.SetBindGroup(0, group0, dynOff);
                        var end = plan.RunStart + plan.RunCount;
                        for (var ri = plan.RunStart; ri < end; ri++)
                        {
                            var run = runs[ri];
                            var pipe = run.Pipe.Pipeline;
                            if (pipe is null) continue;
                            r.DrawBucket(run.BucketKey);
                            enc.SetPipeline(pipe);
                            enc.Draw(ClusterCuller.VerticesPerCluster, run.ClusterCount, 0, run.FirstEntry);
                        }
                    }
                });
        }

        graph.Publish(PublishedResources.ShadowMap, depth);
        graph.Publish(PublishedResources.LocalShadows, localShadowsBuf);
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

        var words = _instances.Words;
        var f32 = MemoryMarshal.Cast<uint, float>(words);
        _sortedTransparent.Clear();
        var totalClusters = 0u;

        for (var i = 0; i < _transparentSlots.Count; i++)
        {
            var (slot, bucket) = _transparentSlots[i];
            var at = slot * InstancePool.RecordWords;
            var rawClusters = words[at + 17];
            if (rawClusters == 0u) continue;
            var isDeformed = (words[at + 19] & InstancePool.FlagDeformed) != 0u;
            var isStreamed = !isDeformed && words[at + 25] != GeometryPool.NoStreamingPageBase;
            var leafClusters = words[at + 23];
            var clusterCount = isStreamed || leafClusters == 0u ? rawClusters : leafClusters;
            var firstCluster = words[at + 16];

            var bx = f32[at + 12];
            var by = f32[at + 13];
            var bz = f32[at + 14];
            var wx = f32[at] * bx + f32[at + 1] * by + f32[at + 2] * bz + f32[at + 3];
            var wy = f32[at + 4] * bx + f32[at + 5] * by + f32[at + 6] * bz + f32[at + 7];
            var wz = f32[at + 8] * bx + f32[at + 9] * by + f32[at + 10] * bz + f32[at + 11];

            if (!isDeformed)
            {
                var sx2 = f32[at] * f32[at] + f32[at + 4] * f32[at + 4] + f32[at + 8] * f32[at + 8];
                var sy2 = f32[at + 1] * f32[at + 1] + f32[at + 5] * f32[at + 5] + f32[at + 9] * f32[at + 9];
                var sz2 = f32[at + 2] * f32[at + 2] + f32[at + 6] * f32[at + 6] + f32[at + 10] * f32[at + 10];
                var radius = f32[at + 15] * MathF.Sqrt(MathF.Max(sx2, MathF.Max(sy2, sz2)));
                if (radius > 0f)
                {
                    var inside = true;
                    for (var k = 0; k < 6; k++)
                    {
                        var p = 4 * k;
                        if (planes[p] * wx + planes[p + 1] * wy + planes[p + 2] * wz + planes[p + 3] < -radius)
                        {
                            inside = false;
                            break;
                        }
                    }
                    if (!inside) continue;
                }
            }

            var viewZ = vfw[2] * wx + vfw[6] * wy + vfw[10] * wz + vfw[14];
            if (float.IsNaN(viewZ)) viewZ = 0f;
            _sortedTransparent.Add(new SortedTransparent(slot, bucket, firstCluster, clusterCount, viewZ));
            totalClusters += clusterCount;
        }

        if (_sortedTransparent.Count == 0 || totalClusters == 0u) return;

        _sortedTransparent.Sort(static (a, b) =>
        {
            var cmp = a.ViewZ.CompareTo(b.ViewZ);
            return cmp != 0 ? cmp : a.Slot.CompareTo(b.Slot);
        });

        var reactiveMask = graph.TryPublished<GraphTexture>(PublishedResources.ReactiveMask);
        var withReactive = reactiveMask is not null;
        var specs = Materials.DrawBucketSpecs;

        _transparentEntries.Clear();
        _transparentRuns.Clear();
        for (var i = 0; i < _sortedTransparent.Count; i++)
        {
            var item = _sortedTransparent[i];
            var spec = specs[item.Bucket];
            var pipe = PipelineOf(spec, withReactive);
            if (pipe is null) continue;

            var firstEntry = (uint)(_transparentEntries.Count / 2);
            for (var c = 0u; c < item.ClusterCount; c++)
            {
                _transparentEntries.Add((uint)item.Slot);
                _transparentEntries.Add(item.FirstCluster + c);
            }

            if (_transparentRuns.Count > 0 && ReferenceEquals(_transparentRuns[^1].Pipe, pipe))
            {
                var prev = _transparentRuns[^1];
                _transparentRuns[^1] = prev with { ClusterCount = prev.ClusterCount + item.ClusterCount };
            }
            else
            {
                _transparentRuns.Add(new TransparentRun(pipe, spec.Key, firstEntry, item.ClusterCount));
            }
        }
        if (_transparentEntries.Count == 0 || _transparentRuns.Count == 0) return;

        var runs = _transparentRuns.ToArray();
        var passName = ShortPassName(_path.Features.Transparent);
        var viewBuf = graph.Published<GraphBuffer>(PublishedResources.View);
        var geomBuf = graph.Published<GraphBuffer>(PublishedResources.GeometryPool);
        var instBuf = graph.Published<GraphBuffer>(PublishedResources.InstancePool);
        var matBuf = graph.Published<GraphBuffer>(PublishedResources.Materials);
        var transVisBuf = graph.UploadBuffer<uint>("icicle.transparentVisible", CollectionsMarshal.AsSpan(_transparentEntries));
        GraphBuffer? zeroBuf = _zeroBucket is not null ? graph.ImportBuffer($"{passName}.zeroBucket", _zeroBucket) : null;
        var shading = ShadingOf(graph, context, TransparentPass);

        var reads = new List<GraphAccess>
        {
            GraphAccess.Read(viewBuf, GraphBufferUsage.Uniform),
            GraphAccess.Read(geomBuf, GraphBufferUsage.Storage),
            GraphAccess.Read(instBuf, GraphBufferUsage.Storage),
            GraphAccess.Read(matBuf, GraphBufferUsage.Storage),
            GraphAccess.Read(transVisBuf, GraphBufferUsage.Storage),
        };
        if (zeroBuf is { } zb) reads.Add(GraphAccess.Read(zb, GraphBufferUsage.Uniform));
        reads.AddRange(shading.Reads);

        var device = _session.Device;
        graph.RasterPass(
            passName,
            new RasterPassDeclaration
            {
                Color = reactiveMask is { } rm ? [sceneColor, rm] : [sceneColor],
                Depth = sceneDepth,
                DepthReadOnly = true,
                Reads = reads,
            },
            (enc, r) =>
            {
                var bgEntries = new List<GpuBindGroupEntry>
                {
                    GpuBindGroupEntry.FromBuffer(0, r.Buffer(viewBuf)),
                    GpuBindGroupEntry.FromBuffer(1, r.Buffer(geomBuf)),
                    GpuBindGroupEntry.FromBuffer(2, r.Buffer(instBuf)),
                    GpuBindGroupEntry.FromBuffer(3, r.Buffer(matBuf)),
                    GpuBindGroupEntry.FromBuffer(4, r.Buffer(transVisBuf)),
                };
                if (zeroBuf is { } zb2)
                    bgEntries.Add(GpuBindGroupEntry.FromBuffer(5, r.Buffer(zb2), 0, 16));
                var group0 = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor { Layout = _drawLayout, Entries = bgEntries }));
                if (zeroBuf is not null)
                {
                    Span<uint> dynOff = [0u];
                    enc.SetBindGroup(0, group0, dynOff);
                }
                else
                {
                    enc.SetBindGroup(0, group0);
                }
                shading.Bind(enc, r);

                for (var i = 0; i < runs.Length; i++)
                {
                    var run = runs[i];
                    var pipe = run.Pipe.Pipeline;
                    if (pipe is null) continue;
                    r.DrawBucket(run.BucketKey);
                    enc.SetPipeline(pipe);
                    enc.Draw(ClusterCuller.VerticesPerCluster, run.ClusterCount, 0, run.FirstEntry);
                }
            });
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
        if (_zeroBucket is not null)
        {
            _zeroBucket.Destroy();
            _zeroBucket.Dispose();
        }
        _sunShadow.Dispose();
        _drawLayout.Dispose();
        _localShadowDrawLayout?.Dispose();
        _localShadowRasterLayout?.Dispose();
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
