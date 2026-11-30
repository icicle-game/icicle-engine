import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import {
  createInspectionClient,
  defineMethod,
  definePlugin,
  defineSystem,
  type Host,
  type HostInputEvent,
  InputModifier,
  type InspectionMethods,
  type JsonObject,
  type Optional,
  res,
  type Send,
  schema,
  Time,
  Update,
} from "@icicle-engine/core";
import type { AppHost } from "@icicle-engine/host-node";
import { afterEach, expect, onTestFinished, test } from "vitest";
import { createDesktopAppHost, type DesktopAppHost, runDesktopApp } from "./desktop-driver.ts";
import type { DesktopNativeAddon, NativePollResult, NativeWindowState } from "./native-addon.ts";

interface FakeAddon extends DesktopNativeAddon {
  readonly queue: HostInputEvent[];
  /** The native windows the OS asks to close at the next poll, as Alt+F4 does. */
  readonly closing: string[];
  readonly calls: string[];
  state: NativeWindowState;
}

function fakeAddon(): FakeAddon {
  const queue: HostInputEvent[] = [];
  const closing: string[] = [];
  const calls: string[] = [];
  const metrics = { width: 800, height: 600, pixelWidth: 1600, pixelHeight: 1200, scaleFactor: 2 };
  const info = {
    id: "native",
    windowId: 1,
    ...metrics,
    nativeHandle: { kind: "null", displayHandle: "", windowHandle: "", metalLayerHandle: "" },
  } as const;
  const addon = {
    queue,
    closing,
    calls,
    state: { maximized: false, minimized: false, focused: true },
    createWindow: () => info,
    destroyWindow: () => true,
    getWindowMetrics: () => metrics,
    getWindowState: () => addon.state,
    pollEvents: (): NativePollResult => ({
      events: queue.splice(0),
      resized: [],
      closeRequested: closing.splice(0),
      quit: false,
    }),
    setImeState: () => true,
    setCursor: () => true,
    setPointerLock: () => true,
    setWindowSize: (_id: string, w: number, h: number) => calls.push(`size ${w}x${h}`) > 0,
    minimizeWindow: () => calls.push("minimize") > 0,
    toggleMaximizeWindow: () => calls.push("toggle-maximize") > 0,
    isWindowMaximized: () => addon.state.maximized,
    restoreWindow: () => calls.push("restore") > 0,
    closeWindow: () => calls.push("close") > 0,
    startWindowDrag: (_id: string, mode: string) => calls.push(`drag ${mode}`) > 0,
  };
  return addon as unknown as FakeAddon;
}

const key = (phase: "down" | "up", code: string, modifiers = 0): HostInputEvent => ({
  kind: "key",
  window: "native",
  phase,
  code,
  key: code,
  repeat: false,
  modifiers,
});
const pointer = (phase: "down" | "move" | "up", x: number, y: number): HostInputEvent => ({
  kind: "pointer",
  window: "native",
  phase,
  pointerId: 1,
  x,
  y,
  button: 0,
  buttons: phase === "up" ? 0 : 1,
  modifiers: 0,
});

/** The Host each App started with, in start order. */
function recording(name: string, hosts: Host[]) {
  return definePlugin({ name, build() {}, start: ({ host }) => void hosts.push(host) });
}

let desktop: Optional<DesktopAppHost>;
afterEach(async () => {
  await desktop?.close();
  desktop = undefined;
});

async function withEditor() {
  const addon = fakeAddon();
  const games: Host[] = [];
  const editors: Host[] = [];
  let connect: Optional<(appId: string) => Send>;
  desktop = await createDesktopAppHost({
    app: { game: recording("game", games), mode: "edit" },
    editor: (appHost) => {
      connect = appHost.connect;
      return recording("studio", editors);
    },
    addon,
    id: "native",
    headless: true,
    upscaler: "none",
  });
  const drained = (host: Optional<Host>) => host?.input?.drain() ?? [];
  return { addon, desktop, games, editor: editors[0], drained, connect };
}

test("without an Editor App, main presents to the native window and gets its input as Window main", async () => {
  const addon = fakeAddon();
  const hosts: Host[] = [];
  desktop = await createDesktopAppHost({
    app: { game: recording("game", hosts) },
    addon,
    id: "native",
    headless: true,
    upscaler: "none",
  });
  const [main] = hosts;
  expect(main?.presentationTargets).toBe(desktop.desktop.host.presentationTargets);
  addon.queue.push(key("down", "KeyW"));
  desktop.frame(0);
  expect(main?.input?.drain()).toEqual([{ ...key("down", "KeyW"), window: "main" }]);
  const agent = createInspectionClient(desktop.appHost.connect("main"));
  expect((await agent.call("host.window")).inputFocus).toEqual({ appId: "main", window: "main" });
});

test("the Editor and Game Apps look missing glyphs up in the system's fonts", async () => {
  const { desktop, games, editor } = await withEditor();
  expect(desktop.desktop.host.fontFallback).toBeTypeOf("function");
  expect(editor?.fontFallback).toBe(desktop.desktop.host.fontFallback);
  expect(games[0]?.fontFallback).toBe(desktop.desktop.host.fontFallback);
});

test("the Editor App reaches host.import_files, the one way it can bring in files dropped on the native window", async () => {
  const { connect } = await withEditor();
  const editor = createInspectionClient((connect as (appId: string) => Send)("main"));
  const names = (await editor.call("rpc.discover")).methods.map((m) => m.name);
  expect(names).toContain("host.import_files");
  // This desktop serves a Game, not a Project, so there is no asset root to copy into.
  await expect(editor.call("host.import_files", { paths: [], folder: "" })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
});

test("the desktop Host answers host.reveal and host.pick_files with the system's file manager and file dialog", async () => {
  const { connect } = await withEditor();
  const names = (await createInspectionClient(connect?.("main") as Send).call("rpc.discover"))
    .methods;
  expect(names.map((m) => m.name)).toEqual(
    expect.arrayContaining(["host.pick_files", "host.reveal"]),
  );
  await desktop?.close();
  const picked: unknown[] = [];
  desktop = await createDesktopAppHost({
    app: { game: recording("game", []) },
    addon: fakeAddon(),
    id: "native",
    headless: true,
    upscaler: "none",
    systemFiles: {
      reveal: async () => {},
      pick: async (options) => {
        picked.push(options);
        return [];
      },
    },
  });
  const agent = createInspectionClient(desktop.appHost.connect("main"));
  expect(await agent.call("host.pick_files", { folder: true })).toEqual({ paths: [] });
  expect(picked).toEqual([{ folder: true, multiple: false }]);
});

test("with an Editor App, the editor presents to the native window and gets its input while main presents to Window Textures", async () => {
  const { addon, desktop, games, editor, drained, connect } = await withEditor();
  expect((await createInspectionClient(connect?.("main") as Send).call("app.info")).mode).toBe(
    "edit",
  );
  const [main] = games;
  expect(editor?.presentationTargets).toBe(desktop.desktop.host.presentationTargets);
  expect(main?.presentationTargets).not.toBe(desktop.desktop.host.presentationTargets);
  addon.queue.push(key("down", "KeyW"));
  desktop.frame(0);
  expect(drained(editor)).toEqual([{ ...key("down", "KeyW"), window: "main" }]);
  expect(drained(main)).toEqual([]);
  const agent = createInspectionClient(desktop.appHost.connect("main"));
  expect(await agent.call("host.window")).toEqual({
    width: 800,
    height: 600,
    scaleFactor: 2,
    maximized: false,
    minimized: false,
    focused: true,
    inputFocus: { appId: "editor", window: "main" },
  });
});

test("host.set_input_focus hands keys and pointer to a Play App Window, pointer mapped from rect, until Shift+F1 hands them back", async () => {
  const { addon, desktop, games, editor, drained } = await withEditor();
  const client = createInspectionClient(desktop.appHost.connect("editor"));
  await client.call("host.create_app", { appId: "play", mode: "play", sceneFrom: "main" });
  const play = games[1];
  // The press that clicks into the Game View reaches the editor, which then hands input over.
  addon.queue.push(pointer("down", 150, 80));
  desktop.frame(0);
  expect(drained(editor)).toEqual([{ ...pointer("down", 150, 80), window: "main" }]);
  const rect = { x: 100, y: 50, width: 200, height: 100 };
  await client.call("host.set_input_focus", { appId: "play", window: "main", rect });
  expect((await client.call("host.window")).inputFocus).toEqual({ appId: "play", window: "main" });
  addon.queue.push(pointer("up", 150, 80), key("down", "KeyW"), pointer("down", 120, 60));
  desktop.frame(16);
  expect(drained(editor)).toEqual([
    { ...pointer("up", 150, 80), window: "main", phase: "cancel", buttons: 0 },
    { kind: "focus", window: "main", focused: false },
  ]);
  // The release of a press the Play App never saw is dropped.
  expect(drained(play)).toEqual([
    { kind: "focus", window: "main", focused: true },
    { ...key("down", "KeyW"), window: "main" },
    { ...pointer("down", 20, 10), window: "main" },
  ]);

  addon.queue.push(key("down", "F1", InputModifier.Shift), key("up", "F1"));
  desktop.frame(32);
  expect(drained(play)).toEqual([
    { ...key("down", "KeyW"), window: "main", phase: "up" },
    { ...pointer("down", 20, 10), window: "main", phase: "cancel", buttons: 0 },
    { kind: "focus", window: "main", focused: false },
  ]);
  expect(drained(editor)).toEqual([{ kind: "focus", window: "main", focused: true }]);
  expect((await client.call("host.window")).inputFocus).toEqual({
    appId: "editor",
    window: "main",
  });
  // Shift+F1 is the Host's: it never reaches the editor either.
  addon.queue.push(key("down", "F1", InputModifier.Shift));
  desktop.frame(48);
  expect(drained(editor)).toEqual([]);
});

test("a press outside rect, or disposing the focused App, hands input back to the editor", async () => {
  const { addon, desktop, games, editor, drained } = await withEditor();
  const client = createInspectionClient(desktop.appHost.connect("editor"));
  await client.call("host.create_app", { appId: "play", mode: "play" });
  const rect = { x: 100, y: 50, width: 200, height: 100 };
  await client.call("host.set_input_focus", { appId: "play", window: "main", rect });
  drained(editor);
  addon.queue.push(pointer("down", 10, 10));
  desktop.frame(0);
  expect(drained(games[1]).at(-1)).toEqual({ kind: "focus", window: "main", focused: false });
  expect(drained(editor)).toEqual([
    { kind: "focus", window: "main", focused: true },
    { ...pointer("down", 10, 10), window: "main" },
  ]);

  await client.call("host.set_input_focus", { appId: "play", window: "main", rect });
  drained(editor);
  await client.call("host.dispose_app", { appId: "play" });
  expect(drained(editor)).toEqual([{ kind: "focus", window: "main", focused: true }]);
  expect((await client.call("host.window")).inputFocus).toEqual({
    appId: "editor",
    window: "main",
  });
  await expect(
    client.call("host.set_input_focus", { appId: "play", window: "main" }),
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", candidates: ["main", "editor"] });
});

test("host.window_control acts on the native window; start_move and start_resize only while a pointer button is held", async () => {
  const { addon, desktop } = await withEditor();
  const agent = createInspectionClient(desktop.appHost.connect("main"));
  const control = (params: InspectionMethods["host.window_control"]["params"]) =>
    agent.call("host.window_control", params);
  expect(await control({ action: "start_move" })).toEqual({ done: false });
  expect(await control({ action: "resize", width: 640, height: 480 })).toEqual({ done: true });
  await expect(control({ action: "resize", width: 640 })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "height",
  });
  expect(await control({ action: "maximize" })).toEqual({ done: true });
  addon.state = { ...addon.state, maximized: true };
  expect(await control({ action: "maximize" })).toEqual({ done: true });
  expect(await control({ action: "restore" })).toEqual({ done: true });
  expect(await control({ action: "minimize" })).toEqual({ done: true });
  addon.queue.push(pointer("down", 5, 5));
  desktop.frame(0);
  expect(await control({ action: "start_resize", edge: "se" })).toEqual({ done: true });
  expect(await control({ action: "start_move" })).toEqual({ done: true });
  await expect(control({ action: "start_resize" })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "edge",
  });
  expect(await control({ action: "close" })).toEqual({ done: true });
  expect(desktop.desktop.window.closeRequested).toBe(true);
  expect(addon.calls).toEqual([
    "size 640x480",
    "toggle-maximize",
    "restore",
    "minimize",
    "drag se",
    "drag move",
    "close",
  ]);
});

test("with an Editor App, the OS asking to close the window runs app.quit interactively and the window stays open until the Editor closes it", async () => {
  const addon = fakeAddon();
  const runs: unknown[] = [];
  desktop = await createDesktopAppHost({
    app: { game: recording("game", []), mode: "edit" },
    editor: () =>
      definePlugin({
        name: "icicle.editor",
        register: [
          defineMethod({
            id: "editor.run_command",
            summary: "Records the command run.",
            effect: "control",
            params: schema.raw<JsonObject>({ type: "object" }),
            result: schema.raw<JsonObject>({ type: "object" }),
            handle: (params) => {
              runs.push(params);
              return {};
            },
          }),
        ],
      }),
    addon,
    id: "native",
    headless: true,
    upscaler: "none",
  });
  addon.closing.push("native");
  desktop.frame(0);
  await new Promise((resolve) => setTimeout(resolve, 0));
  expect(runs).toEqual([{ id: "app.quit", interactive: true }]);
  expect(desktop.desktop.window.closeRequested).toBe(false);
  await createInspectionClient(desktop.appHost.connect("editor")).call("host.window_control", {
    action: "close",
  });
  expect(desktop.desktop.window.closeRequested).toBe(true);
});

test("without an Editor App, the OS asking to close the window closes it", async () => {
  const addon = fakeAddon();
  desktop = await createDesktopAppHost({
    app: { game: recording("game", []), mode: "play" },
    addon,
    id: "native",
    headless: true,
    upscaler: "none",
  });
  addon.closing.push("native");
  desktop.frame(0);
  expect(desktop.desktop.window.closeRequested).toBe(true);
});

test("the desktop's upscaler flags go to each main the Host starts, such as the one opening another Project starts", async () => {
  const addon = Object.assign(fakeAddon(), {
    probeVulkan: () => ({ available: false, loaderPath: "", error: "", devices: [] }),
    probeUpscalers: () => ({ platform: "linux", preferredNative: null, backends: [] }),
  });
  const upscaling: unknown[] = [];
  const render = definePlugin({
    name: "icicle.render",
    register: [
      defineMethod({
        id: "render.set_upscaling",
        summary: "Records the upscaling asked for.",
        effect: "control",
        params: schema.raw<JsonObject>({ type: "object" }),
        result: schema.raw<null>({}),
        handle: (params) => {
          upscaling.push(params);
          return null;
        },
      }),
    ],
  });
  let host: Optional<AppHost>;
  const stop = new AbortController();
  const until = async (done: () => boolean) => {
    while (!done()) await new Promise((resolve) => setTimeout(resolve, 5));
  };
  const running = runDesktopApp({
    app: { game: render, mode: "edit" },
    editor: (appHost) => {
      host = appHost;
      return recording("studio", []);
    },
    addon,
    id: "native",
    headless: true,
    upscaler: "wgsl-fsr",
    upscaleQuality: "quality",
    signal: stop.signal,
  });
  await until(() => upscaling.length === 1);
  await host?.dispose("main");
  await host?.create({ appId: "main" });
  await until(() => upscaling.length === 2);
  stop.abort();
  await running;
  const asked = { window: "main", enabled: true, backend: "wgsl-fsr", quality: "quality" };
  expect(upscaling).toEqual([asked, asked]);
});

test("a frame long after the last one Steps by at most a tenth of a second", async () => {
  const steps: number[] = [];
  desktop = await createDesktopAppHost({
    app: {
      mode: "play",
      game: definePlugin({
        name: "game",
        build: (app) =>
          void app.addSystems(Update, [
            defineSystem({
              id: "game.dt",
              params: { time: res(Time) },
              run: ({ time }) => void steps.push(time.dt),
            }),
          ]),
      }),
    },
    addon: fakeAddon(),
    id: "native",
    headless: true,
    upscaler: "none",
  });
  for (const now of [1000, 1016, 6016, 6032]) desktop.frame(now);
  expect(steps.map((dt) => Number(dt.toFixed(3)))).toEqual([0, 0.016, 0.1, 0.016]);
});

test("every field of the launch description reaches the Apps, the Executor and Task Pool Workers too", async () => {
  const root = await mkdtemp(join(tmpdir(), "icicle-desktop-"));
  onTestFinished(() => rm(root, { recursive: true }));
  await writeFile(join(root, "game.ts"), 'export default { name: "game", build() {} };\n');
  await writeFile(
    join(root, "a.iscene"),
    'format = "icicle.scene@1"\n\n[[entities]]\nid = "lamp"\n',
  );
  desktop = await createDesktopAppHost({
    app: {
      game: join(root, "game.ts"),
      root,
      scene: "a.iscene",
      mode: "edit",
      seed: 9,
      executor: "parallel",
      workers: 1,
    },
    addon: fakeAddon(),
    id: "native",
    headless: true,
    upscaler: "none",
  });
  const agent = createInspectionClient(desktop.appHost.connect("main"));
  expect(await agent.call("app.info")).toMatchObject({
    mode: "edit",
    seed: 9,
    executor: "parallel",
    threads: 1,
  });
  expect((await agent.call("scene.save")).scene?.entities.map((e) => e.id)).toEqual(["lamp"]);
});

test("the Editor App reaches the native window's Host Methods while it starts, and the window is gone when it fails to", async () => {
  const addon = fakeAddon();
  const destroyed: string[] = [];
  addon.destroyWindow = (id) => destroyed.push(id) > 0;
  const focused: unknown[] = [];
  const starting = createDesktopAppHost({
    app: { game: recording("game", []), mode: "edit" },
    editor: ({ connect }) =>
      definePlugin({
        name: "studio",
        async start() {
          const focus = { appId: "main", window: "main" };
          const agent = createInspectionClient(connect("main"));
          focused.push(await agent.call("host.set_input_focus", focus));
          throw new Error("no Editor today");
        },
      }),
    addon,
    id: "native",
    headless: true,
    upscaler: "none",
  });
  await expect(starting).rejects.toThrow("no Editor today");
  expect(focused).toEqual([null]);
  expect(destroyed).toEqual(["native"]);
});
