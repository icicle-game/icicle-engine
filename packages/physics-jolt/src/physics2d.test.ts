import {
  angle2d,
  createApp,
  type Entity,
  type Host,
  Transform,
  TransformPlugin,
  transform2d,
  type World,
  worldHash,
} from "@icicle-engine/core";
import {
  Collider,
  Collider2D,
  ExternalForce2D,
  ExternalImpulse2D,
  Gravity,
  PhysicsHandle,
  RigidBody,
  RigidBody2D,
  Velocity2D,
} from "@icicle-engine/physics";
import { expect, test } from "vitest";
import { type JoltPhysics, JoltPhysicsPlugin, JoltWorld } from "./index.ts";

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

test("2D impulses, forces and velocities act in the plane and write back as Velocity2D", async () => {
  const app = await started();
  app.world.insertResource(Gravity, { value: [0, 0, 0] });
  const body = { kind: "dynamic", mass: 2, linearDamping: 0, angularDamping: 0 } as const;
  const pushed = app.world.spawn(
    [Transform, transform2d(0, 0)],
    [RigidBody2D, body],
    [Collider2D],
    [ExternalImpulse2D, { linear: [4, 0], angular: 0 }],
  );
  const pulled = app.world.spawn(
    [Transform, transform2d(0, 5)],
    [RigidBody2D, body],
    [Collider2D],
    [ExternalForce2D, { force: [0, 4] }],
  );
  const spun = app.world.spawn([Transform, transform2d(0, -5)], [RigidBody2D, body], [Collider2D]);
  app.step(1 / 60);
  app.world.insert(spun, Velocity2D, { linear: [0, 0], angular: 3 });
  app.step(1 / 60);
  expect(app.world.get(pushed, Velocity2D)?.linear[0]).toBeCloseTo(2, 4);
  expect(app.world.get(pushed, ExternalImpulse2D)).toEqual({ linear: [0, 0], angular: 0 });
  for (let i = 0; i < 58; i++) app.step(1 / 60);
  expect(app.world.get(pushed, Velocity2D)?.linear[0]).toBeCloseTo(2, 4);
  expect(app.world.get(pulled, Velocity2D)?.linear[1]).toBeCloseTo(2, 4);
  expect(app.world.get(spun, Velocity2D)?.angular).toBeCloseTo(3, 4);
  expect(angle2d(app.world.get(spun, Transform) as Transform)).toBeCloseTo(2.95, 1);
});

test("a kinematic 2D body follows its Transform, and a Teleport moves a 2D body in x and y", async () => {
  const app = await started();
  const platform = app.world.spawn(
    [Transform, { translation: [0, 0, 4], rotation: [0, 0, 0, 1] }],
    [RigidBody2D, { kind: "kinematic" }],
    [Collider2D, { shape: "box" }],
  );
  const box = box2d(app.world, 5, 0, -2);
  app.step(1 / 60);
  app.world.insert(platform, Transform, { translation: [1, 0, 4] });
  app.world.insert(box, Transform, { ...transform2d(8, 3), translation: [8, 3, -2] });
  app.step(1 / 60);
  expect(app.world.get(platform, Transform)?.translation).toEqual([1, 0, 4]);
  expect(app.world.get(platform, Velocity2D)?.linear[0]).toBeCloseTo(60, 3);
  const [x, y, z] = (app.world.get(box, Transform) as Transform).translation;
  expect([x, z]).toEqual([8, -2]);
  expect(y).toBeCloseTo(3, 1);
});

test("a polygon Collider2D rests on its flat side; one with too few corners gets no body", async () => {
  const app = await started();
  ground2d(app.world);
  const triangle = app.world.spawn(
    [Transform, transform2d(0, 2)],
    [RigidBody2D, { kind: "dynamic" }],
    [
      Collider2D,
      {
        shape: "polygon",
        vertices: [
          [-1, 0],
          [1, 0],
          [0, 1],
          [9, 9],
          [0, 0],
          [0, 0],
          [0, 0],
          [0, 0],
        ],
        vertexCount: 3,
      },
    ],
  );
  const line = app.world.spawn(
    [Transform, transform2d(5, 2)],
    [RigidBody2D, { kind: "dynamic" }],
    [
      Collider2D,
      {
        shape: "polygon",
        vertices: [
          [0, 0],
          [1, 0],
          [0, 0],
          [0, 0],
          [0, 0],
          [0, 0],
          [0, 0],
          [0, 0],
        ],
        vertexCount: 2,
      },
    ],
  );
  for (let i = 0; i < 180; i++) app.step(1 / 60);
  expect(app.world.get(triangle, Transform)?.translation[1]).toBeCloseTo(0, 1);
  expect(app.world.get(line, PhysicsHandle)?.handle).toBe(2 ** 32 - 1);
  expect(app.log.read({ level: "warn" }).records.map((r) => r.data)).toEqual([{ entity: line }]);
});

test("despawning a 2D Rigid Body, or taking its Collider2D away, removes its body", async () => {
  const app = await started();
  const { physicsSystem } = app.world.resource(JoltWorld) as JoltPhysics;
  const [first, second] = [0, 1].map((i) => box2d(app.world, i * 2, 0, 0));
  app.step(1 / 60);
  expect(physicsSystem.GetNumBodies()).toBe(2);
  app.world.despawn(first as Entity);
  app.world.remove(second as Entity, Collider2D);
  app.step(1 / 60);
  expect(physicsSystem.GetNumBodies()).toBe(0);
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
