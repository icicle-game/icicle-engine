import {
  createApp,
  type Entity,
  type Host,
  type JsonObject,
  Transform,
  TransformPlugin,
  type World,
  worldHash,
} from "@icicle-engine/core";
import { Collider, RigidBody, Velocity } from "@icicle-engine/physics";
import { expect, test } from "vitest";
import { type JoltPhysics, JoltPhysicsPlugin, JoltWorld } from "./index.ts";

/** A Host with shared memory and threads, as under cross-origin isolation. */
const isolated: Host = { sharedMemory: true, threads: true, canBlock: true, coreBudget: 8 };
/** A Host without shared memory, as without cross-origin isolation. */
const plain: Host = { sharedMemory: false, threads: true, canBlock: true, coreBudget: 8 };

async function started(host: Host, config: JsonObject = {}) {
  const app = createApp({ host, plugins: [TransformPlugin, [JoltPhysicsPlugin, config]] });
  await app.start();
  return app;
}

/** A static ground slab whose top is y = 0, and ten unit boxes falling onto it side by side. */
function boxesOverGround(world: World): Entity[] {
  world.spawn(
    [Transform, { translation: [0, -0.5, 0] }],
    [RigidBody, { kind: "static" }],
    [Collider, { halfExtents: [20, 0.5, 20] }],
  );
  return Array.from({ length: 10 }, (_, i) =>
    world.spawn(
      [Transform, { translation: [i * 1.5 - 7, 2 + i * 0.25, 0] }],
      [RigidBody, { kind: "dynamic" }],
      [Collider],
    ),
  );
}

test.each([
  ["multithread", isolated],
  ["singlethread", plain],
])("ten boxes fall and come to rest on the ground (%s)", async (_, host) => {
  const app = await started(host);
  const boxes = boxesOverGround(app.world);
  for (let i = 0; i < 240; i++) app.step(1 / 60);
  for (const box of boxes) {
    const y = app.world.get(box, Transform)?.translation[1] as number;
    expect(Math.abs(y - 0.5)).toBeLessThan(0.01);
    const { linear } = app.world.get(box, Velocity) as { linear: number[] };
    expect(Math.hypot(...linear)).toBeLessThan(0.05);
  }
  await app.dispose();
});

/** The World Hash after the boxes fall for 240 steps. */
async function fallenHash(host: Host, config: JsonObject = {}): Promise<string> {
  const app = await started(host, config);
  boxesOverGround(app.world);
  for (let i = 0; i < 240; i++) app.step(1 / 60);
  const { hash } = worldHash(app.world);
  await app.dispose();
  return hash;
}

test.each([
  ["multithread", isolated],
  ["singlethread", plain],
])("two runs on the same Host profile give the same World Hash (%s)", async (_, host) => {
  expect(await fallenHash(host)).toBe(await fallenHash(host));
});

test("the multithread build gives the same World Hash with 0, 3 or 15 worker threads", async () => {
  const hashes = [];
  for (const workerThreads of [0, 3, 15])
    hashes.push(await fallenHash(isolated, { workerThreads }));
  expect(hashes[1]).toBe(hashes[0]);
  expect(hashes[2]).toBe(hashes[0]);
});

test("multithread and singlethread builds may differ, which is reported rather than failed", async ({
  annotate,
}) => {
  const multithread = await fallenHash(isolated);
  const singlethread = await fallenHash(plain);
  await annotate(
    multithread === singlethread
      ? `multithread and singlethread World Hashes agree: ${multithread}`
      : `multithread ${multithread} differs from singlethread ${singlethread}`,
  );
});

test("the Host picks the build, and the core budget less two, at most 15, picks the worker threads", async () => {
  const picked = async (host: Host, config: JsonObject = {}) => {
    const app = await started(host, config);
    const { build, workerThreads } = app.world.resource(JoltWorld) as JoltPhysics;
    await app.dispose();
    return [build, workerThreads];
  };
  expect(await picked(isolated)).toEqual(["multithread", 6]);
  expect(await picked({ ...isolated, coreBudget: 32 })).toEqual(["multithread", 15]);
  expect(await picked({ ...isolated, coreBudget: 1 })).toEqual(["multithread", 0]);
  expect(await picked(plain)).toEqual(["singlethread", 0]);
  expect(await picked({ ...isolated, threads: false })).toEqual(["singlethread", 0]);
  expect(await picked(isolated, { build: "singlethread" })).toEqual(["singlethread", 0]);
  expect(await picked(isolated, { workerThreads: 2 })).toEqual(["multithread", 2]);
});
