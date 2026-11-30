import type {
  Access,
  GraphBuffer,
  GraphTexture,
  ShaderSource,
  ViewFeature,
} from "@icicle-engine/gpu";
import { fromAffine, invert, multiply } from "../forward-plus/view-math.ts";
import { DDGI_IRRADIANCE_TILE, ddgiCommonWesl } from "../gi/ddgi-binding.ts";
import { globalSdfWesl } from "../gi/global-sdf.wesl.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import { GiRuntime, GlobalIllumination } from "./gi-resources.ts";
import {
  type DefinedRenderFeature,
  defineRenderFeature,
  type RenderFeatureContext,
} from "./render-feature.ts";
import { RenderViews } from "./views.ts";

const code = /* wgsl */ `
override decode_srgb: bool;

struct Params {
  viewport: vec4f,
  /** Rows of world from view's rotation. */
  world_from_view: array<vec4f, 3>,
  view_from_clip: mat4x4f,
  /** x: the near plane's distance, y: the far one's, both above zero. */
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

@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}

fn texel_for(position: vec4f, dims: vec2u) -> vec2i {
  let uv = (position.xy - params.viewport.xy) / max(params.viewport.zw, vec2f(1.0));
  return clamp(vec2i(uv * vec2f(dims)), vec2i(0), vec2i(dims) - vec2i(1));
}

/** A display color as the target stores it: the hardware encodes an sRGB target itself. */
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

/** Bright near, dark far: the distance's log between the near and far planes. */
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
`;
const shader: ShaderSource = {
  code,
  locate: (offset) => {
    const before = code.slice(0, offset);
    return {
      module: "icicle.view_mode",
      line: before.split("\n").length,
      column: offset - before.lastIndexOf("\n"),
    };
  },
};

/** The published textures and buffers each debug mode reads, by binding, and its fragment entry point. */
const modes = {
  normals: {
    entryPoint: "normals",
    textures: ["icicle.sceneDepth", "icicle.sceneNormal"] as const,
    buffers: [] as const,
  },
  depth: {
    entryPoint: "depths",
    textures: ["icicle.sceneDepth"] as const,
    buffers: [] as const,
  },
  instances: {
    entryPoint: "instances",
    textures: ["icicle.sceneId"] as const,
    buffers: [] as const,
  },
  clusters: {
    entryPoint: "clusters",
    textures: ["icicle.visBuffer"] as const,
    buffers: ["icicle.visibleClusters"] as const,
  },
  lod: {
    entryPoint: "lods",
    textures: ["icicle.visBuffer"] as const,
    buffers: ["icicle.visibleClusters", "icicle.geometryPool"] as const,
  },
  triangles: {
    entryPoint: "triangles",
    textures: ["icicle.visBuffer"] as const,
    buffers: ["icicle.visibleClusters"] as const,
  },
  motionVectors: {
    entryPoint: "motion_vectors_vis",
    textures: ["icicle.motionVectors"] as const,
    buffers: [] as const,
  },
  reactiveMask: {
    entryPoint: "reactive_mask_vis",
    textures: ["icicle.reactiveMask"] as const,
    buffers: [] as const,
  },
} as const;
const bindings: Record<string, number> = {
  "icicle.sceneDepth": 1,
  "icicle.sceneNormal": 2,
  "icicle.sceneId": 3,
  "icicle.visBuffer": 4,
  "icicle.visibleClusters": 5,
  "icicle.geometryPool": 6,
  "icicle.motionVectors": 7,
  "icicle.reactiveMask": 8,
};

/** The distance ahead of the View to depth `d` on its axis; `viewFromClip` is column-major. */
function distanceAt(viewFromClip: readonly number[], d: number): number {
  const at = (k: number) => viewFromClip[k] as number;
  return -(at(10) * d + at(14)) / (at(11) * d + at(15));
}

const displayFnWesl = /* wgsl */ `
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
`;

const giDebugLibs = (() => {
  const libs = new ShaderLibraries();
  libs.register({
    name: "icicle_gi_debug_sdf",
    edition: "2026_pre",
    modules: { "./lib.wesl": globalSdfWesl },
  });
  libs.register({
    name: "icicle_gi_debug_ddgi",
    edition: "2026_pre",
    modules: { "./lib.wesl": ddgiCommonWesl },
  });
  libs.register({
    name: "icicle_gi_debug",
    edition: "2026_pre",
    modules: {
      "./global_sdf.wesl": /* wgsl */ `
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

@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}
${displayFnWesl}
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
`,
      "./gi_probes.wesl": /* wgsl */ `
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
  /** x: probe sphere radius in meters. */
  radius: vec4f,
}

@group(0) @binding(0) var<uniform> params: ProbeViewParams;
@group(0) @binding(1) var<uniform> ddgi: DdgiUniforms;
@group(0) @binding(2) var<storage, read> probes: array<vec4f>;
@group(0) @binding(3) var ddgi_irradiance: texture_2d_array<f32>;
@group(0) @binding(4) var ddgi_sampler: sampler;
@group(0) @binding(5) var scene_depth: texture_depth_2d;

// Unit octahedron (8 faces = 24 vertices) for low-cost instanced probe debug spheres.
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
${displayFnWesl}
@fragment fn fs(in: ProbeOut) -> @location(0) vec4f {
  let depth_dims = textureDimensions(scene_depth);
  let depth_uv = (in.clip.xy - params.viewport.xy) / max(params.viewport.zw, vec2f(1.0));
  let at = clamp(vec2i(depth_uv * vec2f(depth_dims)), vec2i(0), vec2i(depth_dims) - vec2i(1));
  if (in.clip.z < textureLoad(scene_depth, at, 0)) { discard; }
  if (in.probe_meta.w != 0u) { return display(vec3f(0.95, 0.12, 0.12)); }
  let dims = vec3u(ddgi.grid_dims.xyz);
  let cols = dims.x * dims.z;
  let rows = dims.y;
  let uv = ddgi_atlas_uv(in.probe_meta.x, in.probe_meta.y, cols, rows, ${DDGI_IRRADIANCE_TILE}u, normalize(in.normal));
  let lin = max(textureSampleLevel(ddgi_irradiance, ddgi_sampler, uv, in.probe_meta.z, 0.0).rgb, vec3f(0.0));
  let irrad = lin * ddgi.params.w;
  return display(irrad);
}
`,
    },
  });
  return libs;
})();

const giSamplers = new WeakMap<GPUDevice, GPUSampler>();
function linearSamplerFor(device: GPUDevice): GPUSampler {
  let s = giSamplers.get(device);
  if (!s) {
    s = device.createSampler({
      label: "icicle.viewMode.linear",
      magFilter: "linear",
      minFilter: "linear",
      addressModeU: "clamp-to-edge",
      addressModeV: "clamp-to-edge",
      addressModeW: "clamp-to-edge",
    });
    giSamplers.set(device, s);
  }
  return s;
}

/**
 * `icicle.view_mode`: after `icicle.tonemap`, overwrites a View in the normals, depth, instances,
 * clusters, lod, triangles, globalSdf, or giProbes View Mode with that debug image, read from what
 * its Render Path or frame features published. Adds no pass when required resources are absent.
 */
export const viewModeFeature: DefinedRenderFeature = defineRenderFeature({
  id: "icicle.view_mode",
  create: ({ session, world }: RenderFeatureContext) =>
    ({
      id: "icicle.view_mode",
      after: ["icicle.tonemap"],
      before: ["icicle.highlight"],
      setup(graph, context) {
        const views = world.resource(RenderViews);
        const view = views?.views.find((v) => v.id === context.id);
        const mode = view && views?.modeOf(view.id);
        if (!view || !mode) return;

        if (mode === "globalSdf") {
          let sdfTex: GraphTexture;
          let surfTex: GraphTexture;
          let sdfUniforms: GraphBuffer;
          try {
            sdfTex = graph.published("icicle.globalSdf") as GraphTexture;
            surfTex = graph.published("icicle.globalSurface") as GraphTexture;
            sdfUniforms = graph.published("icicle.globalSdfUniforms") as GraphBuffer;
          } catch {
            return;
          }
          const { format } = view.target;
          const cached = session.pipelines.render(`icicle.view_mode/globalSdf/${format}`, {
            shader: () =>
              giDebugLibs.link({
                root: "icicle_gi_debug::global_sdf",
                tier: session.tier,
                features: session.device.features,
              }),
            descriptor: {
              layout: "auto",
              vertex: { entryPoint: "vs" },
              fragment: {
                entryPoint: "fs",
                targets: [{ format }],
                constants: { decode_srgb: Number(format.endsWith("-srgb")) },
              },
            },
          });
          const viewFromClip = invert(view.projection);
          const t = view.transform;
          const data = new Float32Array([
            ...view.viewport,
            ...[0, 4, 8].flatMap((r) => [t[r], t[r + 1], t[r + 2], 0] as number[]),
            ...viewFromClip,
            t[3] as number,
            t[7] as number,
            t[11] as number,
            1,
          ]);
          const buffer = graph.createBuffer("viewModeGlobalSdfParams", { size: data.byteLength });
          graph.copyPass("viewModeGlobalSdfParams", { writes: [[buffer, "copy-dst"]] }, (_, r) => {
            r.device.queue.writeBuffer(r.buffer(buffer), 0, data);
          });
          const reads: Access[] = [
            [buffer, "uniform"],
            [sdfUniforms, "uniform"],
            [sdfTex, "sampled"],
            [surfTex, "sampled"],
          ];
          graph.rasterPass("viewMode", { color: [context.target], reads }, (pass, r) => {
            const { pipeline } = cached;
            if (!pipeline) return;
            pass.setViewport(...view.viewport, 0, 1);
            pass.setPipeline(pipeline);
            pass.setBindGroup(
              0,
              r.device.createBindGroup({
                layout: pipeline.getBindGroupLayout(0),
                entries: [
                  { binding: 0, resource: { buffer: r.buffer(buffer) } },
                  { binding: 1, resource: { buffer: r.buffer(sdfUniforms) } },
                  { binding: 2, resource: r.texture(sdfTex).createView() },
                  { binding: 3, resource: r.texture(surfTex).createView() },
                  { binding: 4, resource: linearSamplerFor(r.device) },
                ],
              }),
            );
            pass.draw(3);
          });
          return;
        }

        if (mode === "giProbes") {
          let ddgiUniforms: GraphBuffer;
          let ddgiIrrad: GraphTexture;
          let ddgiProbes: GraphBuffer;
          let depthTex: GraphTexture;
          try {
            ddgiUniforms = graph.published("icicle.ddgiUniforms") as GraphBuffer;
            ddgiIrrad = graph.published("icicle.ddgiIrradiance") as GraphTexture;
            ddgiProbes = graph.published("icicle.ddgiProbes") as GraphBuffer;
            depthTex = graph.published("icicle.sceneDepth") as GraphTexture;
          } catch {
            return;
          }
          const runtime = world.resource(GiRuntime);
          const totalProbes = runtime?.ddgi?.stats().totalProbes ?? 0;
          if (totalProbes <= 0) return;
          const radius = world.resource(GlobalIllumination)?.debugProbeRadius ?? 0.15;
          const { format } = view.target;
          const cached = session.pipelines.render(`icicle.view_mode/giProbes/${format}`, {
            shader: () =>
              giDebugLibs.link({
                root: "icicle_gi_debug::gi_probes",
                tier: session.tier,
                features: session.device.features,
              }),
            descriptor: {
              layout: "auto",
              vertex: { entryPoint: "vs" },
              fragment: {
                entryPoint: "fs",
                targets: [{ format }],
                constants: { decode_srgb: Number(format.endsWith("-srgb")) },
              },
              primitive: { cullMode: "back" },
              depthStencil: {
                format: "depth24plus",
                depthWriteEnabled: true,
                depthCompare: "greater",
              },
            },
          });
          const clipFromWorld = multiply(view.projection, invert(fromAffine(view.transform)));
          const data = new Float32Array([...clipFromWorld, ...view.viewport, radius, 0, 0, 0]);
          const buffer = graph.createBuffer("viewModeGiProbesParams", { size: data.byteLength });
          const probeDepth = graph.createTexture("viewModeGiProbesDepth", {
            format: "depth24plus",
            size: [view.target.width, view.target.height],
            clear: 0,
          });
          graph.copyPass("viewModeGiProbesParams", { writes: [[buffer, "copy-dst"]] }, (_, r) => {
            r.device.queue.writeBuffer(r.buffer(buffer), 0, data);
          });
          const reads: Access[] = [
            [buffer, "uniform"],
            [ddgiUniforms, "uniform"],
            [ddgiProbes, "storage"],
            [ddgiIrrad, "sampled"],
            [depthTex, "sampled"],
          ];
          graph.rasterPass(
            "viewMode",
            { color: [context.target], depth: probeDepth, reads },
            (pass, r) => {
              const { pipeline } = cached;
              if (!pipeline) return;
              pass.setViewport(...view.viewport, 0, 1);
              pass.setPipeline(pipeline);
              pass.setBindGroup(
                0,
                r.device.createBindGroup({
                  layout: pipeline.getBindGroupLayout(0),
                  entries: [
                    { binding: 0, resource: { buffer: r.buffer(buffer) } },
                    { binding: 1, resource: { buffer: r.buffer(ddgiUniforms) } },
                    { binding: 2, resource: { buffer: r.buffer(ddgiProbes) } },
                    {
                      binding: 3,
                      resource: r.texture(ddgiIrrad).createView({ dimension: "2d-array" }),
                    },
                    { binding: 4, resource: linearSamplerFor(r.device) },
                    { binding: 5, resource: r.texture(depthTex).createView() },
                  ],
                }),
              );
              pass.draw(24, totalProbes);
            },
          );
          return;
        }

        if (!(mode in modes)) return;
        const spec = modes[mode as keyof typeof modes];
        let textures: GraphTexture[];
        let buffers: GraphBuffer[];
        try {
          textures = spec.textures.map((name) => graph.published(name) as GraphTexture);
          buffers = spec.buffers.map((name) => graph.published(name) as GraphBuffer);
        } catch {
          // A Render Path that publishes nothing this mode reads leaves the View lit.
          return;
        }
        const { format } = view.target;
        const cached = session.pipelines.render(`icicle.view_mode/${mode}/${format}`, {
          shader: () => shader,
          descriptor: {
            layout: "auto",
            vertex: {},
            fragment: {
              entryPoint: spec.entryPoint,
              targets: [{ format }],
              constants: { decode_srgb: Number(format.endsWith("-srgb")) },
            },
          },
        });
        const viewFromClip = invert(view.projection);
        const near = Math.max(1e-3, distanceAt(viewFromClip, 1));
        const far = Math.max(near * 1.001, distanceAt(viewFromClip, 0));
        const t = view.transform;
        const data = new Float32Array([
          ...view.viewport,
          ...[0, 4, 8].flatMap((r) => [t[r], t[r + 1], t[r + 2], 0] as number[]),
          ...viewFromClip,
          near,
          Number.isFinite(far) ? far : near * 1e6,
          0,
          0,
        ]);
        const buffer = graph.createBuffer("viewModeParams", { size: data.byteLength });
        graph.copyPass("viewModeParams", { writes: [[buffer, "copy-dst"]] }, (_, r) => {
          r.device.queue.writeBuffer(r.buffer(buffer), 0, data);
        });
        const reads: Access[] = [
          [buffer, "uniform"],
          ...textures.map((tex) => [tex, "sampled"] as const),
          ...buffers.map((buf) => [buf, "storage"] as const),
        ];
        graph.rasterPass("viewMode", { color: [context.target], reads }, (pass, r) => {
          const { pipeline } = cached;
          if (!pipeline) return;
          pass.setViewport(...view.viewport, 0, 1);
          pass.setPipeline(pipeline);
          pass.setBindGroup(
            0,
            r.device.createBindGroup({
              layout: pipeline.getBindGroupLayout(0),
              entries: [
                { binding: 0, resource: { buffer: r.buffer(buffer) } },
                ...textures.map((texture, i) => ({
                  binding: bindings[spec.textures[i] as string] as number,
                  resource: r.texture(texture).createView(),
                })),
                ...buffers.map((buf, i) => ({
                  binding: bindings[spec.buffers[i] as string] as number,
                  resource: { buffer: r.buffer(buf) },
                })),
              ],
            }),
          );
          pass.draw(3);
        });
      },
    }) satisfies ViewFeature,
});
