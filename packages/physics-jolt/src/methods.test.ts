import {
  createApp,
  createInspectionClient,
  type Host,
  InspectionPlugin,
  serveInspection,
  Transform,
  TransformPlugin,
} from "@icicle-engine/core";
import { Collider, PhysicsHandle, PhysicsJoint, RigidBody } from "@icicle-engine/physics";
import { expect, test } from "vitest";
import { JoltPhysicsPlugin } from "./index.ts";

const plain: Host = { sharedMemory: false, threads: true, canBlock: true, coreBudget: 8 };

test("physics methods query and describe the Jolt Physics World", async () => {
  const app = createApp({
    host: plain,
    plugins: [InspectionPlugin, TransformPlugin, JoltPhysicsPlugin],
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const ground = app.world.spawn(
    [Transform, { translation: [0, -0.5, 0] }],
    [RigidBody],
    [Collider, { halfExtents: [5, 0.5, 5] }],
  );
  const box = app.world.spawn(
    [Transform, { translation: [0, 3, 0] }],
    [RigidBody, { kind: "dynamic", mass: 2 }],
    [Collider],
  );
  app.step(1 / 60);

  const down = { direction: [0, -1, 0], maxDistance: 20 };
  expect(await client.call("physics.raycast", { origin: [0, 10, 0], ...down, all: true })).toEqual({
    hits: [
      expect.objectContaining({ entity: box }),
      expect.objectContaining({ entity: ground, distance: expect.closeTo(10, 4) }),
    ],
  });
  expect(
    await client.call("physics.shape_cast", {
      shape: { shape: "sphere", radius: 0.5 },
      pose: { translation: [3, 10, 0] },
      ...down,
    }),
  ).toEqual({ hits: [expect.objectContaining({ entity: ground, normal: [0, 1, 0] })] });
  expect(
    await client.call("physics.overlap", {
      shape: { shape: "box", halfExtents: [1, 4, 1] },
      pose: { translation: [0, 0, 0] },
    }),
  ).toEqual({ entities: [ground, box] });
  expect(await client.call("physics.point_query", { point: [0, -0.5, 0] })).toEqual({
    entities: [ground],
  });
  expect(await client.call("physics.point_query", { point: [50, 50, 50] })).toEqual({
    entities: [],
  });

  const body = await client.call("physics.body", { entity: box });
  expect(body).toMatchObject({
    entity: box,
    handle: app.world.get(box, PhysicsHandle)?.handle,
    sleeping: false,
    mass: expect.closeTo(2, 4),
  });
  expect(body.translation[1]).toBeLessThan(3);
  expect(await client.call("physics.stats")).toEqual({
    bodies: 2,
    activeBodies: 1,
    contacts: 0,
    characters: 0,
    joints: 0,
    droppedEvents: 0,
    heapBytes: expect.any(Number),
    build: "singlethread",
    workerThreads: 0,
  });

  app.world.spawn([PhysicsJoint, { kind: "fixed", bodyA: ground, bodyB: box }]);
  app.step(1 / 60);
  expect((await client.call("physics.stats")).joints).toBe(1);
  await expect(client.call("physics.body", { entity: 999 })).rejects.toMatchObject({
    kind: "icicle.no_entity",
    path: "entity",
  });
  await app.dispose();
});

test("physics methods refuse Edit Mode with icicle.bad_state under Jolt", async () => {
  const app = createApp({
    mode: "edit",
    host: plain,
    plugins: [InspectionPlugin, TransformPlugin, JoltPhysicsPlugin],
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await expect(client.call("physics.stats")).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
  await expect(client.call("physics.body", { entity: 0 })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
  await expect(
    client.call("physics.raycast", { origin: [0, 1, 0], direction: [0, -1, 0], maxDistance: 10 }),
  ).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
  await expect(client.call("physics.point_query", { point: [0, 0, 0] })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
  await app.dispose();
});
