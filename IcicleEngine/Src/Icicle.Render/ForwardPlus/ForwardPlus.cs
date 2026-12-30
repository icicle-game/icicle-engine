using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Extract;
using Icicle.Render.Features;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Shaders;

namespace Icicle.Render.ForwardPlus;

/// <summary>
/// The default 3D Render Path (<c>icicle.forwardPlus</c>): cluster cull, sun shadow cascade, depth/normal/ID prepass
/// with two-phase HZB occlusion, forward+ opaque shading, wireframe overlay, and hull outlines.
/// </summary>
public sealed class ForwardPlusRenderer : IDisposable
{
    public const string PathId = "icicle.forwardPlus";

    public static RenderPath DefaultPath { get; } = new(
        PathId,
        [
            "icicle.cull",
            "icicle.shadow",
            "icicle.prepass",
            "icicle.opaque",
            "icicle.ssr",
            "icicle.wireframe",
            "icicle.outline",
            "icicle.ssao",
            "icicle.ssil",
            "icicle.volumetricFog",
            "icicle.sky",
            "icicle.motion_vectors",
            "icicle.transparent",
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

    private const string ViewModeWesl = """
import icicle_draw::{view, sun_shadow};
import icicle_draw::view_mode::neutral_lit as neutral_lit_by;
import icicle::shading::SurfaceInput;

/** A neutral surface's lit color under the View's light. */
fn neutral_lit(input: SurfaceInput, v: vec3f) -> vec3f {
  return neutral_lit_by(
    input,
    v,
    view.sky.rgb,
    view.ground.rgb,
    view.sun_direction.xyz,
    view.sun_color.rgb,
    sun_shadow(input.position, input.normal),
  );
}
""";

    private const string WireframeWesl = """
import icicle_draw::{view, vertex};
import icicle_draw::view_mode::mode_wireframe;

struct Corner {
  @builtin(position) @invariant clip: vec4f,
  @location(0) bary: vec3f,
}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Corner {
  var out: Corner;
  out.clip = vertex(v, i, view.clip_from_world).clip;
  out.bary[v % 3u] = 1.0;
  return out;
}

@fragment fn fs(in: Corner) -> @location(0) vec4f {
  let d = in.bary / fwidth(in.bary);
  let a = 1.0 - saturate(min(d.x, min(d.y, d.z)) - 1.5 * 0.5 + 0.5);
  if (view.mode.x == mode_wireframe) { return vec4f(vec3f(0.8) * a, a); }
  return vec4f(0.0, 0.0, 0.0, 0.6 * a);
}
""";

    private static readonly string PrepassEntry = $$"""
import icicle_draw::{view, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
{{DrawShaders.AlphaTest}}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.clip_from_world);
}

struct Prepass {
  @location(0) normal: vec4f,
  @location(1) id: u32,
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> Prepass {
  let input = surface_input(in, front);
  alpha_test(input, in.material);
  let n = normalize((view.view_from_world * vec4f(input.normal, 0.0)).xyz);
  return Prepass(vec4f(n, 0.0), in.slot + 1u);
}
""";

    private static readonly string OpaqueEntry = $$"""
import icicle_draw::{view, instances, vertex, surface_input, Varyings};
import icicle_draw::surface_light::{light_surface, sun_light};
import icicle_draw::lightmap::{apply_instance_lightmap, eval_instance_lightmap, lightmap_density_color};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, LightSample};
import icicle::gi::{set_hemisphere, set_gi_context, irradiance, lightmap_has_direct, packed_surface};
import icicle_draw::view_mode::{
  mode_unlit, mode_lighting, mode_wireframe, mode_gi_irradiance, mode_lightmap, mode_lightmap_density, wireframe_base,
};
import icicle_forward_plus::view_mode::neutral_lit;
{{DrawShaders.Shade}}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.clip_from_world);
}

fn shade_opaque(in: Varyings, front: bool) -> vec4f {
  let input = surface_input(in, front);
  set_footprint(dpdx(in.world) * view.frame.z, dpdy(in.world) * view.frame.z);
  let s = with_decals(model::surface(params::load(header(in.material).params), input), input, in.clip.xy, instances[in.slot].flags);
  let v = normalize(view.camera.xyz - in.world);
  let mode = view.mode.x;
  if (mode == mode_unlit) {
    set_hemisphere(vec3f(1.0), vec3f(1.0));
    return vec4f(model::resolve(s, model::indirect(s, v), v).rgb, 1.0);
  }
  if (mode == mode_lighting) { return vec4f(neutral_lit(input, v), 1.0); }
  if (mode == mode_wireframe) { return vec4f(wireframe_base, 1.0); }
  if (mode == mode_gi_irradiance) {
    let n = normalize(input.normal);
    set_hemisphere(view.sky.rgb, view.ground.rgb);
    set_gi_context(input.position, n, v);
    let lm_tex = instances[input.instance].lightmap_texture;
    let lm_params = instances[input.instance].lightmap_params;
    if (lm_tex != 0u || (lm_params & 1u) != 0u) {
      apply_instance_lightmap(lm_tex, lm_params, instances[input.instance].lightmap_st, input);
    }
    return vec4f(irradiance(n), 1.0);
  }
  if (mode == mode_lightmap) {
    let lm = eval_instance_lightmap(
      instances[input.instance].lightmap_texture,
      instances[input.instance].lightmap_params,
      instances[input.instance].lightmap_st,
      input,
    );
    return vec4f(select(vec3f(0.03, 0.03, 0.05), lm.rgb, lm.a > 0.0), 1.0);
  }
  if (mode == mode_lightmap_density) {
    return vec4f(
      lightmap_density_color(
        instances[input.instance].lightmap_texture,
        instances[input.instance].lightmap_params,
        instances[input.instance].lightmap_st,
        input,
      ),
      1.0,
    );
  }
  return vec4f(model::resolve(s, shade(s, input, v), v).rgb, 1.0);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> @location(0) vec4f {
  return shade_opaque(in, front);
}

struct Shaded {
  @location(0) color: vec4f,
  @location(1) surface: vec4u,
}

@fragment fn fs_surface(in: Varyings, @builtin(front_facing) front: bool) -> Shaded {
  let color = shade_opaque(in, front);
  return Shaded(color, packed_surface());
}
""";

    private readonly OpaqueGeometry.OpaqueGeometry _opaqueGeometry;
    private readonly GpuSession _session;

    public MaterialTable Materials => _opaqueGeometry.Materials;
    public RenderPath Path => DefaultPath;
    public IReadOnlyList<IViewFeature> Features { get; }

    public static ShaderLibrary BuildLibrary(IReadOnlyList<ShadingModelDefinition> models)
    {
        var modules = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./view_mode.wesl"] = ViewModeWesl,
            ["./wireframe.wesl"] = WireframeWesl,
        };
        foreach (var model in models)
        {
            var snake = MaterialSchema.SnakeCase(model.Id);
            modules[$"./prepass/{snake}.wesl"] = DrawShaders.ModelEntry(model, PrepassEntry);
            modules[$"./opaque/{snake}.wesl"] = DrawShaders.OpaqueModelEntry(model, OpaqueEntry);
        }
        return ShaderLibrary.GetOrAdd("icicle_forward_plus", modules);
    }

    public ForwardPlusRenderer(OpaqueGeometryOptions options)
    {
        _session = options.Session;
        _opaqueGeometry = new OpaqueGeometry.OpaqueGeometry(
            options,
            new OpaquePath
            {
                Name = PathId,
                KeyPrefix = string.Empty,
                Features = new OpaquePathFeatures(
                    Cull: "icicle.cull",
                    Shadow: "icicle.shadow",
                    Raster: "icicle.prepass",
                    Shade: "icicle.opaque",
                    Outline: "icicle.outline",
                    Transparent: "icicle.transparent"),
                Libraries = static models => [BuildLibrary(models)],
                Raster = new OpaqueRasterSpec(
                    "icicle_forward_plus::prepass",
                    [
                        new(PublishedResources.SceneNormal, GpuTextureFormat.Rgba16Float),
                        new(PublishedResources.SceneId, GpuTextureFormat.R32Uint),
                    ]),
                OpaqueEntries = "icicle_forward_plus::opaque",
                ShadowStages = GpuShaderStage.Fragment,
            });

        var opaque = new DelegateViewFeature(
            "icicle.opaque",
            after: ["icicle.prepass"],
            publishes: [PublishedResources.SceneColor, PublishedResources.SceneSurface],
            setup: (graph, context) =>
            {
                var view = CameraView.FromContext(context);
                var (w, h) = OpaqueGeometry.OpaqueGeometry.ViewSizeOf(view);
                var cc = view.ClearColor;
                var clear = cc is { Length: >= 4 }
                    ? new GpuColor(cc[0], cc[1], cc[2], cc[3])
                    : new GpuColor(0, 0, 0, 0);
                var color = graph.CreateTexture(PublishedResources.SceneColor, new GraphTextureDescriptor
                {
                    Format = GpuTextureFormat.Rgba16Float,
                    Size = [w, h],
                    ClearColor = clear,
                });
                _opaqueGeometry.Draw(
                    graph,
                    context,
                    "opaque",
                    OpaqueGeometry.OpaqueGeometry.OpaquePass,
                    graph.Published<GraphTexture>(PublishedResources.SceneDepth),
                    _opaqueGeometry.SurfaceOf(graph, context) is { } surface ? [color, surface] : [color]);
                graph.Publish(PublishedResources.SceneColor, color);
            });

        var over = new GpuBlendComponent(GpuBlendOperation.Add, GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha);
        var wireframe = new DelegateViewFeature(
            "icicle.wireframe",
            after: ["icicle.opaque"],
            before: ["icicle.outline"],
            setup: (graph, context) =>
            {
                var mode = _opaqueGeometry.GetViewMode(context.Id);
                if (mode is not (ViewMode.Wireframe or ViewMode.LitWireframe)) return;
                var pipe = _session.Pipelines.Render(
                    $"icicle.wireframe/{_session.Tier}",
                    new RenderPipelineRequest(
                        () => _opaqueGeometry.Link("icicle_forward_plus::wireframe"),
                        new RenderPipelineState
                        {
                            Label = "icicle.wireframe",
                            Layout = _opaqueGeometry.RasterLayout,
                            Vertex = new VertexStageState { EntryPoint = "vs" },
                            Fragment = new FragmentStageState
                            {
                                EntryPoint = "fs",
                                Targets =
                                [
                                    new GpuColorTargetState
                                    {
                                        Format = GpuTextureFormat.Rgba16Float,
                                        Blend = new GpuBlendState { Color = over, Alpha = over },
                                    },
                                ],
                            },
                            Primitive = new GpuPrimitiveState { CullMode = GpuCullMode.None },
                            DepthStencil = new GpuDepthStencilState
                            {
                                Format = GpuTextureFormat.Depth32Float,
                                DepthWriteEnabled = false,
                                DepthCompare = GpuCompareFunction.Equal,
                            },
                        }));
                _opaqueGeometry.Draw(
                    graph,
                    context,
                    "wireframe",
                    OpaqueGeometry.OpaqueGeometry.PrepassPass,
                    graph.Published<GraphTexture>(PublishedResources.SceneDepth),
                    [graph.Published<GraphTexture>(PublishedResources.SceneColor)],
                    pipelineOverride: pipe);
            });

        Features =
        [
            _opaqueGeometry.CullFeature,
            _opaqueGeometry.ShadowFeature,
            _opaqueGeometry.RasterFeature,
            opaque,
            wireframe,
            _opaqueGeometry.OutlineFeature,
            _opaqueGeometry.TransparentFeature,
        ];
    }

    public DrawBucketState[] GetDrawBuckets() => _opaqueGeometry.GetDrawBuckets();
    public Task<ClusterStats> ReadClusterStatsAsync(string viewId) => _opaqueGeometry.ReadClusterStatsAsync(viewId);
    public Task<uint[]> ReadPageFeedbackAsync(string viewId) => _opaqueGeometry.ReadPageFeedbackAsync(viewId);
    public Task ReadyAsync() => _opaqueGeometry.ReadyAsync();

    public void Dispose() => _opaqueGeometry.Dispose();
}
