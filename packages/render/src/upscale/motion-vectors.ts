import type { Optional } from "@icicle-engine/core";
import type { GpuSession, GraphBuffer, GraphTexture, ViewFeature } from "@icicle-engine/gpu";
import { cameraView } from "../extract/camera.ts";
import { fullscreenPass, fullscreenVertex } from "../features/fullscreen.ts";
import { fromAffine, invert, multiply } from "../forward-plus/view-math.ts";
import { materialTableLibrary } from "../materials/material-table.ts";
import { instancePoolLibrary } from "../pools/instance-pool.ts";
import type { ViewMode } from "../protocol.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** Per-instance previous-frame row-major 3x4 world matrices aligned 1:1 with `icicle.instancePool`. */
    "icicle.prevWorlds": GraphBuffer;
    /** rg16float unjittered, undilated render-pixel motion vectors (`prevPx - currPx`). */
    "icicle.motionVectors": GraphTexture;
    /** r8unorm temporal reactivity mask in `[0, 1]` (dynamic offscreen materials, deformed meshes, particles). */
    "icicle.reactiveMask": GraphTexture;
    /** rgba16float display-resolution linear HDR upscaled color written by `icicle.upscale`. */
    "icicle.upscaledColor": GraphTexture;
  }
}

const motionVectorsWesl = /* wgsl */ `
import icicle_instance_pool::{Instance, instance_deformed};
import icicle_material_table::header;

struct MotionParams {
  world_from_curr_clip: mat4x4f,
  prev_clip_from_world: mat4x4f,
  /** xy: render dimensions in pixels; zw: canonical Halton geometry jitter in render pixels. */
  render_size_jitter: vec4f,
  /** x: 1 when previous-frame camera matrices are valid; y: instance pool count. */
  flags: vec4u,
}

@group(0) @binding(0) var<uniform> params: MotionParams;
@group(0) @binding(1) var scene_depth: texture_depth_2d;
@group(0) @binding(2) var scene_id: texture_2d<u32>;
@group(0) @binding(3) var<storage, read> instances: array<Instance>;
@group(0) @binding(4) var<storage, read> prev_worlds: array<mat3x4f>;
// Binding 5: materials, from link constants.

struct MotionOut {
  @location(0) motion: vec4f,
  @location(1) reactive: vec4f,
}

fn invert_affine_point(world_pos: vec3f, w: mat3x4f) -> vec3f {
  let r0 = w[0].xyz;
  let r1 = w[1].xyz;
  let r2 = w[2].xyz;
  let p = world_pos - vec3f(w[0].w, w[1].w, w[2].w);
  let c0 = cross(r1, r2);
  let c1 = cross(r2, r0);
  let c2 = cross(r0, r1);
  let det = dot(r0, c0);
  if (abs(det) <= 1e-12) {
    return vec3f(0.0);
  }
  return (c0 * p.x + c1 * p.y + c2 * p.z) / det;
}

@fragment fn fs(@builtin(position) position: vec4f) -> MotionOut {
  let pixel = vec2i(position.xy);
  let rw = params.render_size_jitter.x;
  let rh = params.render_size_jitter.y;
  let jitter = params.render_size_jitter.zw;

  let depth = textureLoad(scene_depth, pixel, 0);
  let id = textureLoad(scene_id, pixel, 0).r;

  var reactive = 0.0;
  let valid_instance = id != 0u && (id & 0x80000000u) == 0u;
  var slot = 0u;
  if (valid_instance) {
    slot = id - 1u;
    if (slot < arrayLength(&instances)) {
      let inst = instances[slot];
      let mat_h = header(inst.material);
      if (mat_h.reactive) {
        reactive = 1.0;
      }
      if ((inst.flags & instance_deformed) != 0u) {
        reactive = max(reactive, 0.6);
      }
    }
  }

  if (params.flags.x == 0u) {
    return MotionOut(vec4f(0.0, 0.0, 0.0, 0.0), vec4f(reactive, 0.0, 0.0, 1.0));
  }

  let curr_px = position.xy;
  let curr_unjittered_px = curr_px - jitter;
  let curr_ndc = vec2f((curr_px.x / rw) * 2.0 - 1.0, 1.0 - (curr_px.y / rh) * 2.0);

  var prev_clip: vec4f;
  if (depth <= 0.0) {
    // Reversed-Z far plane / sky: reconstruct world ray direction and reproject at infinity (w = 0).
    let near_h = params.world_from_curr_clip * vec4f(curr_ndc, 1.0, 1.0);
    let mid_h = params.world_from_curr_clip * vec4f(curr_ndc, 0.5, 1.0);
    let dir = (mid_h.xyz / mid_h.w) - (near_h.xyz / near_h.w);
    prev_clip = params.prev_clip_from_world * vec4f(dir, 0.0);
  } else {
    let curr_h = params.world_from_curr_clip * vec4f(curr_ndc, depth, 1.0);
    let world_pos = curr_h.xyz / curr_h.w;
    var prev_world_pos = world_pos;
    if (valid_instance && slot < arrayLength(&instances) && slot < arrayLength(&prev_worlds)) {
      let inst = instances[slot];
      let local = invert_affine_point(world_pos, inst.world);
      prev_world_pos = vec4f(local, 1.0) * prev_worlds[slot];
    }
    prev_clip = params.prev_clip_from_world * vec4f(prev_world_pos, 1.0);
  }

  var mv = vec2f(0.0);
  if (abs(prev_clip.w) > 1e-6) {
    let prev_ndc = prev_clip.xy / prev_clip.w;
    let prev_px = vec2f((prev_ndc.x * 0.5 + 0.5) * rw, (0.5 - prev_ndc.y * 0.5) * rh);
    mv = prev_px - curr_unjittered_px;
  }

  return MotionOut(vec4f(mv, 0.0, 0.0), vec4f(reactive, 0.0, 0.0, 1.0));
}
${fullscreenVertex}`;

const motionLibraries = (() => {
  const libs = new ShaderLibraries();
  libs.register(instancePoolLibrary);
  libs.register(materialTableLibrary);
  libs.register({
    name: "icicle_motion_vectors",
    edition: "2026_pre",
    modules: { "./motion.wesl": motionVectorsWesl },
  });
  return libs;
})();

const UNIFORM_BYTES = 160; // 2 * mat4x4f (128B) + 2 * vec4 (32B)

/** What `createMotionVectorsFeature` reads of the frame beside its Views. */
export interface MotionVectorsViewSource {
  /** Each View's View Mode, by id; `lit` when it has none. */
  readonly modes?: Optional<ReadonlyMap<string, ViewMode>>;
}

/**
 * Creates the `icicle.motion_vectors` Render Feature: a single 3-vertex fullscreen raster MRT pass
 * producing canonical render-pixel motion vectors (`rg16float`) and temporal reactivity mask
 * (`r8unorm`) for both `icicle.forwardPlus` and `icicle.visibilityBuffer`.
 */
export function createMotionVectorsFeature(
  session: GpuSession,
  source: MotionVectorsViewSource,
): ViewFeature {
  const { device, tier } = session;
  return {
    id: "icicle.motion_vectors",
    after: [
      "icicle.opaque",
      "icicle.outline",
      "icicle.visResolve",
      "icicle.visOutline",
      "icicle.transparent2d",
    ],
    before: ["icicle.particles.render", "icicle.upscale", "icicle.tonemap"],
    publishes: ["icicle.motionVectors", "icicle.reactiveMask"],
    setup(graph, context) {
      const view = cameraView(context);
      const mode = source.modes?.get(view.id) ?? "lit";
      const needsMotion =
        Boolean(view.upscaling?.temporal) ||
        (view.upscaling !== undefined && view.upscaling.backend !== "wgsl-fsr1") ||
        mode === "motionVectors" ||
        mode === "reactiveMask" ||
        context.options.motionVectors === true;
      if (!needsMotion) return;

      const sceneDepth = graph.tryPublished("icicle.sceneDepth");
      const sceneId = graph.tryPublished("icicle.sceneId");
      const instances = graph.tryPublished("icicle.instancePool");
      const prevWorlds = graph.tryPublished("icicle.prevWorlds");
      const materials = graph.tryPublished("icicle.materials");
      if (!(sceneDepth && sceneId && instances && prevWorlds && materials)) return;

      const [rw, rh] = view.renderSize ?? [view.viewport[2], view.viewport[3]];
      const size: [number, number] = [rw, rh];
      const motionVectors = graph.createTexture("icicle.motionVectors", {
        format: "rg16float",
        size,
        clear: [0, 0, 0, 0],
      });
      const reactiveMask = graph.createTexture("icicle.reactiveMask", {
        format: "r8unorm",
        size,
        clear: [0, 0, 0, 0],
      });

      const currViewFromWorld = invert(fromAffine(view.transform));
      const currProj = view.jitteredProjection ?? view.projection;
      const currClipFromWorld = multiply(currProj, currViewFromWorld);
      const worldFromCurrClip = invert(currClipFromWorld);

      const hasPrev =
        view.prevTransform !== undefined &&
        view.prevProjection !== undefined &&
        view.prevTransform.length >= 12 &&
        view.prevProjection.length >= 16;
      const prevClipFromWorld = hasPrev
        ? multiply(
            view.prevProjection as readonly number[],
            invert(fromAffine(view.prevTransform as readonly number[])),
          )
        : multiply(view.projection, currViewFromWorld);

      const uniformData = new ArrayBuffer(UNIFORM_BYTES);
      const floats = new Float32Array(uniformData);
      const uints = new Uint32Array(uniformData);
      floats.set(worldFromCurrClip, 0);
      floats.set(prevClipFromWorld, 16);
      floats[32] = rw;
      floats[33] = rh;
      floats[34] = view.jitterPx?.[0] ?? 0;
      floats[35] = view.jitterPx?.[1] ?? 0;
      uints[36] = hasPrev ? 1 : 0;
      uints[37] = 0;
      uints[38] = 0;
      uints[39] = 0;

      fullscreenPass(graph, session, {
        name: "motionVectors",
        key: `icicle.motion_vectors/${tier}`,
        shader: () =>
          motionLibraries.link({
            root: "icicle_motion_vectors::motion",
            tier,
            features: device.features,
            constants: { materials_group: 0, materials_binding: 5 },
          }),
        fragment: {
          entryPoint: "fs",
          targets: [{ format: "rg16float" }, { format: "r8unorm" }],
        },
        color: [motionVectors, reactiveMask],
        bindings: {
          0: [graph.uploadBuffer("motionVectorsParams", uniformData), "uniform"],
          1: [sceneDepth, "sampled"],
          2: [sceneId, "sampled"],
          3: [instances, "storage"],
          4: [prevWorlds, "storage"],
          5: [materials, "storage"],
        },
      });

      graph.publish("icicle.motionVectors", motionVectors);
      graph.publish("icicle.reactiveMask", reactiveMask);
    },
  };
}
