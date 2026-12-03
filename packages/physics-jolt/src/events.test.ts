import {
  createApp,
  definePlugin,
  defineSystem,
  type Entity,
  type Host,
  readMessages,
  Time,
  Transform,
  TransformPlugin,
  Update,
  type World,
} from "@icicle-engine/core";
import {
  Collider,
  ColliderFlags,
  CollisionEnded,
  CollisionStarted,
  Gravity,
  RigidBody,
  Velocity,
} from "@icicle-engine/physics";
import { expect, test } from "vitest";
import { JoltPhysicsPlugin } from "./index.ts";

const isolated: Host = { sharedMemory: true, threads: true, canBlock: true, coreBudget: 8 };
const plain: Host = { sharedMemory: false, threads: true, canBlock: true, coreBudget: 8 };
const hosts = [
  ...(typeof Bun === "undefined" ? ([["multithread", isolated]] as const) : []),
  ["singlethread", plain],
] as const;

type Event =
  | { frame: number; started: [Entity, Entity]; point: number[]; normal: number[]; flags: number }
  | { frame: number; ended: [Entity, Entity]; flags: number };

/** An App with Jolt whose `events` collects every collision Message, with the frame it was read in. */
async function recording(host: Host) {
  const events: Event[] = [];
  const recorder = defineSystem({
    id: "test.record",
    on: Update,
    params: { started: readMessages(CollisionStarted), ended: readMessages(CollisionEnded) },
    run({ started, ended }) {
      const frame = app.world.resource(Time).frame;
      for (const { a, b, point, normal, flags } of started)
        events.push({ frame, started: [a, b], point, normal, flags });
      for (const { a, b, flags } of ended) events.push({ frame, ended: [a, b], flags });
    },
  });
  const app = createApp({
    host,
    plugins: [
      TransformPlugin,
      JoltPhysicsPlugin,
      definePlugin({ name: "test", register: [recorder] }),
    ],
  });
  await app.start();
  return { app, events };
}

/** The events as `[kind, a, b]`, ignoring where they happened. */
const pairs = (events: Event[]) =>
  events.map((e) => ("started" in e ? ["started", ...e.started] : ["ended", ...e.ended]));

function ground(world: World, flags = 0): Entity {
  return world.spawn(
    [Transform, { translation: [0, -0.5, 0] }],
    [RigidBody, { kind: "static" }],
    [Collider, { halfExtents: [20, 0.5, 20], flags }],
  );
}

test.each(hosts)(
  "a box that hits the ground and flies off starts and ends one collision (%s)",
  async (_, host) => {
    const { app, events } = await recording(host);
    app.world.insertResource(Gravity, { value: [0, 0, 0] });
    const floor = ground(app.world);
    const box = app.world.spawn(
      [Transform, { translation: [0, 2, 0] }],
      [RigidBody, { kind: "dynamic" }],
      [Collider, { restitution: 1, flags: ColliderFlags.events }],
    );
    app.world.insert(box, Velocity, { linear: [0, -6, 0] });
    for (let i = 0; i < 120; i++) app.step(1 / 60);

    expect(pairs(events)).toEqual([
      ["started", floor, box],
      ["ended", floor, box],
    ]);
    const [started] = events as [Extract<Event, { started: unknown }>];
    expect(started.normal.map((x) => Math.round(x))).toEqual([0, 1, 0]);
    expect(started.point[1]).toBeCloseTo(0, 1);
    expect(started.flags).toBe(0);
    await app.dispose();
  },
);

test("a box falling through a Sensor starts and ends one sensor collision; landing reports nothing", async () => {
  const { app, events } = await recording(plain);
  const sensor = app.world.spawn(
    [Transform, { translation: [0, 2, 0] }],
    [RigidBody, { kind: "static" }],
    [Collider, { halfExtents: [2, 0.2, 2], flags: ColliderFlags.sensor }],
  );
  ground(app.world);
  const box = app.world.spawn(
    [Transform, { translation: [0, 4, 0] }],
    [RigidBody, { kind: "dynamic" }],
    [Collider],
  );
  for (let i = 0; i < 180; i++) app.step(1 / 60);
  expect(pairs(events)).toEqual([
    ["started", sensor, box],
    ["ended", sensor, box],
  ]);
  expect(events.map((e) => e.flags)).toEqual([ColliderFlags.sensor, ColliderFlags.sensor]);
  expect(app.world.get(box, Transform)?.translation[1]).toBeCloseTo(0.5, 1);
  await app.dispose();
});

/** Frames and pairs of every collision while a stack of boxes falls, tumbles and settles. */
async function pileUp(host: Host) {
  const { app, events } = await recording(host);
  ground(app.world, ColliderFlags.events);
  for (let i = 0; i < 12; i++)
    app.world.spawn(
      [Transform, { translation: [(i % 3) * 0.4, 1 + i * 1.2, (i % 2) * 0.3] }],
      [RigidBody, { kind: "dynamic" }],
      [Collider, { flags: ColliderFlags.events }],
    );
  for (let i = 0; i < 300; i++) app.step(1 / 60);
  await app.dispose();
  return events.map((e) => [e.frame, ...(pairs([e])[0] as unknown[])]);
}

test("the multithread and singlethread builds give the same collision sequence", async () => {
  if (typeof Bun !== "undefined") return;
  const multithread = await pileUp(isolated);
  expect(multithread.length).toBeGreaterThan(12);
  expect(await pileUp(plain)).toEqual(multithread);
});

test.each(hosts)(
  "despawning a box in contact ends its collision at the next step (%s)",
  async (_, host) => {
    const { app, events } = await recording(host);
    const floor = ground(app.world, ColliderFlags.events);
    const box = app.world.spawn(
      [Transform, { translation: [0, 0.5, 0] }],
      [RigidBody, { kind: "dynamic" }],
      [Collider],
    );
    for (let i = 0; i < 10; i++) app.step(1 / 60);
    expect(pairs(events)).toEqual([["started", floor, box]]);

    app.world.despawn(box);
    const frame = app.world.resource(Time).frame;
    for (let i = 0; i < 10; i++) app.step(1 / 60);
    expect(events.slice(1)).toEqual([{ frame, ended: [floor, box], flags: 0 }]);
    await app.dispose();
  },
);
