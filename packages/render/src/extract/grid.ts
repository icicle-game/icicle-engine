import {
  type InspectionMethod,
  inspectionMethod,
  type Nullable,
  type Optional,
  type Schema,
  schema,
} from "@icicle-engine/core";
import type { GraphTexture, ShaderSource, ViewFeature } from "@icicle-engine/gpu";
import { invert } from "../forward-plus/view-math.ts";
import { clipFromWorld } from "./camera.ts";
import type { RenderFeatureContext, RenderFeatureFactory } from "./render-plugin.ts";
import { knownWindow, RenderViews, viewsOf, windowParam } from "./views.ts";

/** A Window's Ground Grid. */
export interface GridSettings {
  /** The world plane through the origin it lies in. */
  readonly plane: "xz" | "xy" | "yz";
  /** Meters between the finest lines that can show; 1 by default. */
  readonly cell?: Optional<number>;
  /** How many cells one coarser level spans; 10 by default. */
  readonly subdivisions?: Optional<number>;
}

const gridObject = schema.object({
  plane: schema.enum("xz", "xy", "yz"),
  cell: schema.optional(
    schema.raw<number>({ type: "number", exclusiveMinimum: 0 }, (v, path) =>
      typeof v === "number" && Number.isFinite(v) && v > 0
        ? undefined
        : { path, message: "must be a number above 0" },
    ),
  ),
  subdivisions: schema.optional(
    schema.raw<number>({ type: "integer", minimum: 2 }, (v, path) =>
      Number.isSafeInteger(v) && (v as number) >= 2
        ? undefined
        : { path, message: "must be an integer of at least 2" },
    ),
  ),
});

/** A Ground Grid or null, checked as the object so that a bad field's path reaches the error. */
export const gridSchema: Schema<Nullable<GridSettings>> = schema.raw(
  { anyOf: [gridObject.json, { type: "null" }] },
  (v, path) => (v === null ? undefined : gridObject.check(v, path)),
);

type SetGridParams = { window?: Optional<string>; grid: Nullable<GridSettings> };

/** `render.set_grid`: sets or clears a Window's Ground Grid, kept in RenderViews' `grids`. */
export const setGrid: InspectionMethod<SetGridParams, Record<never, never>> = inspectionMethod({
  id: "render.set_grid",
  summary:
    "Sets or clears a Window's ground grid, the `main` Window by default: lines on a world plane through the origin every `cell` meters and every `cell·subdivisions^k`, fading by distance and pixel spacing, the axes through the origin in their axis colors, hidden behind the scene. Every View on that Window whose Render Path runs icicle.grid draws it from the next frame on; it changes neither the World nor any Camera; screenshots show it. null clears it.",
  effect: "control",
  params: schema.object({ ...windowParam, grid: gridSchema }),
  result: schema.object({}),
  handle({ window, grid }, app) {
    const views = viewsOf(app);
    const id = knownWindow(views, window ?? "main");
    views.grids ??= new Map();
    if (grid) views.grids.set(id, { cell: 1, subdivisions: 10, ...grid });
    else views.grids.delete(id);
    return {};
  },
});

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
  // Meters per pixel along each in-plane axis; taken before any discard.
  let fw = max(fwidth(uv), vec2f(1e-12));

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
  let clip = params.clip_from_world * vec4f(hit, 1.0);
  if (clip.z / clip.w < textureLoad(scene_depth, vec2i(local), 0)) { discard; }

  // A display color as the target stores it: the hardware encodes an sRGB target itself.
  let linear = select(pow((color + 0.055) / 1.055, vec3f(2.4)), color / 12.92, color <= vec3f(0.04045));
  return vec4f(select(color, linear, decode_srgb), alpha);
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
export const gridFeature: RenderFeatureFactory = {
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
        const data = new ArrayBuffer(192);
        const floats = new Float32Array(data);
        floats.set(invert([...clip]), 0);
        floats.set(clip, 16);
        floats.set(view.viewport, 32);
        floats.set([...eye, Math.max(100 * cell, 30 * height)], 36);
        floats.set([cell, grid.subdivisions ?? 10], 40);
        new Uint32Array(data).set(axes, 44);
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
};

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "render.set_grid": { params: SetGridParams; result: Record<never, never> };
  }
}
