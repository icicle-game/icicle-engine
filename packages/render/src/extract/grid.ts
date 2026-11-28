import type { Optional } from "@icicle-engine/core";
import type { GraphTexture, ShaderSource, ViewFeature } from "@icicle-engine/gpu";
import { invert } from "../forward-plus/view-math.ts";
import { clipFromWorld } from "./camera.ts";
import {
  type DefinedRenderFeature,
  defineRenderFeature,
  type RenderFeatureContext,
} from "./render-feature.ts";
import { RenderViews } from "./views.ts";

const code = /* wgsl */ `
override decode_srgb: bool;

struct Params {
  world_from_clip: mat4x4f,
  clip_from_world: mat4x4f,
  viewport: vec4f,
  /** xyz: the View's origin; w: the distance from it, along the plane, where the grid is gone. */
  eye: vec4f,
  /** x: cell, y: subdivisions. */
  grid: vec4f,
  /** The two in-plane axes, then the plane's normal axis. */
  axes: vec4u,
  /** xy: canonical render-pixel geometry jitter of scene_depth; zw: unused. */
  jitter: vec4f,
}

@group(0) @binding(0) var<uniform> params: Params;
@group(0) @binding(1) var scene_depth: texture_depth_2d;

@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}

fn unproject(ndc: vec2f, depth: f32) -> vec3f {
  let p = params.world_from_clip * vec4f(ndc, depth, 1.0);
  return p.xyz / p.w;
}

/** How much of a pixel a line this many pixels wide covers, d pixels from it, along the nearer axis. */
fn coverage(d: vec2f, width: f32) -> f32 {
  let c = saturate(width * 0.5 + 0.5 - d);
  return max(c.x, c.y);
}

@fragment fn fs(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let local = position.xy - params.viewport.xy;
  let ndc = local / params.viewport.zw * vec2f(2.0, -2.0) + vec2f(-1.0, 1.0);
  // Depth is reversed: 1 on the near plane.
  let near = unproject(ndc, 1.0);
  let ray = unproject(ndc, 0.5) - near;
  let axes = params.axes;
  let along = ray[axes.z];
  let t = -near[axes.z] / select(along, 1e-30, along == 0.0);
  let hit = near + ray * t;
  let uv = vec2f(hit[axes.x], hit[axes.y]);
  let clip = params.clip_from_world * vec4f(hit, 1.0);
  let grid_z = clip.z / select(clip.w, 1e-30, abs(clip.w) < 1e-30);
  // Meters per pixel and grid depth slope per display pixel; taken before any discard.
  let fw = max(fwidth(uv), vec2f(1e-12));
  let depth_slope = fwidth(grid_z);

  let facing = abs(along) / length(ray);
  if (t <= 0.0 || facing < 0.05) { discard; }

  // Levels of spacing cell·subdivisions^k: the finest one at least 4 pixels apart and the next two.
  let cell = params.grid.x;
  let sub = params.grid.y;
  let w = max(fw.x, fw.y);
  let first = max(0.0, ceil(log(4.0 * w / cell) / log(sub)));
  var line = 0.0;
  for (var i = 0.0; i < 3.0; i += 1.0) {
    let s = cell * pow(sub, first + i);
    let px = s / w;
    // From a minor level at 32 pixels apart to a major one subdivisions times that.
    let major = saturate(log(px / 32.0) / log(sub));
    let fade = saturate((px - 4.0) / 28.0);
    let d = abs(fract(uv / s - 0.5) - 0.5) * s / fw;
    line = max(line, coverage(d, mix(1.0, 1.5, major)) * fade * mix(0.25, 0.5, major));
  }

  // The line u = 0 runs along axis v and v = 0 along axis u.
  var colors = array<vec3f, 3>(vec3f(1.0, 0.353, 0.373), vec3f(0.494, 0.827, 0.129), vec3f(0.298, 0.612, 1.0));
  let on_v = saturate(1.25 - abs(uv.x) / fw.x);
  let on_u = saturate(1.25 - abs(uv.y) / fw.y);
  let axis = max(on_u, on_v);
  let axis_color = select(colors[axes.y], colors[axes.x], on_u >= on_v);
  // The axis line over the grey ones, so a partly covered axis pixel keeps its hue.
  let covered = axis + line * (1.0 - axis);
  let color = (axis_color * axis + vec3f(0.55) * line * (1.0 - axis)) / max(covered, 1e-6);

  let foot = hit - params.eye.xyz;
  let far = params.eye.w;
  let reach = length(vec2f(foot[axes.x], foot[axes.y]));
  let alpha = covered * smoothstep(0.05, 0.2, facing) * (1.0 - smoothstep(0.6 * far, far, reach));
  if (alpha <= 0.0) { discard; }

  // Hidden where the scene is nearer; zero depth is the far plane.
  // When upscaling or temporal jitter is active, align lookup with jittered low-resolution
  // scene_depth, use 2x2 bilinear visibility to avoid silhouette popping, and apply a slope-scaled
  // depth bias so surfaces coplanar with the grid plane never flicker across Halton jitter phases.
  let depth_dims = vec2f(textureDimensions(scene_depth));
  let max_texel = vec2i(depth_dims) - vec2i(1);
  let depth_uv = local / max(params.viewport.zw, vec2f(1.0));
  let scale = max(
    params.viewport.z / max(depth_dims.x, 1.0),
    params.viewport.w / max(depth_dims.y, 1.0),
  );
  let is_upscaled = scale > 1.001 || any(params.jitter.xy != vec2f(0.0));
  var visibility = 1.0;
  if (is_upscaled) {
    let depth_px = depth_uv * depth_dims + params.jitter.xy;
    let base_f = floor(depth_px - 0.5);
    let frac = clamp(depth_px - 0.5 - base_f, vec2f(0.0), vec2f(1.0));
    let base = vec2i(base_f);
    let z_test = grid_z + 0.75 * scale * depth_slope + 1e-5;
    let v00 = f32(z_test >= textureLoad(scene_depth, clamp(base + vec2i(0, 0), vec2i(0), max_texel), 0));
    let v10 = f32(z_test >= textureLoad(scene_depth, clamp(base + vec2i(1, 0), vec2i(0), max_texel), 0));
    let v01 = f32(z_test >= textureLoad(scene_depth, clamp(base + vec2i(0, 1), vec2i(0), max_texel), 0));
    let v11 = f32(z_test >= textureLoad(scene_depth, clamp(base + vec2i(1, 1), vec2i(0), max_texel), 0));
    visibility = mix(mix(v00, v10, frac.x), mix(v01, v11, frac.x), frac.y);
    if (visibility <= 0.0) { discard; }
  } else {
    let depth_at = clamp(vec2i(depth_uv * depth_dims), vec2i(0), max_texel);
    if (grid_z < textureLoad(scene_depth, depth_at, 0)) { discard; }
  }

  // A display color as the target stores it: the hardware encodes an sRGB target itself.
  let linear = select(pow((color + 0.055) / 1.055, vec3f(2.4)), color / 12.92, color <= vec3f(0.04045));
  return vec4f(select(color, linear, decode_srgb), alpha * visibility);
}
`;
const shader: ShaderSource = {
  code,
  locate: (offset) => {
    const before = code.slice(0, offset);
    return {
      module: "icicle.grid",
      line: before.split("\n").length,
      column: offset - before.lastIndexOf("\n"),
    };
  },
};

/** In-plane axes, then the normal axis, by plane. */
const planeAxes = { xz: [0, 2, 1], xy: [0, 1, 2], yz: [1, 2, 0] } as const;

/**
 * `icicle.grid`: after `icicle.view_mode`, draws the Ground Grid of a View's Window over its target
 * in one full-screen pass. Adds no pass for a Window without one.
 */
export const gridFeature: DefinedRenderFeature = defineRenderFeature({
  id: "icicle.grid",
  create: ({ session, world }: RenderFeatureContext) => {
    // Stands in for `icicle.sceneDepth` in Views whose Render Path has none: it hides nothing.
    let noDepth: Optional<GPUTexture>;
    return {
      id: "icicle.grid",
      after: ["icicle.view_mode"],
      before: ["icicle.highlight"],
      setup(graph, context) {
        const views = world.resource(RenderViews);
        const view = views?.views.find((v) => v.id === context.id);
        const grid = view?.window === undefined ? undefined : views?.grids?.get(view.window);
        if (!(view && grid)) return;
        let depth: GraphTexture;
        try {
          depth = graph.published("icicle.sceneDepth") as GraphTexture;
        } catch {
          noDepth ??= session.createTexture({
            label: "grid noDepth",
            size: [1, 1],
            format: "depth32float",
            usage: GPUTextureUsage.TEXTURE_BINDING,
          });
          depth = graph.importTexture("grid noDepth", noDepth);
        }
        const { format } = view.target;
        const cached = session.pipelines.render(`icicle.grid/${format}`, {
          shader: () => shader,
          descriptor: {
            layout: "auto",
            vertex: {},
            fragment: {
              targets: [
                {
                  format,
                  blend: {
                    color: { srcFactor: "src-alpha", dstFactor: "one-minus-src-alpha" },
                    alpha: { srcFactor: "one", dstFactor: "one-minus-src-alpha" },
                  },
                },
              ],
              constants: { decode_srgb: Number(format.endsWith("-srgb")) },
            },
          },
        });
        const clip = clipFromWorld(view);
        const axes = planeAxes[grid.plane];
        const p = view.projection;
        const t = view.transform;
        const eye = [t[3], t[7], t[11]] as number[];
        // How far the View is from the plane: its origin's height, or for an orthographic one, the
        // meters its viewport spans vertically.
        const height =
          p[15] === 0 ? Math.abs(eye[axes[2]] as number) : 2 / Math.abs(p[5] as number);
        const cell = grid.cell ?? 1;
        const data = new ArrayBuffer(208);
        const floats = new Float32Array(data);
        floats.set(invert([...clip]), 0);
        floats.set(clip, 16);
        floats.set(view.viewport, 32);
        floats.set([...eye, Math.max(100 * cell, 30 * height)], 36);
        floats.set([cell, grid.subdivisions ?? 10], 40);
        new Uint32Array(data).set(axes, 44);
        floats.set([view.jitterPx?.[0] ?? 0, view.jitterPx?.[1] ?? 0, 0, 0], 48);
        const buffer = graph.createBuffer("gridParams", { size: data.byteLength });
        graph.copyPass("gridParams", { writes: [[buffer, "copy-dst"]] }, (_, r) => {
          r.device.queue.writeBuffer(r.buffer(buffer), 0, data);
        });
        graph.rasterPass(
          "grid",
          {
            color: [context.target],
            reads: [
              [buffer, "uniform"],
              [depth, "sampled"],
            ],
          },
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
                  { binding: 1, resource: r.texture(depth).createView() },
                ],
              }),
            );
            pass.draw(3);
          },
        );
      },
    } satisfies ViewFeature;
  },
});
