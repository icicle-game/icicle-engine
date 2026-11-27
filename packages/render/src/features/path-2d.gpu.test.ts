import { createApp, type Entity, Transform } from "@icicle-engine/core";
import { createGpuSession, createRenderGraph, type ViewFeature } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { camera2d, Projection } from "../extract/camera.ts";
import { Pool, Sprite, SpritePlugin, SpritePool } from "../extract/sprites.ts";
import { RenderViews, RenderViewsPlugin } from "../extract/views.ts";
import { unlitShadingModel } from "../forward-plus/shading-models.ts";
import { readMaterial } from "../materials/material.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { createPath2d } from "./path-2d.ts";

test("culling 100000 Sprites packs exactly the visible ones in draw order, with each segment's draw", async () => {
  const count = 100_000;
  const session = await createGpuSession(navigator.gpu, { tier: "T1" });
  const { device } = session;
  const app = createApp({ plugins: [SpritePlugin, RenderViewsPlugin] });
  await app.start();
  const { world } = app;
  const target = device.createTexture({
    size: [64, 64],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT,
  });
  const path = { id: "acme.cull", features: ["icicle.sprite.cull", "acme.readback"] };
  const views: RenderViews = {
    targets: { windows: new Map([["main", target]]), paths: [path] },
    views: [],
  };
  world.insertResource(RenderViews, views);
  // 64 pixels at 10 per meter: the View sees x and y within 3.2 m of the origin.
  const [camera, projection] = camera2d({ path: path.id });
  world.spawn(camera, [Projection, { ...projection[1], pixelsPerUnit: 10 }]);
  const pool = world.resource(SpritePool) as SpritePool;
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
    bindGroup: 1,
  });
  const { materials, features } = createPath2d({
    session,
    pool,
    views,
    pages,
    textures: new TextureTable(),
  });
  const twoSided = materials.add(
    readMaterial({ shadingModel: "icicle.unlit@1", renderState: { doubleSided: true } }, [
      unlitShadingModel,
    ]),
  );

  // Every third Sprite lies far off screen; z, unique per Sprite and within the depth range,
  // shuffles the draw order, and
  // the Materials alternate in runs of 5000 along it.
  const onScreen = new Set<Entity>();
  for (let i = 0; i < count; i++) {
    const order = (i * 104_729) % count;
    const x = i % 3 === 0 ? 50 : ((i * 7919) % 400) / 100 - 2;
    const material = Math.floor(order / 5000) % 2 === 0 ? 0 : twoSided;
    const e = world.spawn(
      [Sprite, { size: [0.5, 0.5], material }],
      [Transform, { translation: [x, 0, order / 1000] }],
    );
    if (x < 3) onScreen.add(e);
  }
  app.step(0);

  const slots = pool.sorted.slots;
  const segments = pool.sorted.segments;
  expect(segments).toHaveLength(20);
  const expected = slots.filter((slot) => onScreen.has(pool.entityOf(slot) as Entity));
  const shown = new Set(expected);
  let before = 0;
  // Per segment: 6 vertices, its visible Sprites, from the visible ones before it.
  const expectedDraws = segments.flatMap(({ first, count }) => {
    const visible = slots.slice(first, first + count).filter((s) => shown.has(s)).length;
    before += visible;
    return [6, visible, 0, before - visible];
  });

  const visibleBytes = 4 * count;
  const drawBytes = 16 * segments.length;
  const readback = device.createBuffer({
    size: visibleBytes + drawBytes,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const readbackFeature: ViewFeature = {
    id: "acme.readback",
    setup(graph) {
      const visible = graph.published("icicle.visibleSprites");
      const draws = graph.published("icicle.spriteDraws");
      const out = graph.importBuffer("readback", readback);
      graph.output(out);
      graph.copyPass(
        "readback",
        {
          reads: [
            [visible, "copy-src"],
            [draws, "copy-src"],
          ],
          writes: [[out, "copy-dst"]],
        },
        (encoder, r) => {
          encoder.copyBufferToBuffer(r.buffer(visible), 0, r.buffer(out), 0, visibleBytes);
          encoder.copyBufferToBuffer(r.buffer(draws), 0, r.buffer(out), visibleBytes, drawBytes);
        },
      );
    },
  };
  const graph = createRenderGraph(session, { features: [...features, readbackFeature] });
  graph.render(views.views);
  await session.pipelines.ready();
  graph.render(views.views);
  await readback.mapAsync(GPUMapMode.READ);
  const words = new Uint32Array(readback.getMappedRange().slice(0));

  expect([...words.subarray(0, expected.length)]).toEqual(expected);
  expect([...words.subarray(count)]).toEqual(expectedDraws);
  await app.dispose();
  device.destroy();
}, 60_000);

test("createPath2d rejects a Shading Model that declares its own binding", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
    bindGroup: 1,
  });
  const boundLibrary = {
    name: "acme_bound",
    edition: "2026_pre" as const,
    modules: { "./bound.wesl": "@group(3) @binding(0) var<uniform> extra: vec4f;" },
  };
  const withBinding = {
    ...unlitShadingModel,
    id: "acme.bound",
    shader: { library: boundLibrary, module: "acme_bound::bound" },
  };
  try {
    expect(() =>
      createPath2d({
        session,
        pool: new Pool(),
        views: { views: [] },
        pages,
        textures: new TextureTable(),
        models: [withBinding],
      }),
    ).toThrow(/acme\.bound declares a binding in acme_bound::bound/);
  } finally {
    session.device.destroy();
  }
});
