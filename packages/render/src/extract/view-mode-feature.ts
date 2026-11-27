import type {
  Access,
  GraphBuffer,
  GraphTexture,
  ShaderSource,
  ViewFeature,
} from "@icicle-engine/gpu";
import { invert } from "../forward-plus/view-math.ts";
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

@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let p = vec2f(f32((v << 1u) & 2u), f32(v & 2u)) * 2.0 - 1.0;
  return vec4f(p, 0.0, 1.0);
}

fn texel(position: vec4f) -> vec2i {
  return vec2i(position.xy - params.viewport.xy);
}

/** A display color as the target stores it: the hardware encodes an sRGB target itself. */
fn display(c: vec3f) -> vec4f {
  let linear = select(pow((c + 0.055) / 1.055, vec3f(2.4)), c / 12.92, c <= vec3f(0.04045));
  return vec4f(select(c, linear, decode_srgb), 1.0);
}

@fragment fn normals(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let at = texel(position);
  if (textureLoad(depth, at, 0) == 0.0) { return display(vec3f(0.0)); }
  let n = textureLoad(normal, at, 0).xyz;
  let r = params.world_from_view;
  let world = normalize(vec3f(dot(r[0].xyz, n), dot(r[1].xyz, n), dot(r[2].xyz, n)));
  return display(world * 0.5 + 0.5);
}

/** Bright near, dark far: the distance's log between the near and far planes. */
@fragment fn depths(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let at = texel(position);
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
  let id = textureLoad(scene_id, texel(position), 0).r;
  if (id == 0u) { return display(vec3f(0.0)); }
  var h = id * 0x9e3779b9u;
  h ^= h >> 16u;
  return display(mix(vec3f(0.25), hue(f32(h & 0xffffu) / 65536.0), 0.75));
}

@fragment fn clusters(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let vis = textureLoad(vis_buffer, texel(position), 0).r;
  if (vis == 0u) { return display(vec3f(0.0)); }
  let cluster_id = visible[(vis - 1u) >> 7u].y;
  return display(hash_color(cluster_id + 1u));
}

const cluster_lod_stream = 10u;
const cluster_lod_stride = 12u;
const cluster_lod_meta_word = 10u;

@fragment fn lods(@builtin(position) position: vec4f) -> @location(0) vec4f {
  let vis = textureLoad(vis_buffer, texel(position), 0).r;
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
  let vis = textureLoad(vis_buffer, texel(position), 0).r;
  if (vis == 0u) { return display(vec3f(0.0)); }
  return display(hash_color(vis));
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
};

/** The distance ahead of the View to depth `d` on its axis; `viewFromClip` is column-major. */
function distanceAt(viewFromClip: readonly number[], d: number): number {
  const at = (k: number) => viewFromClip[k] as number;
  return -(at(10) * d + at(14)) / (at(11) * d + at(15));
}

/**
 * `icicle.view_mode`: after `icicle.tonemap`, overwrites a View in the normals, depth, instances,
 * clusters, lod, or triangles View Mode with that debug image, read from what its Render Path
 * published. Adds no pass in any other mode, or when the path publishes nothing the mode reads.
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
        if (!(view && mode && mode in modes)) return;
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
