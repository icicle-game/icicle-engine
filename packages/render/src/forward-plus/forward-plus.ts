import type { RenderPath, ViewFeature } from "@icicle-engine/gpu";
import { cameraView } from "../extract/camera.ts";
import type { MaterialPass } from "../materials/material-pass.ts";
import { snakeCase } from "../materials/material-schema.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import {
  createOpaqueGeometry,
  materialPasses,
  type OpaqueGeometry,
  type OpaqueGeometryOptions,
  opaqueMaterialPass,
  prepassMaterialPass,
  viewSize,
} from "../opaque-geometry/opaque-geometry.ts";
import { viewModes } from "../protocol.ts";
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

const draw = /* wgsl */ `
import icicle_geometry::{cluster, cluster_vertex, vertex_bases, position, normal, tangent, outline_direction, uv, uv1, color};
import icicle_instance_pool::Instance;
import icicle_view::{View, cascade_shadow};
import icicle::shading::SurfaceInput;
import icicle::frame::set_time;

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var<storage, read> geometry: array<u32>;
@group(0) @binding(2) var<storage, read> instances: array<Instance>;
@group(0) @binding(3) var<storage, read> materials: array<vec4u>;
@group(0) @binding(4) var<storage, read> visible: array<vec2u>;
@if(icicle_tier_t0) @group(0) @binding(5) var<uniform> bucket: vec4u;

@group(2) @binding(0) var shadow_map: texture_depth_2d_array;
@group(2) @binding(1) var shadow_sampler: sampler_comparison;

// T0 has no firstInstance, so the Draw Bucket's first visible Cluster comes by dynamic offset.
@if(icicle_tier_t0) fn first_visible() -> u32 { return bucket.x; }
@if(!icicle_tier_t0) fn first_visible() -> u32 { return 0u; }

struct Varyings {
  @builtin(position) @invariant clip: vec4f,
  @location(0) world: vec3f,
  @location(1) normal: vec3f,
  @location(2) tangent: vec4f,
  @location(3) uv: vec2f,
  @location(4) color: vec4f,
  @location(5) @interpolate(flat) slot: u32,
  @location(6) @interpolate(flat) material: u32,
  @location(7) uv1: vec2f,
}

/**
 * A local normal in world space, unit length: through the inverse transpose of the world matrix,
 * so it stays perpendicular to the surface under non-uniform scale.
 */
fn world_normal(n: vec3f, world: mat3x4f) -> vec3f {
  // world[k].xyz is row k of the linear part; the cofactor rows are the crosses of the other two.
  let r0 = world[0].xyz;
  let r1 = world[1].xyz;
  let r2 = world[2].xyz;
  let cofactor = vec3f(dot(cross(r1, r2), n), dot(cross(r2, r0), n), dot(cross(r0, r1), n));
  // The cofactor matrix is the inverse transpose times the determinant, whose sign a mirror flips.
  return normalize(cofactor) * sign(dot(r0, cross(r1, r2)));
}

/** Corner \`vertex_index\` of visible Cluster \`instance_index\`; corners past its triangles collapse. */
fn vertex(vertex_index: u32, instance_index: u32, clip_from_world: mat4x4f) -> Varyings {
  var out: Varyings;
  let entry = visible[first_visible() + instance_index];
  let c = cluster(&geometry, entry.y);
  if (vertex_index / 3u >= c.triangle_count) { return out; }
  let inst = instances[entry.x];
  let corner = cluster_vertex(&geometry, c, vertex_index);
  let vbases = vertex_bases(&geometry, entry.y, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let deformed = vbases.x + corner;
  let unchanged = vbases.y + corner;
  let world = vec4f(position(&geometry, deformed), 1.0) * inst.world;
  out.clip = clip_from_world * vec4f(world, 1.0);
  out.world = world;
  out.normal = world_normal(normal(&geometry, deformed), inst.world);
  let t = tangent(&geometry, deformed);
  out.tangent = vec4f(vec4f(t.xyz, 0.0) * inst.world, t.w);
  out.uv = uv(&geometry, unchanged);
  out.uv1 = uv1(&geometry, unchanged);
  out.color = color(&geometry, unchanged);
  out.slot = entry.x;
  out.material = inst.material;
  return out;
}

/** The world-space unit direction a Hull Outline pushes corner \`vertex_index\` of visible Cluster \`instance_index\` out along. */
fn outward(vertex_index: u32, instance_index: u32) -> vec3f {
  let entry = visible[first_visible() + instance_index];
  let inst = instances[entry.x];
  let vbases = vertex_bases(&geometry, entry.y, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let v = vbases.x + cluster_vertex(&geometry, cluster(&geometry, entry.y), vertex_index);
  return world_normal(outline_direction(&geometry, v), inst.world);
}

fn surface_input(in: Varyings, front: bool) -> SurfaceInput {
  set_time(view.frame.x);
  // Back faces reach a pass only on double-sided Materials, whose normals then face the viewer.
  let n = select(-in.normal, in.normal, front);
  let g = view.frame.z;
  return SurfaceInput(
    in.world,
    n,
    in.tangent,
    in.uv,
    dpdx(in.uv) * g,
    dpdy(in.uv) * g,
    in.uv1,
    dpdx(in.uv1) * g,
    dpdy(in.uv1) * g,
    in.color,
    in.slot,
    front,
  );
}

/** How much sun reaches \`world\`. */
fn sun_shadow(world: vec3f, n: vec3f) -> f32 {
  return cascade_shadow(&view, shadow_map, shadow_sampler, world, n);
}
`;

/** View Mode numbers as `counts.z` holds them, and the surfaces the modes other than lit shade. */
const viewMode = /* wgsl */ `
import icicle_forward_plus::draw::{view, sun_shadow};
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context};
import icicle::pbr::{Surface, direct, indirect};

${viewModes.map((mode, i) => `const mode_${snakeCase(mode)} = ${i}u;`).join("\n")}

/** The Wireframe mode's dark base color, linear. */
const wireframe_base = vec3f(0.05);

/** A neutral surface's lit color: matte gray PBR under GI and the shadowed sun. */
fn neutral_lit(input: SurfaceInput, v: vec3f) -> vec3f {
  let n = normalize(input.normal);
  let s = Surface(vec3f(0.6), 1.0, n, 0.0, 0.8, vec3f(0.0), 1.0);
  set_hemisphere(view.sky.rgb, view.ground.rgb);
  set_gi_context(input.position, n, v);
  let sun = LightSample(
    normalize(view.sun_direction.xyz),
    view.sun_color.rgb,
    sun_shadow(input.position, input.normal),
    light_directional,
  );
  return indirect(s, v) + direct(s, sun, v);
}
`;

// Each Material Pass entry module starts with `import <Shading Model module> as model;` and
// `import <params library> as params;`.
const alphaTest = /* wgsl */ `
@if(icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {
  let h = header(&materials, material);
  if (model::coverage(params::load(&materials, h.params), input) < h.alpha_cutoff) { discard; }
}
@if(!icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {}
`;

/** The model's lit color at a surface point: GI plus the sun with its shadow. */
const shade = /* wgsl */ `
fn shade(s: model::Surface, input: SurfaceInput, v: vec3f) -> vec3f {
  set_hemisphere(view.sky.rgb, view.ground.rgb);
  set_gi_context(input.position, normalize(input.normal), v);
  let sun = LightSample(
    normalize(view.sun_direction.xyz),
    view.sun_color.rgb,
    sun_shadow(input.position, input.normal),
    light_directional,
  );
  return model::indirect(s, v) + model::direct(s, sun, v);
}
`;

/** Every opaque triangle's edges, 1.5 physical pixels wide, over scene color where the prepass depth is equal. */
const wireframe = /* wgsl */ `
import icicle_forward_plus::draw::{view, vertex};
import icicle_forward_plus::view_mode::mode_wireframe;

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
import icicle_forward_plus::draw::{view, materials, vertex, surface_input, Varyings};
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
  shadow: /* wgsl */ `
import icicle_forward_plus::draw::{view, materials, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
${alphaTest}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.light_clip_from_world);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) {
  alpha_test(surface_input(in, front), in.material);
}
`,
  opaque: /* wgsl */ `
import icicle_forward_plus::draw::{view, materials, vertex, surface_input, sun_shadow, Varyings};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context, irradiance};
import icicle_forward_plus::view_mode::{
  mode_unlit, mode_lighting, mode_wireframe, mode_gi_irradiance, wireframe_base, neutral_lit,
};
${shade}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.clip_from_world);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> @location(0) vec4f {
  let input = surface_input(in, front);
  let s = model::surface(params::load(&materials, header(&materials, in.material).params), input);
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
    return vec4f(irradiance(n), 1.0);
  }
  return vec4f(model::resolve(s, shade(s, input, v), v).rgb, 1.0);
}
`,
  outline: /* wgsl */ `
import icicle_forward_plus::draw::{view, materials, vertex, outward, surface_input, sun_shadow, Varyings};
import icicle_material_table::header;
import icicle::shading::{SurfaceInput, VertexInput, LightSample, light_directional, outline_world, outline_screen};
import icicle::gi::{set_hemisphere, set_gi_context};
import icicle_forward_plus::view_mode::{mode_unlit, mode_lighting, neutral_lit};
${alphaTest}
${shade}
@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  var out = vertex(v, i, view.clip_from_world);
  // Corners past a Cluster's triangles come back collapsed to zero.
  if (out.clip.w == 0.0) { return out; }
  let p = params::load(&materials, header(&materials, out.material).params);
  let input = VertexInput(out.world, normalize(out.normal), out.uv, out.color, out.slot);
  let extent = model::outline_extent(p, input);
  let n = outward(v, i);
  if (extent.space == outline_world) {
    out.world += n * extent.width;
    out.clip = view.clip_from_world * vec4f(out.world, 1.0);
  } else if (extent.space == outline_screen) {
    // Measured in pixels, so the outline is as wide across as up and down.
    let aspect = vec2f(view.frame.y, 1.0);
    let toward = (view.clip_from_world * vec4f(n, 0.0)).xy * aspect;
    if (any(toward != vec2f(0.0))) {
      let offset = normalize(toward) / aspect * 2.0 * extent.width * out.clip.w;
      out.clip += vec4f(offset, 0.0, 0.0);
    }
  }
  return out;
}

struct Outline {
  @location(0) color: vec4f,
  @location(1) id: u32,
}

@fragment fn fs(in: Varyings) -> Outline {
  // The hull shows its back faces; it is lit as the surface it wraps.
  let input = surface_input(in, true);
  alpha_test(input, in.material);
  let s = model::surface(params::load(&materials, header(&materials, in.material).params), input);
  let v = normalize(view.camera.xyz - in.world);
  let mode = view.mode.x;
  var color: vec3f;
  if (mode == mode_unlit) {
    color = model::outline_color(s, vec3f(1.0), v).rgb;
  } else if (mode == mode_lighting) {
    color = neutral_lit(input, v);
  } else {
    color = model::outline_color(s, shade(s, input, v), v).rgb;
  }
  return Outline(vec4f(color, 1.0), in.slot + 1u);
}
`,
};

const passName = (pass: MaterialPass): string => pass.id.slice("icicle.".length);

/** The forward+ Shader Library: shared draw and cull modules, and each Material Pass's entry module per Shading Model. */
function forwardPlusLibrary(models: Iterable<ShadingModel>): ShaderLibrary {
  const modules: Record<string, string> = {
    "./draw.wesl": draw,
    "./view_mode.wesl": viewMode,
    "./wireframe.wesl": wireframe,
  };
  for (const model of models) {
    for (const pass of materialPasses) {
      if (pass.requires?.some((name) => !model.functions.includes(name))) continue;
      modules[`./${passName(pass)}/${snakeCase(model.id)}.wesl`] =
        `import ${model.shader.module} as model;\nimport ${model.params.name} as params;\n${entries[passName(pass)]}`;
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
    entries: {
      raster: "icicle_forward_plus::prepass",
      shadow: "icicle_forward_plus::shadow",
      opaque: "icicle_forward_plus::opaque",
      outline: "icicle_forward_plus::outline",
    },
    targets: { "icicle.sceneNormal": "rgba16float", "icicle.sceneId": "r32uint" },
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
