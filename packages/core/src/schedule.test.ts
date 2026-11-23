import { expect, test } from "vitest";
import { type App, type AppOptions, createApp } from "./app.ts";
import { ComponentKind, component, f32, objectComponent } from "./component.ts";
import { MessageKind, message } from "./message.ts";
import { type AppBuilder, definePlugin } from "./plugin.ts";
import { query, read, write } from "./query.ts";
import { AppBuildError } from "./registry.ts";
import { objectResource, ResourceKind, resource } from "./resource.ts";
import { Extract, FixedUpdate, Update } from "./schedule.ts";
import {
  logger,
  readMessages,
  res,
  resMut,
  SystemKind,
  SystemSetKind,
  system,
  world,
  writeMessages,
} from "./system.ts";

const Position = component("game.Position", 1, { x: f32 });
const Velocity = component("game.Velocity", 1, { x: f32 });
const Brain = objectComponent<{ plan: string }>("game.Brain", 1);
const Score = resource("game.Score", 1, { value: f32 });
const Audio = objectResource<{ volume: number }>("game.Audio", 1);

const note = (id: string, log: string[]) =>
  system(id, {}, () => {
    log.push(id);
  });

async function run(build: (app: AppBuilder) => void, options: Partial<AppOptions> = {}) {
  const app = createApp({ plugins: [definePlugin({ name: "game", build })], ...options });
  await app.start();
  app.step(0);
  return app;
}

const systemsOf = (app: App, schedule: string) =>
  app.scheduleReport().schedules.find((s) => s.id === schedule)?.systems ?? [];

test("a replaced System runs in the original's slot with the original's anchors, and its own Access", async () => {
  const log: string[] = [];
  const base = definePlugin({
    name: "game.base",
    build(app) {
      app
        .add(ComponentKind, Position)
        .add(ComponentKind, Velocity)
        .addSystems(Update, [note("game.first", log)])
        .addSystems(
          Update,
          [system("game.propagate", { q: query([write(Position)]) }, () => log.push("old"))],
          { after: ["game.last"] },
        )
        .addSystems(Update, [note("game.last", log)]);
    },
  });
  const mine = system("game.myPropagate", { q: query([read(Position), write(Velocity)]) }, () => {
    log.push("new");
  });
  const game = definePlugin({
    name: "game",
    requires: [base],
    build(app) {
      app.replace(SystemKind, "game.propagate", mine);
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  app.step(0);
  expect(log).toEqual(["game.first", "game.last", "new"]);
  expect(systemsOf(app, Update)[2]).toMatchObject({
    id: "game.propagate",
    plugin: "game.base",
    overriddenBy: "game",
    after: ["game.last"],
    read: ["game.Position"],
    write: ["game.Velocity"],
  });
});

test("a disabled System keeps its slot: it never runs, but constraints through it still hold", async () => {
  const log: string[] = [];
  const app = await run((app) => {
    app
      .addSystems(Update, [note("game.c", log)], { after: ["game.b"] })
      .addSystems(Update, [note("game.b", log)], { after: ["game.a"] })
      .addSystems(Update, [note("game.a", log)])
      .disable(SystemKind, "game.b");
  });
  expect(log).toEqual(["game.a", "game.c"]);
  expect(systemsOf(app, Update).map((s) => [s.id, s.enabled])).toEqual([
    ["game.a", true],
    ["game.b", false],
    ["game.c", true],
  ]);
});

test("disabling a System Set disables every member", async () => {
  const log: string[] = [];
  await run((app) => {
    app
      .add(SystemSetKind, { id: "game.debug" })
      .addSystems(Update, [note("game.draw", log), note("game.log", log)], { in: ["game.debug"] })
      .addSystems(Update, [note("game.play", log)])
      .disable(SystemSetKind, "game.debug");
  });
  expect(log).toEqual(["game.play"]);
});

test("a System gets an Object Resource itself, and fails clearly when it was never inserted", async () => {
  const volumes: number[] = [];
  const listen = system("game.listen", { a: res(Audio) }, ({ a }) => {
    volumes.push(a.volume);
  });
  const build = (app: AppBuilder) => {
    app.add(ResourceKind, Audio).addSystems(Update, [listen]);
  };
  await expect(run(build)).rejects.toThrow(
    'System "game.listen" reads Resource "game.Audio", which has not been inserted.',
  );
  const app = createApp({ plugins: [definePlugin({ name: "game", build })] });
  await app.start();
  app.world.insertResource(Audio, { volume: 0.5 });
  app.step(0);
  expect(volumes).toEqual([0.5]);
});

test("Pinned is inferred from Object Components, Object Resources, the World and the Extract Schedule; Message readers and loggers are not Pinned", () => {
  const nop = () => {};
  const Hit = message("game.Hit", { damage: f32 });
  const built = createApp({
    plugins: [
      definePlugin({
        name: "game",
        build(app) {
          app
            .add(ComponentKind, Position)
            .add(ComponentKind, Brain)
            .add(ResourceKind, Audio)
            .add(ResourceKind, Score)
            .add(MessageKind, Hit)
            .addSystems(Update, [
              system("game.pod", { q: query([write(Position)]), s: resMut(Score) }, nop),
              system("game.think", { q: query([read(Brain)]) }, nop),
              system("game.sound", { a: res(Audio) }, nop),
              system("game.declared", {}, nop, { pinned: true }),
              system("game.spawner", { w: world() }, nop),
              system("game.hit", { m: writeMessages(Hit) }, nop),
              system("game.hurt", { m: readMessages(Hit) }, nop),
              system("game.say", { log: logger() }, nop),
            ])
            .addSystems(Extract, [system("game.extract", { q: query([read(Position)]) }, nop)]);
        },
      }),
    ],
  });
  const flags = [...systemsOf(built, Update), ...systemsOf(built, Extract)].map((s) => [
    s.id,
    s.pinned,
    s.exclusive,
  ]);
  expect(flags).toEqual([
    ["game.pod", false, false],
    ["game.think", true, false],
    ["game.sound", true, false],
    ["game.declared", true, false],
    ["game.spawner", true, true],
    ["game.hit", false, false],
    ["game.hurt", false, false],
    ["game.say", false, false],
    ["game.extract", true, false],
  ]);
});

test("the Schedule Report names the Query a sliced System is sliced by", () => {
  const app = createApp({
    plugins: [
      definePlugin({
        name: "game",
        build(app) {
          app
            .add(ComponentKind, Position)
            .addSystems(Update, [
              system("game.move", { q: query([write(Position)]) }, () => {}, { parallel: "q" }),
              system("game.stay", { q: query([write(Position)]) }, () => {}),
            ]);
        },
      }),
    ],
  });
  expect(systemsOf(app, Update).map((s) => s.parallel)).toEqual(["q", undefined]);
});

const contested = (app: AppBuilder, ordered: boolean) => {
  const nop = () => {};
  app
    .add(ComponentKind, Position)
    .add(ResourceKind, Score)
    .addSystems(Update, [
      system("game.readA", { q: query([read(Position)]) }, nop),
      system("game.readB", { q: query([read(Position)]), s: res(Score) }, nop),
      system("game.writeA", { s: resMut(Score) }, nop),
    ])
    .addSystems(
      Update,
      [system("game.writeB", { q: query([write(Position)]), s: resMut(Score) }, nop)],
      ordered ? { after: ["game.writeA", "game.readA"] } : {},
    );
};

test("conflicting Systems ordered only by registration order are reported as ambiguities", async () => {
  const update = (app: App) => app.scheduleReport().schedules.find((s) => s.id === Update);
  const loose = update(await run((app) => contested(app, false)));
  expect(loose?.conflicts).toEqual([
    ["game.readA", "game.writeB"],
    ["game.readB", "game.writeA"],
    ["game.readB", "game.writeB"],
    ["game.writeA", "game.writeB"],
  ]);
  expect(loose?.ambiguities).toEqual(loose?.conflicts);
  const ordered = update(await run((app) => contested(app, true)));
  expect(ordered?.conflicts).toEqual(loose?.conflicts);
  expect(ordered?.ambiguities).toEqual([
    ["game.readB", "game.writeA"],
    ["game.readB", "game.writeB"],
  ]);
});

test("a changed filter reads its Component, so a writer and a changed-only reader conflict", async () => {
  const nop = () => {};
  const app = await run((app) => {
    app
      .add(ComponentKind, Position)
      .add(ComponentKind, Velocity)
      .addSystems(Update, [
        system("game.push", { q: query([write(Velocity)]) }, nop),
        system("game.watch", { q: query([read(Position)], { changed: [Velocity] }) }, nop),
      ])
      .addSystems(
        Update,
        [system("game.react", { q: query([read(Position)], { changed: [Velocity] }) }, nop)],
        {
          after: ["game.push"],
        },
      );
  });
  const update = app.scheduleReport().schedules.find((s) => s.id === Update);
  expect(systemsOf(app, Update).find((s) => s.id === "game.watch")?.read).toEqual([
    "game.Position",
    "game.Velocity",
  ]);
  expect(update?.conflicts).toEqual([
    ["game.push", "game.watch"],
    ["game.push", "game.react"],
  ]);
  expect(update?.ambiguities).toEqual([["game.push", "game.watch"]]);
});

test("ambiguity can be configured to fail the build", () => {
  let error: unknown;
  try {
    createApp({
      plugins: [definePlugin({ name: "game", build: (app) => contested(app, true) })],
      ambiguity: "error",
    });
  } catch (e) {
    error = e;
  }
  expect(error).toBeInstanceOf(AppBuildError);
  expect((error as AppBuildError).issues.map((i) => i.code)).toEqual([
    "schedule/ambiguity",
    "schedule/ambiguity",
  ]);
  expect((error as AppBuildError).message).toContain(
    'Systems "game.readB" and "game.writeA" in Schedule "icicle.update" conflict and are ordered only by registration order.',
  );
});

test("Schedule Report", async () => {
  const app = await run((app) => {
    contested(app, true);
    app
      .add(SystemSetKind, { id: "game.physics" })
      .addSystems(FixedUpdate, [system("game.step", {}, () => {}, { edit: "run" })], {
        in: ["game.physics"],
      })
      .addSystems(Extract, [
        note("game.extract", []),
        system("game.debug", {}, () => {}, { edit: "skip" }),
      ]);
  });
  expect(app.scheduleReport()).toMatchInlineSnapshot(`
    {
      "hash": "678b3b0501dc3396",
      "schedules": [
        {
          "ambiguities": [],
          "conflicts": [],
          "id": "icicle.startup",
          "systems": [],
        },
        {
          "ambiguities": [],
          "conflicts": [
            [
              "icicle.applyAssetLoads",
              "icicle.spawnSceneInstances",
            ],
          ],
          "id": "icicle.first",
          "systems": [
            {
              "after": [],
              "before": [],
              "edit": "run",
              "enabled": true,
              "exclusive": false,
              "id": "icicle.applyAssetLoads",
              "overriddenBy": null,
              "pinned": true,
              "plugin": "icicle.app",
              "read": [],
              "sets": [],
              "write": [
                "icicle.AssetEvent",
                "icicle.Assets",
              ],
            },
            {
              "after": [
                "icicle.applyAssetLoads",
              ],
              "before": [],
              "edit": "run",
              "enabled": true,
              "exclusive": true,
              "id": "icicle.spawnSceneInstances",
              "overriddenBy": null,
              "pinned": true,
              "plugin": "icicle.app",
              "read": [
                "icicle.AssetEvent",
              ],
              "sets": [],
              "write": [],
            },
          ],
        },
        {
          "ambiguities": [],
          "conflicts": [],
          "id": "icicle.fixedUpdate",
          "systems": [
            {
              "after": [],
              "before": [],
              "edit": "run",
              "enabled": true,
              "exclusive": false,
              "id": "game.step",
              "overriddenBy": null,
              "pinned": false,
              "plugin": "game",
              "read": [],
              "sets": [
                "game.physics",
              ],
              "write": [],
            },
          ],
        },
        {
          "ambiguities": [
            [
              "game.readB",
              "game.writeA",
            ],
            [
              "game.readB",
              "game.writeB",
            ],
          ],
          "conflicts": [
            [
              "game.readA",
              "game.writeB",
            ],
            [
              "game.readB",
              "game.writeA",
            ],
            [
              "game.readB",
              "game.writeB",
            ],
            [
              "game.writeA",
              "game.writeB",
            ],
          ],
          "id": "icicle.update",
          "systems": [
            {
              "after": [],
              "before": [],
              "edit": "skip",
              "enabled": true,
              "exclusive": false,
              "id": "game.readA",
              "overriddenBy": null,
              "pinned": false,
              "plugin": "game",
              "read": [
                "game.Position",
              ],
              "sets": [],
              "write": [],
            },
            {
              "after": [],
              "before": [],
              "edit": "skip",
              "enabled": true,
              "exclusive": false,
              "id": "game.readB",
              "overriddenBy": null,
              "pinned": false,
              "plugin": "game",
              "read": [
                "game.Position",
                "game.Score",
              ],
              "sets": [],
              "write": [],
            },
            {
              "after": [],
              "before": [],
              "edit": "skip",
              "enabled": true,
              "exclusive": false,
              "id": "game.writeA",
              "overriddenBy": null,
              "pinned": false,
              "plugin": "game",
              "read": [],
              "sets": [],
              "write": [
                "game.Score",
              ],
            },
            {
              "after": [
                "game.writeA",
                "game.readA",
              ],
              "before": [],
              "edit": "skip",
              "enabled": true,
              "exclusive": false,
              "id": "game.writeB",
              "overriddenBy": null,
              "pinned": false,
              "plugin": "game",
              "read": [],
              "sets": [],
              "write": [
                "game.Position",
                "game.Score",
              ],
            },
          ],
        },
        {
          "ambiguities": [],
          "conflicts": [],
          "id": "icicle.postUpdate",
          "systems": [],
        },
        {
          "ambiguities": [],
          "conflicts": [],
          "id": "icicle.last",
          "systems": [],
        },
        {
          "ambiguities": [],
          "conflicts": [],
          "id": "icicle.extract",
          "systems": [
            {
              "after": [],
              "before": [],
              "edit": "run",
              "enabled": true,
              "exclusive": false,
              "id": "game.extract",
              "overriddenBy": null,
              "pinned": true,
              "plugin": "game",
              "read": [],
              "sets": [],
              "write": [],
            },
            {
              "after": [],
              "before": [],
              "edit": "skip",
              "enabled": true,
              "exclusive": false,
              "id": "game.debug",
              "overriddenBy": null,
              "pinned": true,
              "plugin": "game",
              "read": [],
              "sets": [],
              "write": [],
            },
          ],
        },
        {
          "ambiguities": [],
          "conflicts": [],
          "id": "icicle.render",
          "systems": [],
        },
      ],
    }
  `);
});
