import { expect, test } from "vitest";
import { type AppOptions, createApp } from "./app.ts";
import {
  type AnyPlugin,
  definePlugin,
  definePluginGroup,
  type Host,
  type PluginRef,
} from "./plugin.ts";
import { AppBuildError, type BuildIssue } from "./registry.ts";
import { Update } from "./schedule.ts";
import { defineSystem, SystemKind, world } from "./system.ts";

const plain = (name: string, requires: PluginRef[] = []): AnyPlugin =>
  definePlugin({ name, requires, build: () => {} });

function issuesOf(options: AppOptions): [string, string][] {
  try {
    createApp(options);
  } catch (error) {
    if (error instanceof AppBuildError) return error.issues.map((i: BuildIssue) => [i.code, i.id]);
    throw error;
  }
  return [];
}

const pluginsOf = (options: AppOptions) =>
  createApp(options)
    .registryReport()
    .plugins.filter((p) => p.name !== "icicle.app")
    .map(({ name, config, addedBy }) => ({ name, config, addedBy }));

test("build runs at creation; start runs in Plugin order with the Host; dispose runs in reverse", async () => {
  const log: string[] = [];
  const host: Host = { sharedMemory: true, threads: true, canBlock: false, coreBudget: 8 };
  const tracer = (name: string, requires: AnyPlugin[] = []) =>
    definePlugin({
      name,
      requires,
      build: () => {
        log.push(`build ${name}`);
      },
      start: async (ctx) => {
        await Promise.resolve();
        log.push(`start ${name} ${ctx.host.coreBudget}`);
      },
      dispose: async () => {
        await Promise.resolve();
        log.push(`dispose ${name}`);
      },
    });
  const app = createApp({ plugins: [tracer("game", [tracer("base")])], host });
  expect(log).toEqual(["build base", "build game"]);
  expect(() => app.step(0)).toThrow("The App cannot step: it is created, not started.");
  await app.start();
  await app.dispose();
  expect(log.slice(2)).toEqual(["start base 8", "start game 8", "dispose game", "dispose base"]);
});

test("disposing an App during a Plugin's start waits and disposes each started Plugin once", async () => {
  const entered = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  const log: string[] = [];
  const game = definePlugin({
    name: "game",
    build() {},
    async start() {
      entered.resolve();
      await release.promise;
      log.push("started");
    },
    dispose() {
      log.push("disposed");
    },
  });
  const app = createApp({ plugins: [game] });
  const starting = app.start();
  await entered.promise;
  const disposed = Promise.all([app.dispose(), app.dispose()]);
  const caught = starting.then(
    () => undefined,
    (e: unknown) => e,
  );
  release.resolve();
  await disposed;
  expect(((await caught) as Error).message).toBe("The App was disposed during startup.");
  expect(log).toEqual(["started", "disposed"]);
  expect(() => app.step(0)).toThrow(/it is disposed/);
});

test("disposing an App waiting for its Task Pool terminates the Worker and rejects startup", async () => {
  let terminated = false;
  const app = createApp({
    plugins: [],
    workers: 1,
    executor: "parallel",
    host: {
      canBlock: true,
      sharedMemory: true,
      threads: true,
      coreBudget: 1,
      spawnTaskWorker: () => ({
        onMessage() {},
        postMessage() {},
        terminate() {
          terminated = true;
        },
      }),
    },
  });
  const caught = app.start().then(
    () => undefined,
    (e: unknown) => e,
  );
  await app.dispose();
  expect(((await caught) as Error).message).toBe("The App was disposed during startup.");
  expect(terminated).toBe(true);
});

test("a Plugin's failed cleanup still disposes earlier Plugins, the Executor and the Task Pool", async () => {
  const log: string[] = [];
  const host: Host = {
    canBlock: true,
    sharedMemory: true,
    threads: true,
    coreBudget: 1,
    spawnTaskWorker: () => ({
      onMessage: (listen) => listen({ type: "ready" }),
      postMessage() {},
      terminate: () => void log.push("worker"),
    }),
  };
  const addressed = (name: string, dispose: () => void) => ({
    module: import.meta.url,
    export: name,
    plugin: definePlugin({ name, build() {}, dispose }),
  });
  const failure = new Error("Plugin cleanup failed");
  const app = createApp({
    plugins: [
      addressed("base", () => void log.push("base")),
      addressed("game", () => {
        log.push("game");
        throw failure;
      }),
    ],
    host,
    executor(ctx) {
      ctx.taskPool();
      return { ...ctx.single(), dispose: () => void log.push("executor") };
    },
  });
  await app.start();
  const results = await Promise.allSettled([app.dispose(), app.dispose()]);
  expect(log).toEqual(["game", "base", "executor", "worker"]);
  expect(results).toEqual([
    { status: "rejected", reason: failure },
    { status: "rejected", reason: failure },
  ]);
});

test("a failing App start cleans up the Plugins already started and reports the startup error", async () => {
  const log: string[] = [];
  const failure = new Error("Game startup failed");
  const app = createApp({
    plugins: [
      definePlugin({
        name: "base",
        build() {},
        dispose() {
          log.push("base");
          throw new Error("Base cleanup failed");
        },
      }),
      definePlugin({
        name: "game",
        build() {},
        start() {
          throw failure;
        },
      }),
    ],
  });
  await expect(app.start()).rejects.toBe(failure);
  expect(log).toEqual(["base"]);
  expect(() => app.step(0)).toThrow(/it is disposed/);
});

test("a Step is marked in progress, and a System cannot start another Step of its own App", async () => {
  let inner: unknown;
  const flags: boolean[] = [];
  const app = createApp({
    plugins: [
      definePlugin({
        name: "game",
        build: (b) => {
          b.addSystems(Update, [
            defineSystem({
              id: "game.reenter",
              params: { w: world() },
              run: () => {
                flags.push(app.stepping);
                try {
                  app.step(0);
                } catch (error) {
                  inner = error;
                }
              },
            }),
          ]);
        },
      }),
    ],
  });
  await app.start();
  app.step(0);
  expect(flags).toEqual([true]);
  expect(app.stepping).toBe(false);
  expect(String(inner)).toContain("A Step is already running");
});

test("Plugins resolve depth first: each after what it requires, once, in the App's list order", () => {
  const core = plain("icicle.core");
  const render = plain("icicle.render", [core]);
  const game = plain("game", [render, core]);
  expect(pluginsOf({ plugins: [plain("acme.tools"), game] })).toEqual([
    { name: "acme.tools", config: {}, addedBy: "app" },
    { name: "icicle.core", config: {}, addedBy: "requires of icicle.render" },
    { name: "icicle.render", config: {}, addedBy: "requires of game" },
    { name: "game", config: {}, addedBy: "app" },
  ]);
});

test("a requires cycle fails the build and names the cycle", () => {
  const a: { requires: AnyPlugin[] } & AnyPlugin = { name: "acme.a", requires: [], build() {} };
  const b = plain("acme.b", [a]);
  a.requires.push(b);
  expect(() => createApp({ plugins: [a] })).toThrow(
    'Plugins require each other in a cycle: "acme.a" -> "acme.b" -> "acme.a".',
  );
});

test("config must be JSON data; defaults merge with the outermost referrer's config, and peers that disagree fail", () => {
  const outline = definePlugin({
    name: "acme.outline",
    defaults: { width: 1.5, color: [0, 0, 0, 1] },
    build: () => {},
  });
  const tool = plain("acme.tool", [[outline, { width: 3 }]]);
  const game = plain("game", [tool, [outline, { width: 2 }]]);
  expect(pluginsOf({ plugins: [game] })[0]?.config).toEqual({ width: 2, color: [0, 0, 0, 1] });
  expect(
    pluginsOf({ plugins: [game], configure: { "acme.outline": { color: [1, 1, 1, 1] } } })[0]
      ?.config,
  ).toEqual({ width: 1.5, color: [1, 1, 1, 1] });

  const peer = plain("acme.peer", [[outline, { width: 4 }]]);
  expect(issuesOf({ plugins: [tool, peer] })).toEqual([["plugin/config-conflict", "acme.outline"]]);
  expect(() =>
    createApp({ plugins: [[outline, { width: 2, onHit: (() => {}) as never }]] }),
  ).toThrow('Config of Plugin "acme.outline" is not JSON data: "onHit" is a function.');
  expect(() => createApp({ plugins: [[outline, { color: [0, new Date() as never] }]] })).toThrow(
    '"color[1]" is a Date',
  );
});

test("one Plugin per Backend contract; requiring a contract id needs a provider", () => {
  const jolt = definePlugin({ name: "icicle.jolt", provides: "icicle.physics", build: () => {} });
  const other = definePlugin({ name: "acme.bullet", provides: "icicle.physics", build: () => {} });
  const ragdoll = plain("acme.ragdoll", ["icicle.physics"]);
  expect(createApp({ plugins: [ragdoll, jolt] }).registryReport().backends).toEqual({
    "icicle.physics": "icicle.jolt",
  });
  expect(issuesOf({ plugins: [ragdoll] })).toEqual([["plugin/missing-provider", "icicle.physics"]]);
  expect(issuesOf({ plugins: [jolt, other] })).toEqual([
    ["plugin/duplicate-provider", "icicle.physics"],
  ]);
});

test("Plugin Groups expand in order and can drop, swap, configure and insert members", () => {
  const configurable = (name: string) =>
    definePlugin({ name, defaults: { level: 0 }, build: () => {} });
  const group = definePluginGroup("RenderPlugins", [
    configurable("icicle.gpu"),
    configurable("icicle.shadow"),
    configurable("icicle.cull"),
  ]);
  const custom = group
    .without("icicle.shadow")
    .replace("icicle.cull", configurable("acme.hiz"))
    .configure("icicle.gpu", { level: 2 })
    .add(configurable("acme.outline"), { after: "icicle.gpu" });
  expect(custom.members.map((m) => m.plugin.name)).toEqual([
    "icicle.gpu",
    "acme.outline",
    "acme.hiz",
  ]);
  expect(pluginsOf({ plugins: [custom] })).toEqual([
    { name: "icicle.gpu", config: { level: 2 }, addedBy: "app" },
    { name: "acme.outline", config: { level: 0 }, addedBy: "app" },
    { name: "acme.hiz", config: { level: 0 }, addedBy: "app" },
  ]);
  expect(
    issuesOf({ plugins: [group.without("icicle.nope").configure("icicle.nada", {})] }),
  ).toEqual([
    ["plugin/unknown-member", "icicle.nope"],
    ["plugin/unknown-member", "icicle.nada"],
  ]);
});

test("a Plugin removed by a group or by the App's without fails the build if a remaining Plugin requires it", () => {
  const shadow = plain("icicle.shadow");
  const group = definePluginGroup("RenderPlugins", [plain("icicle.gpu"), shadow]);
  const toon = plain("acme.toonShadow", [shadow]);
  expect(issuesOf({ plugins: [group.without("icicle.shadow"), toon] })).toEqual([
    ["plugin/removed-but-required", "icicle.shadow"],
  ]);
  expect(pluginsOf({ plugins: [group], without: ["icicle.shadow"] }).map((p) => p.name)).toEqual([
    "icicle.gpu",
  ]);
  expect(issuesOf({ plugins: [group, toon], without: ["icicle.shadow"] })).toEqual([
    ["plugin/removed-but-required", "icicle.shadow"],
  ]);
  expect(issuesOf({ plugins: [group], without: ["icicle.nope"], configure: { x: {} } })).toEqual([
    ["plugin/unknown", "icicle.nope"],
    ["plugin/unknown", "x"],
  ]);
});

test("Overrides resolve along the requires graph: the outer Plugin wins and unrelated peers conflict", () => {
  const nop = () => {};
  const base = definePlugin({
    name: "icicle.base",
    build: (app) => {
      app.addSystems(Update, [defineSystem({ id: "icicle.propagate", run: nop })]);
    },
  });
  const replacing = (name: string, requires: PluginRef[]) =>
    definePlugin({
      name,
      requires,
      build: (app) => {
        app.replace(
          SystemKind,
          "icicle.propagate",
          defineSystem({ id: `${name}.propagate`, run: nop }),
        );
      },
    });
  const hiz = replacing("acme.hiz", [base]);
  const gpu = replacing("foo.gpu", [base]);
  expect(issuesOf({ plugins: [hiz, gpu] })).toEqual([
    ["registry/override-conflict", "icicle.propagate"],
  ]);
  const game = replacing("game", [hiz, gpu]);
  const entry = createApp({ plugins: [game] })
    .registryReport()
    .entries.find((e) => e.id === "icicle.propagate");
  expect(entry).toMatchObject({ overriddenBy: "game", replacement: "game.propagate" });
});

test("a Backend can replace entries of the Plugin that requires its contract and that it requires", () => {
  const nop = () => {};
  const contract = definePlugin({
    name: "icicle.physics",
    requires: ["icicle.physics"],
    build: (app) => {
      app.addSystems(Update, [defineSystem({ id: "icicle.physics.step", run: nop })]);
    },
  });
  const backend = definePlugin({
    name: "icicle.jolt",
    provides: "icicle.physics",
    requires: [contract],
    build: (app) => {
      app.replace(
        SystemKind,
        "icicle.physics.step",
        defineSystem({ id: "icicle.jolt.step", run: nop }),
      );
    },
  });
  const entry = createApp({ plugins: [backend] })
    .registryReport()
    .entries.find((e) => e.id === "icicle.physics.step");
  expect(entry).toMatchObject({ overriddenBy: "icicle.jolt", replacement: "icicle.jolt.step" });
});

test("Plugin names follow the id rules and keep out of reserved Namespaces", () => {
  expect(
    issuesOf({
      plugins: [plain("Game"), plain("world.tools"), plain("editor.tools"), plain("acme.ok")],
    }),
  ).toEqual([
    ["plugin/invalid-name", "Game"],
    ["plugin/reserved-namespace", "world.tools"],
    ["plugin/reserved-namespace", "editor.tools"],
  ]);
});
