using System.Runtime.InteropServices;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Extract;
using Icicle.Render.Features;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Shaders;

namespace Icicle.Render.VisibilityBuffer;

/// <summary>
/// Hardware Visibility Buffer 3D Render Path (<c>icicle.visibilityBuffer</c>):
/// shared two-pass HZB GPU cluster culling, <c>r32uint</c> visibility ID rasterization
/// (<c>((visIdx &lt;&lt; 7) | triIdx) + 1</c>), 8x8 tile shading-bin classification, and per-bin
/// deferred compute shading resolve within WebGPU default binding limits.
/// </summary>
public sealed class VisibilityBufferRenderer : IClusterStatsReader, IDisposable
{
    public const string PathId = "icicle.visibilityBuffer";
    private const int OffsetAlignment = 256;
    private const int ClassifyBins = 64;

    public static RenderPath DefaultPath { get; } = new(
        PathId,
        [
            "icicle.visCull",
            "icicle.visShadow",
            "icicle.visRaster",
            "icicle.visResolve",
            "icicle.ssr",
            "icicle.visOutline",
            "icicle.ssao",
            "icicle.ssil",
            "icicle.volumetricFog",
            "icicle.sky",
            "icicle.motion_vectors",
            "icicle.visTransparent",
            "icicle.dof",
            "icicle.upscale",
            "icicle.motionBlur",
            "icicle.tonemap",
            "icicle.view_mode",
            "icicle.grid",
            "icicle.highlight",
            "icicle.debug_draw",
        ],
        new Dictionary<string, object?>(StringComparer.Ordinal) { ["tonemap"] = "pbrNeutral" });

    private const string ShadingBinStruct = """
struct ShadingBin {
  bin: u32,
  max_tiles: u32,
  size: vec2u,
}

const max_dispatch_x = 65535u;

// Each bin's tile list is a count followed by max_tiles packed tile coordinates.
fn tile_list_base(b: u32, max_tiles: u32) -> u32 { return b * (max_tiles + 1u); }
""";

    private static readonly IReadOnlyDictionary<string, int> ClassifyConstants =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["materials_group"] = 0,
            ["materials_binding"] = 4,
        };

    internal static readonly IReadOnlyDictionary<string, int> ResolveConstants =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["geometry_group"] = 0,
            ["geometry_binding"] = 2,
            ["materials_group"] = 0,
            ["materials_binding"] = 4,
        };

    private static readonly string ClassifyTilesShader = $$"""
import icicle_instance_pool::Instance;
import icicle_material_table::header;

{{ShadingBinStruct}}
@group(0) @binding(0) var<uniform> cfg: ShadingBin;
@group(0) @binding(1) var vis_buffer: texture_2d<u32>;
@group(0) @binding(2) var<storage, read> visible: array<vec2u>;
@group(0) @binding(3) var<storage, read> instances: array<Instance>;
@group(0) @binding(5) var<storage, read_write> tile_lists: array<u32>;
@group(0) @binding(6) var<storage, read_write> resolve_dispatch: array<atomic<u32>>;
@group(0) @binding(7) var scene_id: texture_storage_2d<r32uint, write>;

var<workgroup> tile_mask: array<atomic<u32>, 2>;

fn bin_count() -> u32 { return arrayLength(&resolve_dispatch) / 4u; }

@compute @workgroup_size(64) fn reset_dispatch(@builtin(global_invocation_id) id: vec3u) {
  let b = id.x;
  if (b >= bin_count()) { return; }
  atomicStore(&resolve_dispatch[b * 4u], 0u);
  atomicStore(&resolve_dispatch[b * 4u + 1u], 1u);
  atomicStore(&resolve_dispatch[b * 4u + 2u], 1u);
  atomicStore(&resolve_dispatch[b * 4u + 3u], 0u);
}

@compute @workgroup_size(8, 8) fn classify(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
  @builtin(local_invocation_index) lidx: u32,
) {
  if (lidx < 2u) { atomicStore(&tile_mask[lidx], 0u); }
  workgroupBarrier();

  let px = wg.xy * 8u + lid.xy;
  if (all(px < cfg.size)) {
    let vis = textureLoad(vis_buffer, px, 0).r;
    if (vis != 0u) {
      let slot = visible[(vis - 1u) >> 7u].x;
      textureStore(scene_id, px, vec4u(slot + 1u, 0u, 0u, 0u));
      let bin = header(instances[slot].material).shading_bin - cfg.bin;
      if (bin < {{ClassifyBins}}u) { atomicOr(&tile_mask[bin >> 5u], 1u << (bin & 31u)); }
    }
  }
  workgroupBarrier();

  let bin = cfg.bin + lidx;
  if (bin < bin_count()) {
    let bit = (atomicLoad(&tile_mask[lidx >> 5u]) >> (lidx & 31u)) & 1u;
    if (bit != 0u) {
      let at = atomicAdd(&resolve_dispatch[bin * 4u + 3u], 1u);
      if (at < cfg.max_tiles) { tile_lists[tile_list_base(bin, cfg.max_tiles) + 1u + at] = wg.x | (wg.y << 16u); }
    }
  }
}

// Folds each bin's tile count into a 2-D resolve dispatch that stays within the per-dimension limit.
@compute @workgroup_size(64) fn fold_dispatch(@builtin(global_invocation_id) id: vec3u) {
  let b = id.x;
  if (b >= bin_count()) { return; }
  let count = min(atomicLoad(&resolve_dispatch[b * 4u + 3u]), cfg.max_tiles);
  tile_lists[tile_list_base(b, cfg.max_tiles)] = count;
  atomicStore(&resolve_dispatch[b * 4u], min(count, max_dispatch_x));
  atomicStore(&resolve_dispatch[b * 4u + 1u], (count + max_dispatch_x - 1u) / max_dispatch_x);
}
""";

    private static readonly string ResolveEntry = $$"""
import icicle_instance_pool::Instance;
import icicle_material_table::header;
import icicle_draw::{view, sun_shadow};
import icicle_draw::triangle::{Triangle, triangle_at, surface_input_of};
import icicle_draw::surface_light::{light_surface, sun_light};
import icicle_draw::lightmap::{apply_instance_lightmap, eval_instance_lightmap, lightmap_density_color};
import icicle::shading::SurfaceInput;
import icicle::gi::{set_hemisphere, set_gi_context, irradiance, lightmap_has_direct, packed_surface};
import icicle::frame::set_time;
import icicle_draw::view_mode::{
  mode_unlit, mode_lighting, mode_wireframe, mode_lit_wireframe, mode_gi_irradiance, mode_lightmap, mode_lightmap_density, wireframe_base, neutral_lit,
};

{{ShadingBinStruct}}
@group(0) @binding(1) var<uniform> bin_cfg: ShadingBin;
@group(0) @binding(3) var<storage, read> instances: array<Instance>;
@group(0) @binding(5) var<storage, read> visible: array<vec2u>;
@group(0) @binding(6) var<storage, read> tile_lists: array<u32>;
@group(0) @binding(7) var vis_buffer: texture_2d<u32>;
@group(0) @binding(8) var scene_color: texture_storage_2d<rgba16float, write>;
@group(0) @binding(9) var scene_normal: texture_storage_2d<rgba16float, write>;
@group(0) @binding(10) var scene_surface: texture_storage_2d<rgba32uint, write>;

var<workgroup> aabb_min: array<vec3f, 64>;
var<workgroup> aabb_max: array<vec3f, 64>;
var<workgroup> tile_lights: array<u32, 256>;
var<workgroup> tile_light_count: atomic<u32>;

fn shade_tile(s: model::Surface, input: SurfaceInput, v: vec3f, tile_count: u32) -> vec3f {
  light_surface(
    input,
    v,
    instances[input.instance].lightmap_texture,
    instances[input.instance].lightmap_params,
    instances[input.instance].lightmap_st,
  );
  var lit = model::indirect(s, v);
  if (lightmap_has_direct()) { return lit; }
  lit += model::direct(s, sun_light(input), v);
  for (var li = 0u; li < tile_count; li += 1u) {
    let l = icicle_draw::eval_dynamic_light(tile_lights[li], input.position, input.normal);
    if (any(l.color > vec3f(0.0))) {
      lit += model::direct(s, l, v);
    }
  }
  return lit;
}

@compute @workgroup_size(8, 8) fn resolve(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
  @builtin(local_invocation_index) lidx: u32,
) {
  let base = tile_list_base(bin_cfg.bin, bin_cfg.max_tiles);
  let tile = wg.x + wg.y * max_dispatch_x;
  let packed = tile_lists[base + 1u + tile];
  let px = vec2u(packed & 0xffffu, packed >> 16u) * 8u + lid.xy;
  var is_active = tile < tile_lists[base] && all(px < bin_cfg.size);
  var vis = 0u;
  if (is_active) {
    vis = textureLoad(vis_buffer, px, 0).r;
    is_active = vis != 0u;
  }

  var slot = 0u;
  var inst: Instance;
  var mat_params = 0u;
  var seen: Triangle;

  if (is_active) {
    let payload = vis - 1u;
    let entry = visible[payload >> 7u];
    slot = entry.x;
    inst = instances[slot];
    let mat_h = header(inst.material);
    mat_params = mat_h.params;
    is_active = mat_h.shading_bin == bin_cfg.bin;
    if (is_active) {
      let size = vec2f(bin_cfg.size);
      seen = triangle_at(inst, entry.y, payload & 0x7fu, (vec2f(px) + 0.5) / size, size);
    }
  }

  // All barriers stay in top-level uniform control flow across the 8x8 workgroup.
  aabb_min[lidx] = select(vec3f(1e30), seen.world, is_active);
  aabb_max[lidx] = select(vec3f(-1e30), seen.world, is_active);
  if (lidx == 0u) { atomicStore(&tile_light_count, 0u); }
  workgroupBarrier();

  for (var s = 32u; s > 0u; s >>= 1u) {
    if (lidx < s) {
      aabb_min[lidx] = min(aabb_min[lidx], aabb_min[lidx + s]);
      aabb_max[lidx] = max(aabb_max[lidx], aabb_max[lidx + s]);
    }
    workgroupBarrier();
  }

  let light_count = icicle_draw::dynamic_light_count();
  let tmin = aabb_min[0];
  let tmax = aabb_max[0];
  if (light_count > 0u && tmin.x <= tmax.x) {
    for (var i = lidx; i < light_count; i += 64u) {
      if (icicle_draw::light_intersects_aabb(i, tmin, tmax)) {
        let dst = atomicAdd(&tile_light_count, 1u);
        if (dst < 256u) { tile_lights[dst] = i; }
      }
    }
  }
  workgroupBarrier();

  if (!is_active) { return; }
  let tile_count = min(atomicLoad(&tile_light_count), 256u);
  let b = seen.at;
  let l = b.lambda;
  set_time(view.frame.x);
  let input = surface_input_of(seen, inst, slot);

  let view_n = normalize((view.view_from_world * vec4f(input.normal, 0.0)).xyz);
  textureStore(scene_normal, px, vec4f(view_n, 0.0));

  set_footprint(seen.world_ddx * view.frame.z, seen.world_ddy * view.frame.z);
  let s = with_decals(model::surface(params::load(mat_params), input), input, vec2f(px), inst.flags);
  let v = normalize(view.camera.xyz - seen.world);
  let mode = view.mode.x;
  var rgb: vec3f;
  if (mode == mode_unlit) {
    set_hemisphere(vec3f(1.0), vec3f(1.0));
    rgb = model::resolve(s, model::indirect(s, v), v).rgb;
  } else if (mode == mode_lighting) {
    rgb = neutral_lit(input, v, view.sky.rgb, view.ground.rgb, view.sun_direction.xyz, view.sun_color.rgb, sun_shadow(input.position, input.normal));
  } else if (mode == mode_wireframe) {
    let fw = max(abs(b.ddx) + abs(b.ddy), vec3f(1e-6));
    let d = l / fw;
    let a = 1.0 - saturate(min(d.x, min(d.y, d.z)) - 0.75 + 0.5);
    rgb = mix(wireframe_base, vec3f(0.8), a);
  } else if (mode == mode_gi_irradiance) {
    let n_unit = normalize(input.normal);
    set_hemisphere(view.sky.rgb, view.ground.rgb);
    set_gi_context(input.position, n_unit, v);
    if (inst.lightmap_texture != 0u || (inst.lightmap_params & 1u) != 0u) {
      apply_instance_lightmap(inst.lightmap_texture, inst.lightmap_params, inst.lightmap_st, input);
    }
    rgb = irradiance(n_unit);
  } else if (mode == mode_lightmap) {
    let lm = eval_instance_lightmap(inst.lightmap_texture, inst.lightmap_params, inst.lightmap_st, input);
    rgb = select(vec3f(0.03, 0.03, 0.05), lm.rgb, lm.a > 0.0);
  } else if (mode == mode_lightmap_density) {
    rgb = lightmap_density_color(inst.lightmap_texture, inst.lightmap_params, inst.lightmap_st, input);
  } else {
    rgb = model::resolve(s, shade_tile(s, input, v, tile_count), v).rgb;
    if (textureDimensions(scene_surface).x > 1u) { textureStore(scene_surface, px, packed_surface()); }
    if (mode == mode_lit_wireframe) {
      let fw = max(abs(b.ddx) + abs(b.ddy), vec3f(1e-6));
      let d = l / fw;
      let a = 1.0 - saturate(min(d.x, min(d.y, d.z)) - 0.75 + 0.5);
      rgb = mix(rgb, vec3f(0.0), 0.6 * a);
    }
  }
  textureStore(scene_color, px, vec4f(rgb, 1.0));
}
""";

    private readonly GpuSession _session;
    private readonly OpaqueGeometry.OpaqueGeometry _opaqueGeometry;
    private readonly IGpuBindGroupLayout _classifyLayout;
    private readonly IGpuBindGroupLayout _resolveLayout;
    private readonly IGpuPipelineLayout _classifyPipeLayout;
    private readonly IGpuPipelineLayout _resolvePipeLayout;
    private readonly CachedPipeline<IGpuComputePipeline> _resetDispatchPipe;
    private readonly CachedPipeline<IGpuComputePipeline> _classifyPipe;
    private readonly CachedPipeline<IGpuComputePipeline> _foldDispatchPipe;
    private readonly Dictionary<string, CachedPipeline<IGpuComputePipeline>> _resolvePipelines = new(StringComparer.Ordinal);
    private ShaderSource? _errorColor;

    /// <summary>One pixel wide, by which the shader knows that nothing reads the surfaces.</summary>
    private static readonly SharedKey<IGpuTexture> NoSurfaceKey = new(static session => session.CreateTexture(new GpuTextureDescriptor
    {
        Label = "icicle.sceneSurface.none",
        Format = GpuTextureFormat.Rgba32Uint,
        Size = new GpuExtent3D(1, 1, 1),
        Usage = GpuTextureUsage.StorageBinding,
    }));

    public MaterialTable Materials => _opaqueGeometry.Materials;
    public RenderPath Path => DefaultPath;
    public IReadOnlyList<IViewFeature> Features { get; }

    public static ShaderLibrary BuildLibrary(IReadOnlyList<ShadingModelDefinition> models)
    {
        var modules = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./classify.wesl"] = ClassifyTilesShader,
        };
        foreach (var model in models)
        {
            var id = MaterialSchema.SnakeCase(model.Id);
            modules[$"./resolve/{id}.wesl"] = DrawShaders.OpaqueModelEntry(model, ResolveEntry);
        }
        return ShaderLibrary.GetOrAdd("icicle_vis", modules);
    }

    public VisibilityBufferRenderer(OpaqueGeometryOptions options)
    {
        _session = options.Session;
        var device = _session.Device;
        var tier = _session.Tier;

        _opaqueGeometry = new OpaqueGeometry.OpaqueGeometry(
            options,
            new OpaquePath
            {
                Name = "icicle.vis",
                KeyPrefix = "vis/",
                Features = new OpaquePathFeatures(
                    Cull: "icicle.visCull",
                    Shadow: "icicle.visShadow",
                    Raster: "icicle.visRaster",
                    Shade: "icicle.visResolve",
                    Outline: "icicle.visOutline",
                    Transparent: "icicle.visTransparent"),
                Libraries = static models => [BuildLibrary(models)],
                Raster = new OpaqueRasterSpec(
                    "icicle_draw::vis_raster",
                    [new(PublishedResources.VisBuffer, GpuTextureFormat.R32Uint)],
                    new Dictionary<string, bool>(StringComparer.Ordinal) { ["icicle_vis_id"] = true }),
                ShadowStages = GpuShaderStage.Fragment | GpuShaderStage.Compute,
                ShadowPages = true,
            });

        static GpuBindGroupLayoutEntry C(uint b, GpuBufferBindingLayout? buf = null, GpuTextureBindingLayout? tex = null, GpuStorageTextureBindingLayout? st = null) =>
            new() { Binding = b, Visibility = GpuShaderStage.Compute, Buffer = buf, Texture = tex, StorageTexture = st };

        var uniform = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform };
        var binUniform = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Uniform, HasDynamicOffset = true };
        var read = new GpuBufferBindingLayout { Type = GpuBufferBindingType.ReadOnlyStorage };
        var write = new GpuBufferBindingLayout { Type = GpuBufferBindingType.Storage };
        var uints = new GpuTextureBindingLayout { SampleType = GpuTextureSampleType.Uint };

        _classifyLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.vis.classify",
            Entries =
            [
                C(0, buf: binUniform),
                C(1, tex: uints),
                C(2, buf: read),
                C(3, buf: read),
                C(4, buf: read),
                C(5, buf: write),
                C(6, buf: write),
                C(7, st: new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.R32Uint }),
            ],
        });

        _resolveLayout = device.CreateBindGroupLayout(new GpuBindGroupLayoutDescriptor
        {
            Label = "icicle.vis.resolve",
            Entries =
            [
                C(0, buf: uniform),
                C(1, buf: binUniform),
                C(2, buf: read),
                C(3, buf: read),
                C(4, buf: read),
                C(5, buf: read),
                C(6, buf: read),
                C(7, tex: uints),
                C(8, st: new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.Rgba16Float }),
                C(9, st: new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.Rgba16Float }),
                C(10, st: new GpuStorageTextureBindingLayout { Access = GpuStorageTextureAccess.WriteOnly, Format = GpuTextureFormat.Rgba32Uint }),
            ],
        });

        _classifyPipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = [_classifyLayout] });
        var resolveLayouts = new IGpuBindGroupLayout[1 + _opaqueGeometry.ShadingLayouts.Count];
        resolveLayouts[0] = _resolveLayout;
        for (var i = 0; i < _opaqueGeometry.ShadingLayouts.Count; i++)
            resolveLayouts[i + 1] = _opaqueGeometry.ShadingLayouts[i];
        _resolvePipeLayout = device.CreatePipelineLayout(new GpuPipelineLayoutDescriptor { BindGroupLayouts = resolveLayouts });

        _resetDispatchPipe = _session.Pipelines.Compute(
            $"icicle.vis.resetDispatch/{tier}",
            new ComputePipelineRequest(
                () => _opaqueGeometry.Link("icicle_vis::classify", null, ClassifyConstants),
                new ComputePipelineState
                {
                    Label = "icicle.vis.resetDispatch",
                    Layout = _classifyPipeLayout,
                    Compute = new ComputeStageState { EntryPoint = "reset_dispatch" },
                }));
        _classifyPipe = _session.Pipelines.Compute(
            $"icicle.vis.classify/{tier}",
            new ComputePipelineRequest(
                () => _opaqueGeometry.Link("icicle_vis::classify", null, ClassifyConstants),
                new ComputePipelineState
                {
                    Label = "icicle.vis.classify",
                    Layout = _classifyPipeLayout,
                    Compute = new ComputeStageState { EntryPoint = "classify" },
                }));
        _foldDispatchPipe = _session.Pipelines.Compute(
            $"icicle.vis.foldDispatch/{tier}",
            new ComputePipelineRequest(
                () => _opaqueGeometry.Link("icicle_vis::classify", null, ClassifyConstants),
                new ComputePipelineState
                {
                    Label = "icicle.vis.foldDispatch",
                    Layout = _classifyPipeLayout,
                    Compute = new ComputeStageState { EntryPoint = "fold_dispatch" },
                }));

        var resolve = new DelegateViewFeature(
            "icicle.visResolve",
            after: ["icicle.visRaster"],
            before: ["icicle.visOutline", "icicle.tonemap"],
            publishes: [PublishedResources.SceneColor, PublishedResources.SceneNormal, PublishedResources.SceneId, PublishedResources.SceneSurface],
            setup: SetupResolve);

        Features =
        [
            _opaqueGeometry.CullFeature,
            _opaqueGeometry.ShadowFeature,
            _opaqueGeometry.RasterFeature,
            resolve,
            _opaqueGeometry.OutlineFeature,
            _opaqueGeometry.TransparentFeature,
        ];
    }

    public CachedPipeline<IGpuComputePipeline> ResolvePipelineOf(ShadingBinSpec bin)
    {
        if (_resolvePipelines.TryGetValue(bin.Key, out var cached)) return cached;
        _errorColor ??= _opaqueGeometry.LinkModel(
            "icicle_vis::resolve",
            BuiltInShadingModels.PositionOnly.Id,
            [],
            null,
            ResolveConstants);
        cached = _session.Pipelines.Compute(
            $"icicle.vis.resolve/{bin.Key}/{_session.Tier}",
            new ComputePipelineRequest(
                () => _opaqueGeometry.LinkModel("icicle_vis::resolve", bin.ModelId, bin.Switches, null, ResolveConstants),
                new ComputePipelineState
                {
                    Label = $"icicle.vis.resolve/{bin.Key}",
                    Layout = _resolvePipeLayout,
                    Compute = new ComputeStageState { EntryPoint = "resolve" },
                },
                Fallback: _errorColor));
        _resolvePipelines[bin.Key] = cached;
        return cached;
    }

    private void SetupResolve(IGraphBuilder graph, ViewContext context)
    {
        var view = CameraView.FromContext(context);
        var (width, height) = OpaqueGeometry.OpaqueGeometry.ViewSizeOf(view);
        uint[] size = [width, height];
        var tilesX = (width + 7u) / 8u;
        var tilesY = (height + 7u) / 8u;
        var maxTiles = Math.Max(1u, tilesX * tilesY);
        var bins = Materials.ShadingBins;
        for (var i = 0; i < bins.Count; i++) ResolvePipelineOf(bins[i]);
        var binCount = bins.Count;
        var room = Math.Max(1, binCount);

        var cc = view.ClearColor;
        var clear = cc is { Length: >= 4 } ? new GpuColor(cc[0], cc[1], cc[2], cc[3]) : new GpuColor(0, 0, 0, 0);
        var sceneColor = graph.CreateTexture(PublishedResources.SceneColor, new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.Rgba16Float,
            Size = size,
            ClearColor = clear,
        });
        var sceneNormal = graph.CreateTexture(PublishedResources.SceneNormal, new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.Rgba16Float,
            Size = size,
        });
        var sceneId = graph.CreateTexture(PublishedResources.SceneId, new GraphTextureDescriptor
        {
            Format = GpuTextureFormat.R32Uint,
            Size = size,
        });

        var visBuffer = graph.Published<GraphTexture>(PublishedResources.VisBuffer);
        var viewUniforms = graph.Published<GraphBuffer>(PublishedResources.View);
        var geometryBuffer = graph.Published<GraphBuffer>(PublishedResources.GeometryPool);
        var instanceBuffer = graph.Published<GraphBuffer>(PublishedResources.InstancePool);
        var materialBuffer = graph.Published<GraphBuffer>(PublishedResources.Materials);
        var visibleBuffer = graph.Published<GraphBuffer>(PublishedResources.VisibleClusters);

        const int strideWords = OffsetAlignment / 4;
        var binWords = new uint[strideWords * room];
        for (var b = 0; b < room; b++)
        {
            var at = strideWords * b;
            binWords[at] = (uint)b;
            binWords[at + 1] = maxTiles;
            binWords[at + 2] = width;
            binWords[at + 3] = height;
        }
        var binUniforms = graph.UploadBuffer("icicle.visResolveBins", binWords.AsSpan());
        // shortcut: each Shading Bin reserves space for every tile; switch to a shared compacted list when bin counts grow large.
        var tileLists = graph.CreateBuffer("icicle.visTileLists", new GraphBufferDescriptor(4UL * (maxTiles + 1UL) * (ulong)room));
        var resolveDispatch = graph.CreateBuffer("icicle.visResolveDispatch", new GraphBufferDescriptor(16UL * (ulong)room));

        var device = _session.Device;
        graph.RasterPass("visClear", new RasterPassDeclaration { Color = [sceneColor, sceneNormal, sceneId] }, static (_, _) => { });
        var surface = _opaqueGeometry.SurfaceOf(graph, context);
        if (surface is { } recorded)
            graph.RasterPass("visClearSurface", new RasterPassDeclaration { Color = [recorded] }, static (_, _) => { });

        graph.ComputePass(
            "visClassify",
            new PassDeclaration
            {
                Reads =
                [
                    GraphAccess.Read(binUniforms, GraphBufferUsage.Uniform),
                    GraphAccess.Read(visBuffer, GraphTextureUsage.Sampled),
                    GraphAccess.Read(visibleBuffer, GraphBufferUsage.Storage),
                    GraphAccess.Read(instanceBuffer, GraphBufferUsage.Storage),
                    GraphAccess.Read(materialBuffer, GraphBufferUsage.Storage),
                ],
                Writes =
                [
                    GraphAccess.Write(tileLists, GraphBufferUsage.Storage),
                    GraphAccess.Write(resolveDispatch, GraphBufferUsage.Storage),
                    GraphAccess.Write(sceneId, GraphTextureUsage.Storage),
                ],
            },
            (pass, r) =>
            {
                var resetPipe = _resetDispatchPipe.Pipeline;
                var clsPipe = _classifyPipe.Pipeline;
                var foldPipe = _foldDispatchPipe.Pipeline;
                if (resetPipe is null || clsPipe is null || foldPipe is null) return;
                var classifyGroup = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = _classifyLayout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(binUniforms), 0, 16),
                        GpuBindGroupEntry.FromTextureView(1, r.Texture(visBuffer).CreateView()),
                        GpuBindGroupEntry.FromBuffer(2, r.Buffer(visibleBuffer)),
                        GpuBindGroupEntry.FromBuffer(3, r.Buffer(instanceBuffer)),
                        GpuBindGroupEntry.FromBuffer(4, r.Buffer(materialBuffer)),
                        GpuBindGroupEntry.FromBuffer(5, r.Buffer(tileLists)),
                        GpuBindGroupEntry.FromBuffer(6, r.Buffer(resolveDispatch)),
                        GpuBindGroupEntry.FromTextureView(7, r.Texture(sceneId).CreateView()),
                    ],
                }));
                Span<uint> dyn = stackalloc uint[1];
                dyn[0] = 0u;
                pass.SetPipeline(resetPipe);
                pass.SetBindGroup(0, classifyGroup, dyn);
                pass.DispatchWorkgroups((uint)((room + 63) / 64));

                pass.SetPipeline(clsPipe);
                for (var first = 0; first < binCount; first += ClassifyBins)
                {
                    dyn[0] = (uint)(first * OffsetAlignment);
                    pass.SetBindGroup(0, classifyGroup, dyn);
                    pass.DispatchWorkgroups(tilesX, tilesY);
                }

                dyn[0] = 0u;
                pass.SetPipeline(foldPipe);
                pass.SetBindGroup(0, classifyGroup, dyn);
                pass.DispatchWorkgroups((uint)((room + 63) / 64));
            });

        var shading = _opaqueGeometry.ShadingComputeOf(graph, context);
        var resolveReads = new List<GraphAccess>
        {
            GraphAccess.Read(viewUniforms, GraphBufferUsage.Uniform),
            GraphAccess.Read(binUniforms, GraphBufferUsage.Uniform),
            GraphAccess.Read(visBuffer, GraphTextureUsage.Sampled),
            GraphAccess.Read(geometryBuffer, GraphBufferUsage.Storage),
            GraphAccess.Read(instanceBuffer, GraphBufferUsage.Storage),
            GraphAccess.Read(materialBuffer, GraphBufferUsage.Storage),
            GraphAccess.Read(visibleBuffer, GraphBufferUsage.Storage),
            GraphAccess.Read(tileLists, GraphBufferUsage.Storage),
            GraphAccess.Read(resolveDispatch, GraphBufferUsage.Indirect),
        };
        resolveReads.AddRange(shading.Reads);

        var binSnapshot = bins.ToArray();
        graph.ComputePass(
            "visResolve",
            new PassDeclaration
            {
                Reads = resolveReads,
                Writes =
                [
                    GraphAccess.Write(sceneColor, GraphTextureUsage.Storage),
                    GraphAccess.Write(sceneNormal, GraphTextureUsage.Storage),
                    .. surface is { } target ? [GraphAccess.Write(target, GraphTextureUsage.Storage)] : (GraphAccess[])[],
                ],
            },
            (pass, r) =>
            {
                if (_resetDispatchPipe.Pipeline is null || _classifyPipe.Pipeline is null || _foldDispatchPipe.Pipeline is null) return;
                var resolveGroup = r.TrackTransient(device.CreateBindGroup(new GpuBindGroupDescriptor
                {
                    Layout = _resolveLayout,
                    Entries =
                    [
                        GpuBindGroupEntry.FromBuffer(0, r.Buffer(viewUniforms)),
                        GpuBindGroupEntry.FromBuffer(1, r.Buffer(binUniforms), 0, 16),
                        GpuBindGroupEntry.FromBuffer(2, r.Buffer(geometryBuffer)),
                        GpuBindGroupEntry.FromBuffer(3, r.Buffer(instanceBuffer)),
                        GpuBindGroupEntry.FromBuffer(4, r.Buffer(materialBuffer)),
                        GpuBindGroupEntry.FromBuffer(5, r.Buffer(visibleBuffer)),
                        GpuBindGroupEntry.FromBuffer(6, r.Buffer(tileLists)),
                        GpuBindGroupEntry.FromTextureView(7, r.Texture(visBuffer).CreateView()),
                        GpuBindGroupEntry.FromTextureView(8, r.Texture(sceneColor).CreateView()),
                        GpuBindGroupEntry.FromTextureView(9, r.Texture(sceneNormal).CreateView()),
                        GpuBindGroupEntry.FromTextureView(10, (surface is { } written ? r.Texture(written) : _session.Shared(NoSurfaceKey)).CreateView()),
                    ],
                }));
                shading.Bind(pass, r);
                var dispatchBuf = r.Buffer(resolveDispatch);
                Span<uint> dyn = stackalloc uint[1];
                for (var b = 0; b < binSnapshot.Length; b++)
                {
                    var pipe = ResolvePipelineOf(binSnapshot[b]).Pipeline;
                    if (pipe is null) continue;
                    dyn[0] = (uint)(b * OffsetAlignment);
                    pass.SetPipeline(pipe);
                    pass.SetBindGroup(0, resolveGroup, dyn);
                    pass.DispatchWorkgroupsIndirect(dispatchBuf, (ulong)(b * 16));
                }
            });

        graph.Publish(PublishedResources.SceneColor, sceneColor);
        graph.Publish(PublishedResources.SceneNormal, sceneNormal);
        graph.Publish(PublishedResources.SceneId, sceneId);
    }

    public Task<ClusterStats> ReadClusterStatsAsync(string viewId) => _opaqueGeometry.ReadClusterStatsAsync(viewId);
    public Task<uint[]> ReadPageFeedbackAsync(string viewId) => _opaqueGeometry.ReadPageFeedbackAsync(viewId);

    public async Task ReadyAsync()
    {
        foreach (var bin in Materials.ShadingBins) ResolvePipelineOf(bin);
        await _opaqueGeometry.ReadyAsync().ConfigureAwait(false);
        await _session.Pipelines.ReadyAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        _opaqueGeometry.Dispose();
        _classifyLayout.Dispose();
        _resolveLayout.Dispose();
        _classifyPipeLayout.Dispose();
        _resolvePipeLayout.Dispose();
    }
}
