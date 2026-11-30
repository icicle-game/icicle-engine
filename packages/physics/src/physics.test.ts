import {
  AppBuildError,
  ChildOf,
  type Component,
  createApp,
  definePlugin,
  defineSystem,
  defineTag,
  type Entity,
  type Fields,
  FixedUpdate,
  GlobalTransform,
  jsonSchema,
  type Layout,
  loadScene,
  POSE,
  PostUpdate,
  query,
  read,
  readMessages,
  replace,
  res,
  SystemKind,
  saveScene,
  Transform,
  TransformPlugin,
  Update,
  worldHash,
  write,
  writeMessages,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import {
  Collider,
  Collider2D,
  ColliderFlags,
  CollisionEnded,
  CollisionStarted,
  ExternalForce,
  ExternalForce2D,
  ExternalImpulse,
  ExternalImpulse2D,
  Gravity,
  PhysicsHandle,
  PhysicsPlugin,
  PhysicsQueries,
  PhysicsSet,
  PhysicsSettings,
  RigidBody,
  RigidBody2D,
  Velocity,
  Velocity2D,
} from "./index.ts";

/** A Backend that does nothing, so Apps with the contract build. */
const stub = definePlugin({
  name: "acme.stub",
  provides: "icicle.physics",
  requires: [PhysicsPlugin],
});

async function started() {
  const app = createApp({ plugins: [TransformPlugin, stub] });
  await app.start();
  return app;
}

const f = Math.fround;

test("an App with the physics contract but no Backend fails to build with missing-provider", () => {
  const build = () => createApp({ plugins: [PhysicsPlugin] });
  expect(build).toThrow(AppBuildError);
  try {
    build();
  } catch (e) {
    expect((e as AppBuildError).issues.map((i) => [i.code, i.id])).toEqual([
      ["plugin/missing-provider", "icicle.physics"],
    ]);
  }
});

test("a Backend fills the prepare, step and writeback slots, which run in that order each fixed update", async () => {
  const runs: string[] = [];
  const stamp = (id: string) => defineSystem({ id, run: () => void runs.push(id) });
  const backend = definePlugin({
    name: "acme.physics",
    provides: "icicle.physics",
    requires: [PhysicsPlugin],
    register: ["prepare", "step", "writeback"].map((slot) =>
      replace(SystemKind, `icicle.physics.${slot}`, stamp(`acme.physics.${slot}`)),
    ),
  });
  const game = definePlugin({
    name: "game",
    requires: [backend],
    register: [
      // Registered after the physics slots, so only the anchor puts it first.
      defineSystem({
        id: "game.jump",
        on: FixedUpdate,
        before: [PhysicsSet],
        run: () => void runs.push("game.jump"),
      }),
    ],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  app.step(2 / 60);
  const iteration = [
    "game.jump",
    "acme.physics.prepare",
    "acme.physics.step",
    "acme.physics.writeback",
  ];
  expect(runs).toEqual([...iteration, ...iteration]);
});

test("components and Resources read their documented defaults when given no value", async () => {
  const { world } = await started();
  const body = world.spawn([RigidBody], [Collider], [ExternalForce], [ExternalImpulse]);
  expect(world.get(body, RigidBody)).toEqual({
    kind: "static",
    mass: 0,
    linearDamping: f(0.05),
    angularDamping: f(0.05),
    gravityScale: 1,
    flags: 1,
  });
  expect(world.get(body, Collider)).toEqual({
    shape: "box",
    halfExtents: [0.5, 0.5, 0.5],
    radius: 0.5,
    halfHeight: 0.5,
    friction: f(0.2),
    restitution: 0,
    density: 1000,
    layers: 1,
    mask: 2 ** 32 - 1,
    flags: 0,
  });
  expect(world.get(body, Velocity)).toEqual({ linear: [0, 0, 0], angular: [0, 0, 0] });
  expect(world.get(body, ExternalForce)).toEqual({ force: [0, 0, 0], torque: [0, 0, 0] });
  expect(world.get(body, ExternalImpulse)).toEqual({ linear: [0, 0, 0], angular: [0, 0, 0] });
  expect(world.get(body, PhysicsHandle)).toEqual({ handle: 2 ** 32 - 1 });

  const body2d = world.spawn([RigidBody2D], [Collider2D], [ExternalForce2D], [ExternalImpulse2D]);
  expect(world.get(body2d, RigidBody2D)).toEqual(world.get(body, RigidBody));
  expect(world.get(body2d, Collider2D)).toEqual({
    shape: "circle",
    halfExtents: [0.5, 0.5],
    radius: 0.5,
    halfHeight: 0.5,
    vertices: Array.from({ length: 8 }, () => [0, 0]),
    vertexCount: 0,
    friction: f(0.2),
    restitution: 0,
    density: 1000,
    layers: 1,
    mask: 2 ** 32 - 1,
    flags: 0,
  });
  expect(world.get(body2d, Velocity2D)).toEqual({ linear: [0, 0], angular: 0 });
  expect(world.get(body2d, ExternalForce2D)).toEqual({ force: [0, 0], torque: 0 });
  expect(world.get(body2d, ExternalImpulse2D)).toEqual({ linear: [0, 0], angular: 0 });
  expect(world.get(body2d, PhysicsHandle)).toEqual({ handle: 2 ** 32 - 1 });

  expect(world.resource(Gravity)).toEqual({ value: [0, f(-9.81), 0] });
  expect(world.resource(PhysicsSettings)).toEqual({ collisionSteps: 1 });
});

test("a Scene round trip keeps Rigid Bodies but never writes PhysicsHandle, which the World Hash ignores", async () => {
  const saved = (await started()).world;
  const box = saved.spawn(
    [Transform, { translation: [0, 5, 0] }],
    [RigidBody, { kind: "dynamic" }],
    [Collider, { halfExtents: [1, 0.25, 1] }],
  );
  const hash = worldHash(saved).hash;
  // What a Backend does once it has built the body.
  saved.insert(box, PhysicsHandle, { handle: 7 });
  expect(worldHash(saved).hash).toBe(hash);

  const { scene } = saveScene(saved);
  expect(scene.entities).toEqual([
    {
      id: "~0",
      components: {
        "icicle.Collider": { halfExtents: [1, 0.25, 1] },
        "icicle.RigidBody": { kind: "dynamic" },
        "icicle.Transform": { translation: [0, 5, 0] },
      },
    },
  ]);
  expect(JSON.stringify(scene)).not.toContain("PhysicsHandle");
  expect(scene.resources).toMatchObject({ "icicle.Gravity": {}, "icicle.PhysicsSettings": {} });

  const { world } = await started();
  const [loaded] = loadScene(world, JSON.parse(JSON.stringify(scene)));
  expect(worldHash(world).hash).toBe(hash);
  expect(world.get(loaded as Entity, PhysicsHandle)).toEqual({ handle: 2 ** 32 - 1 });
});

test("collisions the Backend reports at writeback reach gameplay as CollisionStarted and CollisionEnded", async () => {
  const backend = definePlugin({
    name: "acme.physics",
    provides: "icicle.physics",
    requires: [PhysicsPlugin],
    register: [
      replace(
        SystemKind,
        "icicle.physics.writeback",
        defineSystem({
          id: "acme.physics.writeback",
          params: {
            started: writeMessages(CollisionStarted),
            ended: writeMessages(CollisionEnded),
          },
          run({ started, ended }) {
            started.write({ a: 1, b: 2, point: [0, 0.5, 0], normal: [0, 1, 0] });
            ended.write({ a: 3, b: 4, flags: ColliderFlags.sensor });
          },
        }),
      ),
    ],
  });
  const seen: unknown[] = [];
  const game = definePlugin({
    name: "game",
    requires: [backend],
    register: [
      defineSystem({
        id: "game.hits",
        on: Update,
        params: {
          started: readMessages(CollisionStarted),
          ended: readMessages(CollisionEnded),
        },
        run: ({ started, ended }) => void seen.push(...started, ...ended),
      }),
    ],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  app.step(1 / 60);
  expect(seen).toEqual([
    { a: 1, b: 2, point: [0, 0.5, 0], normal: [0, 1, 0], flags: 0 },
    { a: 3, b: 4, flags: 1 },
  ]);
});

test("the Backend inserts PhysicsQueries at start; Systems that use it run on the App Thread", async () => {
  const backend = definePlugin({
    name: "acme.physics",
    provides: "icicle.physics",
    requires: [PhysicsPlugin],
    start({ world }) {
      const raycast: PhysicsQueries["raycast"] = (origin, dir, maxDistance, filter) =>
        filter?.mask === 0
          ? null
          : { entity: 5, distance: maxDistance / 2, point: origin, normal: dir };
      world.insertResource(PhysicsQueries, { raycast } as PhysicsQueries);
    },
  });
  const hits: unknown[] = [];
  const game = definePlugin({
    name: "game",
    requires: [backend],
    register: [
      defineSystem({
        id: "game.aim",
        on: Update,
        params: { pq: res(PhysicsQueries) },
        run({ pq }) {
          hits.push(
            pq.raycast([0, 1, 0], [0, 0, -1], 50),
            pq.raycast([0, 1, 0], [0, 0, -1], 50, { mask: 0 }),
          );
        },
      }),
    ],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  app.step(1 / 60);
  expect(hits).toEqual([{ entity: 5, distance: 25, point: [0, 1, 0], normal: [0, 0, -1] }, null]);
  const update = app.scheduleReport().schedules.find((s) => s.id === Update);
  expect(update?.systems.find((s) => s.id === "game.aim")?.pinned).toBe(true);
});

test("the contract's schemas and layouts stay as published", () => {
  const components = [
    RigidBody,
    Collider,
    Velocity,
    ExternalForce,
    ExternalImpulse,
    PhysicsHandle,
    RigidBody2D,
    Collider2D,
    Velocity2D,
    ExternalForce2D,
    ExternalImpulse2D,
  ];
  const others: { id: string; fields: Fields; layout: Layout }[] = [
    Gravity,
    PhysicsSettings,
    CollisionStarted,
    CollisionEnded,
  ];
  const fieldsOf = (fields: Fields) =>
    Object.fromEntries(Object.entries(fields).map(([name, field]) => [name, field.json]));
  expect(
    Object.fromEntries([
      ...components.map((c) => [c.id, { layout: c.layout, schema: jsonSchema(c) }]),
      ...others.map((r) => [r.id, { layout: r.layout, fields: fieldsOf(r.fields) }]),
    ]),
  ).toMatchSnapshot();
});

/** A Backend whose every Physics Step moves dynamic bodies 1 m down and turns them 90° about Z, until y reaches 5. */
function falling() {
  type Quat = [number, number, number, number];
  const turn = ([x, y, z, w]: Quat): Quat => {
    const s = Math.SQRT1_2;
    return [(x + y) * s, (y - x) * s, (z + w) * s, (w - z) * s];
  };
  return definePlugin({
    name: "acme.physics",
    provides: "icicle.physics",
    requires: [PhysicsPlugin],
    register: [
      replace(
        SystemKind,
        "icicle.physics.writeback",
        defineSystem({
          id: "acme.physics.writeback",
          params: { bodies: query([read(RigidBody), write(Transform)]) },
          run({ bodies }) {
            bodies.forEach((body, t) => {
              const [x, y, z] = t.translation;
              if (body.kind !== "dynamic" || y <= 5) return;
              t.translation = [x, y - 1, z];
              t.rotation = turn(t.rotation);
            });
          },
        }),
      ),
    ],
  });
}

test("between Physics Steps, a moving body's GlobalTransform shows its pose interpolated by the leftover fixed time, and its subtree follows", async () => {
  const app = createApp({ plugins: [TransformPlugin, falling()] });
  await app.start();
  const { world } = app;
  const box = world.spawn(
    [Transform, { translation: [0, 10, 0] }],
    [RigidBody, { kind: "dynamic" }],
  );
  const child = world.spawn([Transform, { translation: [2, 0, 0] }], [ChildOf, { parent: box }]);
  const ground = world.spawn([Transform, { translation: [0, -1, 0] }], [RigidBody]);
  const shown = (e: Entity) => world.get(e, GlobalTransform)?.matrix as number[];
  /** The angle about Z of a rotation about Z. */
  const angle = (m: number[]) => Math.atan2(m[4] as number, m[0] as number);

  // Six frames of 1/144 s make two 1/60 s Physics Steps and leave half a step over. A body has
  // no pose before its first step, so only the second one interpolates.
  for (let i = 0; i < 6; i++) app.step(1 / 144);
  expect(world.get(box, Transform)?.translation).toEqual([0, 8, 0]);
  expect(shown(box)[7]).toBeCloseTo(8.5, 4);
  expect(angle(shown(box))).toBeCloseTo((3 * Math.PI) / 4, 4);
  // The child sits 2 m along the body's interpolated x axis.
  expect(shown(child)[3]).toBeCloseTo(-Math.SQRT2, 4);
  expect(shown(child)[7]).toBeCloseTo(8.5 + Math.SQRT2, 4);

  let y = shown(box)[7] as number;
  for (let i = 0; i < 20; i++) {
    app.step(1 / 144);
    const now = shown(box)[7] as number;
    const at = world.get(box, Transform)?.translation[1] as number;
    expect(now).toBeLessThanOrEqual(y);
    expect(now).toBeGreaterThanOrEqual(at);
    expect(now).toBeLessThanOrEqual(at + 1);
    y = now;
  }

  // Once the body stops, it shows exactly its Transform again, as do its subtree and static bodies.
  for (let i = 0; i < 20; i++) app.step(1 / 144);
  expect(world.get(box, Transform)?.translation).toEqual([0, 5, 0]);
  const settled = shown(box);
  expect(settled[7]).toBe(5);
  expect(shown(child)[7]).toBeCloseTo(5 + 2 * Math.sin(angle(settled)), 4);
  expect(shown(ground)).toEqual([1, 0, 0, 0, 0, 1, 0, -1, 0, 0, 1, 0]);
});

test("interpolated poses and their subtrees keep their bits", async () => {
  const app = createApp({ plugins: [TransformPlugin, falling()] });
  await app.start();
  const { world } = app;
  const box = world.spawn(
    [Transform, { translation: [0, 10, 0], scale: [1.1, 0.7, 1.3] }],
    [RigidBody, { kind: "dynamic" }],
  );
  const child = world.spawn(
    [Transform, { translation: [2, 0, 0], rotation: [0.36, 0.48, 0.48, 0.64] }],
    [ChildOf, { parent: box }],
  );
  // One Physics Step and a quarter: there is no earlier pose to blend from.
  for (let i = 0; i < 3; i++) app.step(1 / 144);
  expect(world.get(box, GlobalTransform)?.matrix[7]).toBe(9);
  expect(world.get(box, GlobalTransform)?.matrix[4]).toBeCloseTo(1.1, 6);
  for (let i = 0; i < 3; i++) app.step(1 / 144);
  expect(world.get(box, GlobalTransform)?.matrix).toEqual([
    -0.7778172492980957, -0.49497488141059875, 0, 0, 0.7778176665306091, -0.49497461318969727, 0,
    8.5, 0, 0, 1.2999999523162842, 0,
  ]);
  expect(world.get(child, GlobalTransform)?.matrix).toEqual([
    -0.5361567735671997, 0.07048428058624268, -0.7467045187950134, -1.5556344985961914,
    -0.41419467329978943, -0.3476702570915222, 0.7467049360275269, 10.055635452270508,
    -0.34943994879722595, 1.1980799436569214, 0.36399999260902405, 0,
  ]);
});

test("only moving bodies and their subtrees are marked as changed, by their poses and by what they show", async () => {
  const Crate = defineTag("acme.Crate");
  const game = definePlugin({ name: "acme", register: [Crate] });
  const app = createApp({ plugins: [TransformPlugin, falling(), game] });
  await app.start();
  const { world } = app;
  const mover = world.spawn(
    [Transform, { translation: [0, 100, 0] }],
    [RigidBody, { kind: "dynamic" }],
    [Crate],
  );
  const child = world.spawn([Transform, { translation: [2, 0, 0] }], [ChildOf, { parent: mover }]);
  world.spawn([Transform, { translation: [0, 5, 0] }], [RigidBody, { kind: "dynamic" }]);
  for (let i = 0; i < 12; i++) app.step(1 / 144);
  const poses = world.archetypes
    .flatMap((a) => a.components)
    .find((c) => c.id === "icicle.StepPoses") as Component;
  const changed = [poses, GlobalTransform].map((c) => world.query(query([], { changed: [c] })));
  const look = () =>
    changed.map((q) => {
      const found: Entity[] = [];
      q.forEach((e) => {
        found.push(e);
      });
      return found;
    });
  look();
  // Frames of 1/144 s, only some of which make a Physics Step.
  const frames = Array.from({ length: 5 }, () => {
    app.step(1 / 144);
    return look();
  });
  for (const [moved, shown] of frames) {
    expect([[], [mover]]).toContainEqual(moved);
    // With a Physics Step, its writeback touches every Transform, so propagation places every body.
    if (moved?.length === 0) expect(shown).toEqual([mover, child]);
  }
  expect(new Set(frames.map(([moved]) => moved?.length))).toEqual(new Set([0, 1]));
});

test("Systems ordered after the Transform propagation also run after the interpolation", () => {
  // Like the Sort Key System: it reads GlobalTransform and only knows about icicle.transform.
  const reader = defineSystem({
    id: "acme.read",
    on: PostUpdate,
    after: ["icicle.transform"],
    params: { q: query([read(GlobalTransform)]) },
    run() {},
  });
  const game = definePlugin({
    name: "acme.game",
    register: [reader],
  });
  const app = createApp({ plugins: [TransformPlugin, game, stub], ambiguity: "error" });
  const systems = app.scheduleReport().schedules.find((s) => s.id === PostUpdate)?.systems ?? [];
  const ids = systems.map((s) => s.id);
  expect(ids.indexOf("acme.read")).toBeGreaterThan(ids.indexOf("icicle.physics.interpolate"));
});

test("Pose Modifiers run after the Transform propagation and before the interpolation, which then moves their subtrees too", () => {
  const modifier = defineSystem({
    id: "acme.ik",
    on: PostUpdate,
    in: [POSE],
    params: { q: query([write(Transform), write(GlobalTransform)]) },
    run() {},
  });
  const game = definePlugin({
    name: "acme.game",
    register: [modifier],
  });
  const app = createApp({ plugins: [TransformPlugin, game, stub], ambiguity: "error" });
  const systems = app.scheduleReport().schedules.find((s) => s.id === PostUpdate)?.systems ?? [];
  const ids = systems.map((s) => s.id);
  expect(ids.indexOf("acme.ik")).toBeGreaterThan(ids.indexOf("icicle.transform.propagate"));
  expect(ids.indexOf("acme.ik")).toBeLessThan(ids.indexOf("icicle.physics.interpolate"));
});
