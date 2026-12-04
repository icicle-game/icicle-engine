import type { RenderPath, ViewFeature } from "@icicle-engine/gpu";
import { cameraView } from "../extract/camera.ts";
import { snakeCase } from "../materials/material-schema.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import { alphaTest, modelEntry, shade } from "../opaque-geometry/draw.wesl.ts";
import {
  createOpaqueGeometry,
  type OpaqueGeometry,
  type OpaqueGeometryOptions,
  opaqueMaterialPass,
  prepassMaterialPass,
  viewSize,
} from "../opaque-geometry/opaque-geometry.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";

export type ForwardPlusOptions = Omit<OpaqueGeometryOptions, "materials">;

export interface ForwardPlus
  extends Pick<
    OpaqueGeometry,
    "materials" | "drawBuckets" | "readClusterStats" | "readPageFeedback" | "ready"
  > {
  /** `icicle.forwardPlus`: cull, shadow, prepass, opaque, wireframe, outline, then the shared `icicle.tonemap`, `icicle.view_mode`, `icicle.grid`, `icicle.highlight` and `icicle.debug_draw`. */
  readonly path: RenderPath;
  /** Every feature of the path except `icicle.tonemap` and `icicle.debug_draw`, which Render Paths share. */
  readonly features: readonly ViewFeature[];
}

const viewMode = /* wgsl */ `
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
`;

/** Every opaque triangle's edges, 1.5 physical pixels wide, over scene color where the prepass depth is equal. */
const wireframe = /* wgsl */ `
import icicle_draw::{view, vertex};
import icicle_draw::view_mode::mode_wireframe;

struct Corner {
  @builtin(position) @invariant clip: vec4f,
  @location(0) bary: vec3f,
}

// Reuses vertex(), so the depth is bitwise the prepass's and the equal test keeps exactly its pixels.
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Corner {
  var out: Corner;
  out.clip = vertex(v, i, view.clip_from_world).clip;
  out.bary[v % 3u] = 1.0;
  return out;
}

@fragment fn fs(in: Corner) -> @location(0) vec4f {
  // Distance to the nearest edge in pixels, covered within 0.75 of it and fading over one more.
  let d = in.bary / fwidth(in.bary);
  let a = 1.0 - saturate(min(d.x, min(d.y, d.z)) - 1.5 * 0.5 + 0.5);
  // Premultiplied: light opaque edges over the Wireframe base, dark translucent ones over Lit Wireframe.
  if (view.mode.x == mode_wireframe) { return vec4f(vec3f(0.8) * a, a); }
  return vec4f(0.0, 0.0, 0.0, 0.6 * a);
}
`;

const entries: Record<string, string> = {
  prepass: /* wgsl */ `
import icicle_draw::{view, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
${alphaTest}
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
`,
  opaque: /* wgsl */ `
import icicle_draw::{view, instances, vertex, surface_input, sun_shadow, Varyings};
import icicle_draw::lightmap::{apply_instance_lightmap, eval_instance_lightmap, lightmap_density_color};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context, irradiance, lightmap_has_direct};
import icicle_draw::view_mode::{
  mode_unlit, mode_lighting, mode_wireframe, mode_gi_irradiance, mode_lightmap, mode_lightmap_density, wireframe_base,
};
import icicle_forward_plus::view_mode::neutral_lit;
${shade}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.clip_from_world);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> @location(0) vec4f {
  let input = surface_input(in, front);
  let s = model::surface(params::load(header(in.material).params), input);
  let v = normalize(view.camera.xyz - in.world);
  // One View Mode for the whole draw, so the branches are uniform.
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
`,
};

/** The forward+ Shader Library: each Material Pass it rasters or shades has an entry module per Shading Model. */
function forwardPlusLibrary(models: Iterable<ShadingModel>): ShaderLibrary {
  const modules: Record<string, string> = {
    "./view_mode.wesl": viewMode,
    "./wireframe.wesl": wireframe,
  };
  for (const [pass, entry] of Object.entries(entries)) {
    for (const model of models) {
      modules[`./${pass}/${snakeCase(model.id)}.wesl`] = modelEntry(model, entry);
    }
  }
  return { name: "icicle_forward_plus", edition: "2026_pre", modules };
}

/** The default 3D Render Path: cull, shadow, prepass, opaque, then the shared `icicle.tonemap`. */
export const forwardPlusPath: RenderPath = {
  id: "icicle.forwardPlus",
  options: { tonemap: "pbrNeutral" },
  features: [
    "icicle.cull",
    "icicle.shadow",
    "icicle.prepass",
    "icicle.opaque",
    "icicle.wireframe",
    "icicle.outline",
    "icicle.sky",
    "icicle.motion_vectors",
    "icicle.upscale",
    "icicle.tonemap",
    "icicle.view_mode",
    "icicle.grid",
    "icicle.highlight",
    "icicle.debug_draw",
  ],
};

/** The default 3D Render Path, `icicle.forwardPlus`, with the Material Table it draws from. */
export function createForwardPlus(options: ForwardPlusOptions): ForwardPlus {
  const { session } = options;
  const opaqueGeometry = createOpaqueGeometry(options, {
    name: "icicle.forwardPlus",
    keyPrefix: "",
    features: {
      cull: "icicle.cull",
      shadow: "icicle.shadow",
      raster: "icicle.prepass",
      shade: "icicle.opaque",
      outline: "icicle.outline",
    },
    libraries: (models) => [forwardPlusLibrary(models)],
    raster: {
      entries: "icicle_forward_plus::prepass",
      targets: { "icicle.sceneNormal": "rgba16float", "icicle.sceneId": "r32uint" },
    },
    opaque: "icicle_forward_plus::opaque",
    shadowStages: GPUShaderStage.FRAGMENT,
  });
  const { cull, shadow, raster, outline } = opaqueGeometry;

  const opaque: ViewFeature = {
    id: "icicle.opaque",
    after: ["icicle.prepass"],
    publishes: ["icicle.sceneColor"],
    setup(graph, context) {
      const view = cameraView(context);
      const color = graph.createTexture("icicle.sceneColor", {
        format: "rgba16float",
        size: viewSize(view),
        clear: view.clearColor ?? [0, 0, 0, 0],
      });
      opaqueGeometry.draw(graph, context, {
        name: "opaque",
        draws: opaqueMaterialPass,
        color: [color],
        depth: graph.published("icicle.sceneDepth"),
      });
      graph.publish("icicle.sceneColor", color);
    },
  };

  // Requested the first time a View is in a wireframe mode; draws nothing until compiled.
  const wireframePipeline = () =>
    session.pipelines.render(`icicle.wireframe/${session.tier}`, {
      shader: () => opaqueGeometry.link("icicle_forward_plus::wireframe"),
      descriptor: {
        label: "icicle.wireframe",
        layout: opaqueGeometry.rasterLayout,
        vertex: { entryPoint: "vs" },
        fragment: {
          entryPoint: "fs",
          targets: [
            {
              format: "rgba16float",
              blend: {
                color: { srcFactor: "one", dstFactor: "one-minus-src-alpha" },
                alpha: { srcFactor: "one", dstFactor: "one-minus-src-alpha" },
              },
            },
          ],
        },
        primitive: { cullMode: "none" },
        depthStencil: { format: "depth32float", depthWriteEnabled: false, depthCompare: "equal" },
      },
    });

  /** Before outline, which writes depth the equal test would then miss near the hull. */
  const wireframe: ViewFeature = {
    id: "icicle.wireframe",
    after: ["icicle.opaque"],
    before: ["icicle.outline"],
    setup(graph, context) {
      const mode = opaqueGeometry.viewMode(context.id);
      if (mode !== "wireframe" && mode !== "litWireframe") return;
      // Draws every visible opaque triangle's edges (Pass 1 + Pass 2 combined in primary buckets).
      opaqueGeometry.draw(graph, context, {
        name: "wireframe",
        draws: prepassMaterialPass,
        color: [graph.published("icicle.sceneColor")],
        depth: graph.published("icicle.sceneDepth"),
        pipeline: wireframePipeline(),
      });
    },
  };

  const { materials, drawBuckets, readClusterStats, readPageFeedback, ready } = opaqueGeometry;
  return {
    materials,
    path: forwardPlusPath,
    features: [cull, shadow, raster, opaque, wireframe, outline],
    drawBuckets,
    readClusterStats,
    readPageFeedback,
    ready,
  };
}
