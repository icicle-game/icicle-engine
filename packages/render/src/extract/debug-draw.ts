import {
  defineMethod,
  IcicleError,
  type MethodOf,
  type Optional,
  type Schema,
  schema,
} from "@icicle-engine/core";
import type { GraphTexture, ShaderSource, ViewFeature } from "@icicle-engine/gpu";
import type { DebugShape } from "../protocol.ts";
import { clipFromWorld } from "./camera.ts";
import {
  type DefinedRenderFeature,
  defineRenderFeature,
  type RenderFeatureContext,
} from "./render-feature.ts";
import { knownWindow, RenderViews, viewsOf } from "./views.ts";

export type { DebugShape };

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

/** Device pixels; 1 by default. */
const width = schema.optional(
  schema.raw<number>({ type: "number", exclusiveMinimum: 0 }, (v, path) =>
    typeof v === "number" && Number.isFinite(v) && v > 0
      ? undefined
      : { path, message: "must be a number above 0" },
  ),
);

const shapeSchema: Schema<DebugShape> = schema.union(
  schema.object({
    kind: schema.literal("polyline"),
    /** World-space points joined in order; two points make one line. */
    points: schema.array(vec(3)),
    /** Also joins the last point to the first. */
    closed: schema.optional(schema.boolean()),
    width,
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
    width,
    ...style,
  }),
  schema.object({
    kind: schema.literal("mesh"),
    /** World-space triangle corners, filled in `color` on both sides. */
    positions: schema.array(vec(3)),
    /** Three per triangle into `positions`; without, every three positions make one. */
    indices: schema.optional(schema.array(schema.integer())),
    ...style,
  }),
);

/** A layer's shapes, and the Windows whose Views draw them; every View's without. */
interface Layer {
  readonly shapes: readonly DebugShape[];
  readonly windows: Optional<ReadonlySet<string>>;
}

/** A first vertex and a vertex count. */
interface Range {
  readonly first: number;
  readonly count: number;
}

/** A layer's vertices: the Windows whose Views draw them, its hairlines and its triangles. */
interface LayerRange {
  readonly windows: Optional<ReadonlySet<string>>;
  readonly lines: Range;
  readonly triangles: Range;
}

const segmentsPerTurn = 64;
// Position, the other end of its line, color, depth test, and the signed half width in pixels the
// vertex moves sideways by: 0 for a hairline or mesh vertex, which stays where it is.
const floatsPerVertex = 12;

function points(shape: DebugShape & { readonly kind: "polyline" | "arc" }): number[][] {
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

/**
 * Every layer's shapes as one vertex list, a line list of the hairlines followed by a triangle list
 * of the wider lines, each line a quad, and the meshes; and each layer's ranges of it.
 */
export function debugGeometry(layers: ReadonlyMap<string, Layer>): {
  readonly data: Float32Array;
  readonly ranges: readonly LayerRange[];
} {
  const lines: number[] = [];
  const triangles: number[] = [];
  const spans: { windows: Optional<ReadonlySet<string>>; lines: Range; triangles: Range }[] = [];
  const at = (list: number[]) => list.length / floatsPerVertex;
  for (const { shapes, windows } of layers.values()) {
    const [line0, triangle0] = [at(lines), at(triangles)];
    for (const shape of shapes) {
      const tail = [...shape.color, shape.depthTest === false ? 0 : 1];
      const vertex = (p: number[], q: number[], offset: number) => [...p, ...q, ...tail, offset];
      if (shape.kind === "mesh") {
        for (const i of shape.indices ?? shape.positions.keys()) {
          const p = shape.positions[i] as number[];
          triangles.push(...vertex(p, p, 0));
        }
        continue;
      }
      const p = points(shape);
      const h = (shape.width ?? 1) / 2;
      for (let i = 1; i < p.length; i++) {
        const [a, b] = [p[i - 1] as number[], p[i] as number[]];
        if (h <= 0.5) {
          lines.push(...vertex(a, a, 0), ...vertex(b, b, 0));
          continue;
        }
        // Corners a+, a-, b+, b-: the offset's sign flips with the direction from b back to a.
        const [ap, am, bp, bm] = [
          vertex(a, b, h),
          vertex(a, b, -h),
          vertex(b, a, -h),
          vertex(b, a, h),
        ];
        triangles.push(...ap, ...am, ...bp, ...bp, ...am, ...bm);
      }
    }
    spans.push({
      windows,
      lines: { first: line0, count: at(lines) - line0 },
      triangles: { first: triangle0, count: at(triangles) - triangle0 },
    });
  }
  const base = at(lines);
  return {
    data: new Float32Array([...lines, ...triangles]),
    ranges: spans.map((s) => ({
      ...s,
      triangles: { first: base + s.triangles.first, count: s.triangles.count },
    })),
  };
}

/** The ranges a View onto Window `window`, or onto an image when undefined, draws. */
export function rangesFor(ranges: readonly LayerRange[], window: Optional<string>): LayerRange[] {
  return ranges.filter(
    (r) =>
      r.lines.count + r.triangles.count > 0 &&
      (!r.windows || (window !== undefined && r.windows.has(window))),
  );
}

/** Fails at the mesh's path unless its indices, or without them its positions, make whole triangles. */
function checkMesh(shape: DebugShape, path: string): void {
  if (shape.kind !== "mesh") return;
  const { positions, indices } = shape;
  const fail = (at: string, message: string) => {
    throw new IcicleError("icicle.invalid_params", `Invalid params: "${at}" ${message}.`, {
      path: at,
    });
  };
  if (indices === undefined) {
    if (positions.length % 3 !== 0) fail(`${path}.positions`, "must hold three per triangle");
    return;
  }
  if (indices.length % 3 !== 0) fail(`${path}.indices`, "must hold three per triangle");
  indices.forEach((i, k) => {
    if (i < 0 || i >= positions.length) {
      fail(`${path}.indices[${k}]`, `must index one of the ${positions.length} positions`);
    }
  });
}

const code = /* wgsl */ `
struct View { clip_from_world: mat4x4f, viewport: vec4f, jitter: vec4f }

@group(0) @binding(0) var<uniform> view: View;
@group(0) @binding(1) var scene_depth: texture_depth_2d;

struct Out {
  @builtin(position) position: vec4f,
  @location(0) color: vec4f,
  @location(1) @interpolate(flat) depth_test: f32,
}

// A vertex with an offset is a corner of a wide line's quad: it moves |offset| pixels sideways of
// the line to q, and as far out past its own end so that the quads of a polyline overlap at joins.
@vertex fn vs(
  @location(0) p: vec3f,
  @location(1) q: vec3f,
  @location(2) color: vec4f,
  @location(3) depth_test: f32,
  @location(4) offset: f32,
) -> Out {
  var clip = view.clip_from_world * vec4f(p, 1.0);
  if (offset != 0.0) {
    var other = view.clip_from_world * vec4f(q, 1.0);
    let near = 1e-5;
    if (clip.w < near && other.w < near) {
      return Out(vec4f(0.0, 0.0, -1.0, 1.0), color, depth_test);
    }
    // An end behind the camera moves along the line to just in front of it, keeping the direction.
    if (clip.w < near) { clip = mix(clip, other, (near - clip.w) / (other.w - clip.w)); }
    if (other.w < near) { other = mix(other, clip, (near - other.w) / (clip.w - other.w)); }
    let half_size = view.viewport.zw * 0.5;
    let d = other.xy / other.w * half_size - clip.xy / clip.w * half_size;
    let dir = select(vec2f(1.0, 0.0), normalize(d), dot(d, d) > 1e-12);
    let shift = vec2f(-dir.y, dir.x) * offset - dir * abs(offset);
    clip = vec4f(clip.xy + shift / half_size * clip.w, clip.zw);
  }
  return Out(clip, color, depth_test);
}

// Depth is reversed, so a fragment behind the scene has the smaller depth.
@fragment fn fs(in: Out) -> @location(0) vec4f {
  let depth_dims = vec2f(textureDimensions(scene_depth));
  let uv = (in.position.xy - view.viewport.xy) / max(view.viewport.zw, vec2f(1.0));
  let texel = clamp(vec2i(floor(uv * depth_dims + view.jitter.xy)), vec2i(0), vec2i(depth_dims) - vec2i(1));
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
 * Debug Draw: `icicle.debug_draw`, a Render Feature that draws line and mesh shapes over each View's target
 * after `icicle.tonemap`, and `render.debug_draw`, which sets one layer's shapes. The shapes are
 * render-side state: they stay until their layer is set again and never touch the World.
 */
export function debugDraw(): {
  readonly feature: DefinedRenderFeature;
  readonly method: MethodOf<"render.debug_draw">;
} {
  const layers = new Map<string, Layer>();
  /** Counts the changes to `layers`. */
  let version = 0;

  const create = ({ session, world }: RenderFeatureContext): ViewFeature => {
    let shapes: {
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
        if (shapes.version !== version) {
          shapes.buffer?.destroy();
          const { data, ranges } = debugGeometry(layers);
          const buffer =
            data.length > 0
              ? session.createBuffer({
                  label: "debugDraw",
                  size: data.byteLength,
                  usage: GPUBufferUsage.VERTEX | GPUBufferUsage.COPY_DST,
                })
              : undefined;
          if (buffer) session.device.queue.writeBuffer(buffer, 0, data);
          shapes = { version, ...(buffer && { buffer }), ranges };
        }
        const { buffer } = shapes;
        const view = world.resource(RenderViews)?.views.find((v) => v.id === context.id);
        const drawn = view ? rangesFor(shapes.ranges, view.window) : [];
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
        // Debug shapes have no depth buffer of their own: they draw in order, over one another.
        const pipeline = (topology: "line-list" | "triangle-list") =>
          session.pipelines.render(`icicle.debug_draw/${format}/${topology}`, {
            shader: () => shader,
            descriptor: {
              layout: "auto",
              primitive: { topology },
              vertex: {
                buffers: [
                  {
                    arrayStride: 4 * floatsPerVertex,
                    attributes: [
                      { shaderLocation: 0, offset: 0, format: "float32x3" },
                      { shaderLocation: 1, offset: 12, format: "float32x3" },
                      { shaderLocation: 2, offset: 24, format: "float32x4" },
                      { shaderLocation: 3, offset: 40, format: "float32" },
                      { shaderLocation: 4, offset: 44, format: "float32" },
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
        const [lineList, triangleList] = [pipeline("line-list"), pipeline("triangle-list")];
        const uniform = graph.createBuffer("debugDrawView", { size: 96 });
        const data = new Float32Array(24);
        data.set(clipFromWorld(view));
        data.set(view.viewport, 16);
        data.set([view.jitterPx?.[0] ?? 0, view.jitterPx?.[1] ?? 0, 0, 0], 20);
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
            pass.setViewport(...view.viewport, 0, 1);
            pass.setVertexBuffer(0, r.buffer(vertices));
            for (const [cached, part] of [
              [lineList, "lines"],
              [triangleList, "triangles"],
            ] as const) {
              const { pipeline } = cached;
              if (!pipeline) continue;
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
              for (const { first, count } of drawn.map((d) => d[part])) {
                if (count > 0) pass.draw(count, 1, first);
              }
            }
          },
        );
      },
    };
  };

  const method = defineMethod({
    id: "render.debug_draw",
    summary:
      "Sets the shapes of one Debug Draw layer, or clears it with null: polylines and arcs `width` device pixels wide, and filled meshes. Every View whose Render Path runs icicle.debug_draw draws the layer over its frame from the next frame on, a screenshot's included; with windows, only the Views onto those Windows do. The World is unchanged.",
    effect: "control",
    params: schema.object({
      layer: schema.string(),
      shapes: schema.union(schema.array(shapeSchema), schema.literal(null)),
      /** Ids of Windows `render.view_info` lists; every View, an image's too, draws it without. */
      windows: schema.optional(schema.array(schema.string())),
    }),
    result: schema.empty(),
    handle({ layer, shapes, windows }, app) {
      const views = viewsOf(app);
      windows?.forEach((w, i) => void knownWindow(views, w, `windows.${i}`));
      shapes?.forEach((s, i) => void checkMesh(s, `shapes[${i}]`));
      if (shapes) layers.set(layer, { shapes, windows: windows && new Set(windows) });
      else layers.delete(layer);
      version++;
      return {};
    },
  });

  return { feature: defineRenderFeature({ id: "icicle.debug_draw", create }), method };
}
