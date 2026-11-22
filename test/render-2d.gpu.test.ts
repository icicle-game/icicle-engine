import { fileURLToPath } from "node:url";
import { createApp, type Init, Transform, type World } from "@icicle-engine/core";
import { type CapabilityTier, createGpuSession, createRenderGraph } from "@icicle-engine/gpu";
import { compareImages, expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import {
  camera2d,
  compositeFeature,
  Projection,
  path2d,
  path2dFeatures,
  RenderViews,
  RenderViewsPlugin,
  Sorting,
  SortingLayers,
  Sprite,
  SpritePlugin,
  SpritePool,
  TexturePages,
  TextureTable,
} from "@icicle-engine/render";
import { expect, test } from "vitest";

const size = 64;

interface Rendered {
  readonly image: RgbaImage;
  /** Draws of the `icicle.transparent2d` pass. */
  readonly draws: number;
}

/** Renders one Step of `scene` through `icicle.2d` onto a 64x64 target, 10 pixels per meter. */
async function render2d(
  tier: CapabilityTier,
  scene: (world: World, pool: SpritePool, checker: number) => void,
): Promise<Rendered> {
  const session = await createGpuSession(navigator.gpu, { tier });
  const { device } = session;
  const group = { format: "rgba8unorm-srgb", size: 4, layers: 1 } as const;
  const pages = new TexturePages(session, { groups: [group], renderTargets: group, bindGroup: 0 });
  // A 2x2 checker of white and black texels in the page's top-left corner.
  const texels = new Uint8Array(4 * 16);
  for (const [x, y] of [
    [0, 0],
    [1, 1],
  ] as const)
    texels.fill(255, 4 * (4 * y + x), 4 * (4 * y + x) + 4);
  for (const [x, y] of [
    [1, 0],
    [0, 1],
  ] as const)
    texels[4 * (4 * y + x) + 3] = 255;
  device.queue.writeTexture(
    { texture: pages.groups[0] as GPUTexture },
    texels,
    { bytesPerRow: 16 },
    [4, 4],
  );
  const textures = new TextureTable();
  textures.place("checker", {
    group: 0,
    layer: 0,
    sampler: "nearest-clamp",
    rect: { x: 0, y: 0, width: 0.5, height: 0.5 },
  });

  const app = createApp({ plugins: [SpritePlugin, RenderViewsPlugin] });
  await app.start();
  const { world } = app;
  const target = device.createTexture({
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const views: RenderViews = { targets: { window: target, paths: [path2d] }, views: [] };
  world.insertResource(RenderViews, views);
  const [camera, projection] = camera2d({ clearColor: [0.02, 0.02, 0.05, 1] });
  world.spawn(camera, [Projection, { ...projection[1], pixelsPerUnit: 10 }]);
  const pool = world.resource(SpritePool) as SpritePool;
  scene(world, pool, textures.handleOf("checker"));
  app.step(0);

  const graph = createRenderGraph(session, {
    features: [
      ...path2dFeatures({ session, pool, views, pages, textures }),
      compositeFeature(session, views),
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
function layeredScene(world: World, _: SpritePool, checker: number): void {
  world.insertResource(SortingLayers, [
    { name: "ground", axis: [0, -1, 0] },
    { name: "ui", axis: [0, 0, 1] },
  ]);
  const ground = (order = 0): Init<typeof Sorting> => [Sorting, { layer: 0, order }];
  const quad = (
    color: [number, number, number, number],
    size = 2,
    flags = 0,
  ): Init<typeof Sprite> => [Sprite, { color, size: [size, size], flags }];
  world.spawn(quad([0, 0, 1, 1]), at(0.5, -0.5), ground());
  world.spawn(quad([1, 0, 0, 1]), at(-0.5, 0.5), ground());
  world.spawn(quad([1, 1, 1, 1]), at(100, 0.2), ground());
  world.spawn(quad([0, 1, 0, 1]), at(0, 0), ground());
  world.spawn(quad([1, 1, 0, 1]), at(-0.8, -0.8), ground(-1));
  world.spawn(quad([0.5, 0, 0.5, 0.5], 1.5), at(-2, -2), ground());
  world.spawn(quad([0.5, 0.5, 0.5, 1], 1.5, 4), at(1, -1.8), ground());
  world.spawn([Sprite, { texture: checker, size: [1.5, 1.5] }], at(1.5, 1.5, -5), [
    Sorting,
    { layer: 1, order: 0 },
  ]);
}

test("icicle.2d interleaves Sorting Layers and y order, blending premultiplied and additive Sprites in one draw", async () => {
  const { image, draws } = await render2d("T1", layeredScene);
  const result = await expectGolden(
    image,
    fileURLToPath(new URL("golden/render-2d-layers.png", import.meta.url)),
    { threshold: 2 / 255 },
  );
  expect(result.status).toMatch(/match|updated/);
  expect(draws).toBe(1);
});

test("forced T0 draws what T1 draws, segment by segment, across more Sprites than one workgroup culls at once", async () => {
  // 300 Sprites in a 20x15 grid, half of it off screen, in runs of two Draw Buckets.
  const grid = (world: World, pool: SpritePool) => {
    pool.drawBucket = (material) => material;
    for (let i = 0; i < 300; i++) {
      const [x, y] = [(i % 20) * 0.5 - 3, Math.floor(i / 20) * 0.5 - 3];
      const color: [number, number, number, number] = [x / 6 + 0.5, y / 6 + 0.5, (i % 7) / 7, 0.75];
      const material = Math.floor(i / 40) % 2;
      world.spawn([Sprite, { color, size: [0.6, 0.6], material }], at(x, y, i));
    }
  };
  const t1 = await render2d("T1", grid);
  const t0 = await render2d("T0", grid);
  expect([t0.draws, t1.draws]).toEqual([8, 8]);
  const colors = new Set(new Uint32Array(t1.image.data.buffer));
  expect(colors.size).toBeGreaterThan(100);
  expect(compareImages(t0.image, t1.image, { threshold: 1 / 255, ratio: 0 }).match).toBe(true);
});
