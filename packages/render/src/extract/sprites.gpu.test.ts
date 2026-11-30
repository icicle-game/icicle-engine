import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  SceneId,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { readWords as read } from "../test/decode.ts";
import { camera2d } from "./camera.ts";
import { RenderPlugins } from "./render-plugins.ts";
import { Sprite, SpritePlugin, SpritePool } from "./sprites.ts";

test("upload sends the changed records, and the sorted slots and segments only when they change", async () => {
  const session = await createGpuSession(navigator.gpu);
  const app = createApp({ plugins: [SpritePlugin] });
  await app.start();
  const { world } = app;
  const pool = world.resource(SpritePool) as SpritePool;
  pool.drawBucket = (material) => material;
  const at = (z: number, material: number) =>
    world.spawn([Sprite, { material }], [Transform, { translation: [0, 0, z] }]);
  const [a, b, c] = [at(3, 0), at(1, 0), at(2, 1)];
  app.step(0);
  const slot = (e: number) => pool.slotOf(e) as number;

  const first = pool.upload(session);
  const recordWords = pool.records.length / 3;
  expect(await read(session, first.records, 3 * recordWords)).toEqual([...pool.records]);
  expect(await read(session, first.sorted, 3)).toEqual([slot(b), slot(c), slot(a)]);
  // Each segment is its first sorted index and its count.
  expect(await read(session, first.segments, 6)).toEqual([0, 1, 1, 1, 2, 1]);

  const writes = vi.spyOn(session.device.queue, "writeBuffer");
  app.step(0);
  expect(pool.upload(session)).toEqual(first);
  expect(writes).not.toHaveBeenCalled();

  // A tint changes one record and leaves the order alone.
  world.insert(a, Sprite, { color: [1, 0, 0, 1] });
  app.step(0);
  pool.upload(session);
  expect(
    writes.mock.calls.map((call) => [call[0], call[1], (call[2] as Uint32Array).length]),
  ).toEqual([[first.records, 4 * recordWords * slot(a), recordWords]]);
  writes.mockClear();

  // Moving `a` to the back re-sorts it into the first segment.
  world.insert(a, Transform, { translation: [0, 0, 0] });
  app.step(0);
  const moved = pool.upload(session);
  expect(writes.mock.calls.map((call) => call[0])).toEqual([
    moved.records,
    moved.sorted,
    moved.segments,
  ]);
  expect(await read(session, moved.sorted, 3)).toEqual([slot(a), slot(b), slot(c)]);
  expect(await read(session, moved.segments, 4)).toEqual([0, 2, 2, 1]);
  session.device.destroy();
});

test("the records' buffer grows no bigger than the device allows a storage buffer, though the pool would double", async () => {
  const session = await createGpuSession(navigator.gpu);
  const app = createApp({ plugins: [SpritePlugin] });
  await app.start();
  const pool = app.world.resource(SpritePool) as SpritePool;
  const spawn = () => void app.world.spawn([Sprite, {}], [Transform, {}]);
  for (let i = 0; i < 2; i++) spawn();
  app.step(0);
  // Room for 3 records, so the pool of 2 cannot double for the third.
  const bytes = 4 * (pool.records.length / 2);
  const limits = { maxStorageBufferBindingSize: 3 * bytes, maxBufferSize: 3 * bytes };
  const tight = { ...session, device: { limits, queue: session.device.queue } } as typeof session;
  const two = pool.upload(tight).records;
  spawn();
  app.step(0);
  const { records } = pool.upload(tight);
  expect(records).not.toBe(two);
  expect(records.size).toBe(3 * bytes);
  expect(await read(session, records, pool.records.length)).toEqual([...pool.records]);
  spawn();
  app.step(0);
  expect(() => pool.upload(tight)).toThrow(
    `The Sprite Pool needs ${4 * bytes} bytes, more than the ${3 * bytes} the device allows a storage buffer.`,
  );
  session.device.destroy();
});

/** An App with every render Plugin and one 2D Camera. */
async function start() {
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async () => {},
    },
    configure: { "icicle.render": { width: 8, height: 8 } },
  });
  await app.start();
  app.world.spawn(...camera2d());
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("a 2D Render Path given motion vectors and upscaling runs them after its Sprites, and draws", async () => {
  const { app, client } = await start();
  const { features } = await client.call("render.get_path", { id: "icicle.2d" });
  await client.call("render.set_path", {
    id: "icicle.2d",
    features: [...features, "icicle.motion_vectors", "icicle.upscale"],
    options: { motionVectors: true },
  });
  app.step(1 / 60);
  const { views } = await client.call("render.graph_snapshot");
  const ran = views[0]?.features ?? [];
  const drawing = [
    "icicle.transparent2d",
    "icicle.motion_vectors",
    "icicle.upscale",
    "icicle.tonemap",
  ];
  expect(ran.filter((f) => drawing.includes(f))).toEqual(drawing);
  await app.dispose();
});

test("render.pick on a Sprite of the 2D Render Path returns its Entity and no point, as the View has no depth", async () => {
  const { app, client } = await start();
  const hero = app.world.spawn([Sprite, { size: [1, 1] }], [Transform, {}], [SceneId, "hero"]);
  await app.assets.settled();
  app.step(1 / 60);

  expect(await client.call("render.pick", { x: 4, y: 4 })).toEqual({
    entity: hero,
    sceneId: "hero",
  });
  await app.dispose();
});
