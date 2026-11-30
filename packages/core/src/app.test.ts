import { expect, test } from "vitest";
import { type AppOptions, createApp } from "./app.ts";
import { ComponentKind, defineComponent, f32 } from "./component.ts";
import { defineMessage, MessageKind } from "./message.ts";
import { definePlugin } from "./plugin.ts";
import { query, read, write } from "./query.ts";
import { AppBuildError, type BuildIssue } from "./registry.ts";
import { defineResource, ResourceKind } from "./resource.ts";
import { worldHash } from "./scene.ts";
import {
  defineSchedule,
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
import {
  defineSystem,
  defineSystemSet,
  readMessages,
  res,
  resMut,
  SystemKind,
  SystemSetKind,
  world,
  writeMessages,
} from "./system.ts";
import { FixedTime, Rng, random, Time } from "./time.ts";

const Position = defineComponent("game.Position", { x: f32 });
const Speed = defineResource("game.Speed", { v: f32 });

async function started(options: AppOptions) {
  const app = createApp(options);
  await app.start();
  return app;
}

test("a System added to a Schedule runs once per Step with its Query and Resources bound", async () => {
  const move = defineSystem({
    id: "game.move",
    params: { q: query([write(Position)]), speed: res(Speed) },
    run: ({ q, speed }) => {
      q.forEach((p) => {
        p.x += speed.v;
      });
    },
  });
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
  const fixed = defineSystem({
    id: "game.fixed",
    params: { time: res(Time) },
    run: ({ time }) => {
      seen.at(-1)?.push(time.dt);
    },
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

test("every System run gets a strictly greater World tick, so its Queries see changes since their last run", async () => {
  const ticks: number[] = [];
  const stamp = (id: string) =>
    defineSystem({
      id,
      params: { w: world() },
      run: ({ w }) => {
        ticks.push(w.tick);
      },
    });
  const game = definePlugin({
    name: "game",
    build: (app) => {
      app
        .addSystems(FixedUpdate, [stamp("game.fixed")])
        .addSystems(Update, [stamp("game.a"), stamp("game.b")]);
    },
  });
  const app = await started({ plugins: [game], configure: { "icicle.app": { fixedStep: 0.5 } } });
  app.step(1);
  app.step(0.5);
  // Each Schedule's Sync Point takes a tick too, even with no Systems: startup takes 1, first runs the Assets System at 2 and syncs at 3.
  expect(ticks).toEqual([5, 7, 9, 10, 19, 21, 22]);
});

test("a write between Steps is seen as changed by the next run of the last System", async () => {
  const seen: number[] = [];
  const game = definePlugin({
    name: "game",
    build: (app) => {
      app.add(ComponentKind, Position).addSystems(Last, [
        defineSystem({
          id: "game.watch",
          params: { q: query([read(Position)], { changed: [Position] }) },
          run: ({ q }) => {
            let n = 0;
            q.forEach(() => {
              n++;
            });
            seen.push(n);
          },
        }),
      ]);
    },
  });
  const app = await started({ plugins: [game] });
  const e = app.world.spawn([Position]);
  app.step(0);
  app.step(0);
  const row = app.world.query(query([write(Position)])).get(e);
  if (row) row[0].x = 5;
  app.step(0);
  expect(seen).toEqual([1, 0, 1]);
});

test("change detection keeps working when the u32 World tick wraps around", async () => {
  const seen: number[] = [];
  const game = definePlugin({
    name: "game",
    build: (app) => {
      app.add(ComponentKind, Position).addSystems(Update, [
        defineSystem({
          id: "game.touch",
          params: { q: query([write(Position)]), time: res(Time) },
          run: ({ q, time }) => {
            if (time.frame % 2 === 0) for (const _ of q.chunks());
          },
        }),
        defineSystem({
          id: "game.watch",
          params: { q: query([read(Position)], { changed: [Position] }) },
          run: ({ q }) => {
            let n = 0;
            q.forEach(() => {
              n++;
            });
            seen.push(n);
          },
        }),
      ]);
    },
    start: ({ world }) => {
      world.spawn([Position]);
    },
  });
  const app = await started({ plugins: [game] });
  app.world.tick = 2 ** 32 - 5;
  for (let i = 0; i < 6; i++) app.step(0);
  expect(seen).toEqual([1, 0, 1, 0, 1, 0]);
});

test("a column untouched for most of the u32 tick range is still not seen as changed", async () => {
  const seen: number[] = [];
  const game = definePlugin({
    name: "game",
    build: (app) => {
      app.add(ComponentKind, Position).addSystems(Update, [
        defineSystem({
          id: "game.watch",
          params: { q: query([read(Position)], { changed: [Position] }) },
          run: ({ q }) => {
            let n = 0;
            q.forEach(() => {
              n++;
            });
            seen.push(n);
          },
        }),
      ]);
    },
    start: ({ world }) => {
      world.spawn([Position]);
    },
  });
  const app = await started({ plugins: [game] });
  app.step(0);
  // Over three quarters of the range later, a plain wrapped comparison would call tick 0 new.
  app.world.tick = 13 * 2 ** 28 - 1;
  app.step(0);
  expect(seen).toEqual([1, 0]);
});

test("Registry Report lists the resolved Plugins, kinds and entries, with a hash of the structure", () => {
  const nop = () => {};
  const base = definePlugin({
    name: "acme.base",
    defaults: { level: 1 },
    provides: "acme.thing",
    build: (app) => {
      app.addSystems(Update, [
        defineSystem({ id: "acme.tick", run: nop }),
        defineSystem({ id: "acme.tock", run: nop }),
      ]);
    },
  });
  const game = definePlugin({
    name: "game",
    requires: [base, "acme.thing"],
    build: (app) => {
      app
        .add(ComponentKind, Position)
        .replace(SystemKind, "acme.tick", defineSystem({ id: "game.tick", run: nop }))
        .disable(SystemKind, "acme.tock");
    },
  });
  const report = createApp({ plugins: [game] }).registryReport();
  expect(report).toMatchInlineSnapshot(`
    {
      "backends": {
        "acme.thing": "acme.base",
      },
      "entries": [
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.startup",
          "kind": "icicle.schedule",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [
            "icicle.startup",
          ],
          "before": [],
          "enabled": true,
          "id": "icicle.first",
          "kind": "icicle.schedule",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [
            "icicle.first",
          ],
          "before": [],
          "enabled": true,
          "id": "icicle.fixedUpdate",
          "kind": "icicle.schedule",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [
            "icicle.fixedUpdate",
          ],
          "before": [],
          "enabled": true,
          "id": "icicle.update",
          "kind": "icicle.schedule",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [
            "icicle.update",
          ],
          "before": [],
          "enabled": true,
          "id": "icicle.postUpdate",
          "kind": "icicle.schedule",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [
            "icicle.postUpdate",
          ],
          "before": [],
          "enabled": true,
          "id": "icicle.last",
          "kind": "icicle.schedule",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [
            "icicle.last",
          ],
          "before": [],
          "enabled": true,
          "id": "icicle.extract",
          "kind": "icicle.schedule",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [
            "icicle.extract",
          ],
          "before": [],
          "enabled": true,
          "id": "icicle.render",
          "kind": "icicle.schedule",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.Time",
          "kind": "icicle.resource",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.FixedTime",
          "kind": "icicle.resource",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.Rng",
          "kind": "icicle.resource",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.FramePacing",
          "kind": "icicle.resource",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.StepNumber",
          "kind": "icicle.resource",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.RedrawRequest",
          "kind": "icicle.resource",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.ScreenMessages",
          "kind": "icicle.resource",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.Assets",
          "kind": "icicle.resource",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.ChildOf",
          "kind": "icicle.component",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.SceneId",
          "kind": "icicle.component",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.SceneInstance",
          "kind": "icicle.component",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.SpawnedScene",
          "kind": "icicle.component",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "game.Position",
          "kind": "icicle.component",
          "overriddenBy": null,
          "plugin": "game",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.AssetEvent",
          "kind": "icicle.message",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.scene",
          "kind": "icicle.assetKind",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.script",
          "kind": "icicle.assetKind",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.shader",
          "kind": "icicle.assetKind",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "icicle.applyAssetLoads",
          "kind": "icicle.system",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [
            "icicle.applyAssetLoads",
          ],
          "before": [],
          "enabled": true,
          "id": "icicle.spawnSceneInstances",
          "kind": "icicle.system",
          "overriddenBy": null,
          "plugin": "icicle.app",
        },
        {
          "after": [],
          "before": [],
          "enabled": true,
          "id": "acme.tick",
          "kind": "icicle.system",
          "overriddenBy": "game",
          "plugin": "acme.base",
          "replacement": "game.tick",
        },
        {
          "after": [],
          "before": [],
          "enabled": false,
          "id": "acme.tock",
          "kind": "icicle.system",
          "overriddenBy": "game",
          "plugin": "acme.base",
        },
      ],
      "executor": {
        "kind": "single",
        "reason": "The Host cannot share memory between threads.",
      },
      "hash": "31922f2d574733e7",
      "kinds": [
        {
          "id": "icicle.schedule",
          "verbs": [
            "add",
            "order",
          ],
        },
        {
          "id": "icicle.resource",
          "verbs": [
            "add",
          ],
        },
        {
          "id": "icicle.component",
          "verbs": [
            "add",
          ],
        },
        {
          "id": "icicle.message",
          "verbs": [
            "add",
          ],
        },
        {
          "id": "icicle.assetKind",
          "verbs": [
            "add",
            "replace",
            "disable",
          ],
        },
        {
          "id": "icicle.system",
          "verbs": [
            "add",
            "replace",
            "disable",
            "order",
          ],
        },
      ],
      "plugins": [
        {
          "addedBy": "app",
          "config": {
            "fixedStep": 0.016666666666666666,
            "maxFixedSteps": 4,
            "seed": 0,
          },
          "defaults": {
            "fixedStep": 0.016666666666666666,
            "maxFixedSteps": 4,
            "seed": 0,
          },
          "name": "icicle.app",
          "provides": null,
          "requires": [],
        },
        {
          "addedBy": "requires of game",
          "config": {
            "level": 1,
          },
          "defaults": {
            "level": 1,
          },
          "name": "acme.base",
          "provides": "acme.thing",
          "requires": [],
        },
        {
          "addedBy": "app",
          "config": {},
          "defaults": {},
          "name": "game",
          "provides": null,
          "requires": [
            "acme.base",
            "acme.thing",
          ],
        },
      ],
    }
  `);
  const reconfigured = createApp({ plugins: [game], configure: { "acme.base": { level: 2 } } });
  expect(reconfigured.registryReport().hash).not.toBe(report.hash);
  expect(createApp({ plugins: [game] }).registryReport().hash).toBe(report.hash);
});

test("the same seed, inputs and dt sequence give the same World twice; another seed does not", async () => {
  const game = definePlugin({
    name: "game",
    build: (app) => {
      app
        .add(ComponentKind, Position)
        .addSystems(Update, [
          defineSystem({
            id: "game.spawn",
            params: { w: world(), rng: resMut(Rng) },
            run: ({ w, rng }) => {
              if (random(rng) < 0.5) w.spawn([Position, { x: random(rng) }]);
            },
          }),
        ])
        .addSystems(FixedUpdate, [
          defineSystem({
            id: "game.drift",
            params: { q: query([write(Position)]), rng: resMut(Rng), time: res(Time) },
            run: ({ q, rng, time }) => {
              q.forEach((p) => {
                p.x += random(rng) * time.dt;
              });
            },
          }),
        ]);
    },
  });
  const runOnce = async (seed: number) => {
    const app = await started({ plugins: [game], configure: { "icicle.app": { seed } } });
    for (let i = 0; i < 3; i++)
      for (const dt of [0.016, 0.02, 0.05, 0.001, 0.033, 0.1]) app.step(dt);
    const xs: number[] = [];
    app.world.query(query([read(Position)])).forEach((p, e) => {
      xs.push(e, p.x);
    });
    return { xs, rng: app.world.resource(Rng), time: app.world.resource(Time) };
  };
  const first = await runOnce(7);
  expect(first.xs.length).toBeGreaterThan(2);
  expect(await runOnce(7)).toEqual(first);
  expect((await runOnce(8)).xs).not.toEqual(first.xs);
});

/** A System that only records that it ran. */
const note = (id: string, log: string[]) =>
  defineSystem({
    id,
    run: () => {
      log.push(id);
    },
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
        .add(SystemSetKind, defineSystemSet("game.physics"))
        .add(SystemSetKind, defineSystemSet("game.input"))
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
        .add(ScheduleKind, defineSchedule("game.late"))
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

test("in Edit Mode, Steps leave the World Hash unchanged: startup, fixed update and update Systems are skipped and time stands still", async () => {
  const spawn = defineSystem({
    id: "game.spawn",
    params: { w: world(), rng: resMut(Rng) },
    run: ({ w, rng }) => {
      w.spawn([Position, { x: random(rng) }]);
    },
  });
  const move = defineSystem({
    id: "game.move",
    params: { q: query([write(Position)]) },
    run: ({ q }) => {
      q.forEach((p) => {
        p.x += 1;
      });
    },
  });
  const game = definePlugin({
    name: "game",
    build: (app) => {
      app
        .add(ComponentKind, Position)
        .addSystems(Startup, [spawn])
        .addSystems(FixedUpdate, [move])
        .addSystems(Update, [
          defineSystem({ id: "game.spawnMore", params: spawn.params, run: spawn.run }),
        ]);
    },
    start({ world }) {
      world.spawn([Position, { x: 1 }]);
    },
  });
  const app = await started({ plugins: [game], mode: "edit" });
  const before = worldHash(app.world).hash;
  for (let i = 0; i < 100; i++) app.step(1 / 60);
  expect(worldHash(app.world).hash).toBe(before);
});

test("in Edit Mode, a System's edit option overrides its Schedule's default: run in startup runs, skip in postUpdate does not", async () => {
  const log: string[] = [];
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .addSystems(Startup, [
          note("game.setup", log),
          defineSystem({
            id: "game.setupRender",
            edit: "run",
            run: () => log.push("game.setupRender"),
          }),
        ])
        .addSystems(Update, [note("game.play", log)])
        .addSystems(PostUpdate, [
          note("game.derive", log),
          defineSystem({
            id: "game.animate",
            edit: "skip",
            run: () => log.push("game.animate"),
          }),
        ]);
    },
  });
  const app = await started({ plugins: [game], mode: "edit" });
  app.step(0);
  app.step(0);
  expect(log).toEqual(["game.setupRender", "game.derive", "game.derive"]);
  const play = await started({ plugins: [game] });
  log.length = 0;
  play.step(0);
  expect(log).toEqual([
    "game.setup",
    "game.setupRender",
    "game.play",
    "game.derive",
    "game.animate",
  ]);
});

test("a Redraw of a Play App runs once what an Edit Mode Step runs, and leaves Time alone", async () => {
  const log: string[] = [];
  const game = definePlugin({
    name: "game",
    build(app) {
      for (const id of [Startup, First, FixedUpdate, Update, PostUpdate, Last, Extract, Render]) {
        app.addSystems(id, [note(`game.in.${id.split(".")[1]}`, log)]);
      }
      app.addSystems(PostUpdate, [
        defineSystem({ id: "game.animate", edit: "skip", run: () => log.push("game.animate") }),
      ]);
    },
  });
  const app = await started({ plugins: [game] });
  app.step(1 / 60);
  app.step(1 / 60);
  const time = app.world.resource(Time);
  log.length = 0;
  expect(app.redraw()).toBe(true);
  expect(log).toEqual([
    "game.in.first",
    "game.in.postUpdate",
    "game.in.last",
    "game.in.extract",
    "game.in.render",
  ]);
  expect(app.world.resource(Time)).toEqual(time);
});

test("a Redraw before the first Step runs nothing, and one from inside a System fails like a Step", async () => {
  const log: string[] = [];
  let failure: unknown;
  const game = definePlugin({
    name: "game",
    build(b) {
      b.addSystems(Render, [
        defineSystem({
          id: "game.redraw",
          run: () => {
            log.push("game.redraw");
            try {
              app.redraw();
            } catch (e) {
              failure = e;
            }
          },
        }),
      ]);
    },
  });
  const app = await started({ plugins: [game] });
  expect(app.redraw()).toBe(false);
  expect(log).toEqual([]);
  app.step(0);
  expect((failure as Error).message).toBe(
    "A Step is already running; Systems cannot step their own App.",
  );
});

test("Messages written in a Step are still read by the next Step after Redraws", async () => {
  const Ping = defineMessage("game.Ping", { n: f32 });
  const read: number[] = [];
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(MessageKind, Ping).addSystems(Update, [
        defineSystem({
          id: "game.hear",
          params: { pings: readMessages(Ping) },
          run: ({ pings }) => {
            for (const { n } of pings) read.push(n);
          },
        }),
        defineSystem({
          id: "game.say",
          params: { pings: writeMessages(Ping), time: res(Time) },
          run: ({ pings, time }) => {
            if (time.frame === 0) pings.write({ n: 7 });
          },
        }),
      ]);
    },
  });
  const app = await started({ plugins: [game] });
  app.step(1 / 60);
  for (let i = 0; i < 3; i++) app.redraw();
  app.step(1 / 60);
  expect(read).toEqual([7]);
});

test("onStep listeners hear each Redraw", async () => {
  const app = await started({ plugins: [] });
  let heard = 0;
  app.onStep(() => heard++);
  app.step(0);
  app.redraw();
  expect(heard).toBe(2);
});
