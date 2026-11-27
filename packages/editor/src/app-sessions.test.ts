// The test stands in for the Host: it builds Apps, serves them and answers the Host Methods.
import {
  AnimationPlugin,
  type App,
  type AppMode,
  createApp,
  createInspectionClient,
  defineAssetKind,
  defineAssetSource,
  defineImporter,
  defineMethod,
  definePlugin,
  encodeAnimationClip,
  type Host,
  type HostApp,
  hostMethods,
  IcicleError,
  InspectionPlugin,
  type JsonValue,
  type LogLevel,
  memoryAssetSource,
  type Optional,
  type Send,
  schema,
  serveHost,
  serveInspection,
  TransformPlugin,
  targetId,
} from "@icicle-engine/core";
import { expect, test, vi } from "vitest";
import { appSessions, type Session } from "./app-sessions.ts";
import { type LoggedCall, logCalls } from "./call-log.ts";
import { consoleLog } from "./console-log.ts";

/** Whether each App renders, as `render.set_enabled` last left it. */
const rendering = new WeakMap<App, boolean>();

/** Stands in for RenderPlugin's `render.set_enabled`. */
const RenderSwitch = definePlugin({
  name: "icicle.test_render_switch",
  register: [
    defineMethod({
      id: "render.set_enabled",
      summary: "Stops or restarts rendering.",
      effect: "control",
      params: schema.object({ enabled: schema.boolean() }),
      result: schema.object({}),
      handle: ({ enabled }, app) => {
        rendering.set(app, enabled);
        return {};
      },
    }),
  ],
});

/** A Host with a Project whose start Scene holds the Entity `crate`, like the Page Bridge's. */
async function fakeHost(additions: readonly ReturnType<typeof definePlugin>[] = []) {
  const files = new Map<string, Uint8Array>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    files: {
      read: async (path) => files.get(path) ?? Promise.reject(new Error(`No file ${path}.`)),
      write: async (path, bytes) => void files.set(path, bytes),
      list: async () => [...files.keys()],
    },
  };
  /** Whether the Game's code now throws when an App is built from it. */
  let broken = false;
  const build = async (mode: AppMode) => {
    if (broken) throw new Error("broken build");
    const app = createApp({
      plugins: [InspectionPlugin, TransformPlugin, RenderSwitch, ...additions],
      host,
      mode,
    });
    await app.start();
    return app;
  };
  const clientOf = (app: App) => createInspectionClient(serveInspection(app));

  const apps = new Map<
    string,
    { app: App; mode: AppMode; generation: number; lastError?: string }
  >();
  const list = (): HostApp[] =>
    [...apps].map(([appId, { app, mode, generation, lastError }]) => ({
      appId,
      mode,
      game: "src/game.ts",
      executor: "single",
      generation,
      instance: app.instance,
      status: "running",
      ...(lastError !== undefined && { lastError }),
    }));
  const listeners = new Set<(message: string) => void>();
  const changed = () => {
    const message = JSON.stringify({
      jsonrpc: "2.0",
      method: "host.apps_changed",
      params: { apps: list() },
    });
    for (const notify of listeners) notify(message);
  };
  const listed = (appId: string) => list().find((a) => a.appId === appId) as HostApp;
  /** Windows added to the Edit App, and how many more adds fail as while its GPU device is lost. */
  const windows: string[] = [];
  let lostFor = 0;
  const methods = hostMethods({
    apps: list,
    project: () => ({
      format: "icicle.project@2",
      game: "src/game.ts",
      assets: "assets",
      startScene: "icicle.scene:scenes/main.iscene",
    }),
    async createApp({ appId, mode, scene }) {
      const app = await build(mode);
      if (scene !== undefined)
        await clientOf(app).call("scene.load", { path: scene, mode: "replace" });
      apps.set(appId, { app, mode, generation: 0 });
      changed();
      return listed(appId);
    },
    disposeApp({ appId }) {
      apps.delete(appId);
      changed();
      return null;
    },
    async rebuildApp({ appId }) {
      const built = apps.get(appId);
      if (!built) throw new Error(`No App ${appId}.`);
      try {
        const { scene } = await clientOf(built.app).call("scene.save");
        const app = await build(built.mode);
        await clientOf(app).call("scene.load", { scene, mode: "replace" });
        built.app = app;
        built.generation++;
        delete built.lastError;
      } catch (e) {
        built.lastError = (e as Error).message;
        changed();
        throw e;
      }
      changed();
      return listed(appId);
    },
    addWindow({ appId, window }) {
      if (lostFor > 0) {
        lostFor--;
        throw new IcicleError(
          "icicle.bad_state",
          "The GPU device was lost; the render side is rebuilding on a new one.",
        );
      }
      if (!windows.includes(`${appId}/${window}`)) windows.push(`${appId}/${window}`);
      return null;
    },
  });

  /** appIds whose App is stuck in a Step, so it answers nothing; the Host still answers. */
  const stuck = new Set<string>();
  /** Methods whose answers wait until the test releases them. */
  const held = new Map<string, Promise<void>>();
  /** Like the Page Bridge's: an App's client follows it to each new build. */
  const connect = (appId?: string, { notify }: { notify?: (message: string) => void } = {}) => {
    if (notify) listeners.add(notify);
    let served: Optional<{ app: App; send: Send }>;
    const send: Optional<Send> =
      appId === undefined
        ? undefined
        : async (message) => {
            const { app } = apps.get(appId) ?? {};
            if (!app) throw new Error(`No App ${appId}.`);
            if (stuck.has(appId)) return new Promise<never>(() => {});
            if (served?.app !== app) served = { app, send: serveInspection(app, { notify }) };
            const answer = await served.send(message);
            await held.get(JSON.parse(message).method);
            // A call the App had yet to answer when it was disposed fails.
            if (apps.get(appId)?.app !== app) throw new Error(`The App ${appId} was disposed.`);
            return answer;
          };
    return serveHost(methods, send);
  };

  const seed = await build("edit");
  await clientOf(seed).call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "crate",
  });
  await clientOf(seed).call("scene.save", { path: "assets/scenes/main.iscene" });
  return {
    connect,
    /** The Project's files by path. */
    files,
    /** A client of `appId` as an agent outside the Editor has it. */
    agent: (appId?: string) => createInspectionClient(connect(appId)),
    async settle(appId: string) {
      const app = apps.get(appId)?.app;
      await app?.assets.settled();
      app?.step(0);
    },
    breakGame: (now: boolean) => {
      broken = now;
    },
    stick: (appId: string) => void stuck.add(appId),
    /** Writes to the log of `appId` and steps it once, as a System would. */
    log: (appId: string, level: LogLevel, msg: string, data?: JsonValue) => {
      const app = apps.get(appId)?.app;
      app?.log.write(level, "fixture.logger", msg, data);
      app?.step(0);
    },
    /** Holds back the answers to `method` until the returned function is called. */
    hold: (method: string) => {
      const { promise, resolve } = Promise.withResolvers<void>();
      held.set(method, promise);
      return () => {
        held.delete(method);
        resolve();
      };
    },
    windows,
    /** Makes the next `n` host.add_window calls fail as while the render side rebuilds. */
    loseDevice: (n: number) => {
      lostFor = n;
    },
    /** Whether `appId` renders; true unless `render.set_enabled` said otherwise. */
    renders: (appId: string) => {
      const built = apps.get(appId);
      return built ? (rendering.get(built.app) ?? true) : undefined;
    },
  };
}

const names = (sessions: ReturnType<typeof appSessions>) =>
  [...(sessions.session()?.tree.entities().values() ?? [])].map((e) => e.sceneId);

test("opening creates the Edit App on the start Scene and shows its Session", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();

  expect((await host.agent().call("host.apps")).map((a) => a.appId)).toEqual(["edit"]);
  await expect.poll(() => names(sessions)).toEqual(["crate"]);
  expect(sessions.shown()).toBe("edit");
});

test("playing shows a Play App of the Edit World with the Selection carried over; stopping leaves the Edit World as it was", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.session()).toBeDefined();
  const edit = sessions.session();
  await host.agent("edit").call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  await edit?.inspect.select(["crate", "lamp"]);
  const before = await host.agent("edit").call("world.hash");

  await sessions.play();
  expect(sessions.shown()).toBe("play");
  expect(host.files.has(".icicle/editor/play.iscene")).toBe(true);
  await expect
    .poll(() =>
      sessions
        .session()
        ?.inspect.selection()
        .map((e) => e.sceneId),
    )
    .toEqual(["crate", "lamp"]);
  await host.agent("play").call("world.spawn_entity", { components: {}, sceneId: "bullet" });
  await expect.poll(() => names(sessions)).toContain("bullet");

  await sessions.stop();
  expect((await host.agent().call("host.apps")).map((a) => a.appId)).toEqual(["edit"]);
  expect(sessions.session()).toBe(edit);
  expect(edit?.inspect.selection().map((e) => e.sceneId)).toEqual(["crate", "lamp"]);
  expect(await host.agent("edit").call("world.hash")).toEqual(before);
});

test("after a rebuild the Session follows the new build: the Selection stays on its Scene Id and the Change Feed flows again", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.session()).toBeDefined();
  const first = sessions.session();
  await host.agent("edit").call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  await first?.inspect.select(["lamp", "crate"]);

  await host.agent().call("host.rebuild_app", { appId: "edit" });
  await expect.poll(() => sessions.session()).not.toBe(first);
  expect(
    sessions
      .session()
      ?.inspect.selection()
      .map((e) => e.sceneId),
  ).toEqual(["lamp", "crate"]);
  await host.agent("edit").call("world.spawn_entity", { components: {}, sceneId: "post" });
  await expect.poll(() => names(sessions)).toContain("post");
  // Panels subscribe the new build through its Session.
  const heard: unknown[] = [];
  await sessions.session()?.subscribe("world.changes", (changes) => heard.push(changes));
  await host.agent("edit").call("world.spawn_entity", { components: {}, sceneId: "pole" });
  await expect.poll(() => heard.length).toBe(1);
});

test("a change made to a rebuilt Edit App before the Editor follows it still leaves the Scene unsaved", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.session()).toBeDefined();
  const first = sessions.session();

  await host.agent().call("host.rebuild_app", { appId: "edit" });
  await host.agent("edit").call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  await expect.poll(() => sessions.session()).not.toBe(first);
  expect(first?.scene.unsaved()).toBe(true);
});

test("two Apps whose Sessions finish loading together both get their Session", async () => {
  const host = await fakeHost();
  // Each App's first read of its World waits until both Apps have asked for theirs.
  const both = Promise.withResolvers<void>();
  const asking = new Set<string>();
  const connect: typeof host.connect = (appId, options) => {
    const send = host.connect(appId, options);
    return async (message) => {
      const answer = await send(message);
      if (appId !== undefined && JSON.parse(message).method === "world.query") {
        asking.add(appId);
        if (asking.size === 2) both.resolve();
        await both.promise;
      }
      return answer;
    };
  };
  const sessions = appSessions(connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await host.agent().call("host.create_app", { appId: "play", mode: "play" });

  await expect.poll(() => sessions.edit() && sessions.session()).toBeDefined();
  expect(sessions.session()).not.toBe(sessions.edit());
});

test("when the Play App answers nothing for 2 s the Editor says so, and Stop still disposes it", async () => {
  const host = await fakeHost();
  const problems: string[] = [];
  const sessions = appSessions(host.connect, (e) => problems.push(e.message));
  await sessions.open();
  host.stick("play");
  vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
  try {
    await sessions.play();
    await vi.advanceTimersByTimeAsync(1_999);
    expect(problems).toEqual([]);
    await vi.advanceTimersByTimeAsync(1);
    expect(problems).toEqual(['The App "play" is not responding.']);
  } finally {
    vi.useRealTimers();
  }
  await sessions.stop();
  expect(sessions.shown()).toBe("edit");
  expect((await host.agent().call("host.apps")).map((a) => a.appId)).toEqual(["edit"]);
});

test("Stop lets the Play App answer the calls its asset browser made before disposing it, and the browser makes no more", async () => {
  const host = await fakeHost();
  const calls: LoggedCall[] = [];
  const sessions = appSessions(logCalls(host.connect, calls), (e) => expect.unreachable(e.message));
  await sessions.open();
  await sessions.play();
  await expect.poll(() => sessions.session()).toBeDefined();
  const play = sessions.session() as Session;
  const release = host.hold("asset.list");
  const loading = play.assets.load();
  const stopping = sessions.stop();
  await new Promise((resolve) => setTimeout(resolve, 10));
  expect((await host.agent().call("host.apps")).map((a) => a.appId)).toEqual(["edit", "play"]);
  release();
  await stopping;
  await loading;
  void play.assets.view("a.txt", true);
  expect((await host.agent().call("host.apps")).map((a) => a.appId)).toEqual(["edit"]);
  expect(calls.filter((c) => c.appId === "play" && c.failed)).toEqual([]);
  const disposed = calls.findIndex((c) => c.method === "host.dispose_app");
  expect(calls.slice(disposed).filter((c) => c.appId === "play")).toEqual([]);
});

test("Stop disposes a Play App that gets stuck while its asset browser waits for an answer within 1.5 s, leaving the rest of 2 s for the dispose and the Editor's update", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await sessions.play();
  await expect.poll(() => sessions.session()).toBeDefined();
  host.stick("play");
  void (sessions.session() as Session).assets.load().catch(() => undefined);
  const apps = async () => (await host.agent().call("host.apps")).map((a) => a.appId);
  vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
  try {
    const stopping = sessions.stop();
    await vi.advanceTimersByTimeAsync(1_499);
    expect(await apps()).toEqual(["edit", "play"]);
    await vi.advanceTimersByTimeAsync(1);
    expect(await apps()).toEqual(["edit"]);
    await stopping;
  } finally {
    vi.useRealTimers();
  }
  expect(await apps()).toEqual(["edit"]);
});

test("Stop disposes a stuck Play App at once, asking it nothing, when its asset browser has no call to wait for", async () => {
  const host = await fakeHost();
  const calls: LoggedCall[] = [];
  const sessions = appSessions(logCalls(host.connect, calls), (e) => expect.unreachable(e.message));
  await sessions.open();
  await sessions.play();
  await expect.poll(() => sessions.session()).toBeDefined();
  host.stick("play");
  const before = calls.length;
  vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
  try {
    const stopping = sessions.stop();
    await vi.advanceTimersByTimeAsync(0);
    expect((await host.agent().call("host.apps")).map((a) => a.appId)).toEqual(["edit"]);
    await stopping;
  } finally {
    vi.useRealTimers();
  }
  expect(calls.slice(before).filter((c) => c.appId === "play")).toEqual([]);
});

test("in Play the asset browser changes Import Settings through the Edit App", async () => {
  const files = memoryAssetSource("fixture.files", { "a.txt": "ab" });
  const game = definePlugin({
    name: "fixture",
    register: [
      defineAssetKind({ id: "fixture.text", decode: (bytes) => bytes }),
      files,
      defineImporter({
        id: "fixture.copy",
        version: 1,
        extensions: [".txt"],
        produces: ["fixture.text"],
        settings: schema.object({ suffix: schema.string() }),
        defaults: { suffix: "" },
        import: async (ctx) => ({ "": await ctx.read(ctx.path) }),
      }),
    ],
  });
  const host = await fakeHost([game]);
  const configured: Optional<string>[] = [];
  const connect: typeof host.connect = (appId, options) => {
    const send = host.connect(appId, options);
    return (message) => {
      if (JSON.parse(message).method === "asset.configure") configured.push(appId);
      return send(message);
    };
  };
  const sessions = appSessions(connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.edit()).toBeDefined();
  await sessions.play();
  await expect.poll(() => sessions.session() && sessions.session() !== sessions.edit()).toBe(true);
  const play = sessions.session() as Session;
  await play.assets.load();
  await play.assets.select("a.txt");
  play.assets.stage({ suffix: "!" });
  await play.assets.apply();
  expect(configured).toEqual(["edit"]);
  expect(play.assets.file()?.settings).toEqual({ suffix: "!" });
});

test("when the Edit App is rebuilt during Play, the Play App runs on and is marked as running the earlier code until it stops", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await sessions.play();
  expect(sessions.playOutdated()).toBe(false);

  await host.agent().call("host.rebuild_app", { appId: "edit" });
  expect(sessions.playOutdated()).toBe(true);
  await sessions.stop();
  expect(sessions.playOutdated()).toBe(false);
  await sessions.play();
  expect(sessions.playOutdated()).toBe(false);
});

test("when a rebuild fails, the Session stays on the old build and the App's lastError says why", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.session()).toBeDefined();
  const first = sessions.session();

  host.breakGame(true);
  await expect(host.agent().call("host.rebuild_app", { appId: "edit" })).rejects.toThrow();
  expect(sessions.apps()[0]?.lastError).toBe("broken build");
  expect(sessions.session()).toBe(first);
  await host.agent("edit").call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  await expect.poll(() => names(sessions)).toContain("lamp");
});

test("the Console gets the log of each App's builds from debug up with its data, is cleared as Play starts before the Play App's first, and gets each new last error of an App", async () => {
  const host = await fakeHost();
  const log = consoleLog();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message), log);
  await sessions.open();
  await expect.poll(() => sessions.session()).toBeDefined();
  const messages = () => log.entries().map((e) => `${e.app} ${e.level} ${e.source} ${e.message}`);
  host.log("edit", "debug", "edit 0", { n: 1 });
  host.log("edit", "info", "edit 1");
  await expect
    .poll(messages)
    .toEqual(["edit debug fixture.logger edit 0", "edit info fixture.logger edit 1"]);
  expect(log.entries()[0]?.data).toEqual({ n: 1 });

  await sessions.play();
  await expect.poll(() => sessions.session()?.client).toBeDefined();
  host.log("play", "warn", "play 1");
  await expect.poll(messages).toEqual(["play warn fixture.logger play 1"]);

  // A new build's log starts empty; what came before stays.
  await host.agent().call("host.rebuild_app", { appId: "edit" });
  await expect.poll(() => sessions.edit()?.client && sessions.apps()[0]?.generation).toBe(1);
  host.log("edit", "info", "edit 2");
  await expect
    .poll(messages)
    .toEqual(["play warn fixture.logger play 1", "edit info fixture.logger edit 2"]);

  host.breakGame(true);
  await expect(host.agent().call("host.rebuild_app", { appId: "edit" })).rejects.toThrow();
  await expect(host.agent().call("host.rebuild_app", { appId: "edit" })).rejects.toThrow();
  expect(messages().filter((m) => m.includes("host"))).toEqual(["edit error host broken build"]);
});

test("with Clear on Play off, Play starting keeps the Console's entries", async () => {
  const host = await fakeHost();
  const log = consoleLog();
  log.clearOnPlay.set(false);
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message), log);
  await sessions.open();
  await expect.poll(() => sessions.session()).toBeDefined();
  host.log("edit", "info", "edit 1");
  await expect.poll(() => log.entries().length).toBe(1);
  await sessions.play();
  await expect.poll(() => sessions.session()?.client).toBeDefined();
  host.log("play", "info", "play 1");
  await expect.poll(() => log.entries().map((e) => e.message)).toEqual(["edit 1", "play 1"]);
});

test("the hidden Edit App stops rendering during Play, also on a rebuild then, and renders again on Stop", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  expect(host.renders("edit")).toBe(true);

  await sessions.play();
  await expect.poll(() => host.renders("edit")).toBe(false);
  expect(host.renders("play")).toBe(true);
  await host.agent().call("host.rebuild_app", { appId: "edit" });
  await expect.poll(() => host.renders("edit")).toBe(false);

  await sessions.stop();
  await expect.poll(() => host.renders("edit")).toBe(true);
});

test("an Edit App disposed and created again under its appId during Play is a new App: it is hidden too, and the Play App is marked as running the earlier code", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await sessions.play();
  await expect.poll(() => host.renders("edit")).toBe(false);

  await host.agent().call("host.dispose_app", { appId: "edit" });
  await host.agent().call("host.create_app", { appId: "edit", mode: "edit" });
  await expect.poll(() => host.renders("edit")).toBe(false);
  expect(sessions.playOutdated()).toBe(true);
});

/** An Animation Clip and its rig, served to Apps built by the Host. */
function rigFixture() {
  const target = targetId("Hips");
  const scene = "icicle.scene:rig.iscene";
  const clip = "icicle.animationClip:pose.clip";
  const bytes = (value: unknown) => new TextEncoder().encode(JSON.stringify(value));
  const assets = new Map([
    [
      "rig.iscene",
      bytes({
        format: "icicle.scene@1",
        components: { "icicle.Transform": 1, "icicle.AnimationTarget": 1 },
        entities: [
          {
            id: "Hips",
            components: {
              "icicle.Transform": {},
              "icicle.AnimationTarget": { player: null, id: target },
            },
          },
        ],
      }),
    ],
    [
      "pose.clip",
      encodeAnimationClip({
        channels: [{ target, path: "translation", times: [0, 2], values: [0, 0, 0, 2, 0, 0] }],
      }),
    ],
  ]);
  const source = defineAssetSource({
    id: "fixture.files",
    prefix: "",
    read: async (path) => {
      const data = assets.get(path);
      if (!data) throw new Error(`No file ${path}.`);
      return data;
    },
  });
  const game = definePlugin({
    name: "fixture",
    register: [source],
  });
  return { game, scene, clip };
}

test("entering Play clears the Edit App's preview while its Editor Session is attaching", async () => {
  const { game, scene, clip } = rigFixture();
  const host = await fakeHost([AnimationPlugin, game]);
  const schema = Promise.withResolvers<void>();
  const connect: typeof host.connect = (appId, options) => {
    const send = host.connect(appId, options);
    return async (message) => {
      if (appId === "edit" && JSON.parse(message).method === "registry.schema")
        await schema.promise;
      return send(message);
    };
  };
  const sessions = appSessions(connect, (e) => expect.unreachable(e.message));
  try {
    await sessions.open();
    expect(sessions.edit()).toBeUndefined();
    const agent = host.agent("edit");
    const { entity } = await agent.call("world.spawn_entity", {
      components: { "icicle.SceneInstance": { scene } },
    });
    await agent.call("asset.load", { ref: clip });
    await host.settle("edit");
    await agent.call("animation.preview", { entity, clip, time: 1 });
    await host.agent().call("host.create_app", { appId: "play", mode: "play" });
    expect((await agent.call("animation.preview_state")).updates[0]?.preview).toBeNull();
  } finally {
    schema.resolve();
    await expect.poll(() => sessions.edit()).toBeDefined();
  }
});

test("a rebuilt Edit App keeps its own preview when the retired Session is cleaned up", async () => {
  const { game, scene, clip } = rigFixture();
  const host = await fakeHost([AnimationPlugin, game]);
  const deliveries: (() => void)[] = [];
  let delayNotifications = false;
  const connect: typeof host.connect = (appId, options) =>
    host.connect(appId, {
      notify(message) {
        if (delayNotifications && appId === "edit" && JSON.parse(message).method === "rpc.notify") {
          deliveries.push(() => options?.notify?.(message));
        } else {
          options?.notify?.(message);
        }
      },
    });
  const sessions = appSessions(connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.edit()).toBeDefined();
  const agent = host.agent("edit");
  const { entity } = await agent.call("world.spawn_entity", {
    sceneId: "dancer",
    components: { "icicle.SceneInstance": { scene } },
  });
  async function loadClip() {
    await agent.call("asset.load", { ref: clip });
    await host.settle("edit");
  }
  await loadClip();

  const previous = sessions.edit() as Session;
  await previous.inspect.select(entity);
  await previous.timeline?.target(entity, scene);
  await agent.call("animation.preview", { entity, clip, time: 0.5 });
  expect(previous.timeline?.time()).toBe(0.5);
  delayNotifications = true;
  await agent.call("animation.preview", { entity, clip, time: 1 });
  delayNotifications = false;
  expect(deliveries.length).toBeGreaterThan(0);

  await host.agent().call("host.rebuild_app", { appId: "edit" });
  await expect.poll(() => sessions.edit()).not.toBe(previous);
  const current = sessions.edit() as Session;
  const selected = current.inspect.selected();
  expect(selected?.sceneId).toBe("dancer");
  await loadClip();
  await current.timeline?.target(selected?.entity, scene);
  await agent.call("animation.preview", { entity: "dancer", clip, time: 1.5 });

  for (const deliver of deliveries) deliver();
  await previous.timeline?.target(undefined);
  expect(previous.timeline?.time()).toBeUndefined();
  expect(current.timeline?.time()).toBe(1.5);
  expect((await agent.call("animation.preview_state")).updates[0]?.preview?.time).toBe(1.5);
});

test("adding a Window while the render side rebuilds after a GPU device loss waits for it and adds the Window then", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  host.loseDevice(2);

  await sessions.addWindow("edit", "viewport-2");
  await sessions.addWindow("play", "viewport");
  expect(host.windows).toEqual(["edit/viewport-2", "play/viewport"]);
});

test("Edit Session owns Render Hiding across rebuilds, while Play Session has none", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.edit()).toBeDefined();
  const first = sessions.edit() as Session;
  expect(first.hiding).toBeDefined();
  first.hiding?.toggle("crate");
  first.hiding?.isolate(["crate"]);

  await host.agent().call("host.rebuild_app", { appId: "edit" });
  await expect.poll(() => sessions.edit()).not.toBe(first);
  const rebuilt = sessions.edit() as Session;
  expect(rebuilt.hiding).toBe(first.hiding);
  expect([...(rebuilt.hiding?.hidden() ?? [])]).toEqual(["crate"]);
  expect([...(rebuilt.hiding?.isolated() ?? [])]).toEqual(["crate"]);

  await sessions.play();
  await expect.poll(() => sessions.session() && sessions.session() !== rebuilt).toBe(true);
  expect(sessions.session()?.hiding).toBeUndefined();
});

test("replaceScene clears Pose Preview, runs the loader, clears Undo, and resets Render Hiding", async () => {
  const { game, scene, clip } = rigFixture();
  const host = await fakeHost([AnimationPlugin, game]);
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.edit()).toBeDefined();
  const edit = sessions.edit() as Session;
  const agent = host.agent("edit");

  const { results } = await edit.undo.apply([
    { op: "spawn", sceneId: "dancer", components: { "icicle.SceneInstance": { scene } } },
  ]);
  const entity = results[0]?.entity as number;
  await agent.call("asset.load", { ref: clip });
  await host.settle("edit");
  await edit.timeline?.target(entity, scene);
  await agent.call("animation.preview", { entity, clip, time: 0.75 });
  expect(edit.timeline?.time()).toBe(0.75);
  expect(edit.undo.undoable()).toBe(true);
  edit.hiding?.toggle("crate");
  edit.hiding?.isolate(["dancer"]);

  const steps: string[] = [];
  await edit.replaceScene(async () => {
    steps.push(
      (await agent.call("animation.preview_state")).updates[0]?.preview === null
        ? "preview-cleared"
        : "preview-active",
    );
    await edit.scene.create();
    steps.push("loaded");
  });

  expect(steps).toEqual(["preview-cleared", "loaded"]);
  expect(edit.undo.undoable()).toBe(false);
  expect(edit.hiding?.hidden().size).toBe(0);
  expect(edit.hiding?.isolated()).toBeUndefined();
});
