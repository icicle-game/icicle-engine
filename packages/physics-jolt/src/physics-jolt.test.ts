import { once } from "node:events";
import { Worker } from "node:worker_threads";
import {
  ChildOf,
  createApp,
  type Entity,
  GlobalTransform,
  type Host,
  type JsonObject,
  Transform,
  TransformPlugin,
  type World,
  worldHash,
} from "@icicle-engine/core";
import {
  Collider,
  Collider2D,
  ColliderFlags,
  ExternalForce,
  ExternalImpulse,
  Gravity,
  PhysicsHandle,
  PhysicsQueries,
  RigidBody,
  RigidBody2D,
  Velocity,
  Velocity2D,
} from "@icicle-engine/physics";
import { expect, test } from "vitest";
import { fall } from "./fall.fixture.ts";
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
  ...(typeof Bun === "undefined" ? ([["multithread", isolated]] as const) : []),
  ["singlethread", plain] as const,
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

test.each([
  ...(typeof Bun === "undefined" ? ([["multithread", isolated]] as const) : []),
  ["singlethread", plain] as const,
])("a box that falls asleep keeps the pose and rest of its last step (%s)", async (_, host) => {
  const app = await started(host);
  const boxes = boxesOverGround(app.world);
  for (let i = 0; i < 240; i++) app.step(1 / 60);
  const { jolt, bodyInterface } = app.world.resource(JoltWorld) as JoltPhysics;
  for (const box of boxes) {
    expect(awake(app.world, box)).toBe(false);
    const id = new jolt.BodyID(app.world.get(box, PhysicsHandle)?.handle as number);
    const p = bodyInterface.GetPosition(id);
    jolt.destroy(id);
    expect(app.world.get(box, Transform)?.translation).toEqual(
      [p.GetX(), p.GetY(), p.GetZ()].map(Math.fround),
    );
    expect(app.world.get(box, Velocity)).toEqual({ linear: [0, 0, 0], angular: [0, 0, 0] });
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
  ...(typeof Bun === "undefined" ? ([["multithread", isolated]] as const) : []),
  ["singlethread", plain] as const,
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

test("multithread and singlethread builds may differ, which is reported rather than failed", async (ctx) => {
  if (typeof Bun !== "undefined") return;
  const annotate = ctx?.annotate;
  const multithread = await fallenHash(isolated);
  const singlethread = await fallenHash(plain);
  await annotate(
    multithread === singlethread
      ? `multithread and singlethread World Hashes agree: ${multithread}`
      : `multithread ${multithread} differs from singlethread ${singlethread}`,
  );
});

test("the Host picks the build, and the core budget less two, at most 15, picks the worker threads", async () => {
  if (typeof Bun !== "undefined") return;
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

test("an App started after another disposes reuses its Jolt instance, while Apps alive together get their own", async () => {
  const jolt = (app: { world: World }) => (app.world.resource(JoltWorld) as JoltPhysics).jolt;
  const first = await started(isolated);
  const second = await started(isolated);
  // Identity only: a diff of two Jolt modules exhausts the heap.
  expect(jolt(second) === jolt(first)).toBe(false);
  const firstJolt = jolt(first);
  await first.dispose();
  const third = await started(isolated);
  expect(jolt(third) === firstJolt).toBe(true);
  await second.dispose();
  await third.dispose();
});

/** Whether the Physics World is simulating the Entity's body rather than letting it sleep. */
function awake(world: World, e: Entity): boolean {
  const { jolt, bodyInterface } = world.resource(JoltWorld) as JoltPhysics;
  const id = new jolt.BodyID(world.get(e, PhysicsHandle)?.handle as number);
  const active = bodyInterface.IsActive(id);
  jolt.destroy(id);
  return active;
}

test("a Teleport moves a sleeping box at the next step and wakes no other box in its Chunk", async () => {
  const app = await started(isolated);
  const { world } = app;
  const boxes = boxesOverGround(world);
  for (let i = 0; i < 240; i++) app.step(1 / 60);
  expect(boxes.filter((b) => awake(world, b))).toEqual([]);
  const before = boxes.map((b) => world.get(b, Transform));

  const moved = boxes[3] as Entity;
  world.insert(moved, Transform, { translation: [0, 5, 10] });
  app.step(1 / 60);

  const [x, y, z] = (world.get(moved, Transform) as Transform).translation;
  expect([x, z]).toEqual([0, 10]);
  expect(y).toBeCloseTo(5, 1);
  expect(boxes.filter((b) => awake(world, b))).toEqual([moved]);
  boxes.forEach((b, i) => {
    if (b !== moved) expect(world.get(b, Transform)).toEqual(before[i]);
  });
});

test("a Velocity that gameplay sets on a sleeping box applies at the next step", async () => {
  const app = await started(plain);
  const boxes = boxesOverGround(app.world);
  for (let i = 0; i < 240; i++) app.step(1 / 60);
  const box = boxes[0] as Entity;
  const y = app.world.get(box, Transform)?.translation[1] as number;

  app.world.insert(box, Velocity, { linear: [0, 5, 0] });
  app.step(1 / 60);
  expect(awake(app.world, box)).toBe(true);
  expect((app.world.get(box, Transform)?.translation[1] as number) - y).toBeCloseTo(5 / 60, 2);
});

test("a kinematic body follows its Transform, which the Physics World never writes", async () => {
  const app = await started(plain);
  const platform = app.world.spawn(
    [Transform, { translation: [0, 0, 0] }],
    [RigidBody, { kind: "kinematic" }],
    [Collider],
  );
  app.step(1 / 60);
  app.world.insert(platform, Transform, { translation: [1, 0, 0] });
  app.step(1 / 60);
  expect(app.world.get(platform, Transform)?.translation).toEqual([1, 0, 0]);
  expect(app.world.get(platform, Velocity)?.linear[0]).toBeCloseTo(60, 3);

  app.step(1 / 60);
  expect(app.world.get(platform, Transform)?.translation).toEqual([1, 0, 0]);
  expect(app.world.get(platform, Velocity)?.linear).toEqual([0, 0, 0]);
});

test("an ExternalImpulse applies once and clears; an ExternalForce applies every step", async () => {
  const app = await started(plain);
  app.world.insertResource(Gravity, { value: [0, 0, 0] });
  const pushed = app.world.spawn(
    [Transform],
    [RigidBody, { kind: "dynamic", mass: 2, linearDamping: 0 }],
    [Collider],
    [ExternalImpulse, { linear: [4, 0, 0] }],
  );
  const pulled = app.world.spawn(
    [Transform, { translation: [0, 0, 5] }],
    [RigidBody, { kind: "dynamic", mass: 2, linearDamping: 0 }],
    [Collider],
    [ExternalForce, { force: [0, 0, 4] }],
  );
  app.step(1 / 60);
  expect(app.world.get(pushed, Velocity)?.linear[0]).toBeCloseTo(2, 4);
  expect(app.world.get(pushed, ExternalImpulse)?.linear).toEqual([0, 0, 0]);
  for (let i = 0; i < 59; i++) app.step(1 / 60);
  expect(app.world.get(pushed, Velocity)?.linear[0]).toBeCloseTo(2, 4);
  expect(app.world.get(pulled, Velocity)?.linear[2]).toBeCloseTo(2, 4);
});

test("at 144 frames per second, bodies spawned or despawned between fixed updates are still built and removed", async () => {
  const app = await started(plain);
  const { physicsSystem } = app.world.resource(JoltWorld) as JoltPhysics;
  const boxes = boxesOverGround(app.world);
  for (let i = 0; i < 6; i++) app.step(1 / 144);
  expect(physicsSystem.GetNumBodies()).toBe(11);
  for (const box of boxes) app.world.despawn(box);
  for (let i = 0; i < 6; i++) app.step(1 / 144);
  expect(physicsSystem.GetNumBodies()).toBe(1);
});

test("despawning a Rigid Body, or taking its Collider away, removes its body", async () => {
  const app = await started(plain);
  const boxes = boxesOverGround(app.world);
  app.step(1 / 60);
  const { physicsSystem, entityOf } = app.world.resource(JoltWorld) as JoltPhysics;
  const [first, second] = boxes as [Entity, Entity];
  const handle = app.world.get(first, PhysicsHandle)?.handle as number;
  expect(entityOf(handle)).toBe(first);
  expect(physicsSystem.GetNumBodies()).toBe(11);

  app.world.despawn(first);
  app.world.remove(second, Collider);
  app.step(1 / 60);
  expect(entityOf(handle)).toBeUndefined();
  expect(app.world.get(second, PhysicsHandle)?.handle).toBe(2 ** 32 - 1);
  expect(physicsSystem.GetNumBodies()).toBe(9);
});

type Structure = (world: World, e: Entity) => void;
const outer = (world: World) => world.spawn([Transform, { translation: [0, 0, 4] }]);

test.each<[string, Structure, Structure]>([
  ["a Transform", (w, e) => w.insert(e, Transform), (w, e) => w.remove(e, Transform)],
  ["a Collider", (w, e) => w.insert(e, Collider), (w, e) => w.remove(e, Collider)],
  ["a Collider2D", (w, e) => w.insert(e, Collider2D), (w, e) => w.remove(e, Collider2D)],
  ["a Velocity", (w, e) => w.insert(e, Velocity), (w, e) => w.remove(e, Velocity)],
  ["a Velocity2D", (w, e) => w.insert(e, Velocity2D), (w, e) => w.remove(e, Velocity2D)],
  [
    "no parent",
    (w, e) => w.remove(e, ChildOf),
    (w, e) => w.insert(e, ChildOf, { parent: outer(w) }),
  ],
])(
  "a Rigid Body has a body while it has %s, whenever it gains or loses it",
  async (what, gain, lose) => {
    const app = await started(plain);
    const { world } = app;
    const { physicsSystem } = world.resource(JoltWorld) as JoltPhysics;
    const box = () =>
      what.endsWith("2D")
        ? world.spawn([Transform], [RigidBody2D, { kind: "dynamic" }], [Collider2D])
        : world.spawn([Transform], [RigidBody, { kind: "dynamic" }], [Collider]);
    const [body, other] = [box(), box()];
    for (let round = 0; round < 2; round++) {
      lose(world, body);
      app.step(1 / 60);
      expect(world.get(body, PhysicsHandle)?.handle).toBe(2 ** 32 - 1);
      expect(physicsSystem.GetNumBodies()).toBe(1);
      gain(world, body);
      app.step(1 / 60);
      expect(world.get(body, PhysicsHandle)?.handle).not.toBe(2 ** 32 - 1);
      expect(physicsSystem.GetNumBodies()).toBe(2);
    }
    expect(world.get(other, PhysicsHandle)?.handle).not.toBe(2 ** 32 - 1);
    await app.dispose();
  },
);

test.each<[string, Structure, Structure]>([
  [
    "RigidBody",
    (w, e) => w.insert(e, RigidBody, { kind: "dynamic" }),
    (w, e) => w.remove(e, RigidBody),
  ],
  [
    "RigidBody2D",
    (w, e) => w.insert(e, RigidBody2D, { kind: "dynamic" }),
    (w, e) => w.remove(e, RigidBody2D),
  ],
])(
  "a %s taken away and added again before the next Step has its PhysicsHandle name its body",
  async (_, gain, lose) => {
    const app = await started(plain);
    const { world } = app;
    const e = world.spawn([Transform], [Collider], [Collider2D]);
    gain(world, e);
    app.step(1 / 60);
    lose(world, e);
    world.remove(e, PhysicsHandle);
    gain(world, e);
    expect(world.get(e, PhysicsHandle)?.handle).toBe(2 ** 32 - 1);
    app.step(1 / 60);
    const queries = world.resource(PhysicsQueries) as PhysicsQueries;
    const { entityOf, physicsSystem } = world.resource(JoltWorld) as JoltPhysics;
    const handle = world.get(e, PhysicsHandle)?.handle as number;
    expect(handle).toBe(queries.body(e)?.handle);
    expect(entityOf(handle)).toBe(e);
    expect(physicsSystem.GetNumBodies()).toBe(1);
    await app.dispose();
  },
);

test("a Rigid Body that gains a parent loses its body with one warning and is shown where its parent puts it", async () => {
  const app = await started(plain);
  const { world } = app;
  const body = world.spawn(
    [Transform, { translation: [0, 1, 0] }],
    [RigidBody, { kind: "dynamic", gravityScale: 0 }],
    [Collider],
  );
  app.step(1 / 60);
  world.insert(body, ChildOf, { parent: outer(world) });
  for (let i = 0; i < 4; i++) {
    // Another in its Chunk, which has it looked at again.
    world.spawn([Transform], [RigidBody], [Collider], [ChildOf, { parent: body }]);
    app.step(1 / 60);
  }
  expect((world.resource(PhysicsQueries) as PhysicsQueries).body(body)).toBeNull();
  expect(world.get(body, GlobalTransform)?.matrix.filter((_, i) => i % 4 === 3)).toEqual([0, 1, 4]);
  const warned = app.log.read({ level: "warn" }).records.map((r) => r.data as { entity: Entity });
  expect(warned.filter((d) => d.entity === body)).toHaveLength(1);
  await app.dispose();
});

test("changing a Collider or Rigid Body rebuilds its body; touching neither keeps it", async () => {
  const app = await started(plain);
  const [box, other] = boxesOverGround(app.world) as [Entity, Entity];
  for (let i = 0; i < 240; i++) app.step(1 / 60);
  const handle = app.world.get(other, PhysicsHandle)?.handle;

  app.world.insert(box, Collider, { halfExtents: [1, 1, 1] });
  for (let i = 0; i < 120; i++) app.step(1 / 60);
  expect(app.world.get(box, Transform)?.translation[1]).toBeCloseTo(1, 1);

  app.world.insert(box, RigidBody, { kind: "kinematic" });
  app.world.insert(box, Velocity, { linear: [0, 0, 0] });
  app.world.insert(box, Transform, { translation: [0, 5, 0] });
  for (let i = 0; i < 60; i++) app.step(1 / 60);
  expect(app.world.get(box, Transform)?.translation).toEqual([0, 5, 0]);
  expect(app.world.get(other, PhysicsHandle)?.handle).toBe(handle);
});

test("a Rigid Body the Physics World cannot hold gets no body and a warning, and stepping goes on", async () => {
  const app = await started(plain, { maxBodies: 1 });
  const parent = app.world.spawn([Transform]);
  const child = app.world.spawn(
    [Transform],
    [ChildOf, { parent }],
    [RigidBody, { kind: "dynamic" }],
    [Collider],
  );
  const [built, extra] = [0, 1].map(() =>
    app.world.spawn([Transform], [RigidBody, { kind: "dynamic" }], [Collider]),
  ) as [Entity, Entity];
  app.step(1 / 60);
  app.step(1 / 60);
  expect(app.world.get(built, PhysicsHandle)?.handle).not.toBe(2 ** 32 - 1);
  expect(app.world.get(child, PhysicsHandle)?.handle).toBe(2 ** 32 - 1);
  expect(app.world.get(extra, PhysicsHandle)?.handle).toBe(2 ** 32 - 1);
  expect(app.log.read({ level: "warn" }).records.map((r) => [r.source, r.data])).toEqual([
    ["icicle.jolt.prepare", { entity: child }],
    ["icicle.jolt.prepare", { entity: extra }],
  ]);

  app.world.despawn(built);
  app.step(1 / 60);
  expect(app.world.get(extra, PhysicsHandle)?.handle).not.toBe(2 ** 32 - 1);
});

test("the multithread build starts inside a worker thread and steps as it does on the main thread", async () => {
  if (typeof Bun !== "undefined") return;
  const worker = new Worker(new URL("./fall.fixture.ts", import.meta.url));
  try {
    worker.postMessage(isolated);
    const [inWorker] = await once(worker, "message");
    expect(inWorker).toEqual({ build: "multithread", pose: expect.anything() });
    expect(inWorker).toEqual(await fall(isolated));
  } finally {
    await worker.terminate();
  }
});

test("Colliders whose Collision Layers miss each other pass through each other", async () => {
  const app = await started(plain);
  app.world.spawn(
    [Transform, { translation: [0, -0.5, 0] }],
    [RigidBody],
    [Collider, { halfExtents: [20, 0.5, 20], layers: 0b01 }],
  );
  const ghost = app.world.spawn(
    [Transform, { translation: [0, 2, 0] }],
    [RigidBody, { kind: "dynamic" }],
    [Collider, { layers: 0b10, mask: 0b10 }],
  );
  for (let i = 0; i < 120; i++) app.step(1 / 60);
  expect(app.world.get(ghost, Transform)?.translation[1]).toBeLessThan(-5);
});

test("at 144 frames per second a falling box's GlobalTransform descends monotonically between its two latest step poses", async () => {
  const app = await started(plain);
  const box = app.world.spawn(
    [Transform, { translation: [0, 10, 0] }],
    [RigidBody, { kind: "dynamic" }],
    [Collider],
  );
  const shownY = () => app.world.get(box, GlobalTransform)?.matrix[7] as number;
  const stepY = () => app.world.get(box, Transform)?.translation[1] as number;
  let y = 10;
  let previous = 10;
  for (let i = 0; i < 144; i++) {
    const at = stepY();
    app.step(1 / 144);
    if (stepY() !== at) previous = at;
    expect(shownY()).toBeLessThanOrEqual(y);
    expect(shownY()).toBeLessThanOrEqual(previous);
    expect(shownY()).toBeGreaterThanOrEqual(stepY());
    y = shownY();
  }
  expect(y).toBeLessThan(6);
  await app.dispose();
});

test("turning interpolation off leaves the World Hash unchanged and shows each Transform as is", async () => {
  const at144 = async (interpolate: boolean) => {
    const app = await started(plain, { interpolate });
    const boxes = boxesOverGround(app.world);
    for (let i = 0; i < 100; i++) app.step(1 / 144);
    const { hash } = worldHash(app.world);
    const ys = boxes.map((b) => [
      app.world.get(b, GlobalTransform)?.matrix[7],
      app.world.get(b, Transform)?.translation[1],
    ]);
    await app.dispose();
    return { hash, ys };
  };
  const on = await at144(true);
  const off = await at144(false);
  expect(off.hash).toBe(on.hash);
  for (const [shown, at] of off.ys) expect(shown).toBe(at);
  expect(on.ys.some(([shown, at]) => shown !== at)).toBe(true);
});

test.each([
  ["singlethread", plain] as const,
  ...(typeof Bun === "undefined" ? ([["multithread", isolated]] as const) : []),
])(
  "repeated start, step and dispose cycles do not leak the reused Wasm heap (%s)",
  async (_, host) => {
    const cycle = async () => {
      const app = await started(host);
      app.world.spawn(
        [Transform, { translation: [0, -0.5, 0] }],
        [RigidBody],
        [Collider, { halfExtents: [5, 0.5, 5], flags: ColliderFlags.events }],
      );
      app.world.spawn(
        [Transform, { translation: [0, 0.5, 0] }],
        [RigidBody, { kind: "dynamic" }],
        [Collider, { flags: ColliderFlags.events }],
      );
      app.step(1 / 60);
      const pq = app.world.resource(PhysicsQueries) as PhysicsQueries;
      pq.raycast([0, 5, 0], [0, -1, 0], 10);
      const { heapBytes } = pq.stats();
      await app.dispose();
      return heapBytes;
    };
    // Warm up one cycle so one-time Wasm allocations settle before measuring.
    await cycle();
    const baseline = await cycle();
    let last = baseline;
    for (let i = 0; i < 15; i++) last = await cycle();
    expect(last).toBe(baseline);
  },
);
