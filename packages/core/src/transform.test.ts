import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import { type App, createApp } from "./app.ts";
import { ComponentKind, defineTag, type Entity } from "./component.ts";
import { hash64 } from "./hash.ts";
import { ChildOf } from "./hierarchy.ts";
import { definePlugin } from "./plugin.ts";
import { query, read, write } from "./query.ts";
import { PostUpdate } from "./schedule.ts";
import { defineSystem, hierarchy, SystemKind } from "./system.ts";
import {
  angle2d,
  GlobalTransform,
  globalMatrix,
  POSE,
  placeSubtree,
  Transform,
  TransformPlugin,
  transform2d,
  transformUnder,
} from "./transform.ts";

/** The GlobalTransform rows, with -0 read as 0. */
const rows = (app: App, e: Entity) => app.world.get(e, GlobalTransform)?.matrix.map((v) => v + 0);

async function started() {
  const app = createApp({ plugins: [TransformPlugin] });
  await app.start();
  return app;
}

test("a Transform with no value is the identity, and so is its GlobalTransform", async () => {
  const app = await started();
  const e = app.world.spawn([Transform]);
  expect(app.world.get(e, Transform)).toEqual({
    translation: [0, 0, 0],
    rotation: [0, 0, 0, 1],
    scale: [1, 1, 1],
  });
  app.step(0);
  expect(app.world.get(e, GlobalTransform)?.matrix).toEqual([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0]);
});

test("a zero scale and rotation are kept as given, not read as the identity", async () => {
  const app = await started();
  const e = app.world.spawn([Transform, { rotation: [0, 0, 0, 0], scale: [0, -0, 1.5] }]);
  expect(app.world.get(e, Transform)).toEqual({
    translation: [0, 0, 0],
    rotation: [0, 0, 0, 0],
    scale: [0, -0, 1.5],
  });
});

test("a root's GlobalTransform is its Transform as row-major 3x4 rows", async () => {
  const app = await started();
  const e: Entity = app.world.spawn([
    Transform,
    { translation: [5, 6, 7], rotation: [0, 0, 1, 0], scale: [2, 3, 4] },
  ]);
  app.step(0);
  // 180 degrees about Z, then scale: each row is [x y z | translation].
  expect(app.world.get(e, GlobalTransform)?.matrix).toEqual([-2, 0, 0, 5, 0, -3, 0, 6, 0, 0, 4, 7]);
});

test("GlobalTransforms compose down the Hierarchy and follow a reparented child", async () => {
  const app = await started();
  const { world } = app;
  // Spawned child first, so storage order is not parent order.
  const parent = world.spawn([Transform, { translation: [10, 0, 0], scale: [2, 2, 2] }]);
  const child = world.spawn([Transform, { translation: [1, 0, 0], rotation: [0, 0, 1, 0] }]);
  const grandchild = world.spawn(
    [Transform, { translation: [0, 1, 0], scale: [1, 3, 1] }],
    [ChildOf, { parent: child }],
  );
  world.insert(child, ChildOf, { parent });
  app.step(0);
  expect(rows(app, child)).toEqual([-2, 0, 0, 12, 0, -2, 0, 0, 0, 0, 2, 0]);
  expect(rows(app, grandchild)).toEqual([-2, 0, 0, 12, 0, -6, 0, -2, 0, 0, 2, 0]);
  world.insert(grandchild, ChildOf, { parent });
  app.step(0);
  expect(rows(app, grandchild)).toEqual([2, 0, 0, 10, 0, 6, 0, 2, 0, 0, 2, 0]);
});

test("a child of an Entity without a Transform is placed as a root", async () => {
  const app = await started();
  const group = app.world.spawn();
  const e = app.world.spawn([Transform, { translation: [1, 2, 3] }], [ChildOf, { parent: group }]);
  app.step(0);
  expect(rows(app, e)).toEqual([1, 0, 0, 1, 0, 1, 0, 2, 0, 0, 1, 3]);
});

test("GlobalTransforms reach the end of a 100,000-Entity Hierarchy", async () => {
  const app = await started();
  const { world } = app;
  const root = world.spawn([Transform, { translation: [1, 0, 0] }]);
  let tail = root;
  for (let depth = 1; depth < 100_000; depth++) {
    tail = world.spawn([Transform, { translation: [1, 0, 0] }], [ChildOf, { parent: tail }]);
  }

  app.step(0);
  expect(rows(app, tail)?.[3]).toBe(100_000);

  world.insert(root, Transform, { translation: [2, 0, 0] });
  app.step(0);
  expect(rows(app, tail)?.[3]).toBe(100_001);
});

test("many Transform roots in one Chunk give propagation more than one Slice", async () => {
  let slices = 0;
  const app = createApp({
    plugins: [TransformPlugin],
    executor: (ctx) => ({
      ...ctx.single(),
      run(schedule) {
        const run = ctx.begin(schedule);
        for (const system of run.systems) {
          const count = system.start();
          if (system.id === "icicle.transform.propagate") slices = count;
          system.runSlices(0, count);
          system.finish();
        }
        run.end();
      },
    }),
  });
  await app.start();
  const roots = Array.from({ length: 100 }, () =>
    app.world.spawn([Transform, { translation: [1, 0, 0] }]),
  );

  app.step(0);

  expect(slices).toBeGreaterThanOrEqual(3);
  expect(
    app
      .scheduleReport()
      .schedules.flatMap((schedule) => schedule.systems)
      .find((system) => system.id === "icicle.transform.propagate"),
  ).toMatchObject({ slicePartitions: 32, pinned: false });
  expect(roots.map((root) => rows(app, root)?.[3])).toEqual(roots.map(() => 1));
});

test("Systems after the icicle.transform Set in postUpdate see this Step's GlobalTransforms", async () => {
  const seen: number[][] = [];
  const late = definePlugin({
    name: "game",
    requires: [TransformPlugin],
    build(app) {
      app.addSystems(
        PostUpdate,
        [
          defineSystem({
            id: "game.read",
            params: { q: query([read(GlobalTransform)]) },
            run: ({ q }) => {
              q.forEach((g) => void seen.push(g.matrix));
            },
          }),
        ],
        { after: ["icicle.transform"] },
      );
    },
  });
  const app = createApp({ plugins: [late] });
  await app.start();
  app.world.spawn([Transform, { translation: [4, 0, 0] }]);
  app.step(0);
  expect(seen).toEqual([[1, 0, 0, 4, 0, 1, 0, 0, 0, 0, 1, 0]]);
  const propagate = app
    .scheduleReport()
    .schedules.flatMap((s) => s.systems.map((x) => ({ schedule: s.id, ...x })))
    .find((x) => x.id === "icicle.transform.propagate");
  expect(propagate).toMatchObject({ schedule: PostUpdate, sets: ["icicle.transform"] });
});

test("another Plugin can replace the propagation System by name", async () => {
  const frozen = definePlugin({
    name: "game",
    requires: [TransformPlugin],
    build(app) {
      app.replace(
        SystemKind,
        "icicle.transform.propagate",
        defineSystem({ id: "game.noPropagate", run: () => {} }),
      );
    },
  });
  const app = createApp({ plugins: [frozen] });
  await app.start();
  const e = app.world.spawn([Transform, { translation: [4, 0, 0] }]);
  app.step(0);
  expect(app.world.get(e, GlobalTransform)?.matrix).toEqual(Array(12).fill(0));
});

test("transform2d rotates about Z and angle2d reads the angle back", async () => {
  const app = await started();
  const e = app.world.spawn([Transform, transform2d(1, 2, Math.PI / 2, 2, 3)]);
  app.step(0);
  const matrix = app.world.get(e, GlobalTransform)?.matrix ?? [];
  [0, -3, 0, 1, 2, 0, 0, 2, 0, 0, 1, 0].forEach((v, i) => {
    expect(matrix[i]).toBeCloseTo(v, 6);
  });
  for (const angle of [-3, -Math.PI / 2, 0, 1, 3]) {
    app.world.insert(e, Transform, transform2d(0, 0, angle));
    expect(angle2d(app.world.get(e, Transform) as Transform)).toBeCloseTo(angle, 6);
  }
  expect(transform2d(5, 6)).toEqual({
    translation: [5, 6, 0],
    rotation: [0, 0, 0, 1],
    scale: [1, 1, 1],
  });
});

/** Expects each field of `actual` within 1e-5 of `expected`. */
function expectNear(actual: Optional<Transform>, expected: Transform) {
  for (const key of ["translation", "rotation", "scale"] as const) {
    (actual?.[key] ?? []).forEach((v, i) => {
      expect(Math.abs(v - (expected[key][i] as number))).toBeLessThan(1e-5);
    });
    expect(actual?.[key]).toHaveLength(expected[key].length);
  }
}

test("globalMatrix gives the same bits down a chain, with fields left out or not", () => {
  let seed = 11;
  const small = () => {
    seed = (Math.imul(seed, 1103515245) + 12345) >>> 0;
    return (((seed >>> 8) % 1999) - 999) / 333;
  };
  const all: number[] = [];
  let m: Optional<readonly number[]>;
  for (let i = 0; i < 12; i++) {
    const t: Partial<Transform> = {
      translation: [small(), small(), small()],
      rotation: [small(), small(), small(), small()],
      scale: [small(), small(), small()],
    };
    if (i % 4 === 1) delete t.scale;
    if (i % 4 === 2) delete t.rotation;
    m = globalMatrix(t, i % 6 ? m : undefined);
    all.push(...m);
  }
  expect(hash64(JSON.stringify(all))).toBe("581a64fab7c66101");
});

test("`any` of a Query of changed GlobalTransforms is true again in the Schedule in which propagation placed some", async () => {
  const found: boolean[] = [];
  const watch = (id: string, at: object) =>
    defineSystem({
      id,
      on: PostUpdate,
      ...at,
      params: { q: query([], { changed: [GlobalTransform] }) },
      run: ({ q }) => void found.push(q.any()),
    });
  const game = definePlugin({
    name: "game",
    requires: [TransformPlugin],
    register: [
      watch("game.before", { before: ["icicle.transform"] }),
      watch("game.after", { after: ["icicle.transform"] }),
    ],
  });
  const app = createApp({ plugins: [game], executor: "single" });
  await app.start();
  const e = app.world.spawn([Transform]);
  app.step(0);
  app.step(0);
  app.step(0);
  found.length = 0;
  app.world.insert(e, Transform, { translation: [1, 2, 3] });
  app.step(0);
  expect(found).toEqual([false, true]);
  await app.dispose();
});

/** An App with a chain of so many Entities, each 1 along x from its parent and followed by a sibling. */
async function chain(length: number) {
  const app = createApp({ plugins: [TransformPlugin] });
  await app.start();
  const value: Partial<Transform> = { translation: [1, 0, 0] };
  let parent = app.world.spawn([Transform, value]);
  let sibling = parent;
  for (let i = 1; i < length; i++) {
    const next = app.world.spawn([Transform, value], [ChildOf, { parent }]);
    sibling = app.world.spawn([Transform, value], [ChildOf, { parent }]);
    parent = next;
  }
  return { app, last: parent, sibling };
}

test("every node of a Hierarchy tens of thousands deep is placed, above a deeper one a Step throws", async () => {
  const { app, last, sibling } = await chain(20_000);
  app.step(0);
  const x = (e: Entity) => app.world.get(e, GlobalTransform)?.matrix[3];
  expect([last, sibling].map(x)).toEqual([20_000, 20_000]);
  await app.dispose();
  const deeper = await chain(100_000);
  expect(() => deeper.app.step(0)).toThrow("The Hierarchy is too deep");
  await deeper.app.dispose();
});

test("placeSubtree places what its Query matches under the given matrix, and marks only their Chunks", async () => {
  const Posed = defineTag("game.Posed");
  let pose: Optional<[Entity, readonly number[]]>;
  const changed: Entity[] = [];
  const game = definePlugin({
    name: "game",
    requires: [TransformPlugin],
    register: [
      Posed,
      defineSystem({
        id: "game.pose",
        on: PostUpdate,
        in: [POSE],
        params: {
          nodes: query([read(Transform), write(GlobalTransform)], { with: [Posed] }),
          h: hierarchy(),
        },
        run({ nodes, h }) {
          if (pose) placeSubtree(pose[0], nodes, h, pose[1]);
        },
      }),
      defineSystem({
        id: "game.watch",
        on: PostUpdate,
        after: ["icicle.transform", POSE],
        params: { q: query([], { changed: [GlobalTransform] }) },
        run({ q }) {
          changed.length = 0;
          q.forEach((e) => {
            changed.push(e);
          });
        },
      }),
    ],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const { world } = app;
  const node = (parent: Optional<Entity>, x: number, posed: boolean) => {
    const e = world.spawn([Transform, { translation: [x, 0, 0] }]);
    if (parent !== undefined) world.insert(e, ChildOf, { parent });
    if (posed) world.insert(e, Posed);
    return e;
  };
  const root = node(undefined, 1, false);
  const arm = node(root, 2, true);
  const hand = node(arm, 4, true);
  const ring = node(hand, 8, false);
  const thumb = node(hand, 16, true);
  const other = node(undefined, 32, false);
  const x = (e: Entity) => world.get(e, GlobalTransform)?.matrix[3];
  app.step(0);
  expect([root, arm, hand, ring, thumb, other].map(x)).toEqual([1, 3, 7, 15, 23, 32]);

  pose = [arm, globalMatrix({ translation: [100, 0, 0] })];
  app.step(0);
  // The ring is not the Query's, so it stays, and so do the Chunks of the roots.
  expect([root, arm, hand, ring, thumb, other].map(x)).toEqual([1, 102, 106, 15, 122, 32]);
  expect(new Set(changed)).toEqual(new Set([arm, hand, thumb]));
  pose = [thumb, globalMatrix({})];
  app.step(0);
  expect([arm, hand, thumb].map(x)).toEqual([102, 106, 16]);
});

test("transformUnder gives back the Transform a world matrix was placed from under a parent", () => {
  const half = Math.SQRT1_2;
  // 90 degrees about Y, scaled 2, moved to (1, 2, 3).
  const parent = globalMatrix({
    rotation: [0, half, 0, half],
    scale: [2, 2, 2],
    translation: [1, 2, 3],
  });
  const q = Math.hypot(0.1, -0.3, 0.5, 0.8);
  const t: Transform = {
    translation: [0.5, -1, 2],
    rotation: [0.1 / q, -0.3 / q, 0.5 / q, 0.8 / q],
    scale: [1, 3, 0.5],
  };
  expectNear(transformUnder(globalMatrix(t, parent), parent), t);
  expectNear(transformUnder(globalMatrix(t)), t);
  // Half turns about each axis, where w is 0.
  for (const rotation of [
    [1, 0, 0, 0],
    [0, 1, 0, 0],
    [0, 0, 1, 0],
  ] as const) {
    const turned: Transform = { ...t, rotation: [...rotation] };
    expectNear(transformUnder(globalMatrix(turned, parent), parent), turned);
  }
  // A mirroring matrix comes back with its x scale negated.
  const mirrored: Transform = { ...t, scale: [-1, 3, 0.5] };
  expectNear(transformUnder(globalMatrix(mirrored, parent), parent), mirrored);
  expect(transformUnder(globalMatrix(t), globalMatrix({ scale: [0, 1, 1] }))).toBeUndefined();
});

test("moving a parent rewrites only the GlobalTransforms of its subtree's Chunks", async () => {
  const Red = defineTag("game.Red");
  const Blue = defineTag("game.Blue");
  const seen: Entity[][] = [];
  const watch = definePlugin({
    name: "game",
    requires: [TransformPlugin],
    build(app) {
      app
        .add(ComponentKind, Red)
        .add(ComponentKind, Blue)
        .addSystems(
          PostUpdate,
          [
            defineSystem({
              id: "game.watch",
              params: { q: query([read(GlobalTransform)], { changed: [GlobalTransform] }) },
              run: ({ q }) => {
                const changed: Entity[] = [];
                q.forEach((_, e) => void changed.push(e));
                seen.push(changed.sort());
              },
            }),
          ],
          { after: ["icicle.transform"] },
        );
    },
  });
  const app = createApp({ plugins: [watch] });
  await app.start();
  const { world } = app;
  // One Chunk each: the parent, its child, and an unrelated root.
  const parent = world.spawn([Transform]);
  const child = world.spawn([Transform], [ChildOf, { parent }], [Red]);
  const other = world.spawn([Transform], [Blue]);
  app.step(0);
  app.step(0);
  world.insert(parent, Transform, { translation: [1, 0, 0] });
  app.step(0);
  expect(seen).toEqual([[parent, child, other].sort(), [], [parent, child].sort()]);
  expect(rows(app, child)).toEqual([1, 0, 0, 1, 0, 1, 0, 0, 0, 0, 1, 0]);
});

test("propagating only changed subtrees gives the same bits as propagating everything", async () => {
  const Red = defineTag("game.Red");
  const Blue = defineTag("game.Blue");
  const tags = [Red, Blue];
  const tagged = definePlugin({
    name: "game",
    requires: [TransformPlugin],
    build(app) {
      app.add(ComponentKind, Red).add(ComponentKind, Blue);
    },
  });
  // Touching every Transform first makes each Step propagate the whole World.
  const everything = definePlugin({
    name: "game.everything",
    requires: [tagged],
    build(app) {
      app.addSystems(
        PostUpdate,
        [
          defineSystem({
            id: "game.touch",
            params: { q: query([write(Transform)]) },
            run: ({ q }) => {
              for (const _ of q.chunks());
            },
          }),
        ],
        { before: ["icicle.transform"] },
      );
    },
  });
  const apps = [createApp({ plugins: [tagged] }), createApp({ plugins: [everything] })];
  for (const app of apps) await app.start();
  const bits = (app: App) =>
    entities
      .filter((e) => app.world.alive(e) && app.world.get(e, GlobalTransform))
      .map((e) => [
        e,
        ...new Uint32Array(
          new Float32Array(app.world.get(e, GlobalTransform)?.matrix ?? []).buffer,
        ),
      ]);

  let seed = 7;
  const next = (n: number) => {
    seed = (Math.imul(seed, 1103515245) + 12345) >>> 0;
    return (seed >>> 8) % n;
  };
  const small = () => (next(9) - 4) / 2;
  const value = (): Transform => ({
    translation: [small(), small(), small()],
    rotation: [small() / 2, small() / 2, small() / 2, small() / 2],
    scale: [small(), small(), small()],
  });
  const entities: Entity[] = [];
  const pick = () => {
    const alive = entities.filter((e) => apps[0]?.world.alive(e));
    return alive[next(alive.length)];
  };
  // Each edit is drawn once and applied to both Worlds.
  const edit = (): Optional<(world: App["world"]) => void> => {
    const e = pick();
    const other = pick();
    switch (next(8)) {
      case 0:
      case 1: {
        const v = value();
        const color = next(3);
        const parent = next(2) ? other : undefined;
        return (w) => {
          const spawned = w.spawn([Transform, v]);
          if (parent !== undefined) w.insert(spawned, ChildOf, { parent });
          const t = tags[color];
          if (t) w.insert(spawned, t);
          if (w === apps[0]?.world) entities.push(spawned);
        };
      }
      case 2: {
        const v = value();
        return e === undefined ? undefined : (w) => w.insert(e, Transform, v);
      }
      case 3:
        return e === undefined || other === undefined
          ? undefined
          : (w) => {
              try {
                w.insert(e, ChildOf, { parent: other });
              } catch {}
            };
      case 4:
        return e === undefined ? undefined : (w) => w.remove(e, ChildOf);
      case 5:
        return e === undefined ? undefined : (w) => w.remove(e, Transform);
      case 6: {
        const v = value();
        return e === undefined ? undefined : (w) => w.insert(e, Transform, v);
      }
      default:
        return next(4) || e === undefined ? undefined : (w) => w.despawn(e);
    }
  };
  for (let step = 0; step < 200; step++) {
    for (let n = next(4); n > 0; n--) {
      const change = edit();
      for (const app of apps) change?.(app.world);
    }
    for (const app of apps) app.step(0);
    expect(bits(apps[0] as App)).toEqual(bits(apps[1] as App));
  }
  expect(entities.filter((e) => apps[0]?.world.alive(e)).length).toBeGreaterThan(20);
});
