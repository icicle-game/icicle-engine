import {
  type App,
  AssetSourceKind,
  createApp,
  createHostInputQueue,
  createInspectionClient,
  DriverPlugin,
  definePlugin,
  drive,
  type HostApp,
  type HostFiles,
  hostMethods,
  type InspectionClient,
  InspectionPlugin,
  type JsonObject,
  memoryAssetSource,
  type Optional,
  type Plugin,
  parseToml,
  type Scene,
  type Send,
  serveHost,
  serveInspection,
  stopDriver,
  TransformPlugin,
} from "@icicle-engine/core";
import { UiRuntime, type UiTree } from "@icicle-engine/ui";
import { onTestFinished } from "vitest";
import { type EditorPluginOptions, editorPlugin } from "./editor-plugin.ts";
import type { EditorState, EditorUiNode } from "./protocol.ts";
import type { RecoveryStore } from "./scene.ts";

async function started(app: App): Promise<App> {
  onTestFinished(() => app.dispose());
  await app.start();
  return app;
}

/** Project files held in memory, by path from the Project root. */
function memoryFiles(): HostFiles & { readonly held: Map<string, string> } {
  const held = new Map<string, string>();
  return {
    held,
    read: async (path) => {
      const file = held.get(path);
      if (file === undefined)
        throw Object.assign(new Error(`No file "${path}".`), { name: "NotFoundError" });
      return new TextEncoder().encode(file);
    },
    write: async (path, bytes) => void held.set(path, new TextDecoder().decode(bytes)),
    list: async () => [...held.keys()],
  };
}

/** A recovery file held in memory. */
export function memoryRecovery(text?: string): RecoveryStore & { text: Optional<string> } {
  const store = {
    text,
    read: async () => store.text,
    write: async (t: string) => {
      store.text = t;
    },
    remove: async () => {
      store.text = undefined;
    },
  };
  return store;
}

const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
  nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);

/** A message the Editor sent the endpoint of the App `appId`. */
export interface Sent {
  readonly appId: string;
  readonly method: string;
  readonly params: JsonObject;
}

export interface ProjectEditor {
  readonly editor: App;
  /** The App `main`, the one the Editor edits. */
  readonly app: App;
  /** An agent's client of the Editor App. */
  readonly agent: InspectionClient;
  readonly tree: UiTree;
  readonly main: InspectionClient;
  readonly files: { readonly held: Map<string, string> };
  /** Every message the Editor sent, oldest first. */
  readonly sent: Sent[];
  /** An agent's client of the Host's endpoint of the App `appId`. */
  endpoint(appId: string): InspectionClient;
  /**
   * Puts an App with the Game's Plugins and `plugins` in `main`'s place, its World carried over, as
   * `host.rebuild_app` does after the Game's code changed.
   */
  rebuildMain(plugins?: readonly Plugin[]): Promise<void>;
  /**
   * Has the Host tell that the Game's code changed, which `host.rebuild_app` then builds `main`
   * from: with `code` as more Plugins, or failing with it.
   */
  saveCode(code: readonly Plugin[] | Error): void;
  /** The Play App while the Host holds one. */
  play(): Optional<App>;
  /** `n` frames of the Play App's real-time Driver, `dt` seconds apart. */
  playFrames(n?: number, dt?: number): Promise<void>;
  frames(n?: number, dt?: number): Promise<void>;
  /** The pointer cursor the Editor last asked its main Window's Host for. */
  cursor(): Optional<string>;
  run(id: string, args?: JsonObject): Promise<unknown>;
  state(): Promise<EditorState>;
  /** The Scene Ids of `main`'s World. */
  sceneIds(): Promise<string[]>;
  /** The Scene Ids in the Scene file at a Project path. */
  fileIds(path: string): string[];
  nodes(): Promise<EditorUiNode[]>;
  find(role: string, name: string): Promise<EditorUiNode>;
  click(node: Pick<EditorUiNode, "rect">, count?: number): Promise<void>;
}

/**
 * The Project `/work/my-game` whose start Scene `assets/scenes/main.scene.toml` holds the Entity `cube`, with
 * `assets/scenes/other.scene.toml` empty; `main` edits it and an Editor App in a `width` x 900 window edits
 * `main`. The Host creates the App `play` from `main`'s World, driven by `playFrames`; `host`
 * answers Host Methods before it does, and the Editor App reaches itself as `editor`. `game` adds Plugins to `main` and files by Asset Path.
 */
export async function projectEditor(
  options: Omit<EditorPluginOptions, "connect"> = {},
  host: Readonly<Record<string, (params: JsonObject) => unknown>> = {},
  width = 1600,
  game: {
    readonly plugins?: Optional<readonly Plugin[]>;
    readonly assets?: Optional<Readonly<Record<string, string | Uint8Array>>>;
  } = {},
): Promise<ProjectEditor> {
  const files = memoryFiles();
  const scenes = {
    "assets/scenes/main.scene.toml": "",
    "assets/scenes/other.scene.toml": "",
    ...game.assets,
  };
  /** The Game's own Plugins, which `main` and the Play App both run. */
  const gamePlugins = () => [
    ...(game.plugins ?? []),
    definePlugin({
      name: "game.assets",
      build: (app) => void app.add(AssetSourceKind, memoryAssetSource("game.files", scenes)),
    }),
  ];
  const startMain = (plugins: readonly Plugin[] = []) =>
    started(
      createApp({
        plugins: [InspectionPlugin, TransformPlugin, ...gamePlugins(), ...plugins],
        mode: "edit",
        host: { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1, files },
      }),
    );
  let main = await startMain();
  const mainClient = createInspectionClient((message, signal) =>
    serveInspection(main)(message, signal),
  );
  await mainClient.call("scene.save", { path: "assets/scenes/other.scene.toml" });
  await mainClient.call("world.apply", {
    ops: [{ op: "spawn", sceneId: "cube", components: { "icicle.Transform": {} } }],
  });
  await mainClient.call("scene.save", { path: "assets/scenes/main.scene.toml" });
  const manifest = {
    format: "icicle.project@2" as const,
    game: "icicle.script:src/game.ts",
    assets: "assets",
    code: "src",
    startScene: "icicle.scene:assets/scenes/main.scene.toml",
    gamePath: "src/game.ts",
    startScenePath: "assets/scenes/main.scene.toml",
  };
  let play: Optional<App>;
  const due: ((now: number) => void)[] = [];
  let clock = 0;
  let code: readonly Plugin[] | Error = [];
  let codeChanges = 0;
  let lastError: Optional<string>;
  const listed = (appId: string, app: App): HostApp => ({
    appId,
    mode: app.mode,
    role: "game",
    game: manifest.game,
    executor: "single",
    generation: 0,
    instance: app.instance,
    status: "running",
    ...(app === main && codeChanges > 0 && { codeChanges }),
    ...(app === main && lastError !== undefined && { lastError }),
  });
  async function rebuildMain(plugins?: readonly Plugin[]) {
    const { scene } = await mainClient.call("scene.save", {});
    const next = await startMain(plugins);
    await createInspectionClient(serveInspection(next)).call("scene.load", {
      scene: scene as Scene,
      mode: "replace",
    });
    main = next;
  }
  const methods = hostMethods({
    apps: () => [listed("main", main), ...(play ? [listed("play", play)] : [])],
    project: () => manifest,
    async createApp({ appId, mode, sceneFrom }) {
      if (appId !== "play" || play || sceneFrom !== "main") {
        throw new Error(`This Host makes only "play" from "main", once, not "${appId}".`);
      }
      const app = createApp({
        plugins: [InspectionPlugin, TransformPlugin, DriverPlugin, ...gamePlugins()],
        mode,
      });
      await started(app);
      const { scene } = await mainClient.call("scene.save", {});
      await createInspectionClient(serveInspection(app)).call("scene.load", {
        scene: scene as Scene,
        mode: "replace",
      });
      drive(app, (callback) => void due.push(callback));
      play = app;
      return listed(appId, app);
    },
    async rebuildApp() {
      if (code instanceof Error) {
        lastError = code.message;
        throw new Error(`The rebuild failed: ${code.message}`);
      }
      await rebuildMain(code);
      codeChanges = 0;
      lastError = undefined;
      return listed("main", main);
    },
    async disposeApp({ appId }) {
      if (appId !== "play" || !play) throw new Error(`No App "${appId}" to dispose.`);
      const app = play;
      play = undefined;
      stopDriver(app);
      await app.dispose();
      return null;
    },
  });
  const answers: Record<string, (params: JsonObject) => unknown> = host;
  const sent: Sent[] = [];
  const connect =
    (appId: string): Send =>
    async (message, signal) => {
      const { id, method, params } = JSON.parse(message) as {
        id: number;
        method: string;
        params?: JsonObject;
      };
      sent.push({ appId, method, params: params ?? {} });
      const answer = answers[method];
      if (answer) {
        return JSON.stringify({ jsonrpc: "2.0", id, result: await answer(params ?? {}) });
      }
      const app = appId === "play" ? play : appId === "editor" ? editorApp : main;
      return serveHost(methods, app && serveInspection(app))(message, signal);
    };
  let editorApp: Optional<App>;
  const input = createHostInputQueue();
  const editor = await started(
    createApp({
      plugins: [InspectionPlugin, editorPlugin({ project: "/work/my-game", ...options, connect })],
      host: { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1, input },
    }),
  );
  editorApp = editor;
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const tree = runtime.windowSurface("main")?.tree as UiTree;
  tree.setViewport(width, 900);
  const agent = createInspectionClient(serveInspection(editor));
  /** `n` frames of `dt` seconds, each letting the Editor's protocol answers come back. */
  const frames = async (n = 2, dt = 1 / 60) => {
    for (let i = 0; i < n; i++) {
      editor.step(dt);
      await new Promise((resolve) => setTimeout(resolve, 0));
      tree.layout(runtime.atlas.engine);
    }
  };
  await frames();
  const playFrames = async (n = 1, dt = 1 / 60) => {
    for (let i = 0; i < n; i++) {
      clock += dt * 1000;
      for (const callback of due.splice(0)) callback(clock);
    }
    await frames(1);
  };
  const run = (id: string, args?: JsonObject) =>
    agent.call("editor.run_command", { id, ...(args && { args }) });
  const state = () => agent.call("editor.state", {});
  const sceneIds = async () =>
    (await mainClient.call("scene.save", {})).scene?.entities.map((e) => e.id) ?? [];
  const fileIds = (path: string) =>
    (
      parseToml(files.held.get(path) ?? "") as unknown as { entities?: { id: string }[] }
    ).entities?.map((e) => e.id) ?? [];
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const find = async (role: string, name: string) => {
    const found = (await nodes()).find((n) => n.role === role && n.name === name);
    if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
    return found;
  };
  /** A click in the middle of the node, `count` presses, then frames for what it ran. */
  const click = async (node: Pick<EditorUiNode, "rect">, count = 1) => {
    const x = node.rect.x + node.rect.width / 2;
    const y = node.rect.y + node.rect.height / 2;
    for (let i = 0; i < count; i++) {
      await agent.call("editor.input", {
        events: [
          { kind: "pointer", phase: "down", x, y },
          { kind: "pointer", phase: "up", x, y },
        ],
      });
    }
    await frames(4);
  };
  return {
    editor,
    get app() {
      return main;
    },
    agent,
    tree,
    main: mainClient,
    files,
    sent,
    endpoint: (appId) => createInspectionClient(connect(appId)),
    rebuildMain,
    saveCode(next) {
      code = next;
      codeChanges++;
    },
    play: () => play,
    playFrames,
    frames,
    cursor: () => input.cursors.get("main"),
    run,
    state,
    sceneIds,
    fileIds,
    nodes,
    find,
    click,
  };
}
