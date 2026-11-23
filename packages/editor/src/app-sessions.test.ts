// The test stands in for the Host: it builds Apps, serves them and answers the Host Methods.
import {
  type App,
  type AppMode,
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  type HostApp,
  hostMethods,
  InspectionMethodKind,
  InspectionPlugin,
  inspectionMethod,
  type Send,
  schema,
  serveHost,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { expect, test, vi } from "vitest";
import { appSessions } from "./app-sessions.ts";
import { type LoggedCall, logCalls } from "./call-log.ts";
import type { Session } from "./panels.tsx";

/** Whether each App renders, as `render.set_enabled` last left it. */
const rendering = new WeakMap<App, boolean>();

/** Stands in for RenderPlugin's `render.set_enabled`. */
const RenderSwitch = definePlugin({
  name: "icicle.test_render_switch",
  build: (app) =>
    void app.add(
      InspectionMethodKind,
      inspectionMethod({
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
    ),
});

/** A Host with a Project whose start Scene holds the Entity `crate`, like the Page Bridge's. */
async function fakeHost() {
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
      plugins: [InspectionPlugin, TransformPlugin, RenderSwitch],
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
  const methods = hostMethods({
    apps: list,
    project: () => ({
      format: "icicle.project@1",
      game: "src/game.ts",
      assets: "assets",
      startScene: "main.scene.json",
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
  });

  /** appIds whose App is stuck in a Step, so it answers nothing; the Host still answers. */
  const stuck = new Set<string>();
  /** Methods whose answers wait until the test releases them. */
  const held = new Map<string, Promise<void>>();
  /** Like the Page Bridge's: an App's client follows it to each new build. */
  const connect = (appId?: string, { notify }: { notify?: (message: string) => void } = {}) => {
    if (notify) listeners.add(notify);
    let served: { app: App; send: Send } | undefined;
    const send: Send | undefined =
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
  await clientOf(seed).call("scene.save", { path: "main.scene.json" });
  return {
    connect,
    /** A client of `appId` as an agent outside the Editor has it. */
    agent: (appId?: string) => createInspectionClient(connect(appId)),
    breakGame: (now: boolean) => {
      broken = now;
    },
    stick: (appId: string) => void stuck.add(appId),
    /** Holds back the answers to `method` until the returned function is called. */
    hold: (method: string) => {
      const { promise, resolve } = Promise.withResolvers<void>();
      held.set(method, promise);
      return () => {
        held.delete(method);
        resolve();
      };
    },
    /** Whether `appId` renders; true unless `render.set_enabled` said otherwise. */
    renders: (appId: string) => {
      const built = apps.get(appId);
      return built ? (rendering.get(built.app) ?? true) : undefined;
    },
  };
}

const names = (sessions: ReturnType<typeof appSessions>) =>
  [...(sessions.session.value?.tree.entities.value.values() ?? [])].map((e) => e.sceneId);

test("opening creates the Edit App on the start Scene and shows its Session", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();

  expect((await host.agent().call("host.apps")).map((a) => a.appId)).toEqual(["edit"]);
  await expect.poll(() => names(sessions)).toEqual(["crate"]);
  expect(sessions.shown.value).toBe("edit");
});

test("playing shows a Play App of the Edit World with the Selection carried over; stopping leaves the Edit World as it was", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.session.value).toBeDefined();
  const edit = sessions.session.value;
  await edit?.inspect.select("crate");
  const before = await host.agent("edit").call("world.hash");

  await sessions.play();
  expect(sessions.shown.value).toBe("play");
  await expect.poll(() => sessions.session.value?.inspect.selected.value?.sceneId).toBe("crate");
  await host.agent("play").call("world.spawn_entity", { components: {}, sceneId: "bullet" });
  await expect.poll(() => names(sessions)).toContain("bullet");

  await sessions.stop();
  expect((await host.agent().call("host.apps")).map((a) => a.appId)).toEqual(["edit"]);
  expect(sessions.session.value).toBe(edit);
  expect(edit?.inspect.selected.value?.sceneId).toBe("crate");
  expect(await host.agent("edit").call("world.hash")).toEqual(before);
});

test("after a rebuild the Session follows the new build: the Selection stays on its Scene Id and the Change Feed flows again", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.session.value).toBeDefined();
  const first = sessions.session.value;
  await first?.inspect.select("crate");

  await host.agent().call("host.rebuild_app", { appId: "edit" });
  await expect.poll(() => sessions.session.value).not.toBe(first);
  expect(sessions.session.value?.inspect.selected.value?.sceneId).toBe("crate");
  await host.agent("edit").call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  await expect.poll(() => names(sessions)).toContain("lamp");
  // Panels subscribe the new build through its Session.
  const heard: unknown[] = [];
  await sessions.session.value?.subscribe("world.changes", (changes) => heard.push(changes));
  await host.agent("edit").call("world.spawn_entity", { components: {}, sceneId: "post" });
  await expect.poll(() => heard.length).toBe(1);
});

test("a change made to a rebuilt Edit App before the Editor follows it still leaves the Scene unsaved", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.session.value).toBeDefined();
  const first = sessions.session.value;

  await host.agent().call("host.rebuild_app", { appId: "edit" });
  await host.agent("edit").call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  await expect.poll(() => sessions.session.value).not.toBe(first);
  expect(first?.scene.unsaved.value).toBe(true);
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
  expect(sessions.shown.value).toBe("edit");
  expect((await host.agent().call("host.apps")).map((a) => a.appId)).toEqual(["edit"]);
});

test("Stop lets the Play App answer the calls its asset browser made before disposing it, and the browser makes no more", async () => {
  const host = await fakeHost();
  const calls: LoggedCall[] = [];
  const sessions = appSessions(logCalls(host.connect, calls), (e) => expect.unreachable(e.message));
  await sessions.open();
  await sessions.play();
  await expect.poll(() => sessions.session.value).toBeDefined();
  const play = sessions.session.value as Session;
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
  expect(calls.filter((c) => c.failed)).toEqual([]);
  const disposed = calls.findIndex((c) => c.method === "host.dispose_app");
  expect(calls.slice(disposed).filter((c) => c.appId === "play")).toEqual([]);
});

test("Stop disposes a Play App that gets stuck while its asset browser waits for an answer within 1.5 s, leaving the rest of 2 s for the dispose and the Editor's update", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await sessions.play();
  await expect.poll(() => sessions.session.value).toBeDefined();
  host.stick("play");
  void (sessions.session.value as Session).assets.load().catch(() => undefined);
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
  await expect.poll(() => sessions.session.value).toBeDefined();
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

test("when the Edit App is rebuilt during Play, the Play App runs on and is marked as running the earlier code until it stops", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await sessions.play();
  expect(sessions.playOutdated.value).toBe(false);

  await host.agent().call("host.rebuild_app", { appId: "edit" });
  expect(sessions.playOutdated.value).toBe(true);
  await sessions.stop();
  expect(sessions.playOutdated.value).toBe(false);
  await sessions.play();
  expect(sessions.playOutdated.value).toBe(false);
});

test("when a rebuild fails, the Session stays on the old build and the App's lastError says why", async () => {
  const host = await fakeHost();
  const sessions = appSessions(host.connect, (e) => expect.unreachable(e.message));
  await sessions.open();
  await expect.poll(() => sessions.session.value).toBeDefined();
  const first = sessions.session.value;

  host.breakGame(true);
  await expect(host.agent().call("host.rebuild_app", { appId: "edit" })).rejects.toThrow();
  expect(sessions.apps.value[0]?.lastError).toBe("broken build");
  expect(sessions.session.value).toBe(first);
  await host.agent("edit").call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  await expect.poll(() => names(sessions)).toContain("lamp");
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
  expect(sessions.playOutdated.value).toBe(true);
});
