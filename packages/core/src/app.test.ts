import { expect, test } from "vitest";
import { type AppOptions, createApp } from "./app.ts";
import { ComponentKind, component, f32 } from "./component.ts";
import { definePlugin } from "./plugin.ts";
import { query, write } from "./query.ts";
import { AppBuildError, type BuildIssue } from "./registry.ts";
import { ResourceKind, resource } from "./resource.ts";
import {
  Extract,
  First,
  FixedUpdate,
  Last,
  PostUpdate,
  Render,
  ScheduleKind,
  Startup,
  Update,
} from "./schedule.ts";
import { res, SystemKind, SystemSetKind, system } from "./system.ts";
import { FixedTime, Time } from "./time.ts";

const Position = component("game.Position", 1, { x: f32 });
const Speed = resource("game.Speed", 1, { v: f32 });

async function started(options: AppOptions) {
  const app = createApp(options);
  await app.start();
  return app;
}

test("a System added to a Schedule runs once per Step with its Query and Resources bound", async () => {
  const move = system(
    "game.move",
    { q: query([write(Position)]), speed: res(Speed) },
    ({ q, speed }) => {
      q.forEach((p) => {
        p.x += speed.v;
      });
    },
  );
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Position).add(ResourceKind, Speed).addSystems(Update, [move]);
    },
    start({ world }) {
      world.insertResource(Speed, { v: 2 });
      world.spawn([Position, { x: 1 }]);
    },
  });
  const app = await started({ plugins: [game] });
  app.step(1 / 60);
  app.step(1 / 60);
  const xs: number[] = [];
  app.world.query(query([write(Position)])).forEach((p) => {
    xs.push(p.x);
  });
  expect(xs).toEqual([5]);
});

test("fixed update runs once per whole fixed step accumulated, at most maxFixedSteps times, and sees the fixed step as dt", async () => {
  const seen: number[][] = [];
  const fixed = system("game.fixed", { time: res(Time) }, ({ time }) => {
    seen.at(-1)?.push(time.dt);
  });
  const game = definePlugin({
    name: "game",
    build: (app) => {
      app.addSystems(FixedUpdate, [fixed]);
    },
  });
  const app = await started({
    plugins: [game],
    configure: { "icicle.app": { fixedStep: 1 / 64, maxFixedSteps: 4 } },
  });
  const accumulators: number[] = [];
  for (const dt of [1 / 64, 1 / 128, 1 / 128, 3 / 64 + 1 / 256, 1]) {
    seen.push([]);
    app.step(dt);
    accumulators.push(app.world.resource(FixedTime).accumulator);
  }
  expect(seen).toEqual([
    [1 / 64],
    [],
    [1 / 64],
    [1 / 64, 1 / 64, 1 / 64],
    [1 / 64, 1 / 64, 1 / 64, 1 / 64],
  ]);
  // Whole steps past the limit are dropped; the partial step carries over.
  expect(accumulators).toEqual([0, 1 / 128, 0, 1 / 256, 1 / 256]);
  expect(app.world.resource(Time)).toEqual({ dt: 1, elapsed: 1 + 5 / 64 + 1 / 256, frame: 5 });
});

/** A System that only records that it ran. */
const note = (id: string, log: string[]) =>
  system(id, {}, () => {
    log.push(id);
  });

function issuesOf(build: () => unknown): readonly BuildIssue[] {
  try {
    build();
  } catch (error) {
    if (error instanceof AppBuildError) return error.issues;
    throw error;
  }
  return [];
}

test("without constraints, Systems run in registration order: required Plugins first, then the App's list, then each Plugin's own order", async () => {
  const log: string[] = [];
  const base = definePlugin({
    name: "base",
    build: (app) => {
      app.addSystems(Update, [note("base.a", log), note("base.b", log)]);
    },
  });
  const game = definePlugin({
    name: "game",
    requires: [base],
    build: (app) => {
      app.addSystems(Update, [note("game.a", log)]);
    },
  });
  const extra = definePlugin({
    name: "extra",
    build: (app) => {
      app.addSystems(Update, [note("extra.a", log)]);
    },
  });
  const app = await started({ plugins: [extra, game] });
  app.step(0);
  expect(log).toEqual(["extra.a", "base.a", "base.b", "game.a"]);
});

test("explicit before and after constraints win over registration order, transitively", async () => {
  const log: string[] = [];
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .addSystems(Update, [note("game.a", log), note("game.b", log)])
        .addSystems(Update, [note("game.c", log)], { before: ["game.a"] })
        .order(SystemKind, "game.a", { after: ["game.b"] });
    },
  });
  const app = await started({ plugins: [game] });
  app.step(0);
  expect(log).toEqual(["game.b", "game.c", "game.a"]);
});

test("a System Set is an anchor for all its members, and Sets order against each other", async () => {
  const log: string[] = [];
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(SystemSetKind, { id: "game.physics" })
        .add(SystemSetKind, { id: "game.input" })
        .order(SystemSetKind, "game.input", { before: ["game.physics"] })
        .addSystems(Update, [note("game.late", log)], { after: ["game.physics"] })
        .addSystems(Update, [note("game.step", log), note("game.sync", log)], {
          in: ["game.physics"],
        })
        .addSystems(Update, [note("game.keys", log)], { in: ["game.input"] });
    },
  });
  const app = await started({ plugins: [game] });
  app.step(0);
  expect(log).toEqual(["game.keys", "game.step", "game.sync", "game.late"]);
});

test("unknown anchors fail the build with a suggestion", () => {
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .addSystems(Update, [note("game.b", [])])
        .addSystems(Update, [note("game.c", [])], { after: ["game.bb"] });
    },
  });
  expect(issuesOf(() => createApp({ plugins: [game] }))).toEqual([
    expect.objectContaining({
      code: "registry/unknown-id",
      id: "game.bb",
      hint: 'Did you mean "game.b"?',
    }),
  ]);
});

test("ordering cycles and unknown Schedules or System Sets fail the build together", () => {
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .addSystems(Update, [note("game.a", [])], { after: ["game.b"] })
        .addSystems(Update, [note("game.b", [])], { after: ["game.a"] })
        .addSystems("game.nowhere", [note("game.c", [])], { in: ["game.noSet"] });
    },
  });
  expect(issuesOf(() => createApp({ plugins: [game] })).map((i) => [i.code, i.id])).toEqual([
    ["registry/unknown-id", "game.nowhere"],
    ["registry/unknown-id", "game.noSet"],
    ["schedule/cycle", Update],
  ]);
});

test("a Step runs the main sequence in order, startup only in the first Step, and Plugin Schedules where they are anchored", async () => {
  const log: string[] = [];
  const main = [Startup, First, FixedUpdate, Update, PostUpdate, Last, Extract, Render];
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(ScheduleKind, { id: "game.late" })
        .order(ScheduleKind, "game.late", { after: [Update], before: [PostUpdate] })
        .addSystems("game.late", [note("game.inLate", log)]);
      for (const id of main) app.addSystems(id, [note(`game.in.${id.split(".")[1]}`, log)]);
    },
  });
  const app = await started({ plugins: [game] });
  app.step(1 / 60);
  expect(log).toEqual([
    "game.in.startup",
    "game.in.first",
    "game.in.fixedUpdate",
    "game.in.update",
    "game.inLate",
    "game.in.postUpdate",
    "game.in.last",
    "game.in.extract",
    "game.in.render",
  ]);
  log.length = 0;
  app.step(0);
  expect(log).toEqual([
    "game.in.first",
    "game.in.update",
    "game.inLate",
    "game.in.postUpdate",
    "game.in.last",
    "game.in.extract",
    "game.in.render",
  ]);
});
