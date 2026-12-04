using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Shaders;

namespace Icicle.Render.Extract;

/// <summary>Optional interface implemented by a GI runtime resource to supply DDGI probe counts for <c>giProbes</c> View Mode.</summary>
public interface IGiProbeCountProvider
{
    int TotalProbes { get; }
    float DebugProbeRadius { get; }
}

/// <summary>
/// <c>icicle.view_mode</c>: after <c>icicle.tonemap</c>, overwrites a View in normals, depth, instances,
/// clusters, lod, triangles, motionVectors, reactiveMask, globalSdf, or giProbes mode using the published
/// textures and buffers of its Render Path. Adds zero passes when required resources are absent.
/// </summary>
public static class ViewModeFeature
{
    public const string FeatureId = "icicle.view_mode";

    private static readonly ShaderSource Shader = ShaderSource.RawShader(
        FeatureId,
        """
override decode_srgb: bool;

struct Params {
  viewport: vec4f,
  world_from_view: array<vec4f, 3>,
  view_from_clip: mat4x4f,
  range: vec4f,
}

@group(0) @binding(0) var<uniform> params: Params;
@group(0) @binding(1) var depth: texture_depth_2d;
@group(0) @binding(2) var normal: texture_2d<f32>;
@group(0) @binding(3) var scene_id: texture_2d<u32>;
@group(0) @binding(4) var vis_buffer: texture_2d<u32>;
@group(0) @binding(5) var<storage, read> visible: array<vec2u>;
@group(0) @binding(6) var<storage, read> geometry: array<u32>;
@group(0) @binding(7) var motion_vectors: texture_2d<f32>;
@group(0) @binding(8) var reactive_mask: texture_2d<f32>;

fn texel_for(position: vec4f, dims: vec2u) -> vec2i {
  let uv = (position.xy - params.viewport.xy) / max(params.viewport.zw, vec2f(1.0));
  return clamp(vec2i(uv * vec2f(dims)), vec2i(0), vec2i(dims) - vec2i(1));
}

fn display(c: vec3f) -> vec4f {
  let linear = select(pow((c + 0.055) / 1.055, vec3f(2.4)), c / 12.92, c <= vec3f(0.04045));
  return vec4f(select(c, linear, decode_srgb), 1.0);
}

@fragment fn normals(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let at = texel_for(position, textureDimensions(depth));
  if (textureLoad(depth, at, 0) == 0.0) { return display(vec3f(0.0)); }
  let n = textureLoad(normal, texel_for(position, textureDimensions(normal)), 0).xyz;
  let r = params.world_from_view;
  let world = normalize(vec3f(dot(r[0].xyz, n), dot(r[1].xyz, n), dot(r[2].xyz, n)));
  return display(world * 0.5 + 0.5);
}

@fragment fn depths(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let at = texel_for(position, textureDimensions(depth));
  let d = textureLoad(depth, at, 0);
  if (d == 0.0) { return display(vec3f(0.0)); }
  let ndc = vec2f(position.xy - params.viewport.xy) / params.viewport.zw * vec2f(2.0, -2.0) + vec2f(-1.0, 1.0);
  let p = params.view_from_clip * vec4f(ndc, d, 1.0);
  let distance = max(-p.z / p.w, params.range.x);
  let t = log(distance / params.range.x) / log(params.range.y / params.range.x);
  return display(vec3f(1.0 - saturate(t)));
}

fn hue(h: f32) -> vec3f {
  return saturate(abs(fract(h + vec3f(0.0, 2.0 / 3.0, 1.0 / 3.0)) * 6.0 - 3.0) - 1.0);
}

fn hash_color(id: u32) -> vec3f {
  var h = id * 0x9e3779b9u;
  h ^= h >> 16u;
  h *= 0x85ebca6bu;
  h ^= h >> 13u;
  return mix(vec3f(0.25), hue(f32(h & 0xffffu) / 65536.0), 0.75);
}

@fragment fn instances(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let id = textureLoad(scene_id, texel_for(position, textureDimensions(scene_id)), 0).r;
  if (id == 0u) { return display(vec3f(0.0)); }
  var h = id * 0x9e3779b9u;
  h ^= h >> 16u;
  return display(mix(vec3f(0.25), hue(f32(h & 0xffffu) / 65536.0), 0.75));
}

@fragment fn clusters(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let vis = textureLoad(vis_buffer, texel_for(position, textureDimensions(vis_buffer)), 0).r;
  if (vis == 0u) { return display(vec3f(0.0)); }
  let cluster_id = visible[(vis - 1u) >> 7u].y;
  return display(hash_color(cluster_id + 1u));
}

const cluster_lod_stream = 10u;
const cluster_lod_stride = 12u;
const cluster_lod_meta_word = 10u;

@fragment fn lods(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let vis = textureLoad(vis_buffer, texel_for(position, textureDimensions(vis_buffer)), 0).r;
  if (vis == 0u) { return display(vec3f(0.0)); }
  let cluster_id = visible[(vis - 1u) >> 7u].y;
  let lod_base = geometry[cluster_lod_stream];
  let level = geometry[lod_base + cluster_lod_stride * cluster_id + cluster_lod_meta_word] & 0xffu;
  let palette = array<vec3f, 6>(
    vec3f(0.18, 0.78, 0.28),
    vec3f(0.15, 0.78, 0.85),
    vec3f(0.95, 0.85, 0.18),
    vec3f(0.95, 0.48, 0.12),
    vec3f(0.90, 0.18, 0.22),
    vec3f(0.85, 0.22, 0.82),
  );
  return display(palette[min(level, 5u)]);
}

@fragment fn triangles(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let vis = textureLoad(vis_buffer, texel_for(position, textureDimensions(vis_buffer)), 0).r;
  if (vis == 0u) { return display(vec3f(0.0)); }
  let payload = vis - 1u;
  let entry = visible[payload >> 7u];
  let tri = payload & 0x7fu;
  var h = (entry.x + 1u) * 0x9e3779b9u;
  h ^= (entry.y + 1u) * 0x85ebca6bu;
  h ^= h >> 16u;
  h *= 0x85ebca6bu;
  h ^= (tri + 1u) * 0xc2b2ae35u;
  return display(hash_color(h));
}

@fragment fn motion_vectors_vis(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let mv = textureLoad(motion_vectors, texel_for(position, textureDimensions(motion_vectors)), 0).xy;
  let mag = saturate(length(mv) * 0.05);
  let rg = clamp(mv * 0.05 + vec2f(0.5), vec2f(0.0), vec2f(1.0));
  return display(vec3f(rg.x, rg.y, mag));
}

@fragment fn reactive_mask_vis(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let r = textureLoad(reactive_mask, texel_for(position, textureDimensions(reactive_mask)), 0).r;
  return display(vec3f(r));
}
""" + FullscreenPass.VertexShader);

    private const string DisplayFnWesl = """
fn display(c: vec3f) -> vec4f {
  let hdr = max(c, vec3f(0.0));
  let mapped = hdr / (vec3f(1.0) + hdr);
  let srgb = select(
    1.055 * pow(mapped, vec3f(1.0 / 2.4)) - 0.055,
    mapped * 12.92,
    mapped <= vec3f(0.0031308),
  );
  return vec4f(select(srgb, mapped, decode_srgb), 1.0);
}
""";

    private static readonly Lazy<ShaderLibraries> GiDebugLibs = new(static () =>
    {
        var libs = new ShaderLibraries();
        libs.Add(new ShaderLibrary("icicle_gi_debug_sdf", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = DdgiBinding.GlobalSdfWesl,
        }));
        libs.Add(new ShaderLibrary("icicle_gi_debug_ddgi", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = DdgiBinding.DdgiCommonWesl,
        }));
        libs.Add(new ShaderLibrary("icicle_gi_debug", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./global_sdf.wesl"] = """
import icicle_gi_debug_sdf::{
  GlobalSdfUniforms,
  trace_global_sdf,
  sample_global_sdf_gradient,
  sample_global_surface,
};

override decode_srgb: bool;

struct RayParams {
  viewport: vec4f,
  world_from_view: array<vec4f, 3>,
  view_from_clip: mat4x4f,
  camera_pos: vec4f,
}

@group(0) @binding(0) var<uniform> params: RayParams;
@group(0) @binding(1) var<uniform> sdf_cfg: GlobalSdfUniforms;
@group(0) @binding(2) var global_sdf_tex: texture_3d<f32>;
@group(0) @binding(3) var global_surf_tex: texture_3d<f32>;
@group(0) @binding(4) var linear_sampler: sampler;
""" + FullscreenPass.VertexShader + DisplayFnWesl + """
@fragment fn fs(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let ndc = (position.xy - params.viewport.xy) / params.viewport.zw * vec2f(2.0, -2.0) + vec2f(-1.0, 1.0);
  let vp = params.view_from_clip * vec4f(ndc, 0.5, 1.0);
  let view_dir = normalize(vp.xyz / vp.w);
  let r = params.world_from_view;
  let world_dir = normalize(vec3f(
    dot(r[0].xyz, view_dir),
    dot(r[1].xyz, view_dir),
    dot(r[2].xyz, view_dir),
  ));
  let hit = trace_global_sdf(global_sdf_tex, linear_sampler, sdf_cfg, params.camera_pos.xyz, world_dir, 0.05, 128.0, 64u);
  if (!hit.hit) { return display(vec3f(0.04, 0.05, 0.08)); }
  let voxel = sdf_cfg.cascades[min(hit.cascade, max(sdf_cfg.info.x, 1u) - 1u)].w;
  let n = sample_global_sdf_gradient(global_sdf_tex, linear_sampler, sdf_cfg, hit.position, 0.5 * voxel);
  let surf = sample_global_surface(global_surf_tex, global_sdf_tex, linear_sampler, sdf_cfg, hit.position);
  let sun_dir = normalize(vec3f(0.4, 1.0, 0.3));
  let lit = surf.albedo * (0.3 + 0.7 * max(dot(n, sun_dir), 0.0)) + surf.emissive;
  let color = select(lit, n * 0.5 + 0.5, dot(lit, lit) < 1e-4);
  return display(color);
}
""",
            ["./gi_probes.wesl"] = $$"""
import icicle_gi_debug_ddgi::{
  DdgiUniforms,
  ddgi_probe_is_active,
  ddgi_slot_to_grid,
  ddgi_atlas_uv,
};

override decode_srgb: bool;

struct ProbeViewParams {
  clip_from_world: mat4x4f,
  viewport: vec4f,
  radius: vec4f,
}

@group(0) @binding(0) var<uniform> params: ProbeViewParams;
@group(0) @binding(1) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(2) var<storage, read> probes: array<vec4f>;
@group(0) @binding(3) var ddgi_irradiance: texture_2d_array<f32>;
@group(0) @binding(4) var ddgi_sampler: sampler;
@group(0) @binding(5) var scene_depth: texture_depth_2d;

const oct_verts = array<vec3f, 24>(
  vec3f( 0.0,  1.0,  0.0), vec3f( 0.0,  0.0,  1.0), vec3f( 1.0,  0.0,  0.0),
  vec3f( 0.0,  1.0,  0.0), vec3f( 1.0,  0.0,  0.0), vec3f( 0.0,  0.0, -1.0),
  vec3f( 0.0,  1.0,  0.0), vec3f( 0.0,  0.0, -1.0), vec3f(-1.0,  0.0,  0.0),
  vec3f( 0.0,  1.0,  0.0), vec3f(-1.0,  0.0,  0.0), vec3f( 0.0,  0.0,  1.0),
  vec3f( 0.0, -1.0,  0.0), vec3f( 1.0,  0.0,  0.0), vec3f( 0.0,  0.0,  1.0),
  vec3f( 0.0, -1.0,  0.0), vec3f( 0.0,  0.0, -1.0), vec3f( 1.0,  0.0,  0.0),
  vec3f( 0.0, -1.0,  0.0), vec3f(-1.0,  0.0,  0.0), vec3f( 0.0,  0.0, -1.0),
  vec3f( 0.0, -1.0,  0.0), vec3f( 0.0,  0.0,  1.0), vec3f(-1.0,  0.0,  0.0),
);

struct ProbeOut {
  @builtin(position) clip: vec4f,
  @location(0) normal: vec3f,
  @location(1) @interpolate(flat) probe_meta: vec4u,
}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) inst: u32) -> ProbeOut {
  let per_cascade = ddgi.grid_dims.w;
  let cascade = inst / per_cascade;
  let local_p = inst - cascade * per_cascade;
  let dims = vec3i(ddgi.grid_dims.xyz);
  let cols = u32(dims.x * dims.z);
  let row = local_p / cols;
  let col = local_p - row * cols;
  let slot = vec3i(i32(col % u32(dims.x)), i32(row), i32(col / u32(dims.x)));
  let origin_i = vec3i(round(ddgi.cascade_origins[cascade].xyz));
  let spacing = ddgi.cascade_origins[cascade].w;
  let grid_coord = ddgi_slot_to_grid(slot, origin_i - dims / 2, dims);
  let p_state = probes[inst];
  let is_inactive = !ddgi_probe_is_active(p_state.w);
  let center = vec3f(grid_coord) * spacing + select(p_state.xyz, vec3f(0.0), is_inactive);

  let local_n = normalize(oct_verts[v]);
  let world_p = center + local_n * params.radius.x;
  let inactive = select(0u, 1u, is_inactive);
  return ProbeOut(
    params.clip_from_world * vec4f(world_p, 1.0),
    local_n,
    vec4u(col, row, cascade, inactive),
  );
}
{{DisplayFnWesl}}
@fragment fn fs(in: ProbeOut) -> @location(0) vec4f {
  let depth_dims = textureDimensions(scene_depth);
  let depth_uv = (in.clip.xy - params.viewport.xy) / max(params.viewport.zw, vec2f(1.0));
  let at = clamp(vec2i(depth_uv * vec2f(depth_dims)), vec2i(0), vec2i(depth_dims) - vec2i(1));
  if (in.clip.z < textureLoad(scene_depth, at, 0)) { discard; }
  if (in.probe_meta.w != 0u) { return display(vec3f(0.95, 0.12, 0.12)); }
  let dims = vec3u(ddgi.grid_dims.xyz);
  let cols = dims.x * dims.z;
  let rows = dims.y;
  let uv = ddgi_atlas_uv(in.probe_meta.x, in.probe_meta.y, cols, rows, {{DdgiBinding.IrradianceTile}}u, normalize(in.normal));
  let lin = max(textureSampleLevel(ddgi_irradiance, ddgi_sampler, uv, in.probe_meta.z, 0.0).rgb, vec3f(0.0));
  let irrad = lin * ddgi.params.w;
  return display(irrad);
}
""",
        }));
        return libs;
    });

    private static readonly ConditionalWeakTable<IGpuDevice, IGpuSampler> Samplers = new();

    private static IGpuSampler LinearSamplerFor(IGpuDevice device) =>
        Samplers.GetValue(device, static d => d.CreateSampler(new GpuSamplerDescriptor
        {
            Label = "icicle.viewMode.linear",
            MagFilter = GpuFilterMode.Linear,
            MinFilter = GpuFilterMode.Linear,
            AddressModeU = GpuAddressMode.ClampToEdge,
            AddressModeV = GpuAddressMode.ClampToEdge,
            AddressModeW = GpuAddressMode.ClampToEdge,
        }));

    private static float DistanceAt(ReadOnlySpan<float> viewFromClip, float d) =>
        -(viewFromClip[10] * d + viewFromClip[14]) / (viewFromClip[11] * d + viewFromClip[15]);

    private static readonly ResourceDefinition GiRuntimeRef =
        ResourceDefinition.DefineObject<object>("icicle.GiRuntime", state: false);

    public static RenderFeatureEntry Entry { get; } = RenderFeatureEntry.Define(
        FeatureId,
        static ctx => new DelegateViewFeature(
            FeatureId,
            after: ["icicle.tonemap"],
            before: ["icicle.highlight"],
            setup: (graph, context) => Setup(graph, context, ctx.Session, ctx.World)));

    private static void Setup(IGraphBuilder graph, ViewContext context, GpuSession session, World world)
    {
        var views = world.GetObjectResource<RenderViews>(RenderViews.Resource);
        var view = CameraView.FromContext(context);
        var mode = views?.ModeOf(view.Id) ?? ViewMode.Lit;
        var format = view.Target.Format;
        var decodeSrgb = FullscreenPass.IsSrgbFormat(format) ? 1.0 : 0.0;

        if (mode == ViewMode.GlobalSdf)
        {
            var sdf = graph.TryPublished<GraphTexture>(PublishedResources.GlobalSdf);
            var surf = graph.TryPublished<GraphTexture>(PublishedResources.GlobalSurface);
            var sdfUniforms = graph.TryPublished<GraphBuffer>(PublishedResources.GlobalSdfUniforms);
            if (sdf is null || surf is null || sdfUniforms is null) return;
            var vfc = ViewMath.Invert(view.Projection);
            var t = view.Transform;
            var data = new float[36];
            data[0] = view.Viewport.X; data[1] = view.Viewport.Y; data[2] = view.Viewport.Width; data[3] = view.Viewport.Height;
            data[4] = t[0]; data[5] = t[1]; data[6] = t[2];
            data[8] = t[4]; data[9] = t[5]; data[10] = t[6];
            data[12] = t[8]; data[13] = t[9]; data[14] = t[10];
            vfc.CopyTo(data, 16);
            data[32] = t[3]; data[33] = t[7]; data[34] = t[11]; data[35] = 1f;
            var paramBuf = graph.UploadBuffer("viewModeGlobalSdfParams", MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
            FullscreenPass.Add(graph, session, new FullscreenPassSpec
            {
                Name = "viewMode",
                Key = $"icicle.view_mode/globalSdf/{format}",
                Shader = () => GiDebugLibs.Value.Link("icicle_gi_debug::global_sdf", session.Tier, session.Device.Features),
                Fragment = new FragmentStageState
                {
                    EntryPoint = "fs",
                    Targets = [new GpuColorTargetState { Format = format }],
                    Constants = new Dictionary<string, double>(StringComparer.Ordinal) { ["decode_srgb"] = decodeSrgb },
                },
                Color = [context.Target],
                Viewport = view.Viewport,
                Bindings = new Dictionary<uint, FullscreenBinding>
                {
                    [0] = GraphAccess.Read(paramBuf, GraphBufferUsage.Uniform),
                    [1] = GraphAccess.Read(sdfUniforms.Value, GraphBufferUsage.Uniform),
                    [2] = GraphAccess.Read(sdf.Value, GraphTextureUsage.Sampled),
                    [3] = GraphAccess.Read(surf.Value, GraphTextureUsage.Sampled),
                    [4] = FullscreenBinding.Of(LinearSamplerFor(session.Device)),
                },
            });
            return;
        }

        if (mode == ViewMode.GiProbes)
        {
            var ddgiUniforms = graph.TryPublished<GraphBuffer>(PublishedResources.DdgiUniforms);
            var ddgiIrrad = graph.TryPublished<GraphTexture>(PublishedResources.DdgiIrradiance);
            var ddgiProbes = graph.TryPublished<GraphBuffer>(PublishedResources.DdgiProbes);
            var depthTex = graph.TryPublished<GraphTexture>(PublishedResources.SceneDepth);
            if (ddgiUniforms is null || ddgiIrrad is null || ddgiProbes is null || depthTex is null) return;
            var provider = world.GetObjectResource<object>(GiRuntimeRef) as IGiProbeCountProvider;
            var totalProbes = provider?.TotalProbes ?? 0;
            if (totalProbes <= 0) return;
            var radius = provider?.DebugProbeRadius ?? 0.15f;
            var cached = session.Pipelines.Render(
                $"icicle.view_mode/giProbes/{format}",
                new RenderPipelineRequest(
                    () => GiDebugLibs.Value.Link("icicle_gi_debug::gi_probes", session.Tier, session.Device.Features),
                    new RenderPipelineState
                    {
                        Label = "icicle.view_mode.giProbes",
                        Layout = null,
                        Vertex = new VertexStageState { EntryPoint = "vs" },
                        Fragment = new FragmentStageState
                        {
                            EntryPoint = "fs",
                            Targets = [new GpuColorTargetState { Format = format }],
                            Constants = new Dictionary<string, double>(StringComparer.Ordinal) { ["decode_srgb"] = decodeSrgb },
                        },
                        Primitive = new GpuPrimitiveState { CullMode = GpuCullMode.Back },
                        DepthStencil = new GpuDepthStencilState
                        {
                            Format = GpuTextureFormat.Depth24Plus,
                            DepthWriteEnabled = true,
                            DepthCompare = GpuCompareFunction.Greater,
                        },
                    }));
            var clip = ViewMath.Multiply(view.Projection, ViewMath.Invert(ViewMath.FromAffine(view.Transform)));
            var data = new float[24];
            clip.CopyTo(data, 0);
            data[16] = view.Viewport.X; data[17] = view.Viewport.Y; data[18] = view.Viewport.Width; data[19] = view.Viewport.Height;
            data[20] = radius;
            var buffer = graph.UploadBuffer("viewModeGiProbesParams", MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
            var probeDepth = graph.CreateTexture("viewModeGiProbesDepth", new GraphTextureDescriptor
            {
                Format = GpuTextureFormat.Depth24Plus,
                Size = [view.Target.Width, view.Target.Height],
                ClearDepth = 0f,
            });
            graph.RasterPass(
                "viewMode",
                new RasterPassDeclaration
                {
                    Color = [context.Target],
                    Depth = probeDepth,
                    Reads =
                    [
                        GraphAccess.Read(buffer, GraphBufferUsage.Uniform),
                        GraphAccess.Read(ddgiUniforms.Value, GraphBufferUsage.Uniform),
                        GraphAccess.Read(ddgiProbes.Value, GraphBufferUsage.Storage),
                        GraphAccess.Read(ddgiIrrad.Value, GraphTextureUsage.Sampled),
                        GraphAccess.Read(depthTex.Value, GraphTextureUsage.Sampled),
                    ],
                },
                (pass, r) =>
                {
                    var pipeline = cached.Pipeline;
                    if (pipeline is null) return;
                    pass.SetViewport(view.Viewport.X, view.Viewport.Y, view.Viewport.Width, view.Viewport.Height, 0f, 1f);
                    pass.SetPipeline(pipeline);
                    pass.SetBindGroup(0, r.Device.CreateBindGroup(new GpuBindGroupDescriptor
                    {
                        Layout = pipeline.GetBindGroupLayout(0),
                        Entries =
                        [
                            GpuBindGroupEntry.FromBuffer(0, r.Buffer(buffer)),
                            GpuBindGroupEntry.FromBuffer(1, r.Buffer(ddgiUniforms.Value)),
                            GpuBindGroupEntry.FromBuffer(2, r.Buffer(ddgiProbes.Value)),
                            GpuBindGroupEntry.FromTextureView(3, r.Texture(ddgiIrrad.Value).CreateView(new GpuTextureViewDescriptor { Dimension = GpuTextureViewDimension.D2Array })),
                            GpuBindGroupEntry.FromSampler(4, LinearSamplerFor(r.Device)),
                            GpuBindGroupEntry.FromTextureView(5, r.Texture(depthTex.Value).CreateView()),
                        ],
                    }));
                    pass.Draw(24, (uint)totalProbes);
                });
            return;
        }

        string? entryPoint;
        var bindings = new Dictionary<uint, FullscreenBinding>();
        bool TryTex(uint b, string name)
        {
            var h = graph.TryPublished<GraphTexture>(name);
            if (h is null) return false;
            bindings[b] = GraphAccess.Read(h.Value, GraphTextureUsage.Sampled);
            return true;
        }
        bool TryBuf(uint b, string name)
        {
            var h = graph.TryPublished<GraphBuffer>(name);
            if (h is null) return false;
            bindings[b] = GraphAccess.Read(h.Value, GraphBufferUsage.Storage);
            return true;
        }

        switch (mode)
        {
            case ViewMode.Normals:
                entryPoint = "normals";
                if (!TryTex(1, PublishedResources.SceneDepth) || !TryTex(2, PublishedResources.SceneNormal)) return;
                break;
            case ViewMode.Depth:
                entryPoint = "depths";
                if (!TryTex(1, PublishedResources.SceneDepth)) return;
                break;
            case ViewMode.Instances:
                entryPoint = "instances";
                if (!TryTex(3, PublishedResources.SceneId)) return;
                break;
            case ViewMode.Clusters:
                entryPoint = "clusters";
                if (!TryTex(4, PublishedResources.VisBuffer) || !TryBuf(5, PublishedResources.VisibleClusters)) return;
                break;
            case ViewMode.Lod:
                entryPoint = "lods";
                if (!TryTex(4, PublishedResources.VisBuffer) || !TryBuf(5, PublishedResources.VisibleClusters) || !TryBuf(6, PublishedResources.GeometryPool)) return;
                break;
            case ViewMode.Triangles:
                entryPoint = "triangles";
                if (!TryTex(4, PublishedResources.VisBuffer) || !TryBuf(5, PublishedResources.VisibleClusters)) return;
                break;
            case ViewMode.MotionVectors:
                entryPoint = "motion_vectors_vis";
                if (!TryTex(7, PublishedResources.MotionVectors)) return;
                break;
            case ViewMode.ReactiveMask:
                entryPoint = "reactive_mask_vis";
                if (!TryTex(8, PublishedResources.ReactiveMask)) return;
                break;
            default:
                return;
        }

        var viewFromClip = ViewMath.Invert(view.Projection);
        var near = MathF.Max(1e-3f, DistanceAt(viewFromClip, 1f));
        var farRaw = DistanceAt(viewFromClip, 0f);
        var far = float.IsFinite(farRaw) ? MathF.Max(near * 1.001f, farRaw) : near * 1e6f;
        var tr = view.Transform;
        var pData = new float[36];
        pData[0] = view.Viewport.X; pData[1] = view.Viewport.Y; pData[2] = view.Viewport.Width; pData[3] = view.Viewport.Height;
        pData[4] = tr[0]; pData[5] = tr[1]; pData[6] = tr[2];
        pData[8] = tr[4]; pData[9] = tr[5]; pData[10] = tr[6];
        pData[12] = tr[8]; pData[13] = tr[9]; pData[14] = tr[10];
        viewFromClip.CopyTo(pData, 16);
        pData[32] = near;
        pData[33] = far;
        bindings[0] = GraphAccess.Read(
            graph.UploadBuffer("viewModeParams", MemoryMarshal.AsBytes(pData.AsSpan()).ToArray()),
            GraphBufferUsage.Uniform);

        FullscreenPass.Add(graph, session, new FullscreenPassSpec
        {
            Name = "viewMode",
            Key = $"icicle.view_mode/{mode.ToWireName()}/{format}",
            Shader = static () => Shader,
            Fragment = new FragmentStageState
            {
                EntryPoint = entryPoint,
                Targets = [new GpuColorTargetState { Format = format }],
                Constants = new Dictionary<string, double>(StringComparer.Ordinal) { ["decode_srgb"] = decodeSrgb },
            },
            Color = [context.Target],
            Viewport = view.Viewport,
            Bindings = bindings,
        });
    }
}
