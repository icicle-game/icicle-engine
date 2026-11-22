import {
  createApp,
  type Entity,
  type Host,
  Transform,
  TransformPlugin,
  type World,
} from "@icicle-engine/core";
import { Collider, PhysicsQueries, RigidBody } from "@icicle-engine/physics";
import { expect, test } from "vitest";
import { JoltPhysicsPlugin } from "./index.ts";

const plain: Host = { sharedMemory: false, threads: true, canBlock: true, coreBudget: 8 };

async function started() {
  const app = createApp({ host: plain, plugins: [TransformPlugin, JoltPhysicsPlugin] });
  await app.start();
  return app;
}

/** A static unit box at `at`. */
const box = (world: World, at: [number, number, number], layers = 1): Entity =>
  world.spawn([Transform, { translation: at }], [RigidBody], [Collider, { layers }]);

const queries = (world: World): PhysicsQueries => world.resource(PhysicsQueries) as PhysicsQueries;

test("a raycast hits the nearest box its filter lets through", async () => {
  const app = await started();
  const near = box(app.world, [0, 0, -3]);
  const far = box(app.world, [0, 0, -6], 0b10);
  app.step(1 / 60);
  const pq = queries(app.world);

  const hit = pq.raycast([0, 0, 0], [0, 0, -2], 50);
  expect(hit?.entity).toBe(near);
  expect(hit?.distance).toBeCloseTo(2.5, 4);
  expect(hit?.point.map((x) => +x.toFixed(4))).toEqual([0, 0, -2.5]);
  expect(hit?.normal.map((x) => Math.round(x))).toEqual([0, 0, 1]);

  expect(pq.raycast([0, 0, 0], [0, 0, -1], 50, { mask: 0b10 })?.entity).toBe(far);
  expect(pq.raycast([0, 0, 0], [0, 0, -1], 50, { mask: ~0, exclude: [near] })?.entity).toBe(far);
  expect(pq.raycast([0, 0, 0], [0, 0, -1], 2)).toBeNull();
  expect(pq.raycast([0, 0, 0], [0, 0, 1], 50)).toBeNull();
  expect(pq.raycastAll([0, 0, 0], [0, 0, -1], 50).map((h) => [h.entity, h.distance])).toEqual([
    [near, expect.closeTo(2.5, 4)],
    [far, expect.closeTo(5.5, 4)],
  ]);
});

test("a raycast that hits two boxes at the same distance gives the lower Entity", async () => {
  const app = await started();
  // The lower Entity gets its body second, so Jolt knows the higher one first.
  const lower = app.world.spawn([Transform, { translation: [0, 0, -3] }]);
  const higher = box(app.world, [0, 0, -3]);
  app.step(1 / 60);
  app.world.insert(lower, RigidBody);
  app.world.insert(lower, Collider);
  app.step(1 / 60);
  const pq = queries(app.world);
  expect(pq.raycast([0, 0, 0], [0, 0, -1], 50)?.entity).toBe(lower);
  expect(pq.raycastAll([0, 0, 0], [0, 0, -1], 50).map((h) => h.entity)).toEqual([lower, higher]);
});

test("overlap and point queries give every box they touch, in Entity order", async () => {
  const app = await started();
  const boxes = [0, 1.5, 3, 10].map((x) => box(app.world, [x, 0, 0]));
  app.step(1 / 60);
  const pq = queries(app.world);
  const rotation = [0, 0, 0, 1] as const;
  expect(
    pq.overlap({ shape: "box", halfExtents: [2, 1, 1] }, { translation: [1.5, 0, 0], rotation }),
  ).toEqual(boxes.slice(0, 3));
  expect(
    pq.overlap({ shape: "sphere", radius: 0.2 }, { translation: [5, 0, 0], rotation }),
  ).toEqual([]);
  expect(pq.pointQuery([10.2, 0.3, 0])).toEqual([boxes[3]]);
  expect(pq.pointQuery([1.5, 0, 0], { mask: 0 })).toEqual([]);
});

test("a shape cast gives the first box the shape sweeps into", async () => {
  const app = await started();
  box(app.world, [0, -4, 0]);
  const top = box(app.world, [0, -2, 0]);
  app.step(1 / 60);
  const hit = queries(app.world).shapeCast(
    { shape: "sphere", radius: 0.5 },
    { translation: [0, 0, 0], rotation: [0, 0, 0, 1] },
    [0, -1, 0],
    10,
  );
  expect(hit?.entity).toBe(top);
  expect(hit?.distance).toBeCloseTo(1, 2);
  expect(hit?.normal.map((x) => Math.round(x))).toEqual([0, 1, 0]);
});
