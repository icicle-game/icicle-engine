import type {
  GpuSession,
  GraphBuffer,
  RenderFeature,
  RenderPath,
  ViewContext,
} from "@icicle-engine/gpu";
import { type CameraView, clipFromWorld } from "../extract/camera.ts";
import type { SpritePool } from "../extract/sprites.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import type { TexturePages } from "../textures/texture-pages.ts";
import type { TextureTable } from "../textures/texture-table.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** The Sprite Pool records, by slot. */
    "icicle.spritePool": GraphBuffer;
    /** The Sprite Pool slots in draw order. */
    "icicle.sortedSprites": GraphBuffer;
    /** Runs of sorted slots sharing a Draw Bucket: first sorted index and count, two u32 each. */
    "icicle.spriteSegments": GraphBuffer;
    /** A View's visible slots, in draw order. */
    "icicle.visibleSprites": GraphBuffer;
    /** A View's indirect draw per segment, then each segment's first visible index every 256 bytes. */
    "icicle.spriteDraws": GraphBuffer;
    /** A View's clip-from-world matrix and its sorted and segment counts. */
    "icicle.spriteView": GraphBuffer;
  }
}

const workgroup = 256;

/**
 * `icicle_sprite` reads the Sprite Pool: `Sprite` is one record, `SpriteView` a View's uniform, and
 * `clip_position` places a corner of a Sprite's quad.
 */
const spriteLibrary: ShaderLibrary = {
  name: "icicle_sprite",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": /* wgsl */ `
const flip_x = 1u;
const flip_y = 2u;
const additive = 4u;

struct Sprite {
  transform: mat3x4f,
  color: vec4f,
  rect: vec4f,
  size: vec2f,
  anchor: vec2f,
  texture: u32,
  material: u32,
  flags: u32,
}

struct SpriteView {
  clip_from_world: mat4x4f,
  count: u32,
  segments: u32,
}

// Corner k of the quad, +y up: (0, 0), (1, 0), (0, 1), (1, 1).
fn corner(k: u32) -> vec2f {
  return vec2f(f32(k & 1u), f32(k >> 1u));
}

fn clip_position(s: Sprite, c: vec2f, clip_from_world: mat4x4f) -> vec4f {
  let local = vec4f((c - s.anchor) * s.size, 0.0, 1.0);
  return clip_from_world * vec4f(local * s.transform, 1.0);
}
`,
    "./cull.wesl": /* wgsl */ `
import icicle_sprite::Sprite;
import icicle_sprite::SpriteView;
import icicle_sprite::clip_position;
import icicle_sprite::corner;

struct Segment { first: u32, count: u32 }

@group(0) @binding(0) var<storage, read> sprites: array<Sprite>;
@group(0) @binding(1) var<storage, read> sorted: array<u32>;
@group(0) @binding(2) var<storage, read> segments: array<Segment>;
@group(0) @binding(3) var<uniform> view: SpriteView;
@group(0) @binding(4) var<storage, read_write> visible: array<u32>;
@group(0) @binding(5) var<storage, read_write> offsets: array<u32>;
@group(0) @binding(6) var<storage, read_write> draws: array<u32>;

const size = ${workgroup}u;
var<workgroup> scan: array<u32, size>;

// Outside when all four corners lie beyond one clip plane; depth is reversed, so 0..w.
fn in_view(s: Sprite) -> bool {
  var below = vec3(true);
  var above = vec3(true);
  for (var k = 0u; k < 4u; k++) {
    let p = clip_position(s, corner(k), view.clip_from_world);
    below = below & (p.xyz < vec3f(-p.w, -p.w, 0.0));
    above = above & (p.xyz > vec3f(p.w));
  }
  return !any(below) && !any(above);
}

@if(icicle_tier_t0) fn first_instance(first: u32) -> u32 { return 0u; }
@else fn first_instance(first: u32) -> u32 { return first; }

// One workgroup walks the sorted slots a block at a time; a prefix sum over each block packs the
// visible ones in the same order.
@compute @workgroup_size(size) fn main(@builtin(local_invocation_index) t: u32) {
  var total = 0u;
  for (var start = 0u; start < view.count; start += size) {
    let i = start + t;
    var keep = 0u;
    if (i < view.count && in_view(sprites[sorted[i]])) { keep = 1u; }
    scan[t] = keep;
    workgroupBarrier();
    for (var d = 1u; d < size; d <<= 1u) {
      var add = 0u;
      if (t >= d) { add = scan[t - d]; }
      workgroupBarrier();
      scan[t] += add;
      workgroupBarrier();
    }
    let at = total + scan[t] - keep;
    if (i < view.count) {
      offsets[i] = at;
      if (keep == 1u) { visible[at] = sorted[i]; }
    }
    total += scan[size - 1u];
    workgroupBarrier();
  }
  if (t == 0u) { offsets[view.count] = total; }
  storageBarrier();
  let bases = (view.segments * 4u + 63u) / 64u * 64u;
  for (var s = t; s < view.segments; s += size) {
    let first = offsets[segments[s].first];
    draws[4u * s] = 6u;
    draws[4u * s + 1u] = offsets[segments[s].first + segments[s].count] - first;
    draws[4u * s + 2u] = 0u;
    draws[4u * s + 3u] = first_instance(first);
    draws[bases + 64u * s] = first;
  }
}
`,
    "./draw.wesl": /* wgsl */ `
import icicle_sprite::Sprite;
import icicle_sprite::SpriteView;
import icicle_sprite::additive;
import icicle_sprite::clip_position;
import icicle_sprite::corner;
import icicle_sprite::flip_x;
import icicle_sprite::flip_y;
import icicle_texture::sample;

@group(1) @binding(0) var<storage, read> sprites: array<Sprite>;
@group(1) @binding(1) var<storage, read> visible: array<u32>;
@group(1) @binding(2) var<uniform> view: SpriteView;
@if(icicle_tier_t0) @group(2) @binding(0) var<uniform> segment_base: u32;

// T1 and up start the instance index at the segment's base; T0 passes the base in a uniform.
@if(icicle_tier_t0) fn base() -> u32 { return segment_base; }
@else fn base() -> u32 { return 0u; }

struct Out {
  @builtin(position) position: vec4f,
  @location(0) uv: vec2f,
  @location(1) @interpolate(flat) slot: u32,
}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Out {
  var quad = array(0u, 1u, 2u, 2u, 1u, 3u);
  let slot = visible[base() + i];
  let s = sprites[slot];
  let c = corner(quad[v]);
  var uv = vec2f(c.x, 1.0 - c.y);
  if ((s.flags & flip_x) != 0u) { uv.x = 1.0 - uv.x; }
  if ((s.flags & flip_y) != 0u) { uv.y = 1.0 - uv.y; }
  return Out(clip_position(s, c, view.clip_from_world), s.rect.xy + uv * s.rect.zw, slot);
}

// Premultiplied; an additive Sprite writes alpha 0, so the over blend adds it.
@fragment fn fs(in: Out) -> @location(0) vec4f {
  let s = sprites[in.slot];
  let c = sample(s.texture, in.uv, dpdx(in.uv), dpdy(in.uv)) * s.color;
  return vec4f(c.rgb * c.a, select(c.a, 0.0, (s.flags & additive) != 0u));
}
`,
  },
};

/** The default 2D Render Path: cull, draw the Sprites, then tonemap and composite. */
export const path2d: RenderPath = {
  id: "icicle.2d",
  features: ["icicle.sprite.cull", "icicle.transparent2d", "icicle.tonemap"],
};

export interface Path2dOptions {
  readonly session: GpuSession;
  readonly pool: SpritePool;
  readonly views: { readonly views: readonly CameraView[] };
  /** Built with `bindGroup: 0`. */
  readonly pages: TexturePages;
  readonly textures: TextureTable;
}

/** Byte offset of the segment bases in `icicle.spriteDraws`, after the indirect draws. */
const basesAt = (segments: number): number => Math.ceil((16 * segments) / 256) * 256;

/**
 * The Render Features of `icicle.2d` apart from `icicle.tonemap`: `icicle.spritePool` uploads the
 * Sprite Pool once a frame, `icicle.sprite.cull` packs each View's visible Sprites in draw order and
 * writes one indirect draw per segment, and `icicle.transparent2d` draws them into the View's
 * `icicle.sceneColor`, one draw per segment.
 */
export function path2dFeatures({
  session,
  pool,
  views,
  pages,
  textures,
}: Path2dOptions): RenderFeature[] {
  const { device, tier } = session;
  const libraries = new ShaderLibraries();
  libraries.register(pages.library);
  libraries.register(spriteLibrary);
  const cull = session.pipelines.compute(`icicle.sprite.cull/${tier}`, {
    shader: () => libraries.link({ root: "icicle_sprite::cull", tier }),
    descriptor: { layout: "auto" },
  });
  const over: GPUBlendComponent = { srcFactor: "one", dstFactor: "one-minus-src-alpha" };
  const draw = session.pipelines.render(`icicle.transparent2d/${tier}`, {
    shader: () => libraries.link({ root: "icicle_sprite::draw", tier }),
    descriptor: {
      layout: "auto",
      vertex: {},
      fragment: { targets: [{ format: "rgba16float", blend: { color: over, alpha: over } }] },
    },
  });
  const viewOf = (context: ViewContext): CameraView => {
    const view = views.views.find((v) => v.id === context.id);
    if (!view) throw new Error(`View "${context.id}" is not in the extracted View list`);
    return view;
  };
  const bind = (pipeline: GPUPipelineBase, group: number, buffers: readonly GPUBufferBinding[]) =>
    device.createBindGroup({
      layout: pipeline.getBindGroupLayout(group),
      entries: buffers.map((resource, binding) => ({ binding, resource })),
    });

  return [
    {
      id: "icicle.spritePool",
      scope: "frame",
      publishes: ["icicle.spritePool", "icicle.sortedSprites", "icicle.spriteSegments"],
      setup(graph) {
        const { records, sorted, segments } = pool.upload(session);
        graph.publish("icicle.spritePool", graph.importBuffer("spritePool", records));
        graph.publish("icicle.sortedSprites", graph.importBuffer("sortedSprites", sorted));
        graph.publish("icicle.spriteSegments", graph.importBuffer("spriteSegments", segments));
      },
    },
    {
      id: "icicle.sprite.cull",
      publishes: ["icicle.visibleSprites", "icicle.spriteDraws", "icicle.spriteView"],
      setup(graph, context) {
        const view = viewOf(context);
        const count = pool.sorted.slots.length;
        const segments = pool.sorted.segments.length;
        const uniform = graph.createBuffer("spriteView", { size: 80 });
        const visible = graph.createBuffer("visibleSprites", { size: 4 * Math.max(1, count) });
        const offsets = graph.createBuffer("spriteOffsets", { size: 4 * (count + 1) });
        const draws = graph.createBuffer("spriteDraws", {
          size: basesAt(segments) + 256 * Math.max(1, segments),
        });
        const data = new ArrayBuffer(80);
        new Float32Array(data).set(clipFromWorld(view));
        new Uint32Array(data).set([count, segments], 16);
        graph.copyPass("spriteView", { writes: [[uniform, "copy-dst"]] }, (_, resources) => {
          device.queue.writeBuffer(resources.buffer(uniform), 0, data);
        });
        const records = graph.published("icicle.spritePool");
        const sorted = graph.published("icicle.sortedSprites");
        const segmentTable = graph.published("icicle.spriteSegments");
        graph.computePass(
          "cull",
          {
            reads: [
              [records, "storage"],
              [sorted, "storage"],
              [segmentTable, "storage"],
              [uniform, "uniform"],
            ],
            writes: [
              [visible, "storage"],
              [offsets, "storage"],
              [draws, "storage"],
            ],
          },
          (pass, resources) => {
            const { pipeline } = cull;
            if (!pipeline || segments === 0) return;
            pass.setPipeline(pipeline);
            pass.setBindGroup(
              0,
              bind(
                pipeline,
                0,
                [records, sorted, segmentTable, uniform, visible, offsets, draws].map((h) => ({
                  buffer: resources.buffer(h),
                })),
              ),
            );
            pass.dispatchWorkgroups(1);
          },
        );
        graph.publish("icicle.visibleSprites", visible);
        graph.publish("icicle.spriteDraws", draws);
        graph.publish("icicle.spriteView", uniform);
      },
    },
    {
      id: "icicle.transparent2d",
      publishes: ["icicle.sceneColor"],
      setup(graph, context) {
        const view = viewOf(context);
        const segments = pool.sorted.segments.length;
        const color = graph.createTexture("sceneColor", {
          format: "rgba16float",
          size: [view.viewport[2], view.viewport[3]],
          clear: view.clearColor ?? [0, 0, 0, 0],
        });
        const records = graph.published("icicle.spritePool");
        const visible = graph.published("icicle.visibleSprites");
        const draws = graph.published("icicle.spriteDraws");
        const uniform = graph.published("icicle.spriteView");
        const table = textures.upload(session);
        graph.rasterPass(
          "sprites",
          {
            color: [color],
            reads: [
              [records, "storage"],
              [visible, "storage"],
              [uniform, "uniform"],
              [draws, "indirect"],
              ...(tier === "T0" ? [[draws, "uniform"] as const] : []),
            ],
          },
          (pass, resources) => {
            const { pipeline } = draw;
            if (!pipeline || !cull.pipeline || segments === 0) return;
            pass.setPipeline(pipeline);
            pass.setBindGroup(0, pages.bindGroup(pipeline.getBindGroupLayout(0), table));
            pass.setBindGroup(
              1,
              bind(
                pipeline,
                1,
                [records, visible, uniform].map((h) => ({ buffer: resources.buffer(h) })),
              ),
            );
            const args = resources.buffer(draws);
            if (tier !== "T0") {
              session.multiDrawIndirect(pass, args, 0, segments);
              return;
            }
            for (let s = 0; s < segments; s++) {
              const offset = basesAt(segments) + 256 * s;
              pass.setBindGroup(2, bind(pipeline, 2, [{ buffer: args, offset, size: 4 }]));
              pass.drawIndirect(args, 16 * s);
            }
          },
        );
        graph.publish("icicle.sceneColor", color);
      },
    },
  ];
}
