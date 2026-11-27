import { layoutOf, type Optional } from "@icicle-engine/core";
import type {
  Access,
  CachedPipeline,
  GpuSession,
  GraphBuffer,
  RenderFeature,
  RenderPath,
  ViewContext,
} from "@icicle-engine/gpu";
import { type CameraView, clipFromWorld } from "../extract/camera.ts";
import { imageReads } from "../extract/image-targets.ts";
import { type SpritePool, spriteRecord } from "../extract/sprites.ts";
import { icicleLibrary, unlitShadingModel } from "../forward-plus/shading-models.ts";
import { readMaterial } from "../materials/material.ts";
import type { MaterialPass } from "../materials/material-pass.ts";
import { snakeCase } from "../materials/material-schema.ts";
import { MaterialTable, materialTableLibrary } from "../materials/material-table.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import type { TexturePages } from "../textures/texture-pages.ts";
import { samplerKinds, type TextureTable } from "../textures/texture-table.ts";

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

/** Draws Sprites in Sort Key order, blending premultiplied over what is behind. */
export const transparent2dMaterialPass: MaterialPass = { id: "icicle.transparent2d" };

const workgroup = 256;

const lib = /* wgsl */ `
const flip_x = 1u;
const flip_y = 2u;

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

fn world_position(s: Sprite, c: vec2f) -> vec3f {
  return vec4f((c - s.anchor) * s.size, 0.0, 1.0) * s.transform;
}

fn clip_position(s: Sprite, c: vec2f, clip_from_world: mat4x4f) -> vec4f {
  return clip_from_world * vec4f(world_position(s, c), 1.0);
}
`;

const cull = /* wgsl */ `
import icicle_sprite::{Sprite, SpriteView, clip_position, corner};

struct Segment { first: u32, count: u32 }

@group(0) @binding(0) var<storage, read> sprites: array<Sprite>;
@group(0) @binding(1) var<storage, read> sorted: array<u32>;
@group(0) @binding(2) var<storage, read> segments: array<Segment>;
@group(0) @binding(3) var<uniform> view: SpriteView;
@group(0) @binding(4) var<storage, read_write> visible: array<u32>;
@group(0) @binding(5) var<storage, read_write> offsets: array<u32>;
@group(0) @binding(6) var<storage, read_write> draws: array<u32>;
@group(0) @binding(7) var<storage, read_write> blocks: array<u32>;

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

// The workgroup's inclusive prefix sum of value; scan holds every invocation's afterwards.
fn workgroup_scan(t: u32, value: u32) -> u32 {
  scan[t] = value;
  workgroupBarrier();
  for (var d = 1u; d < size; d <<= 1u) {
    var add = 0u;
    if (t >= d) { add = scan[t - d]; }
    workgroupBarrier();
    scan[t] += add;
    workgroupBarrier();
  }
  return scan[t];
}

// Each block of sorted slots: how many are visible up to each slot, and in the whole block.
@compute @workgroup_size(size) fn mark(
  @builtin(workgroup_id) block: vec3u,
  @builtin(local_invocation_index) t: u32,
) {
  let i = block.x * size + t;
  var keep = 0u;
  if (i < view.count && in_view(sprites[sorted[i]])) { keep = 1u; }
  let counted = workgroup_scan(t, keep);
  if (i < view.count) { offsets[i] = counted; }
  if (t == size - 1u) { blocks[block.x] = counted; }
}

// Turns block totals into each block's first visible index, and writes the total after the last slot.
@compute @workgroup_size(size) fn scan_blocks(@builtin(local_invocation_index) t: u32) {
  let n = (view.count + size - 1u) / size;
  var total = 0u;
  for (var start = 0u; start < n; start += size) {
    let b = start + t;
    var value = 0u;
    if (b < n) { value = blocks[b]; }
    let counted = workgroup_scan(t, value);
    if (b < n) { blocks[b] = total + counted - value; }
    total += scan[size - 1u];
    workgroupBarrier();
  }
  if (t == 0u) { offsets[view.count] = total; }
}

// Packs each block's visible slots after those of the blocks before it, keeping their order.
@compute @workgroup_size(size) fn pack(
  @builtin(workgroup_id) block: vec3u,
  @builtin(local_invocation_index) t: u32,
) {
  let i = block.x * size + t;
  var counted = 0u;
  if (i < view.count) { counted = offsets[i]; }
  scan[t] = counted;
  workgroupBarrier();
  if (i >= view.count) { return; }
  var before = 0u;
  if (t > 0u) { before = scan[t - 1u]; }
  let at = blocks[block.x] + before;
  offsets[i] = at;
  if (counted > before) { visible[at] = sorted[i]; }
}

@if(icicle_tier_t0) fn first_instance(first: u32) -> u32 { return 0u; }
@else fn first_instance(first: u32) -> u32 { return first; }

// One indirect draw per segment, then each segment's first visible index at its T0 offset.
@compute @workgroup_size(size) fn write_draws(@builtin(global_invocation_id) id: vec3u) {
  let s = id.x;
  if (s >= view.segments) { return; }
  let first = offsets[segments[s].first];
  draws[4u * s] = 6u;
  draws[4u * s + 1u] = offsets[segments[s].first + segments[s].count] - first;
  draws[4u * s + 2u] = 0u;
  draws[4u * s + 3u] = first_instance(first);
  let bases = (view.segments * 4u + 63u) / 64u * 64u;
  draws[bases + 64u * s] = first;
}
`;

const draw = /* wgsl */ `
import icicle_sprite::{Sprite, SpriteView, corner, flip_x, flip_y, world_position};
import icicle_texture::sample;
import icicle::shading::SurfaceInput;

@group(0) @binding(0) var<storage, read> sprites: array<Sprite>;
@group(0) @binding(1) var<storage, read> visible: array<u32>;
@group(0) @binding(2) var<uniform> view: SpriteView;
@group(0) @binding(3) var<storage, read> materials: array<vec4u>;
@if(icicle_tier_t0) @group(2) @binding(0) var<uniform> segment_base: u32;

// T1 and up start the instance index at the segment's base; T0 passes the base in a uniform.
@if(icicle_tier_t0) fn base() -> u32 { return segment_base; }
@else fn base() -> u32 { return 0u; }

struct Varyings {
  @builtin(position) position: vec4f,
  @location(0) world: vec3f,
  @location(1) uv: vec2f,
  @location(2) @interpolate(flat) slot: u32,
}

fn vertex(v: u32, i: u32) -> Varyings {
  var quad = array(0u, 1u, 2u, 2u, 1u, 3u);
  let slot = visible[base() + i];
  let s = sprites[slot];
  let c = corner(quad[v]);
  var uv = vec2f(c.x, 1.0 - c.y);
  if ((s.flags & flip_x) != 0u) { uv.x = 1.0 - uv.x; }
  if ((s.flags & flip_y) != 0u) { uv.y = 1.0 - uv.y; }
  let world = world_position(s, c);
  return Varyings(view.clip_from_world * vec4f(world, 1.0), world, s.rect.xy + uv * s.rect.zw, slot);
}

/** The Sprite's texel times its tint is the color; the quad's normal faces the viewer. */
fn surface_input(in: Varyings, front: bool) -> SurfaceInput {
  let s = sprites[in.slot];
  let ddx = dpdx(in.uv);
  let ddy = dpdy(in.uv);
  let n = normalize(vec4f(0.0, 0.0, 1.0, 0.0) * s.transform);
  let t = normalize(vec4f(1.0, 0.0, 0.0, 0.0) * s.transform);
  let color = sample(s.texture, in.uv, ddx, ddy) * s.color;
  return SurfaceInput(in.world, select(-n, n, front), vec4f(t, 1.0), in.uv, ddx, ddy, vec2f(0.0), vec2f(0.0), vec2f(0.0), color, in.slot, front);
}
`;

// Each entry module starts with `import <Shading Model module> as model;` and `import <params library> as params;`.
const entry = /* wgsl */ `
import icicle_sprite::draw::{sprites, materials, vertex, surface_input, Varyings};
import icicle_material_table::header;
import icicle::shading::SurfaceInput;
import icicle::gi::set_hemisphere;

@if(icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {
  let h = header(&materials, material);
  if (model::coverage(params::load(&materials, h.params), input) < h.alpha_cutoff) { discard; }
}
@if(!icicle_alpha_mask) fn alpha_test(input: SurfaceInput, material: u32) {}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Varyings {
  return vertex(v, i);
}

struct Out {
  @location(0) color: vec4f,
  @location(1) id: u32,
}

// Premultiplied; an additive Material writes alpha 0, so the over blend adds it. The Pick ID is the
// Sprite Pool slot + 1 with the high bit set.
@fragment fn fs(in: Varyings, @builtin(front_facing) front: bool) -> Out {
  let input = surface_input(in, front);
  let material = sprites[in.slot].material;
  alpha_test(input, material);
  let h = header(&materials, material);
  let s = model::surface(params::load(&materials, h.params), input);
  // No light reaches 2D yet: an even white sky and ground light every Shading Model alike.
  set_hemisphere(vec3f(1.0), vec3f(1.0));
  let c = model::resolve(s, model::indirect(s, input.normal), input.normal);
  let color = vec4f(c.rgb * c.a, select(c.a, 0.0, h.additive));
  // Adding nothing to the color, the fragment does not take the pixel's Pick ID either.
  if (all(color == vec4f(0.0))) { discard; }
  return Out(color, 0x80000000u | (in.slot + 1u));
}
`;

const passName = "transparent2d";

/**
 * `icicle_sprite` reads the Sprite Pool: `Sprite` is one record, `SpriteView` a View's uniform,
 * `cull` the culling kernels, `draw` what the `transparent2d` entry module of each Shading Model shares.
 */
function spriteLibrary(models: Iterable<ShadingModel>): ShaderLibrary {
  const modules: Record<string, string> = {
    "./lib.wesl": lib,
    "./cull.wesl": cull,
    "./draw.wesl": draw,
  };
  for (const model of models) {
    modules[`./${passName}/${snakeCase(model.id)}.wesl`] =
      `import ${model.shader.module} as model;\nimport ${model.params.name} as params;\n${entry}`;
  }
  return { name: "icicle_sprite", edition: "2026_pre", modules };
}

/** The default 2D Render Path: cull, draw the Sprites, tonemap and composite, then Debug Draw. */
export const path2d: RenderPath = {
  id: "icicle.2d",
  features: [
    "icicle.sprite.cull",
    "icicle.transparent2d",
    "icicle.tonemap",
    "icicle.view_mode",
    "icicle.grid",
    "icicle.highlight",
    "icicle.debug_draw",
  ],
};

export interface Path2dOptions {
  readonly session: GpuSession;
  /** Its hooks are pointed at the path: Draw Buckets at its Material Table, Texture sizes at `textures`. */
  readonly pool: SpritePool;
  /** The frame's Views, each feature finding its View here by id, and the images they render to. */
  readonly views: {
    readonly views: readonly CameraView[];
    readonly targets?: { readonly images?: ReadonlyMap<number, GPUTexture> };
  };
  /** Built with `bindGroup: 1`. */
  readonly pages: TexturePages;
  readonly textures: TextureTable;
  /** The Shading Models Sprite Materials may use besides `icicle.unlit`. */
  readonly models?: Iterable<ShadingModel>;
}

export interface Path2d {
  /** The Material Table `Sprite.material` indexes; slot 0 holds the default `icicle.unlit` Material. */
  readonly materials: MaterialTable;
  /** Every feature of `icicle.2d` except `icicle.tonemap`, which Render Paths share. */
  readonly features: readonly RenderFeature[];
}

const { size: recordBytes, offsets: recordOffsets } = layoutOf(spriteRecord);
const [recordWords, sizeWord, anchorWord, textureWord, materialWord] = [
  recordBytes,
  ...["size", "anchor", "texture", "material"].map((name) => recordOffsets[name] as number),
].map((bytes) => bytes / 4) as [number, number, number, number, number];

/**
 * Whether the Sprite whose record starts at word `at` is not wholly beyond one clip plane, as
 * `icicle.sprite.cull` tests it.
 */
function spriteInView(f32: Float32Array, at: number, clip: Float32Array): boolean {
  const m = (i: number) => f32[at + i] as number;
  const [width, height, ax, ay] = [m(sizeWord), m(sizeWord + 1), m(anchorWord), m(anchorWord + 1)];
  const below = [true, true, true];
  const above = [true, true, true];
  for (const [cx, cy] of [
    [0, 0],
    [1, 0],
    [0, 1],
    [1, 1],
  ] as const) {
    const [lx, ly] = [(cx - ax) * width, (cy - ay) * height];
    const world = [0, 4, 8].map((r) => m(r) * lx + m(r + 1) * ly + m(r + 3));
    const [x, y, z, w] = [0, 1, 2, 3].map(
      (i) =>
        (clip[i] as number) * (world[0] as number) +
        (clip[4 + i] as number) * (world[1] as number) +
        (clip[8 + i] as number) * (world[2] as number) +
        (clip[12 + i] as number),
    ) as [number, number, number, number];
    [x < -w, y < -w, z < 0].forEach((b, i) => {
      below[i] &&= b;
    });
    [x > w, y > w, z > w].forEach((b, i) => {
      above[i] &&= b;
    });
  }
  return !below.some(Boolean) && !above.some(Boolean);
}

/** Byte offset of the segment bases in `icicle.spriteDraws`, after the indirect draws. */
const basesAt = (segments: number): number => Math.ceil((16 * segments) / 256) * 256;

const vertexStage = 1;
const fragmentStage = 2;
const computeStage = 4;

/**
 * The default 2D Render Path's Material Table and Render Features: `icicle.spritePool` uploads the
 * Sprite Pool once a frame, `icicle.sprite.cull` packs each View's visible Sprites in draw order and
 * writes one indirect draw per segment, and `icicle.transparent2d` draws each segment with its Draw
 * Bucket's pipeline into the View's `icicle.sceneColor`.
 */
export function createPath2d({
  session,
  pool,
  views,
  pages,
  textures,
  models = [],
}: Path2dOptions): Path2d {
  const { device, tier } = session;
  const byId = new Map<string, ShadingModel>();
  for (const model of [unlitShadingModel, ...models]) byId.set(model.id, model);
  const materials = new MaterialTable({
    models: byId.values(),
    passes: [transparent2dMaterialPass],
    textures,
  });
  materials.add(readMaterial({ shadingModel: "icicle.unlit@1" }, [unlitShadingModel]));
  pool.drawBucket = (material) => materials.drawBucketOf(material, 0) ?? -1;
  pool.textureSize = (texture) => textures.sizeOf(pool.textureHandle(texture));
  pool.imageHandle = (image) => textures.handleOf(`icicle.image:${image}`);

  const libraries = new ShaderLibraries();
  for (const library of [
    icicleLibrary,
    materialTableLibrary,
    pages.library,
    spriteLibrary(byId.values()),
    ...[...byId.values()].flatMap((m) => [m.params, m.shader.library]),
  ]) {
    libraries.register(library);
  }
  const link = (root: string, conditions: Record<string, boolean> = {}) =>
    libraries.link({ root, tier, features: device.features, conditions });

  const storage = (binding: number, visibility: number): GPUBindGroupLayoutEntry => ({
    binding,
    visibility,
    buffer: { type: "read-only-storage" },
  });
  const cullLayout = device.createBindGroupLayout({
    label: "icicle.sprite.cull",
    entries: [
      ...[0, 1, 2].map((b) => storage(b, computeStage)),
      { binding: 3, visibility: computeStage, buffer: { type: "uniform" } },
      ...[4, 5, 6, 7].map((binding) => ({
        binding,
        visibility: computeStage,
        buffer: { type: "storage" as const },
      })),
    ],
  });
  const pagesLayout = device.createBindGroupLayout({
    label: "icicle.transparent2d.texturePages",
    entries: [
      storage(0, fragmentStage),
      ...samplerKinds.map((_, i) => ({
        binding: 1 + i,
        visibility: fragmentStage,
        sampler: { type: "filtering" as const },
      })),
      ...pages.groups.map((_, i) => ({
        binding: 1 + samplerKinds.length + i,
        visibility: fragmentStage,
        texture: { sampleType: "float" as const, viewDimension: "2d-array" as const },
      })),
    ],
  });
  const spritesLayout = device.createBindGroupLayout({
    label: "icicle.transparent2d.sprites",
    entries: [
      storage(0, vertexStage | fragmentStage),
      storage(1, vertexStage),
      { binding: 2, visibility: vertexStage, buffer: { type: "uniform" } },
      storage(3, fragmentStage),
    ],
  });
  const baseLayout = device.createBindGroupLayout({
    label: "icicle.transparent2d.segmentBase",
    entries: [{ binding: 0, visibility: vertexStage, buffer: { type: "uniform" } }],
  });
  const drawLayout = device.createPipelineLayout({
    bindGroupLayouts: [spritesLayout, pagesLayout, ...(tier === "T0" ? [baseLayout] : [])],
  });

  const culling = ["mark", "scan_blocks", "pack", "write_draws"].map((entryPoint) =>
    session.pipelines.compute(`icicle.sprite.cull/${entryPoint}/${tier}`, {
      shader: () => link("icicle_sprite::cull"),
      descriptor: {
        layout: device.createPipelineLayout({ bindGroupLayouts: [cullLayout] }),
        compute: { entryPoint },
      },
    }),
  );

  const over: GPUBlendComponent = { srcFactor: "one", dstFactor: "one-minus-src-alpha" };
  const pipelines = new Map<string, CachedPipeline<GPURenderPipeline>>();
  /** The pipeline of a Draw Bucket number, requested on first use; nothing for no Draw Bucket. */
  function pipelineOf(bucket: number): Optional<CachedPipeline<GPURenderPipeline>> {
    const key = materials.drawBuckets[bucket];
    if (key === undefined) return undefined;
    let cached = pipelines.get(key);
    if (cached) return cached;
    const [, program = "", state = ""] = key.split("/");
    const [modelId = "", ...on] = program.split("+");
    const model = byId.get(modelId) as ShadingModel;
    const conditions: Record<string, boolean> = { icicle_alpha_mask: state.startsWith("mask") };
    for (const name of model.switches) {
      conditions[`${snakeCase(model.id)}_${snakeCase(name)}`] = on.includes(name);
    }
    // Sprites draw both faces whatever the Material says, so a mirrored Sprite stays visible.
    cached = session.pipelines.render(`${key}/${tier}`, {
      shader: () => link(`icicle_sprite::${passName}::${snakeCase(model.id)}`, conditions),
      descriptor: {
        label: key,
        layout: drawLayout,
        vertex: { entryPoint: "vs" },
        fragment: {
          entryPoint: "fs",
          targets: [
            { format: "rgba16float", blend: { color: over, alpha: over } },
            { format: "r32uint" },
          ],
        },
      },
    });
    pipelines.set(key, cached);
    return cached;
  }

  const viewOf = (context: ViewContext): CameraView => {
    const view = views.views.find((v) => v.id === context.id);
    if (!view) throw new Error(`View "${context.id}" is not in the extracted View list`);
    return view;
  };
  const bind = (layout: GPUBindGroupLayout, buffers: readonly GPUBufferBinding[]) =>
    device.createBindGroup({
      layout,
      entries: buffers.map((resource, binding) => ({ binding, resource })),
    });

  /** The images the Sprites inside `view` sample, through their texture or their Material. */
  function sampledImages(view: CameraView): number[] {
    const images = views.targets?.images;
    if (!images?.size) return [];
    const byHandle = new Map(
      [...images.keys()].map((image) => [textures.handleOf(`icicle.image:${image}`), image]),
    );
    const { records } = pool;
    const f32 = new Float32Array(records.buffer, records.byteOffset, records.length);
    const clip = clipFromWorld(view);
    const found = new Set<number>();
    for (const slot of pool.sorted.slots) {
      const at = slot * recordWords;
      const own = byHandle.get(records[at + textureWord] as number);
      const sampled = [
        ...(own === undefined ? [] : [own]),
        ...(materials.images.get(records[at + materialWord] as number) ?? []),
      ];
      if (sampled.every((image) => found.has(image)) || !spriteInView(f32, at, clip)) continue;
      for (const image of sampled) found.add(image);
    }
    return [...found];
  }

  const features: RenderFeature[] = [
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
        const blockCount = Math.ceil(count / workgroup);
        const uniform = graph.createBuffer("spriteView", { size: 80 });
        const visible = graph.createBuffer("visibleSprites", { size: 4 * Math.max(1, count) });
        const offsets = graph.createBuffer("spriteOffsets", { size: 4 * (count + 1) });
        const blocks = graph.createBuffer("spriteBlocks", { size: 4 * Math.max(1, blockCount) });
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
              [blocks, "storage"],
            ],
          },
          (pass, resources) => {
            const [mark, scan, packing, writeDraws] = culling.map((c) => c.pipeline);
            if (!mark || !scan || !packing || !writeDraws || segments === 0) return;
            pass.setBindGroup(
              0,
              bind(
                cullLayout,
                [records, sorted, segmentTable, uniform, visible, offsets, draws, blocks].map(
                  (h) => ({ buffer: resources.buffer(h) }),
                ),
              ),
            );
            const steps = [
              [mark, blockCount],
              [scan, 1],
              [packing, blockCount],
              [writeDraws, Math.ceil(segments / workgroup)],
            ] as const;
            for (const [pipeline, workgroups] of steps) {
              pass.setPipeline(pipeline);
              pass.dispatchWorkgroups(workgroups);
            }
          },
        );
        graph.publish("icicle.visibleSprites", visible);
        graph.publish("icicle.spriteDraws", draws);
        graph.publish("icicle.spriteView", uniform);
      },
    },
    {
      id: "icicle.transparent2d",
      publishes: ["icicle.sceneColor", "icicle.sceneId"],
      setup(graph, context) {
        const view = viewOf(context);
        const segments = pool.sorted.segments;
        // Pipelines are requested as soon as a segment needs them, not when first drawn.
        const drawn = segments.map((s) => pipelineOf(s.bucket));
        const size = [view.viewport[2], view.viewport[3]] as const;
        const color = graph.createTexture("sceneColor", {
          format: "rgba16float",
          size,
          clear: view.clearColor ?? [0, 0, 0, 0],
        });
        const id = graph.createTexture("icicle.sceneId", { format: "r32uint", size });
        const records = graph.published("icicle.spritePool");
        const visible = graph.published("icicle.visibleSprites");
        const draws = graph.published("icicle.spriteDraws");
        const uniform = graph.published("icicle.spriteView");
        const materialBuffer = graph.importBuffer("icicle.materials", materials.upload(session));
        const table = textures.upload(session);
        graph.rasterPass(
          "sprites",
          {
            color: [color, id],
            reads: [
              [records, "storage"],
              [visible, "storage"],
              [uniform, "uniform"],
              [materialBuffer, "storage"],
              [draws, "indirect"],
              ...(tier === "T0" ? [[draws, "uniform"] as const] : []),
              ...imageReads(graph, context.id, sampledImages(view), views, (ref) =>
                textures.handleOf(ref),
              ),
            ] as Access[],
          },
          (pass, resources) => {
            if (culling.some((c) => !c.pipeline)) return;
            pass.setBindGroup(1, pages.bindGroup(pagesLayout, table));
            pass.setBindGroup(
              0,
              bind(
                spritesLayout,
                [records, visible, uniform, materialBuffer].map((h) => ({
                  buffer: resources.buffer(h),
                })),
              ),
            );
            const args = resources.buffer(draws);
            drawn.forEach((cached, s) => {
              const pipeline = cached?.pipeline;
              if (!pipeline) return;
              pass.setPipeline(pipeline);
              if (tier === "T0") {
                const offset = basesAt(segments.length) + 256 * s;
                pass.setBindGroup(2, bind(baseLayout, [{ buffer: args, offset, size: 4 }]));
              }
              resources.drawBucket(materials.drawBuckets[segments[s]?.bucket ?? -1] as string);
              pass.drawIndirect(args, 16 * s);
            });
          },
        );
        graph.publish("icicle.sceneColor", color);
        graph.publish("icicle.sceneId", id);
      },
    },
  ];
  return { materials, features };
}
