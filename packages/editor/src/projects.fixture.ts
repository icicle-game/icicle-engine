import {
  type App,
  createApp,
  createInspectionClient,
  type InspectionClient,
  InspectionPlugin,
  type JsonObject,
  type JsonValue,
  type Optional,
  type Send,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { UiRuntime, type UiTree } from "@icicle-engine/ui";
import { onTestFinished } from "vitest";
import type { LayoutStore } from "./dock/dock.ts";
import { type EditorPluginOptions, editorPlugin } from "./editor-plugin.ts";
import type { UserPreferenceStore } from "./preferences.ts";
import type {
  NewProject,
  OpenedProject,
  ProjectSession,
  PublishProjectRequest,
  PublishProjectResult,
} from "./project.ts";
import { memoryRecovery } from "./project-editor.fixture.ts";
import type { EditorInputEvent, EditorState, EditorUiNode } from "./protocol.ts";

/** A file held in memory. */
export function memoryFile(text?: string): LayoutStore & { text: Optional<string> } {
  const file = {
    text,
    read: async () => file.text,
    write: async (t: string) => {
      file.text = t;
    },
  };
  return file;
}

/** A Project on the fake disk: its Editor files, as `.icicle/editor/` holds them. */
export interface DiskProject {
  readonly layout: ReturnType<typeof memoryFile>;
  readonly hierarchy: ReturnType<typeof memoryFile>;
  readonly recovery: ReturnType<typeof memoryRecovery>;
  /** The template it was made from, if made by `create`. */
  readonly template?: Optional<string>;
}

/** User preferences in memory, by file, each file a plain document. */
export function memoryPreferences(files: Record<string, JsonObject> = {}): {
  readonly store: UserPreferenceStore;
  readonly held: Map<string, JsonObject>;
} {
  const held = new Map<string, JsonObject>(Object.entries(files));
  const store: UserPreferenceStore = {
    readSettings: async (file = "settings") => structuredClone(held.get(file) ?? {}),
    async writeSetting(table, key, value, file = "settings") {
      const doc = held.get(file) ?? {};
      const at = (doc[table] ?? {}) as JsonObject;
      held.set(file, { ...doc, [table]: { ...at, [key]: value as JsonValue } });
      return true;
    },
    async writeSettings(doc, file) {
      held.set(file, structuredClone(doc));
      return true;
    },
    listThemes: async () => [],
    writeTheme: async (id) => `/config/editor/themes/${id}.toml`,
    deleteTheme: async () => {},
  };
  return { store: store, held: held };
}

const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
  nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);

/** A `main` App in memory whose World holds the Entity `cube`, as its start Scene had it. */
async function mainApp(): Promise<App> {
  const app = createApp({
    plugins: [InspectionPlugin, TransformPlugin],
    mode: "edit",
    host: { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1 },
  });
  onTestFinished(() => app.dispose());
  await app.start();
  await createInspectionClient(serveInspection(app)).call("world.apply", {
    ops: [{ op: "spawn", sceneId: "cube", components: { "icicle.Transform": {} } }],
  });
  return app;
}

export interface ProjectsEditor {
  readonly editor: App;
  readonly agent: InspectionClient;
  readonly tree: UiTree;
  /** The fake disk: the Projects by path, and other folders. */
  readonly disk: Map<string, DiskProject>;
  readonly folders: Set<string>;
  readonly preferences: ReturnType<typeof memoryPreferences>;
  /** The paths `ProjectSession.open` was asked for, and how many times `close`. */
  readonly calls: string[];
  /** The publish requests `ProjectSession.publish` received. */
  readonly published: PublishProjectRequest[];
  /** The output paths `ProjectSession.revealPath` received. */
  readonly revealed: string[];
  /** A client of `main` as it is now; none on the Start Screen. */
  main(): Optional<InspectionClient>;
  frames(n?: number, dt?: number): Promise<void>;
  run(id: string, args?: JsonObject): Promise<unknown>;
  state(): Promise<EditorState>;
  nodes(): Promise<EditorUiNode[]>;
  find(role: string, name: string): Promise<EditorUiNode>;
  click(node: Pick<EditorUiNode, "rect">): Promise<void>;
  /** Moves the pointer onto the node's middle. */
  hover(node: Pick<EditorUiNode, "rect">): Promise<void>;
  type(text: string): Promise<void>;
  key(key: string, modifiers?: number): Promise<void>;
}

/**
 * An Editor App with a Project Session over a fake disk holding the Projects `/work/my-game` and
 * `/work/other` and the plain folder `/work/notes`, in a 1600 x 900 window. Nothing is open until
 * `open` names a Project; `host` answers Host Methods beyond `host.project`.
 */
export async function projectsEditor(
  options: Omit<EditorPluginOptions, "connect"> & {
    readonly open?: Optional<string>;
    /** Awaited once `ProjectSession.open` started the Project's main, before it answers. */
    readonly started?: Optional<() => Promise<void>>;
    /** Overrides `ProjectSession.publish`; `null` omits it to simulate a host without publish. */
    readonly publish?: Optional<
      ((request: PublishProjectRequest) => Promise<PublishProjectResult>) | null
    >;
  } = {},
  host: Readonly<Record<string, (params: JsonObject) => unknown>> = {},
  stored: Record<string, JsonObject> = {},
): Promise<ProjectsEditor> {
  const disk = new Map<string, DiskProject>();
  const project = (template?: string): DiskProject => ({
    layout: memoryFile(),
    hierarchy: memoryFile(),
    recovery: memoryRecovery(),
    template,
  });
  disk.set("/work/my-game", project());
  disk.set("/work/other", project());
  const folders = new Set(["/work", "/work/notes", "/home/me"]);
  const calls: string[] = [];
  const published: PublishProjectRequest[] = [];
  const revealed: string[] = [];
  let main: Optional<{ app: App; send: Send; client: InspectionClient }>;
  const start = async (dir: string) => {
    const app = await mainApp();
    const send = serveInspection(app);
    main = { app, send, client: createInspectionClient(send) };
    return dir;
  };
  const opened = (path: string): OpenedProject => {
    const p = disk.get(path) as DiskProject;
    return { path, layout: p.layout, hierarchy: p.hierarchy, recovery: p.recovery };
  };
  const session: ProjectSession = {
    templates: [
      "3d",
      "2d",
      "virtual-geometry",
      "realtime-gi",
      "particles",
      "showcase",
      "crowd",
      "orrery",
      "swarm",
      "physics-pile",
    ],
    home: "/home/me",
    async open(dir) {
      calls.push(dir);
      if (!disk.has(dir)) throw new Error(`"${dir}" has no project.icicle.`);
      await main?.app.dispose();
      await start(dir);
      await options.started?.();
      return opened(dir);
    },
    async create({ template, name, location }: NewProject) {
      const path = `${location}/${name}`;
      if (disk.has(path) || folders.has(path)) return undefined;
      disk.set(path, project(template));
      return path;
    },
    async close() {
      calls.push("close");
      await main?.app.dispose();
      main = undefined;
    },
    exists: async (paths) => paths.map((p) => disk.has(p) || folders.has(p)),
    async browse(dir) {
      const inside = [...folders, ...disk.keys()]
        .filter((p) => p.startsWith(`${dir}/`) && !p.slice(dir.length + 1).includes("/"))
        .sort();
      const parent = dir === "/" ? undefined : dir.slice(0, dir.lastIndexOf("/")) || "/";
      return { parent, folders: inside };
    },
    ...(options.publish === null
      ? {}
      : {
          async publish(request: PublishProjectRequest): Promise<PublishProjectResult> {
            published.push(request);
            if (options.publish) return options.publish(request);
            const name = request.name ?? "game";
            const suffix = request.target === "web" ? "web" : "linux-x64";
            const outputDir = `${request.outDir}/${name}-${suffix}`;
            return {
              target: request.target,
              outputDir,
              entry:
                request.target === "web" ? `${outputDir}/index.html` : `${outputDir}/${name}.sh`,
              bakedAssets: request.bake === false ? 0 : 2,
            };
          },
        }),
    async revealPath(path: string) {
      revealed.push(path);
    },
  };
  const manifest = {
    format: "icicle.project@2",
    game: "icicle.script:src/game.ts",
    assets: "assets",
    code: "src",
    startScene: "icicle.scene:assets/scenes/main.scene",
    gamePath: "src/game.ts",
    startScenePath: "assets/scenes/main.scene",
  };
  const answers: Record<string, (params: JsonObject) => unknown> = {
    "host.project": () => manifest,
    ...host,
  };
  const connect = (): Send => async (message, signal) => {
    const { id, method, params } = JSON.parse(message) as {
      id: number;
      method: string;
      params?: JsonObject;
    };
    const answer = answers[method];
    if (answer && (main || !method.startsWith("host.project"))) {
      return JSON.stringify({ jsonrpc: "2.0", id, result: answer(params ?? {}) });
    }
    if (main) return main.send(message, signal);
    return JSON.stringify({
      jsonrpc: "2.0",
      id,
      error: { code: -32601, message: `No App "main".`, data: { kind: "icicle.bad_state" } },
    });
  };
  const preferences = memoryPreferences(stored);
  const { open, started: _, publish: __, ...rest } = options;
  if (open !== undefined) await start(open);
  const editor = createApp({
    plugins: [
      InspectionPlugin,
      editorPlugin({
        preferences: preferences.store,
        projects: session,
        ...(open !== undefined && { project: open, ...opened(open) }),
        ...rest,
        connect,
      }),
    ],
  });
  onTestFinished(() => editor.dispose());
  await editor.start();
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const tree = runtime.windowSurface("main")?.tree as UiTree;
  tree.setViewport(1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  const frames = async (n = 2, dt = 1 / 60) => {
    for (let i = 0; i < n; i++) {
      editor.step(dt);
      await new Promise((resolve) => setTimeout(resolve, 0));
      tree.layout(runtime.atlas.engine);
    }
  };
  await frames();
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const input = async (...events: EditorInputEvent[]) => {
    await agent.call("editor.input", { events });
    await frames(4);
  };
  return {
    editor,
    agent,
    tree,
    disk,
    folders,
    preferences,
    calls,
    published,
    revealed,
    main: () => main?.client,
    frames,
    async run(id, args) {
      const result = await agent.call("editor.run_command", { id, ...(args && { args }) });
      await frames();
      return result;
    },
    state: () => agent.call("editor.state", {}),
    nodes,
    async find(role, name) {
      const found = (await nodes()).find((n) => n.role === role && n.name === name);
      if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
      return found;
    },
    async click(node) {
      const x = node.rect.x + node.rect.width / 2;
      const y = node.rect.y + node.rect.height / 2;
      await input(
        { kind: "pointer", phase: "move", x, y },
        { kind: "pointer", phase: "down", x, y },
        { kind: "pointer", phase: "up", x, y },
      );
    },
    async hover(node) {
      const x = node.rect.x + node.rect.width / 2;
      const y = node.rect.y + node.rect.height / 2;
      await input({ kind: "pointer", phase: "move", x, y });
    },
    type: (text) => input({ kind: "text", text }),
    key: (key, modifiers = 0) => input({ kind: "key", key, modifiers }),
  };
}
