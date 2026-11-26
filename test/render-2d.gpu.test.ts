import { fileURLToPath } from "node:url";
import { createApp, type Init, Transform, vec3f, type World } from "@icicle-engine/core";
import { type CapabilityTier, createGpuSession, createRenderGraph } from "@icicle-engine/gpu";
import { compareImages, expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import {
  camera2d,
  compositeFeature,
  createPath2d,
  defineShadingModel,
  type MaterialTable,
  Projection,
  path2d,
  RenderViews,
  RenderViewsPlugin,
  readMaterial,
  type ShadingModel,
  Sorting,
  SortingLayers,
  Sprite,
  SpritePlugin,
  SpritePool,
  TexturePages,
  TextureTable,
  toonShadingModel,
  unlitShadingModel,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { needT2, unsafeGpu } from "./t2-gpu.ts";

const size = 64;

interface Rendered {
  readonly image: RgbaImage;
  /** Draws of the `icicle.transparent2d` pass. */
  readonly draws: number;
}

interface Scene {
  readonly world: World;
  /** The 2D Material Table; slot 0 holds the default `icicle.unlit` Material. */
  readonly materials: MaterialTable;
  /** The Texture Handle of a 2x2 checker. */
  readonly checker: number;
  readonly pages: TexturePages;
  readonly textures: TextureTable;
}

/** Renders one Step of `scene` through `icicle.2d` onto a 64x64 target, 10 pixels per meter. */
async function render2d(
  tier: CapabilityTier,
  scene: (scene: Scene) => void,
  models: readonly ShadingModel[] = [],
  gpu: GPU = navigator.gpu,
): Promise<Rendered> {
  const session = await createGpuSession(gpu, { tier });
  const { device } = session;
  const group = { format: "rgba8unorm-srgb", size: 8, layers: 1, usage: "atlas" } as const;
  const pages = new TexturePages(session, { groups: [group], renderTargets: group, bindGroup: 1 });
  const [w, b] = [
    [255, 255, 255, 255],
    [0, 0, 0, 255],
  ];
  const textures = new TextureTable();
  // A 2x2 checker: white texels top-left and bottom-right.
  textures.place(
    "checker",
    pages.add({
      colorSpace: "srgb",
      usage: "atlas",
      sampler: "nearest-clamp",
      sourceSize: [2, 2],
      pixelsPerUnit: 100,
      anchor: [0.5, 0.5],
      width: 2,
      height: 2,
      levels: [new Uint8Array([w, b, b, w].flat())],
    }),
  );

  const app = createApp({ plugins: [SpritePlugin, RenderViewsPlugin] });
  await app.start();
  const { world } = app;
  const target = device.createTexture({
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const views: RenderViews = {
    targets: { windows: new Map([["main", target]]), paths: [path2d] },
    views: [],
  };
  world.insertResource(RenderViews, views);
  const [camera, projection] = camera2d({ clearColor: [0.02, 0.02, 0.05, 1] });
  world.spawn(camera, [Projection, { ...projection[1], pixelsPerUnit: 10 }]);
  const pool = world.resource(SpritePool) as SpritePool;
  const { materials, features } = createPath2d({ session, pool, views, pages, textures, models });
  scene({ world, materials, checker: textures.handleOf("checker"), pages, textures });
  app.step(0);

  const graph = createRenderGraph(session, {
    features: [
      ...features,
      compositeFeature(session, views),
      // The Render Path ends in View Mode, Ground Grid, Highlight and Debug Draw, which RenderPlugin registers; here they draw nothing.
      { id: "icicle.view_mode", setup() {} },
      { id: "icicle.grid", setup() {} },
      { id: "icicle.highlight", setup() {} },
      { id: "icicle.debug_draw", setup() {} },
    ],
  });
  graph.render(views.views);
  await session.pipelines.ready();
  device.pushErrorScope("validation");
  graph.render(views.views);

  const readback = device.createBuffer({
    size: 4 * size * size,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const encoder = device.createCommandEncoder();
  encoder.copyTextureToBuffer({ texture: target }, { buffer: readback, bytesPerRow: 4 * size }, [
    size,
    size,
  ]);
  device.queue.submit([encoder.finish()]);
  expect((await device.popErrorScope())?.message).toBeUndefined();
  await readback.mapAsync(GPUMapMode.READ);
  const data = new Uint8Array(readback.getMappedRange()).slice();
  const draws = graph
    .snapshot()
    .passes.filter((p) => p.feature === "icicle.transparent2d")
    .reduce((n, p) => n + p.draws, 0);
  await app.dispose();
  device.destroy();
  return { image: { width: size, height: size, data }, draws };
}

const at = (x: number, y: number, z = 0): Init<typeof Transform> => [
  Transform,
  { translation: [x, y, z] },
];

/**
 * A top-down ground layer sorted by -y, with sprites overlapping in y and one put behind by its
 * order, a sprite off screen in the middle of the draw order, half-transparent and additive
 * sprites, and a textured sprite on a UI layer that draws on top though it is farthest back in z.
 */
function layeredScene({ world, materials, checker }: Scene): void {
  const additive = materials.add(
    readMaterial({ shadingModel: "icicle.unlit@1", renderState: { additive: true } }, [
      unlitShadingModel,
    ]),
  );
  world.insertResource(SortingLayers, [
    { name: "ground", axis: [0, -1, 0] },
    { name: "ui", axis: [0, 0, 1] },
  ]);
  const ground = (order = 0): Init<typeof Sorting> => [Sorting, { layer: 0, order }];
  const quad = (
    color: [number, number, number, number],
    size = 2,
    material = 0,
  ): Init<typeof Sprite> => [Sprite, { color, size: [size, size], material }];
  world.spawn(quad([0, 0, 1, 1]), at(0.5, -0.5), ground());
  world.spawn(quad([1, 0, 0, 1]), at(-0.5, 0.5), ground());
  world.spawn(quad([1, 1, 1, 1]), at(100, 0.2), ground());
  world.spawn(quad([0, 1, 0, 1]), at(0, 0), ground());
  world.spawn(quad([1, 1, 0, 1]), at(-0.8, -0.8), ground(-1));
  world.spawn(quad([0.5, 0, 0.5, 0.5], 1.5), at(-2, -2), ground());
  world.spawn(quad([0.5, 0.5, 0.5, 1], 1.5, additive), at(1, -1.8), ground());
  world.spawn([Sprite, { texture: checker, size: [1.5, 1.5] }], at(1.5, 1.5, -5), [
    Sorting,
    { layer: 1, order: 0 },
  ]);
}

test("icicle.2d interleaves Sorting Layers and y order, blending premultiplied Sprites and those of an additive Material in one draw", async () => {
  const { image, draws } = await render2d("T1", layeredScene);
  const result = await expectGolden(
    image,
    fileURLToPath(new URL("golden/render-2d-layers.png", import.meta.url)),
    { ratio: 0.001 },
  );
  expect(result.status).toMatch(/^(match|updated)$/);
  expect(draws).toBe(1);
});

const acme = {
  name: "acme",
  edition: "2026_pre",
  modules: {
    "./mono.wesl": /* wgsl */ `
import acme_mono_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { color: vec4f }
fn surface(p: Params, i: SurfaceInput) -> Surface {
  return Surface(vec4f(p.ink * dot(i.color.rgb, vec3f(0.2126, 0.7152, 0.0722)), i.color.a));
}
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return s.color; }
`,
  },
};

/** Inks the luminance of the Sprite's texel times its tint. */
const mono = defineShadingModel({
  id: "acme.mono",
  version: 1,
  shader: { library: acme, module: "acme::mono" },
  schema: { ink: vec3f },
});

const monoMaterial = (materials: MaterialTable, ink: [number, number, number]): number =>
  materials.add(readMaterial({ shadingModel: "acme.mono@1", params: { ink } }, [mono]));

/** Sprites of `icicle.unlit` and `acme.mono` alternating in draw order, overlapping each next one. */
function interleavedScene({ world, materials, checker }: Scene): void {
  const cyan = monoMaterial(materials, [0, 1, 1]);
  world.spawn([Sprite, { color: [1, 0, 0, 1], size: [3, 3] }], at(-1, 0, 0));
  world.spawn([Sprite, { texture: checker, size: [3, 3], material: cyan }], at(0, 0, 1));
  world.spawn([Sprite, { color: [0, 0, 1, 0.5], size: [2, 2] }], at(1, 0.5, 2));
  world.spawn(
    [Sprite, { color: [1, 1, 0, 1], size: [1.5, 1.5], material: cyan }],
    at(1.5, -1.5, 3),
  );
}

const shadingModelsGolden = fileURLToPath(
  new URL("golden/render-2d-shading-models.png", import.meta.url),
);

test("Sprites of two Shading Models interleaved in draw order each shade by their own model, one draw per run", async () => {
  const { image, draws } = await render2d("T1", interleavedScene, [mono]);
  const result = await expectGolden(image, shadingModelsGolden, { ratio: 0.001 });
  expect(result.status).toMatch(/^(match|updated)$/);
  expect(draws).toBe(4);
});

test("at T2 the transparent 2D pass keeps draw order over Draw Buckets that share a pipeline, the same as at T1", async (context) => {
  await needT2(context);

  const t2 = await render2d("T2", interleavedScene, [mono], unsafeGpu);
  const t1 = await render2d("T1", interleavedScene, [mono], unsafeGpu);

  expect(t2.draws).toBe(4);
  expect(compareImages(t2.image, t1.image, { threshold: 1 / 255, ratio: 0 }).match).toBe(true);
  expect((await expectGolden(t2.image, shadingModelsGolden, { ratio: 0.001 })).status).toBe(
    "match",
  );
});

test.each(["T0", "T1"] as const)(
  "a toon Sprite draws in icicle.transparent2d at %s, evenly lit by the white 2D sky",
  async (tier) => {
    const { image } = await render2d(
      tier,
      ({ world, materials }) => {
        const toon = materials.add(
          readMaterial(
            { shadingModel: "icicle.toon@1", params: { baseColorFactor: [0.5, 0.25, 0.75, 1] } },
            [toonShadingModel],
          ),
        );
        world.spawn([Sprite, { size: [2, 2], material: toon }], at(0, 0));
      },
      [toonShadingModel],
    );

    const center = 4 * (size * (size / 2) + size / 2);
    // Base color under white GI, sRGB-encoded.
    Array.from(image.data.subarray(center, center + 3)).forEach((v, i) => {
      expect(Math.abs(v - ([188, 137, 225][i] as number))).toBeLessThanOrEqual(2);
    });
  },
);

test("a Sprite of size zero takes its Texture's source size over its Pixels Per Unit", async () => {
  const { image } = await render2d("T1", ({ world, pages, textures }) => {
    // One white pixel baked from a 20x10 source at 10 Pixels Per Unit: 2 m by 1 m.
    textures.place(
      "banner",
      pages.add({
        colorSpace: "srgb",
        usage: "atlas",
        sampler: "nearest-clamp",
        sourceSize: [20, 10],
        pixelsPerUnit: 10,
        anchor: [0.5, 0.5],
        width: 1,
        height: 1,
        levels: [new Uint8Array([255, 255, 255, 255])],
      }),
    );
    world.spawn([Sprite, { texture: textures.handleOf("banner") }], at(0, 0));
  });
  const white: [number, number][] = [];
  for (let i = 0; i < size * size; i++) {
    if (image.data[4 * i] === 255) white.push([i % size, Math.floor(i / size)]);
  }
  // The View shows 10 pixels per meter, so 20x10 pixels around the center.
  expect(white).toHaveLength(200);
  expect(white[0]).toEqual([22, 27]);
  expect(white.at(-1)).toEqual([41, 36]);
});

test("forced T0 draws what T1 draws, segment by segment, across more Sprites than one workgroup culls at once", async () => {
  // 300 Sprites in a 20x15 grid, half of it off screen, in runs of two Shading Models.
  const grid = ({ world, materials }: Scene) => {
    const inked = [0, monoMaterial(materials, [1, 0.5, 0])];
    for (let i = 0; i < 300; i++) {
      const [x, y] = [(i % 20) * 0.5 - 3, Math.floor(i / 20) * 0.5 - 3];
      const color: [number, number, number, number] = [x / 6 + 0.5, y / 6 + 0.5, (i % 7) / 7, 0.75];
      const material = inked[Math.floor(i / 40) % 2] as number;
      world.spawn([Sprite, { color, size: [0.6, 0.6], material }], at(x, y, i));
    }
  };
  const t1 = await render2d("T1", grid, [mono]);
  const t0 = await render2d("T0", grid, [mono]);
  expect([t0.draws, t1.draws]).toEqual([8, 8]);
  const colors = new Set(new Uint32Array(t1.image.data.buffer));
  expect(colors.size).toBeGreaterThan(100);
  expect(compareImages(t0.image, t1.image, { threshold: 1 / 255, ratio: 0 }).match).toBe(true);
});
