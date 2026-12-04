import type { Optional } from "@icicle-engine/core";
import type { CachedPipeline, RenderPath, ViewFeature } from "@icicle-engine/gpu";
import { cameraView } from "../extract/camera.ts";
import { positionOnlyShadingModel } from "../forward-plus/shading-models.ts";
import { snakeCase } from "../materials/material-schema.ts";
import type { ShadingBinSpec } from "../materials/material-table.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import { alphaTest, modelEntry, shade } from "../opaque-geometry/draw.wesl.ts";
import {
  createOpaqueGeometry,
  type OpaqueGeometry,
  type OpaqueGeometryOptions,
  viewSize,
} from "../opaque-geometry/opaque-geometry.ts";
import type { LinkedShader, ShaderLibrary } from "../shaders/link-shader.ts";
import { barycentricsLibrary } from "./barycentrics.wesl.ts";

export type VisibilityBufferOptions = OpaqueGeometryOptions;

export interface VisibilityBufferInstance
  extends Pick<OpaqueGeometry, "materials" | "readClusterStats" | "readPageFeedback" | "ready"> {
  readonly path: RenderPath;
  readonly features: readonly ViewFeature[];
}

const offsetAlignment = 256;
/** How many Shading Bins one classify dispatch sorts tiles into. */
const CLASSIFY_BINS = 64;

const shadingBin = /* wgsl */ `
struct ShadingBin {
  bin: u32,
  max_tiles: u32,
  /** Of the View, in pixels. */
  size: vec2u,
}
`;

const visRasterEntry = /* wgsl */ `
import icicle_draw::{view, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
${alphaTest}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i, view.clip_from_world);
}

@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> @location(0) u32 {
  alpha_test(surface_input(in, front), in.material);
  return in.vis_id;
}
`;

const classifyConstants = { materials_group: 0, materials_binding: 4 };
const resolveConstants = {
  geometry_group: 0,
  geometry_binding: 2,
  materials_group: 0,
  materials_binding: 4,
};

const classifyTilesShader = /* wgsl */ `
import icicle_instance_pool::Instance;
import icicle_material_table::header;

${shadingBin}
/** The first Shading Bin this dispatch sorts into. */
@group(0) @binding(0) var<uniform> cfg: ShadingBin;
@group(0) @binding(1) var vis_buffer: texture_2d<u32>;
@group(0) @binding(2) var<storage, read> visible: array<vec2u>;
@group(0) @binding(3) var<storage, read> instances: array<Instance>;
// Binding 4: materials, from classifyConstants.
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
      // Bins before this dispatch's wrap to large numbers.
      let bin = header(instances[slot].material).shading_bin - cfg.bin;
      if (bin < ${CLASSIFY_BINS}u) { atomicOr(&tile_mask[bin >> 5u], 1u << (bin & 31u)); }
    }
  }
  workgroupBarrier();

  let bin = cfg.bin + lidx;
  if (bin < bin_count()) {
    let bit = (atomicLoad(&tile_mask[lidx >> 5u]) >> (lidx & 31u)) & 1u;
    if (bit != 0u) {
      let at = atomicAdd(&resolve_dispatch[bin * 4u], 1u);
      if (at < cfg.max_tiles) { tile_lists[bin * cfg.max_tiles + at] = wg.x | (wg.y << 16u); }
    }
  }
}
`;

const resolveEntry = /* wgsl */ `
import icicle_geometry::{cluster, cluster_vertex, vertex_bases, position, normal, tangent, uv, uv1, color};
import icicle_instance_pool::Instance;
import icicle_material_table::header;
import icicle_barycentrics::calc_bary_deriv;
import icicle_draw::{view, world_normal, sun_shadow};
import icicle_draw::lightmap::{apply_instance_lightmap, eval_instance_lightmap, lightmap_density_color};
import icicle::shading::{SurfaceInput, LightSample, light_directional};
import icicle::gi::{set_hemisphere, set_gi_context, irradiance, lightmap_has_direct};
import icicle::frame::set_time;
import icicle_draw::view_mode::{
  mode_unlit, mode_lighting, mode_wireframe, mode_lit_wireframe, mode_gi_irradiance, mode_lightmap, mode_lightmap_density, wireframe_base, neutral_lit,
};

${shadingBin}
@group(0) @binding(1) var<uniform> bin_cfg: ShadingBin;
// Bindings 2 (geometry) and 4 (materials) come from resolveConstants.
@group(0) @binding(3) var<storage, read> instances: array<Instance>;
@group(0) @binding(5) var<storage, read> visible: array<vec2u>;
@group(0) @binding(6) var<storage, read> tile_lists: array<u32>;
@group(0) @binding(7) var vis_buffer: texture_2d<u32>;
@group(0) @binding(8) var scene_color: texture_storage_2d<rgba16float, write>;
@group(0) @binding(9) var scene_normal: texture_storage_2d<rgba16float, write>;

${shade}
@compute @workgroup_size(8, 8) fn resolve(
  @builtin(workgroup_id) wg: vec3u,
  @builtin(local_invocation_id) lid: vec3u,
) {
  let packed = tile_lists[bin_cfg.bin * bin_cfg.max_tiles + wg.x];
  let px = vec2u(packed & 0xffffu, packed >> 16u) * 8u + lid.xy;
  if (any(px >= bin_cfg.size)) { return; }

  let vis = textureLoad(vis_buffer, px, 0).r;
  if (vis == 0u) { return; }

  let payload = vis - 1u;
  let tri = payload & 0x7fu;
  let vis_idx = payload >> 7u;
  let entry = visible[vis_idx];
  let slot = entry.x;
  let inst = instances[slot];
  let mat_h = header(inst.material);
  if (mat_h.shading_bin != bin_cfg.bin) { return; }

  let c = cluster(entry.y);
  let k0 = cluster_vertex(c, tri * 3u);
  let k1 = cluster_vertex(c, tri * 3u + 1u);
  let k2 = cluster_vertex(c, tri * 3u + 2u);

  let vbases = vertex_bases(entry.y, inst.page_base, inst.deform_vertex_base, inst.static_vertex_base);
  let d0 = vbases.x + k0;
  let d1 = vbases.x + k1;
  let d2 = vbases.x + k2;
  let s0 = vbases.y + k0;
  let s1 = vbases.y + k1;
  let s2 = vbases.y + k2;

  let pw0 = vec4f(position(d0), 1.0) * inst.world;
  let pw1 = vec4f(position(d1), 1.0) * inst.world;
  let pw2 = vec4f(position(d2), 1.0) * inst.world;
  let pc0 = view.clip_from_world * vec4f(pw0, 1.0);
  let pc1 = view.clip_from_world * vec4f(pw1, 1.0);
  let pc2 = view.clip_from_world * vec4f(pw2, 1.0);

  let vp = vec2f(bin_cfg.size);
  let at = (vec2f(px) + 0.5) / vp;
  let ndc = vec2f(at.x * 2.0 - 1.0, 1.0 - at.y * 2.0);
  let b = calc_bary_deriv(pc0, pc1, pc2, ndc, vp);
  let l = b.lambda;

  let world_pos = pw0 * l.x + pw1 * l.y + pw2 * l.z;
  let n0 = world_normal(normal(d0), inst.world);
  let n1 = world_normal(normal(d1), inst.world);
  let n2 = world_normal(normal(d2), inst.world);
  let n_raw = n0 * l.x + n1 * l.y + n2 * l.z;
  let n = select(-n_raw, n_raw, b.front_facing);

  let t0_raw = tangent(d0);
  let t1_raw = tangent(d1);
  let t2_raw = tangent(d2);
  let t0 = vec4f(vec4f(t0_raw.xyz, 0.0) * inst.world, t0_raw.w);
  let t1 = vec4f(vec4f(t1_raw.xyz, 0.0) * inst.world, t1_raw.w);
  let t2 = vec4f(vec4f(t2_raw.xyz, 0.0) * inst.world, t2_raw.w);
  let tan_interp = t0 * l.x + t1 * l.y + t2 * l.z;

  let grad_scale = view.frame.z;
  let u0 = uv(s0);
  let u1 = uv(s1);
  let u2 = uv(s2);
  let uv0_val = u0 * l.x + u1 * l.y + u2 * l.z;
  let uv0_ddx = (u0 * b.ddx.x + u1 * b.ddx.y + u2 * b.ddx.z) * grad_scale;
  let uv0_ddy = (u0 * b.ddy.x + u1 * b.ddy.y + u2 * b.ddy.z) * grad_scale;

  let u1_0 = uv1(s0);
  let u1_1 = uv1(s1);
  let u1_2 = uv1(s2);
  let uv1_val = u1_0 * l.x + u1_1 * l.y + u1_2 * l.z;
  let uv1_ddx = (u1_0 * b.ddx.x + u1_1 * b.ddx.y + u1_2 * b.ddx.z) * grad_scale;
  let uv1_ddy = (u1_0 * b.ddy.x + u1_1 * b.ddy.y + u1_2 * b.ddy.z) * grad_scale;

  let col0 = color(s0);
  let col1 = color(s1);
  let col2 = color(s2);
  let col_val = col0 * l.x + col1 * l.y + col2 * l.z;

  set_time(view.frame.x);
  let input = SurfaceInput(
    world_pos, n, tan_interp,
    uv0_val, uv0_ddx, uv0_ddy,
    uv1_val, uv1_ddx, uv1_ddy,
    col_val, slot, b.front_facing,
  );

  let view_n = normalize((view.view_from_world * vec4f(input.normal, 0.0)).xyz);
  textureStore(scene_normal, px, vec4f(view_n, 0.0));

  let s = model::surface(params::load(mat_h.params), input);
  let v = normalize(view.camera.xyz - world_pos);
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
    apply_instance_lightmap(inst.lightmap_texture, inst.lightmap_params, inst.lightmap_st, input);
    rgb = irradiance(n_unit);
  } else if (mode == mode_lightmap) {
    let lm = eval_instance_lightmap(inst.lightmap_texture, inst.lightmap_params, inst.lightmap_st, input);
    rgb = select(vec3f(0.03, 0.03, 0.05), lm.rgb, lm.a > 0.0);
  } else if (mode == mode_lightmap_density) {
    rgb = lightmap_density_color(inst.lightmap_texture, inst.lightmap_params, inst.lightmap_st, input);
  } else {
    rgb = model::resolve(s, shade(s, input, v), v).rgb;
    if (mode == mode_lit_wireframe) {
      let fw = max(abs(b.ddx) + abs(b.ddy), vec3f(1e-6));
      let d = l / fw;
      let a = 1.0 - saturate(min(d.x, min(d.y, d.z)) - 0.75 + 0.5);
      rgb = mix(rgb, vec3f(0.0), 0.6 * a);
    }
  }
  textureStore(scene_color, px, vec4f(rgb, 1.0));
}
`;

function visLibrary(models: Iterable<ShadingModel>): ShaderLibrary {
  const modules: Record<string, string> = {
    "./classify.wesl": classifyTilesShader,
  };
  for (const model of models) {
    const id = snakeCase(model.id);
    modules[`./raster/${id}.wesl`] = modelEntry(model, visRasterEntry);
    modules[`./resolve/${id}.wesl`] = modelEntry(model, resolveEntry);
  }
  return { name: "icicle_vis", edition: "2026_pre", modules };
}

/** Hardware Visibility Buffer 3D Render Path: shared GPU cluster culling + two-pass HZB + 8×8 tile shading resolve. */
export const visibilityBufferPath: RenderPath = {
  id: "icicle.visibilityBuffer",
  options: { tonemap: "pbrNeutral" },
  features: [
    "icicle.visCull",
    "icicle.visShadow",
    "icicle.visRaster",
    "icicle.visResolve",
    "icicle.visOutline",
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

/** Creates the Visibility Buffer Render Path (`icicle.visibilityBuffer`). */
export function createVisibilityBuffer(options: VisibilityBufferOptions): VisibilityBufferInstance {
  const { session } = options;
  const { device, tier } = session;
  const opaqueGeometry = createOpaqueGeometry(options, {
    name: "icicle.vis",
    keyPrefix: "vis/",
    features: {
      cull: "icicle.visCull",
      shadow: "icicle.visShadow",
      raster: "icicle.visRaster",
      shade: "icicle.visResolve",
      outline: "icicle.visOutline",
    },
    libraries: (models) => [barycentricsLibrary, visLibrary(models)],
    raster: {
      entries: "icicle_vis::raster",
      conditions: { icicle_vis_id: true },
      targets: { "icicle.visBuffer": "r32uint" },
    },
    shadowStages: GPUShaderStage.FRAGMENT | GPUShaderStage.COMPUTE,
  });
  const { materials, link, linkModel, cull, shadow, raster, outline } = opaqueGeometry;

  /** Compute bindings in order, numbered from 0. */
  const layoutOf = (
    label: string,
    ...bindings: Omit<GPUBindGroupLayoutEntry, "binding" | "visibility">[]
  ): GPUBindGroupLayout =>
    device.createBindGroupLayout({
      label,
      entries: bindings.map((bound, binding) => ({
        binding,
        visibility: GPUShaderStage.COMPUTE,
        ...bound,
      })),
    });
  const uniform = { buffer: { type: "uniform" } } as const;
  const binUniform = { buffer: { type: "uniform", hasDynamicOffset: true } } as const;
  const read = { buffer: { type: "read-only-storage" } } as const;
  const write = { buffer: { type: "storage" } } as const;
  const uints = { texture: { sampleType: "uint" } } as const;
  const image = (format: GPUTextureFormat) =>
    ({ storageTexture: { access: "write-only", format } }) as const;
  const classifyLayout = layoutOf(
    "icicle.vis.classify",
    binUniform,
    uints,
    read,
    read,
    read,
    write,
    write,
    image("r32uint"),
  );
  const resolveLayout = layoutOf(
    "icicle.vis.resolve",
    uniform,
    binUniform,
    read,
    read,
    read,
    read,
    read,
    uints,
    image("rgba16float"),
    image("rgba16float"),
  );

  const classifyPipeLayout = device.createPipelineLayout({
    bindGroupLayouts: [classifyLayout],
  });
  const resolvePipeLayout = device.createPipelineLayout({
    bindGroupLayouts: [resolveLayout, ...opaqueGeometry.shadingLayouts],
  });

  const resetDispatchPipe = session.pipelines.compute(`icicle.vis.resetDispatch/${tier}`, {
    shader: () => link("icicle_vis::classify", {}, classifyConstants),
    descriptor: {
      label: "icicle.vis.resetDispatch",
      layout: classifyPipeLayout,
      compute: { entryPoint: "reset_dispatch" },
    },
  });
  const classifyPipe = session.pipelines.compute(`icicle.vis.classify/${tier}`, {
    shader: () => link("icicle_vis::classify", {}, classifyConstants),
    descriptor: {
      label: "icicle.vis.classify",
      layout: classifyPipeLayout,
      compute: { entryPoint: "classify" },
    },
  });

  let errorColor: Optional<LinkedShader>;
  const resolvePipelines = new Map<string, CachedPipeline<GPUComputePipeline>>();
  function resolvePipelineOf(bin: ShadingBinSpec): CachedPipeline<GPUComputePipeline> {
    let cached = resolvePipelines.get(bin.key);
    if (cached) return cached;
    errorColor ??= linkModel(
      "icicle_vis::resolve",
      positionOnlyShadingModel.id,
      [],
      {},
      resolveConstants,
    );
    cached = session.pipelines.compute(`icicle.vis.resolve/${bin.key}/${tier}`, {
      shader: () =>
        linkModel("icicle_vis::resolve", bin.modelId, bin.switches, {}, resolveConstants),
      // A Shading Bin that failed still resolves, in the error color.
      fallback: errorColor,
      descriptor: {
        label: `icicle.vis.resolve/${bin.key}`,
        layout: resolvePipeLayout,
        compute: { entryPoint: "resolve" },
      },
    });
    resolvePipelines.set(bin.key, cached);
    return cached;
  }

  const resolve: ViewFeature = {
    id: "icicle.visResolve",
    after: ["icicle.visRaster"],
    before: ["icicle.visOutline", "icicle.tonemap"],
    publishes: ["icicle.sceneColor", "icicle.sceneNormal", "icicle.sceneId"],
    setup(graph, context) {
      const view = cameraView(context);
      const size = viewSize(view);
      const [width, height] = size;
      const tilesX = Math.ceil(width / 8);
      const tilesY = Math.ceil(height / 8);
      const maxTiles = Math.max(1, tilesX * tilesY);
      const bins = materials.shadingBins;
      // Requested as soon as a Material brings a new Shading Bin.
      for (const bin of bins) resolvePipelineOf(bin);
      const binCount = bins.length;
      const room = Math.max(1, binCount);

      const sceneColor = graph.createTexture("icicle.sceneColor", {
        format: "rgba16float",
        size,
        clear: view.clearColor ?? [0, 0, 0, 0],
      });
      const sceneNormal = graph.createTexture("icicle.sceneNormal", {
        format: "rgba16float",
        size,
      });
      const sceneId = graph.createTexture("icicle.sceneId", { format: "r32uint", size });

      const visBuffer = graph.published("icicle.visBuffer");
      const viewUniforms = graph.published("icicle.view");
      const geometryBuffer = graph.published("icicle.geometryPool");
      const instanceBuffer = graph.published("icicle.instancePool");
      const materialBuffer = graph.published("icicle.materials");
      const visibleBuffer = graph.published("icicle.visibleClusters");

      const binWords = new Uint32Array((offsetAlignment / 4) * room);
      for (let b = 0; b < room; b++) {
        binWords.set([b, maxTiles, width, height], (offsetAlignment / 4) * b);
      }
      const binUniforms = graph.uploadBuffer("icicle.visResolveBins", binWords);
      // shortcut: each Shading Bin's list has room for every tile, 128 MiB at 4K from 259 bins on;
      // share one list once Projects get there.
      const tileLists = graph.createBuffer("icicle.visTileLists", { size: 4 * maxTiles * room });
      const resolveDispatch = graph.createBuffer("icicle.visResolveDispatch", { size: 16 * room });

      // Clears what no resolve reaches: the background, and Materials whose resolve is compiling.
      graph.rasterPass("visClear", { color: [sceneColor, sceneNormal, sceneId] }, () => {});
      graph.computePass(
        "visClassify",
        {
          reads: [
            [binUniforms, "uniform"],
            [visBuffer, "sampled"],
            [visibleBuffer, "storage"],
            [instanceBuffer, "storage"],
            [materialBuffer, "storage"],
          ],
          writes: [
            [tileLists, "storage"],
            [resolveDispatch, "storage"],
            [sceneId, "storage"],
          ],
        },
        (pass, r) => {
          if (!resetDispatchPipe.pipeline || !classifyPipe.pipeline) return;
          const classifyGroup = device.createBindGroup({
            layout: classifyLayout,
            entries: [
              { binding: 0, resource: { buffer: r.buffer(binUniforms), size: 16 } },
              { binding: 1, resource: r.texture(visBuffer).createView() },
              { binding: 2, resource: { buffer: r.buffer(visibleBuffer) } },
              { binding: 3, resource: { buffer: r.buffer(instanceBuffer) } },
              { binding: 4, resource: { buffer: r.buffer(materialBuffer) } },
              { binding: 5, resource: { buffer: r.buffer(tileLists) } },
              { binding: 6, resource: { buffer: r.buffer(resolveDispatch) } },
              { binding: 7, resource: r.texture(sceneId).createView() },
            ],
          });
          pass.setPipeline(resetDispatchPipe.pipeline);
          pass.setBindGroup(0, classifyGroup, [0]);
          pass.dispatchWorkgroups(Math.ceil(room / 64));

          pass.setPipeline(classifyPipe.pipeline);
          for (let first = 0; first < binCount; first += CLASSIFY_BINS) {
            pass.setBindGroup(0, classifyGroup, [first * offsetAlignment]);
            pass.dispatchWorkgroups(tilesX, tilesY);
          }
        },
      );

      const shading = opaqueGeometry.shading(graph, context);
      graph.computePass(
        "visResolve",
        {
          reads: [
            [viewUniforms, "uniform"],
            [binUniforms, "uniform"],
            [visBuffer, "sampled"],
            [geometryBuffer, "storage"],
            [instanceBuffer, "storage"],
            [materialBuffer, "storage"],
            [visibleBuffer, "storage"],
            [tileLists, "storage"],
            [resolveDispatch, "indirect"],
            ...shading.reads,
          ],
          writes: [
            [sceneColor, "storage"],
            [sceneNormal, "storage"],
          ],
        },
        (pass, r) => {
          // Without its tiles classified, a dispatch would be whatever the pooled buffer last held.
          if (!resetDispatchPipe.pipeline || !classifyPipe.pipeline) return;
          const resolveGroup = device.createBindGroup({
            layout: resolveLayout,
            entries: [
              { binding: 0, resource: { buffer: r.buffer(viewUniforms) } },
              { binding: 1, resource: { buffer: r.buffer(binUniforms), size: 16 } },
              { binding: 2, resource: { buffer: r.buffer(geometryBuffer) } },
              { binding: 3, resource: { buffer: r.buffer(instanceBuffer) } },
              { binding: 4, resource: { buffer: r.buffer(materialBuffer) } },
              { binding: 5, resource: { buffer: r.buffer(visibleBuffer) } },
              { binding: 6, resource: { buffer: r.buffer(tileLists) } },
              { binding: 7, resource: r.texture(visBuffer).createView() },
              { binding: 8, resource: r.texture(sceneColor).createView() },
              { binding: 9, resource: r.texture(sceneNormal).createView() },
            ],
          });
          shading.bind(pass, r);
          const dispatchBuf = r.buffer(resolveDispatch);
          for (let b = 0; b < binCount; b++) {
            const pipe = resolvePipelineOf(bins[b] as ShadingBinSpec).pipeline;
            if (!pipe) continue;
            pass.setPipeline(pipe);
            pass.setBindGroup(0, resolveGroup, [b * offsetAlignment]);
            pass.dispatchWorkgroupsIndirect(dispatchBuf, b * 16);
          }
        },
      );

      graph.publish("icicle.sceneColor", sceneColor);
      graph.publish("icicle.sceneNormal", sceneNormal);
      graph.publish("icicle.sceneId", sceneId);
    },
  };

  const { readClusterStats, readPageFeedback } = opaqueGeometry;
  return {
    materials,
    path: visibilityBufferPath,
    features: [cull, shadow, raster, resolve, outline],
    readClusterStats,
    readPageFeedback,
    async ready() {
      for (const bin of materials.shadingBins) resolvePipelineOf(bin);
      await opaqueGeometry.ready();
    },
  };
}
