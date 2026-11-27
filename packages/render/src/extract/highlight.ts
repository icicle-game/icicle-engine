import {
  type App,
  type Entity,
  GlobalTransform,
  type InspectionMethod,
  inspectionMethod,
  type ObjectResource,
  type Optional,
  schema,
  type World,
} from "@icicle-engine/core";
import type { GraphTexture, ShaderSource, ViewFeature } from "@icicle-engine/gpu";
import { type CameraView, clipFromWorld } from "./camera.ts";
import { MeshExtract, MeshRenderer } from "./mesh-renderer.ts";
import type { RenderFeatureContext, RenderFeatureFactory } from "./render-plugin.ts";
import { Sprite, SpritePool, spriteSize } from "./sprites.ts";
import { knownWindow, RenderViews, viewsOf } from "./views.ts";

type HighlightParams = {
  entities: Entity[];
  color?: Optional<number[]>;
  windows?: Optional<string[]>;
};

const spriteBit = 0x80000000;
const orange = [1, 0.5, 0, 1];

/** A Resource of a Plugin the App may not have, such as SpritePool in a 3D-only App. */
function optional<T>(world: World, resource: ObjectResource<T>): Optional<T> {
  try {
    return world.resource(resource);
  } catch {
    return undefined;
  }
}

const code = /* wgsl */ `
struct Highlight { color: vec4f, viewport: vec4f, ids: array<u32> }

@group(0) @binding(0) var<storage, read> highlight: Highlight;
@group(0) @binding(1) var scene_id: texture_2d<u32>;

@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}

fn highlighted(id: u32) -> bool {
  if (id == 0u) { return false; }
  // shortcut: a linear search per texel, fine for a selection of a few Entities; use a bitset over slots for thousands.
  for (var i = 0u; i < arrayLength(&highlight.ids); i++) {
    if (highlight.ids[i] == id) { return true; }
  }
  return false;
}

// Colors the pixels within 2 texels outside a highlighted ID's edge.
@fragment fn fs(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let size = vec2i(textureDimensions(scene_id));
  let uv = (position.xy - highlight.viewport.xy) / highlight.viewport.zw;
  let texel = vec2i(uv * vec2f(size));
  var edge = false;
  for (var y = -2; y <= 2; y++) {
    for (var x = -2; x <= 2; x++) {
      let near = clamp(texel + vec2i(x, y), vec2i(0), size - 1);
      edge = edge || highlighted(textureLoad(scene_id, near, 0).r);
    }
  }
  if (!edge || highlighted(textureLoad(scene_id, texel, 0).r)) { discard; }
  return highlight.color;
}
`;
const shader: ShaderSource = {
  code,
  locate: (offset) => {
    const before = code.slice(0, offset);
    return {
      module: "icicle.highlight",
      line: before.split("\n").length,
      column: offset - before.lastIndexOf("\n"),
    };
  },
};

/** The world-space corners of a Sprite's quad, as the 2D path places them. */
function quad(m: readonly number[], sprite: Sprite, [w, h]: readonly number[]): number[][] {
  const [ax = 0, ay = 0] = sprite.anchor;
  return [0, 1, 2, 3].map((k) => {
    const [x, y] = [((k & 1) - ax) * (w as number), ((k >> 1) - ay) * (h as number)];
    return [0, 1, 2].map(
      (r) => (m[4 * r] as number) * x + (m[4 * r + 1] as number) * y + (m[4 * r + 3] as number),
    );
  });
}

/**
 * Points whose hull holds local box `aabb` (min xyz, max xyz) under `m` grown by `grow` meters in
 * every direction: each corner, moved by `grow` along each world axis both ways.
 */
function box(m: readonly number[], aabb: readonly number[], grow: number): number[][] {
  return Array.from({ length: 64 }, (_, c) => {
    const [x, y, z] = [0, 1, 2].map((k) => aabb[(c >> k) & 1 ? k + 3 : k] as number);
    return [0, 1, 2].map(
      (r) =>
        (m[4 * r] as number) * (x as number) +
        (m[4 * r + 1] as number) * (y as number) +
        (m[4 * r + 2] as number) * (z as number) +
        (m[4 * r + 3] as number) +
        ((c >> (3 + r)) & 1 ? grow : -grow),
    );
  });
}

/**
 * The scissor rect, in target pixels, the outline around `corners` can show in: their screen box
 * grown by `screen` screen heights and the outline's 2 texels, within the viewport. All of the
 * viewport without corners, or when one is nearer than the near plane. Shading only there keeps
 * the pass cheap on a CPU adapter, where its cost grows with every pixel shaded.
 */
function reach(
  view: CameraView,
  corners: Optional<number[][]>,
  screen: number,
): [number, number, number, number] {
  const [vx, vy, vw, vh] = view.viewport;
  const whole: [number, number, number, number] = [vx, vy, vw, vh];
  if (!corners) return whole;
  const clip = clipFromWorld(view);
  let [left, top, right, bottom] = [Infinity, Infinity, -Infinity, -Infinity];
  for (const [x = 0, y = 0, z = 0] of corners) {
    const row = (r: number) =>
      (clip[r] as number) * x +
      (clip[4 + r] as number) * y +
      (clip[8 + r] as number) * z +
      (clip[12 + r] as number);
    const w = row(3);
    // Depth is reversed: past the near plane toward the camera, z exceeds w.
    if (!(w > 0) || row(2) > w) return whole;
    const [px, py] = [vx + ((row(0) / w + 1) * vw) / 2, vy + ((1 - row(1) / w) * vh) / 2];
    [left, top, right, bottom] = [
      Math.min(left, px),
      Math.min(top, py),
      Math.max(right, px),
      Math.max(bottom, py),
    ];
  }
  // 2 texels of outline, and 1 more for rounding.
  const margin = Math.ceil(screen * vh) + 3;
  const x0 = Math.max(vx, Math.floor(left) - margin);
  const y0 = Math.max(vy, Math.floor(top) - margin);
  const x1 = Math.min(vx + vw, Math.ceil(right) + margin);
  const y1 = Math.min(vy + vh, Math.ceil(bottom) + margin);
  return [x0, y0, Math.max(0, x1 - x0), Math.max(0, y1 - y0)];
}

/**
 * Highlight: `icicle.highlight`, a Render Feature that outlines the highlighted Entities over each
 * View's target after `icicle.tonemap`, read from the View's `icicle.sceneId`, and
 * `render.set_highlight`, which sets them. The Highlight is render-side state: it never touches
 * the World, and while it is empty the Feature adds no pass.
 */
export function highlight(check: (app: App) => unknown): {
  readonly feature: RenderFeatureFactory;
  readonly method: InspectionMethod<HighlightParams, Record<never, never>>;
} {
  let entities: readonly Entity[] = [];
  let color = orange;
  /** The Windows whose Views outline; every View's, an image's too, when undefined. */
  let windows: Optional<ReadonlySet<string>>;

  const create = ({ session, world }: RenderFeatureContext) =>
    ({
      id: "icicle.highlight",
      after: ["icicle.tonemap"],
      before: ["icicle.debug_draw"],
      setup(graph, context) {
        const meshes = optional(world, MeshExtract);
        const sprites = optional(world, SpritePool);
        const view = world.resource(RenderViews)?.views.find((v) => v.id === context.id);
        if (!view) return;
        if (windows && !(view.window !== undefined && windows.has(view.window))) return;
        const ids: number[] = [];
        /**
         * World-space corners of what the highlighted Entities draw, Hull Outlines in meters included;
         * undefined once one may draw anywhere.
         */
        let corners: Optional<number[][]> = [];
        /** The farthest a highlighted Hull Outline reaches in screen heights. */
        let screen = 0;
        for (const e of entities) {
          const slots = meshes?.instances.slotsOf(e);
          if (slots) for (let s = 1; s <= slots.count; s++) ids.push(slots.first + s);
          if (meshes && slots && slots.count > 0) {
            const m = world.get(e, GlobalTransform)?.matrix;
            const renderer = world.get(e, MeshRenderer);
            const resolved = renderer && meshes.resolve(renderer.mesh, renderer.material);
            const reaches = resolved?.materials.map((s) => meshes.outlineReach?.(s));
            if (!(m && resolved && reaches) || reaches.some((r) => !r)) corners = undefined;
            else {
              const grow = Math.max(0, ...reaches.map((r) => r?.world ?? 0));
              screen = Math.max(screen, ...reaches.map((r) => r?.screen ?? 0));
              corners?.push(...box(m, resolved.mesh.aabb, grow));
            }
          }
          const sprite = sprites?.slotOf(e);
          if (sprite === undefined) continue;
          ids.push((spriteBit | (sprite + 1)) >>> 0);
          const m = world.get(e, GlobalTransform)?.matrix;
          const drawn = world.get(e, Sprite);
          if (!(m && drawn && sprites)) corners = undefined;
          else corners?.push(...quad(m, drawn, spriteSize(drawn, sprites.textureSize)));
        }
        if (ids.length === 0) return;
        const scissor = reach(view, corners, screen);
        if (scissor[2] <= 0 || scissor[3] <= 0) return;
        let sceneId: GraphTexture;
        try {
          sceneId = graph.published("icicle.sceneId");
        } catch {
          // A Render Path that writes no Pick IDs has nothing to outline.
          return;
        }
        const { format } = view.target;
        const cached = session.pipelines.render(`icicle.highlight/${format}`, {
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
            },
          },
        });
        // The struct's size rounds up to 16 bytes; the padding IDs are 0, which is never highlighted.
        const data = new ArrayBuffer(32 + 16 * Math.ceil(ids.length / 4));
        new Float32Array(data, 0, 8).set([...color, ...view.viewport]);
        new Uint32Array(data, 32).set(ids);
        const buffer = graph.createBuffer("highlightIds", { size: data.byteLength });
        graph.copyPass("highlightIds", { writes: [[buffer, "copy-dst"]] }, (_, r) => {
          r.device.queue.writeBuffer(r.buffer(buffer), 0, data);
        });
        graph.rasterPass(
          "highlight",
          {
            color: [context.target],
            reads: [
              [buffer, "storage"],
              [sceneId, "sampled"],
            ],
          },
          (pass, r) => {
            const { pipeline } = cached;
            if (!pipeline) return;
            pass.setViewport(...view.viewport, 0, 1);
            pass.setScissorRect(...scissor);
            pass.setPipeline(pipeline);
            pass.setBindGroup(
              0,
              r.device.createBindGroup({
                layout: pipeline.getBindGroupLayout(0),
                entries: [
                  { binding: 0, resource: { buffer: r.buffer(buffer) } },
                  { binding: 1, resource: r.texture(sceneId).createView() },
                ],
              }),
            );
            pass.draw(3);
          },
        );
      },
    }) satisfies ViewFeature;

  const method: InspectionMethod<HighlightParams, Record<never, never>> = inspectionMethod({
    id: "render.set_highlight",
    summary:
      "Sets the Highlight: the Entities every View whose Render Path runs icicle.highlight outlines from the next frame on, a screenshot's included; with windows, only the Views onto those Windows do, an image's never; [] clears it. Each call replaces the entities, color and windows. The World is unchanged.",
    effect: "control",
    params: schema.object({
      entities: schema.array(schema.integer()),
      /** Straight RGBA, each 0 to 1, written to the target as it is; orange by default. */
      color: schema.optional(
        schema.raw<number[]>(
          { type: "array", items: { type: "number" }, minItems: 4, maxItems: 4 },
          (value, path) =>
            Array.isArray(value) && value.length === 4 && value.every(Number.isFinite)
              ? undefined
              : { path, message: "must be an array of 4 numbers" },
        ),
      ),
      /** Ids of Windows `render.view_info` lists; every View, an image's too, outlines without. */
      windows: schema.optional(schema.array(schema.string())),
    }),
    result: schema.object({}),
    handle(params, app) {
      check(app);
      params.windows?.forEach((w, i) => void knownWindow(viewsOf(app), w, `windows.${i}`));
      entities = params.entities;
      color = params.color ?? orange;
      windows = params.windows && new Set(params.windows);
      return {};
    },
  });

  return { feature: { id: "icicle.highlight", create }, method };
}

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "render.set_highlight": { params: HighlightParams; result: Record<never, never> };
  }
}
