import {
  type App,
  type InspectionMethod,
  inspectionMethod,
  type Nullable,
  type Optional,
  type Schema,
  schema,
} from "@icicle-engine/core";
import type { GraphTexture, ShaderSource, ViewFeature } from "@icicle-engine/gpu";
import { clipFromWorld } from "./camera.ts";
import type { RenderFeatureContext, RenderFeatureFactory } from "./render-plugin.ts";
import { knownWindow, RenderViews, viewsOf } from "./views.ts";

const vec = (n: number): Schema<number[]> =>
  schema.raw<number[]>(
    { type: "array", items: { type: "number" }, minItems: n, maxItems: n },
    (value, path) =>
      Array.isArray(value) && value.length === n && value.every(Number.isFinite)
        ? undefined
        : { path, message: `must be an array of ${n} numbers` },
  );

const style = {
  /** Straight RGBA, each 0 to 1, written to the target as it is. */
  color: vec(4),
  /** Hidden where the scene's `icicle.sceneDepth` is nearer; true by default. */
  depthTest: schema.optional(schema.boolean()),
};

interface ShapeStyle {
  readonly color: number[];
  readonly depthTest?: Optional<boolean>;
}

/** A line shape of Debug Draw, in world space. */
export type DebugShape =
  | (ShapeStyle & {
      readonly kind: "polyline";
      readonly points: number[][];
      readonly closed?: Optional<boolean>;
    })
  | (ShapeStyle & {
      readonly kind: "arc";
      readonly center: number[];
      readonly x: number[];
      readonly y: number[];
      readonly start?: Optional<number>;
      readonly end?: Optional<number>;
    });

const shapeSchema: Schema<DebugShape> = schema.union(
  schema.object({
    kind: schema.literal("polyline"),
    /** World-space points joined in order; two points make one line. */
    points: schema.array(vec(3)),
    /** Also joins the last point to the first. */
    closed: schema.optional(schema.boolean()),
    ...style,
  }),
  schema.object({
    kind: schema.literal("arc"),
    center: vec(3),
    /** The world-space points at angle `t` are `center + cos(t) x + sin(t) y`. */
    x: vec(3),
    y: vec(3),
    /** Radians; 0 and 2π, a full ellipse, by default. */
    start: schema.optional(schema.number()),
    end: schema.optional(schema.number()),
    ...style,
  }),
);

type DebugDrawParams = {
  layer: string;
  shapes: Nullable<DebugShape[]>;
  windows?: Optional<string[]>;
};

/** A layer's shapes, and the Windows whose Views draw them; every View's without. */
interface Layer {
  readonly shapes: readonly DebugShape[];
  readonly windows: Optional<ReadonlySet<string>>;
}

/** A layer's vertices in the line list: the Windows whose Views draw them, first vertex and count. */
interface LayerRange {
  readonly windows: Optional<ReadonlySet<string>>;
  readonly first: number;
  readonly count: number;
}

const segmentsPerTurn = 64;
// Position, color and depth test per vertex.
const floatsPerVertex = 8;

function points(shape: DebugShape): number[][] {
  if (shape.kind === "polyline") {
    const first = shape.points[0];
    return shape.closed && first ? [...shape.points, first] : shape.points;
  }
  const { center, x, y, start = 0, end = 2 * Math.PI } = shape;
  const n = Math.max(1, Math.ceil((Math.abs(end - start) / (2 * Math.PI)) * segmentsPerTurn));
  return Array.from({ length: n + 1 }, (_, i) => {
    const t = start + ((end - start) * i) / n;
    return center.map(
      (c, k) => c + Math.cos(t) * (x[k] as number) + Math.sin(t) * (y[k] as number),
    );
  });
}

/** Every layer's shapes as one line list, and each layer's range of it. */
export function lineList(layers: ReadonlyMap<string, Layer>): {
  readonly data: Float32Array;
  readonly ranges: readonly LayerRange[];
} {
  const out: number[] = [];
  const ranges: LayerRange[] = [];
  for (const { shapes, windows } of layers.values()) {
    const first = out.length / floatsPerVertex;
    for (const shape of shapes) {
      const tail = [...shape.color, shape.depthTest === false ? 0 : 1];
      const p = points(shape);
      for (let i = 1; i < p.length; i++) {
        out.push(...(p[i - 1] ?? []), ...tail, ...(p[i] ?? []), ...tail);
      }
    }
    ranges.push({ windows, first, count: out.length / floatsPerVertex - first });
  }
  return { data: new Float32Array(out), ranges };
}

/** The ranges a View onto Window `window`, or onto an image when undefined, draws. */
export function rangesFor(ranges: readonly LayerRange[], window: Optional<string>): LayerRange[] {
  return ranges.filter(
    (r) => r.count > 0 && (!r.windows || (window !== undefined && r.windows.has(window))),
  );
}

const code = /* wgsl */ `
struct View { clip_from_world: mat4x4f, origin: vec2f }

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var scene_depth: texture_depth_2d;

struct Out {
  @builtin(position) position: vec4f,
  @location(0) color: vec4f,
  @location(1) @interpolate(flat) depth_test: f32,
}

@vertex fn vs(@location(0) p: vec3f, @location(1) color: vec4f, @location(2) depth_test: f32) -> Out {
  return Out(view.clip_from_world * vec4f(p, 1.0), color, depth_test);
}

// Depth is reversed, so a fragment behind the scene has the smaller depth.
@fragment fn fs(in: Out) -> @location(0) vec4f {
  let texel = vec2i(in.position.xy - view.origin);
  if (in.depth_test > 0.5 && in.position.z < textureLoad(scene_depth, texel, 0)) { discard; }
  return in.color;
}
`;
const shader: ShaderSource = {
  code,
  locate: (offset) => {
    const before = code.slice(0, offset);
    return {
      module: "icicle.debug_draw",
      line: before.split("\n").length,
      column: offset - before.lastIndexOf("\n"),
    };
  },
};

/**
 * Debug Draw: `icicle.debug_draw`, a Render Feature that draws line shapes over each View's target
 * after `icicle.tonemap`, and `render.debug_draw`, which sets one layer's shapes. The shapes are
 * render-side state: they stay until their layer is set again and never touch the World.
 */
export function debugDraw(check: (app: App) => unknown): {
  readonly feature: RenderFeatureFactory;
  readonly method: InspectionMethod<DebugDrawParams, Record<never, never>>;
} {
  const layers = new Map<string, Layer>();
  /** Counts the changes to `layers`. */
  let version = 0;

  const create = ({ session, world }: RenderFeatureContext): ViewFeature => {
    let lines: {
      readonly version: number;
      readonly buffer?: GPUBuffer;
      readonly ranges: readonly LayerRange[];
    } = { version: -1, ranges: [] };
    // Stands in for `icicle.sceneDepth` in Views whose Render Path has none, such as `icicle.2d`:
    // zero is the far plane, so it hides nothing.
    let noDepth: Optional<GPUTexture>;
    return {
      id: "icicle.debug_draw",
      after: ["icicle.tonemap"],
      setup(graph, context) {
        if (lines.version !== version) {
          lines.buffer?.destroy();
          const { data, ranges } = lineList(layers);
          const buffer =
            data.length > 0
              ? session.createBuffer({
                  label: "debugDraw",
                  size: data.byteLength,
                  usage: GPUBufferUsage.VERTEX | GPUBufferUsage.COPY_DST,
                })
              : undefined;
          if (buffer) session.device.queue.writeBuffer(buffer, 0, data);
          lines = { version, ...(buffer && { buffer }), ranges };
        }
        const { buffer } = lines;
        const view = world.resource(RenderViews)?.views.find((v) => v.id === context.id);
        const drawn = view ? rangesFor(lines.ranges, view.window) : [];
        if (!(buffer && view && drawn.length > 0)) return;
        const { format } = view.target;
        let depth: GraphTexture;
        try {
          depth = graph.published("icicle.sceneDepth") as GraphTexture;
        } catch {
          noDepth ??= session.createTexture({
            label: "debugDraw noDepth",
            size: [1, 1],
            format: "depth32float",
            usage: GPUTextureUsage.TEXTURE_BINDING,
          });
          depth = graph.importTexture("debugDraw noDepth", noDepth);
        }
        const cached = session.pipelines.render(`icicle.debug_draw/${format}`, {
          shader: () => shader,
          descriptor: {
            layout: "auto",
            primitive: { topology: "line-list" },
            vertex: {
              buffers: [
                {
                  arrayStride: 4 * floatsPerVertex,
                  attributes: [
                    { shaderLocation: 0, offset: 0, format: "float32x3" },
                    { shaderLocation: 1, offset: 12, format: "float32x4" },
                    { shaderLocation: 2, offset: 28, format: "float32" },
                  ],
                },
              ],
            },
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
            },
          },
        });
        const uniform = graph.createBuffer("debugDrawView", { size: 80 });
        const data = new Float32Array(20);
        data.set(clipFromWorld(view));
        data.set(view.viewport.slice(0, 2), 16);
        graph.copyPass("debugDrawView", { writes: [[uniform, "copy-dst"]] }, (_, r) => {
          r.device.queue.writeBuffer(r.buffer(uniform), 0, data);
        });
        const vertices = graph.importBuffer("debugDraw", buffer);
        graph.rasterPass(
          "debugDraw",
          {
            color: [context.target],
            reads: [
              [vertices, "vertex"],
              [uniform, "uniform"],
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
                  { binding: 0, resource: { buffer: r.buffer(uniform) } },
                  { binding: 1, resource: r.texture(depth).createView() },
                ],
              }),
            );
            pass.setVertexBuffer(0, r.buffer(vertices));
            for (const { first, count } of drawn) pass.draw(count, 1, first);
          },
        );
      },
    };
  };

  const method: InspectionMethod<DebugDrawParams, Record<never, never>> = inspectionMethod({
    id: "render.debug_draw",
    summary:
      "Sets the line shapes of one Debug Draw layer, or clears it with null. Every View whose Render Path runs icicle.debug_draw draws the layer over its frame from the next frame on, a screenshot's included; with windows, only the Views onto those Windows do. The World is unchanged.",
    effect: "control",
    params: schema.object({
      layer: schema.string(),
      shapes: schema.union(schema.array(shapeSchema), schema.literal(null)),
      /** Ids of Windows `render.view_info` lists; every View, an image's too, draws it without. */
      windows: schema.optional(schema.array(schema.string())),
    }),
    result: schema.object({}),
    handle({ layer, shapes, windows }, app) {
      check(app);
      windows?.forEach((w, i) => void knownWindow(viewsOf(app), w, `windows.${i}`));
      if (shapes) layers.set(layer, { shapes, windows: windows && new Set(windows) });
      else layers.delete(layer);
      version++;
      return {};
    },
  });

  return { feature: { id: "icicle.debug_draw", create }, method };
}
