import {
  type App,
  type Entity,
  type InspectionMethod,
  inspectionMethod,
  type ObjectResource,
  schema,
  type World,
} from "@icicle-engine/core";
import type { GraphTexture, ShaderSource, ViewFeature } from "@icicle-engine/gpu";
import { MeshExtract } from "./mesh-renderer.ts";
import type { RenderFeatureContext, RenderFeatureFactory } from "./render-plugin.ts";
import { SpritePool } from "./sprites.ts";
import { RenderViews } from "./views.ts";

type HighlightParams = { entities: Entity[]; color?: number[] | undefined };

const spriteBit = 0x80000000;
const orange = [1, 0.5, 0, 1];

/** A Resource of a Plugin the App may not have, such as SpritePool in a 3D-only App. */
function optional<T>(world: World, resource: ObjectResource<T>): T | undefined {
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

  const create = ({ session, world }: RenderFeatureContext) =>
    ({
      id: "icicle.highlight",
      after: ["icicle.tonemap"],
      before: ["icicle.debug_draw"],
      setup(graph, context) {
        const instances = optional(world, MeshExtract)?.instances;
        const sprites = optional(world, SpritePool);
        const ids: number[] = [];
        for (const e of entities) {
          const slots = instances?.slotsOf(e);
          if (slots) for (let s = 1; s <= slots.count; s++) ids.push(slots.first + s);
          const sprite = sprites?.slotOf(e);
          if (sprite !== undefined) ids.push((spriteBit | (sprite + 1)) >>> 0);
        }
        const view = world.resource(RenderViews)?.views.find((v) => v.id === context.id);
        if (ids.length === 0 || !view) return;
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
      "Sets the Highlight: the Entities every View whose Render Path runs icicle.highlight outlines from the next frame on, a screenshot's included; [] clears it. The World is unchanged.",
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
    }),
    result: schema.object({}),
    handle(params, app) {
      check(app);
      entities = params.entities;
      color = params.color ?? orange;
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
