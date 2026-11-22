import {
  createApp,
  type Entity,
  type Host,
  Transform,
  TransformPlugin,
  transform2d,
  type World,
  worldHash,
} from "@icicle-engine/core";
import { Collider, Collider2D, RigidBody, RigidBody2D } from "@icicle-engine/physics";
import { expect, test } from "vitest";
import { JoltPhysicsPlugin } from "./index.ts";

const plain: Host = { sharedMemory: false, threads: true, canBlock: true, coreBudget: 8 };

async function started() {
  const app = createApp({ host: plain, plugins: [TransformPlugin, JoltPhysicsPlugin] });
  await app.start();
  return app;
}

/** A static 2D ground whose top is y = 0. */
const ground2d = (world: World): Entity =>
  world.spawn(
    [Transform, transform2d(0, -0.5)],
    [RigidBody2D, { kind: "static" }],
    [Collider2D, { shape: "box", halfExtents: [20, 0.5] }],
  );

/** A dynamic unit 2D box at (x, y) whose Transform sits at depth z. */
const box2d = (world: World, x: number, y: number, z: number, angle = 0): Entity =>
  world.spawn(
    [Transform, { ...transform2d(x, y, angle), translation: [x, y, z] }],
    [RigidBody2D, { kind: "dynamic" }],
    [Collider2D, { shape: "box" }],
  );

test("2D boxes at different depths stack on each other, keep their z bit for bit and turn only about Z", async () => {
  const app = await started();
  ground2d(app.world);
  const stack = [0, -3, 2].map((z, i) => box2d(app.world, 0, 0.5 + i * 1.05, z));
  const tumbling = box2d(app.world, 6, 3, -1.7, 1);
  for (let i = 0; i < 600; i++) app.step(1 / 60);

  stack.forEach((box, i) => {
    const { translation, rotation } = app.world.get(box, Transform) as Transform;
    expect(translation[1]).toBeCloseTo(0.5 + i, 1);
    expect(Object.is(translation[2], [0, -3, 2][i])).toBe(true);
    expect([rotation[0], rotation[1]]).toEqual([0, 0]);
  });
  const { translation, rotation } = app.world.get(tumbling, Transform) as Transform;
  expect(translation[2]).toBe(Math.fround(-1.7));
  expect([rotation[0], rotation[1]]).toEqual([0, 0]);
  // It fell over onto a side.
  expect(translation[1]).toBeCloseTo(0.5, 1);
  expect(Math.abs(rotation[2])).toBeGreaterThan(0.1);
});

test("a 3D box falls through 2D ground, and a 2D box through 3D ground", async () => {
  const app = await started();
  ground2d(app.world);
  app.world.spawn(
    [Transform, { translation: [30, -0.5, 0] }],
    [RigidBody],
    [Collider, { halfExtents: [5, 0.5, 5] }],
  );
  const box3d = app.world.spawn(
    [Transform, { translation: [0, 2, 0] }],
    [RigidBody, { kind: "dynamic" }],
    [Collider],
  );
  const box = box2d(app.world, 30, 2, 0);
  for (let i = 0; i < 120; i++) app.step(1 / 60);
  expect(app.world.get(box3d, Transform)?.translation[1]).toBeLessThan(-5);
  expect(app.world.get(box, Transform)?.translation[1]).toBeLessThan(-5);
});

test("two runs of a 2D scene give the same World Hash", async () => {
  const run = async () => {
    const app = await started();
    ground2d(app.world);
    for (let i = 0; i < 8; i++) box2d(app.world, (i % 3) * 0.4, 1 + i * 1.1, i - 4, i * 0.3);
    for (let i = 0; i < 240; i++) app.step(1 / 60);
    const { hash } = worldHash(app.world);
    await app.dispose();
    return hash;
  };
  expect(await run()).toBe(await run());
});
