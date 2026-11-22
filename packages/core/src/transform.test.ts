import { expect, test } from "vitest";
import { type App, createApp } from "./app.ts";
import type { Entity } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { definePlugin } from "./plugin.ts";
import { query, read } from "./query.ts";
import { PostUpdate } from "./schedule.ts";
import { SystemKind, system } from "./system.ts";
import { angle2d, GlobalTransform, Transform, TransformPlugin, transform2d } from "./transform.ts";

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

test("Systems after the icicle.transform Set in postUpdate see this Step's GlobalTransforms", async () => {
  const seen: number[][] = [];
  const late = definePlugin({
    name: "game",
    requires: [TransformPlugin],
    build(app) {
      app.addSystems(
        PostUpdate,
        [
          system("game.read", { q: query([read(GlobalTransform)]) }, ({ q }) => {
            q.forEach((g) => void seen.push(g.matrix));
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
        system("game.noPropagate", {}, () => {}),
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
