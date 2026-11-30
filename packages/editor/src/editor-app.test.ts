import {
  type App,
  createApp,
  createInspectionClient,
  type IcicleError,
  InspectionPlugin,
  type JsonObject,
  type JsonValue,
  type Optional,
  parseToml,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { type UiNode, UiRuntime, type UiTree } from "@icicle-engine/ui";
import { afterEach, expect, test, vi } from "vitest";
import { type EditorPluginOptions, editorPlugin } from "./editor-plugin.ts";
import { catalog } from "./i18n/locale.ts";
import { clipped, untranslated } from "./i18n/pseudo.ts";
import type { UserPreferenceStore } from "./preferences.ts";
import type { ProjectSession } from "./project.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(app: App): Promise<App> {
  apps.push(app);
  await app.start();
  return app;
}

const editApp = () =>
  started(createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }));

/** An Editor App editing `main`, with every message it sends `main`, and an agent's client of it. */
async function editorOf(main: App, options: Omit<EditorPluginOptions, "connect"> = {}) {
  const sent: string[] = [];
  const toMain = serveInspection(main);
  const editor = await started(
    createApp({
      plugins: [
        InspectionPlugin,
        editorPlugin({
          ...options,
          connect(appId) {
            if (appId !== "main") throw new Error(`No App "${appId}" in this test.`);
            return (message, signal) => {
              sent.push(message);
              return toMain(message, signal);
            };
          },
        }),
      ],
    }),
  );
  return { editor, sent, agent: createInspectionClient(serveInspection(editor)) };
}

const nodes = (node: UiNode): UiNode[] => [node, ...(node.children ?? []).flatMap(nodes)];

test("editor.state starts with no Selection, stopped, the default Theme and main's Window as the Viewport", async () => {
  const { agent } = await editorOf(await editApp());
  const state = await agent.call("editor.state");
  expect(state).toMatchObject({
    selection: { entities: [], active: null },
    play: "stopped",
    tool: "move",
    space: "world",
    pivot: "center",
    viewports: [{ app: "main", window: "main" }],
    theme: { active: "glacier" },
  });
  expect(state.theme.available.map((t) => t.id)).toContain("basalt");
});

test("editor.state starts with no focus, no Asset Selection, nothing to undo, no status receipt and no Toasts", async () => {
  const { agent } = await editorOf(await editApp());
  expect(await agent.call("editor.state")).toMatchObject({
    focus: { panel: null, popup: null },
    assetSelection: [],
    undo: { canUndo: false, canRedo: false, depth: 0 },
    status: null,
    toasts: [],
  });
});

test("editor.run_command with interactive opens the Quick Pick for the args it lacks and answers at once with what it prompted", async () => {
  const { agent } = await editorOf(await editApp());
  expect(await agent.call("editor.run_command", { id: "view.theme", interactive: true })).toEqual({
    result: { prompted: "quick-pick" },
  });
  const state = await agent.call("editor.state");
  expect(state.focus.popup).toBe("quick-pick");
  expect(state.theme.active).toBe("glacier");
});

test("a command that changes nothing on screen leaves a status receipt", async () => {
  const { agent } = await editorOf(await editApp());
  await agent.call("editor.run_command", { id: "view.theme", args: { theme: "basalt" } });
  expect((await agent.call("editor.state")).status).toBe("Theme: Basalt");
});

test("a command that fails, even one an agent ran, shows an error Toast with the protocol error as its detail", async () => {
  // main has no Transform Component for a new Entity to start with.
  const { agent } = await editorOf(
    await started(createApp({ plugins: [InspectionPlugin], mode: "edit" })),
  );
  const error = await agent
    .call("editor.run_command", { id: "entity.create-empty" })
    .catch((e: IcicleError) => e);
  expect(error).toMatchObject({ kind: "editor.command_failed" });
  expect((await agent.call("editor.state")).toasts).toEqual([
    {
      id: expect.any(String),
      kind: "error",
      text: "Couldn't run Create Empty Entity.",
      detail: (error as IcicleError).message,
      actions: [],
    },
  ]);
  await agent.call("editor.run_command", { id: "view.nope" }).catch(() => {});
  expect((await agent.call("editor.state")).toasts).toHaveLength(1);
});

test("editor.commands lists each Editor Command with its en-US title, description, category and Shortcuts", async () => {
  const { agent } = await editorOf(await editApp());
  const commands = await agent.call("editor.commands");
  expect(commands.find((c) => c.id === "entity.create-empty")).toEqual({
    id: "entity.create-empty",
    title: "Create Empty Entity",
    description: expect.any(String),
    category: "entity",
    keys: ["Ctrl+N"],
    when: "sceneOpen",
    enabled: true,
  });
  expect(commands.find((c) => c.id === "view.theme")).toMatchObject({
    category: "view",
    keys: [],
    enabled: true,
    params: { type: "object", required: ["theme"] },
  });
});

test("every Editor Command has a description in en-US and zh-CN: a phrase other than its title, with no full stop", async () => {
  // A Project session registers the project commands too; this test never runs them.
  const projects = { templates: ["3d"], home: "/home", exists: async () => [] } as unknown;
  const { agent } = await editorOf(await editApp(), { projects: projects as ProjectSession });
  const commands = await agent.call("editor.commands");
  const zh = catalog("zh-CN").descriptions as Readonly<Record<string, Optional<string>>>;
  const lacking = commands.flatMap((c) => {
    const en = c.description;
    const ok = en !== undefined && en !== c.title && !/[.。]$/.test(en) && zh[c.id] !== undefined;
    return ok ? [] : [c.id];
  });
  expect(lacking).toEqual([]);
});

test("editor.run_command runs an Editor Command by id, and refuses with a stable error kind", async () => {
  const main = await editApp();
  const { agent } = await editorOf(main);
  const { result } = await agent.call("editor.run_command", { id: "entity.create-empty" });
  const { sceneId } = result as { sceneId: string };
  expect((await agent.call("editor.state")).selection.entities).toEqual([sceneId]);
  const mainClient = createInspectionClient(serveInspection(main));
  expect(await mainClient.call("world.get_components", { entity: sceneId })).toMatchObject({
    sceneId,
  });

  await agent.call("editor.run_command", { id: "view.theme", args: { theme: "basalt" } });
  expect((await agent.call("editor.state")).theme.active).toBe("basalt");
  await agent.call("editor.run_command", { id: "selection.set", args: { entities: [] } });
  expect((await agent.call("editor.state")).selection.entities).toEqual([]);

  const refusal = (params: { id: string; args?: object }) =>
    agent.call("editor.run_command", params as never).then(
      () => undefined,
      (e: IcicleError) => e.kind,
    );
  expect(await refusal({ id: "view.nope" })).toBe("editor.unknown_command");
  expect(await refusal({ id: "view.theme", args: { theme: "nope" } })).toBe("editor.invalid_args");
  expect(await refusal({ id: "view.theme" })).toBe("editor.invalid_args");
});

test("everything the Editor did to main, an agent does by sending main the same protocol messages", async () => {
  const main = await editApp();
  const { editor, agent, sent } = await editorOf(main);
  editor.step(1 / 60);
  await agent.call("editor.run_command", { id: "entity.create-empty" });
  await agent.call("editor.run_command", { id: "entity.create-empty" });
  await agent.call("editor.run_command", { id: "selection.set", args: { entities: [] } });
  editor.step(1 / 60);
  await agent.call("editor.run_command", { id: "view.theme", args: { theme: "glacier-light" } });
  expect(sent.some((m) => JSON.parse(m).method === "world.apply")).toBe(true);

  const replayed = await editApp();
  const replay = serveInspection(replayed);
  for (const message of sent) await replay(message);

  const saved = (app: App) => createInspectionClient(serveInspection(app)).call("scene.save");
  expect(await saved(replayed)).toEqual(await saved(main));
  expect((await saved(main)).scene?.entities).toHaveLength(2);
});

test("the Editor App shows main's Window Texture, the Selection and main's Entity count, kept current by the Change Feed", async () => {
  const main = await editApp();
  const { editor, agent } = await editorOf(main);
  const shown = () =>
    nodes(editor.world.resource(UiRuntime)?.windowSurface("main")?.tree.root as UiNode);
  expect(shown().find((n) => n.image !== undefined)?.image?.source).toEqual({
    windowTexture: { app: "main", window: "main" },
  });

  await agent.call("editor.run_command", { id: "entity.create-empty" });
  editor.step(1 / 60);
  await new Promise((resolve) => setTimeout(resolve, 0));
  expect(shown().map((n) => n.text?.content)).toContain("1 selected · 1 entity");
});

test("the Editor starts in the Theme and UI scale it is given", async () => {
  const { editor, agent } = await editorOf(await editApp(), { theme: "basalt", uiScale: 1.25 });
  expect((await agent.call("editor.state")).theme.active).toBe("basalt");
  expect(editor.world.resource(UiRuntime)?.windowSurface("main")?.tree.scale).toBe(1.25);
});

test("in the pseudo-locale every text the Editor shows comes from its catalog, while editor.commands stays en-US", async () => {
  const main = await editApp();
  const { editor, agent } = await editorOf(main, { locale: "en-XA" });
  await agent.call("editor.run_command", { id: "entity.create-empty" });
  editor.step(1 / 60);
  await new Promise((resolve) => setTimeout(resolve, 0));
  const root = editor.world.resource(UiRuntime)?.windowSurface("main")?.tree.root as UiNode;
  expect(
    nodes(root).some((n) => typeof n.text?.content === "string" && n.text.content.startsWith("［")),
  ).toBe(true);
  expect(untranslated(root)).toEqual([]);
  expect((await agent.call("editor.commands")).map((c) => c.title)).toContain(
    "Create Empty Entity",
  );
});

/** A UserPreferenceStore in memory, with each write it was asked for. */
function memoryStore(initial: JsonObject = {}, themes: Record<string, string> = {}) {
  /** Nothing stands for a settings.toml that does not parse: it reads as empty and refuses writes. */
  const state: { settings: Optional<JsonObject> } = { settings: initial };
  const files = new Map(Object.entries(themes));
  const writes: [string, string, Optional<JsonValue>][] = [];
  const pathOf = (id: string) => `/config/editor/themes/${id}.toml`;
  const listeners = new Set<() => void>();
  const store: UserPreferenceStore = {
    readSettings: async () => structuredClone(state.settings ?? {}),
    async writeSetting(table, key, value) {
      writes.push([table, key, value]);
      const at = state.settings;
      if (!at) return false;
      state.settings = {
        ...at,
        [table]: { ...(at[table] as JsonObject), [key]: value as JsonValue },
      };
      return true;
    },
    writeSettings: async () => true,
    listThemes: async () => [...files].map(([id, text]) => ({ id, path: pathOf(id), text })),
    async writeTheme(id, text) {
      files.set(id, text);
      return pathOf(id);
    },
    async deleteTheme(id) {
      files.delete(id);
    },
    watch(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
  };
  /** Tells the Editor of a hand edit of the files, and lets it reload. */
  const changed = async () => {
    for (const listener of listeners) listener();
    await new Promise((resolve) => setTimeout(resolve, 0));
  };
  /** Replaces the settings as a hand edit of the file would. */
  const edit = (next: JsonObject) => {
    state.settings = next;
    void changed();
  };
  return { store, writes, settings: () => state.settings, edit, listeners, files, state, changed };
}

const shellOf = (editor: App) => editor.world.resource(UiRuntime)?.windowSurface("main")?.tree;

test("the Editor starts in the stored appearance, and its options override it for the session without writing", async () => {
  const stored = {
    appearance: { theme: "basalt", density: "compact", uiScale: 1.5, reduceMotion: true },
  };
  const { store, writes } = memoryStore(stored);
  const { editor, agent } = await editorOf(await editApp(), { preferences: store });
  expect((await agent.call("editor.state")).theme).toMatchObject({
    active: "basalt",
    density: "compact",
    uiScale: 1.5,
    reduceMotion: true,
  });
  expect(shellOf(editor)?.scale).toBe(1.5);

  const { agent: overridden } = await editorOf(await editApp(), {
    preferences: memoryStore(stored).store,
    theme: "glacier-light",
    density: "default",
  });
  expect((await overridden.call("editor.state")).theme).toMatchObject({
    active: "glacier-light",
    density: "default",
    uiScale: 1.5,
  });
  expect(writes).toEqual([]);
});

test("a stored appearance that is unknown or out of range starts on the defaults and is left as it is", async () => {
  const { store, writes } = memoryStore({
    appearance: { theme: "neon", density: "roomy", uiScale: 9, reduceMotion: "yes" },
  });
  const { agent } = await editorOf(await editApp(), { preferences: store });
  expect((await agent.call("editor.state")).theme).toMatchObject({
    active: "glacier",
    density: "default",
    uiScale: 1,
    reduceMotion: false,
  });
  expect(writes).toEqual([]);
});

test("view.theme, view.density, view.ui-scale and view.reduce-motion apply at once and write the preference", async () => {
  const { store, settings } = memoryStore();
  const { editor, agent } = await editorOf(await editApp(), { preferences: store });
  const run = (id: string, args?: JsonValue) =>
    agent.call("editor.run_command", args === undefined ? { id } : { id, args });
  const background = () => shellOf(editor)?.root.style?.background;
  const dark = background();

  await run("view.theme", { theme: "glacier-light" });
  expect(background()).not.toEqual(dark);
  await run("view.density");
  await run("view.ui-scale", { scale: 1.25 });
  await run("view.reduce-motion");
  expect((await agent.call("editor.state")).theme).toMatchObject({
    active: "glacier-light",
    density: "compact",
    uiScale: 1.25,
    reduceMotion: true,
  });
  expect(shellOf(editor)?.scale).toBe(1.25);
  expect(settings()).toEqual({
    appearance: { theme: "glacier-light", density: "compact", uiScale: 1.25, reduceMotion: true },
  });

  await run("view.density", { density: "compact" });
  await run("view.reduce-motion", { enabled: false });
  await run("view.theme", { theme: "basalt", persist: false });
  expect((await agent.call("editor.state")).theme).toMatchObject({
    active: "basalt",
    density: "compact",
    reduceMotion: false,
  });
  expect(settings()).toMatchObject({ appearance: { theme: "glacier-light", reduceMotion: false } });

  const refused = (id: string, args: JsonValue) =>
    run(id, args).then(
      () => undefined,
      (e: IcicleError) => e.kind,
    );
  expect(await refused("view.ui-scale", { scale: 1.1 })).toBe("editor.invalid_args");
  expect(await refused("view.ui-scale", { scale: 2.25 })).toBe("editor.invalid_args");
  expect(await refused("view.density", { density: "roomy" })).toBe("editor.invalid_args");
});

test("editor.state lists each built-in Theme with its mode, status and diagnostics", async () => {
  const { agent } = await editorOf(await editApp());
  expect((await agent.call("editor.state")).theme.available).toContainEqual({
    id: "glacier-light",
    name: "Glacier Light",
    mode: "light",
    source: "builtin",
    status: "ok",
    diagnostics: [],
  });
});

/** The texts the Editor App shows now. */
const texts = (editor: App) =>
  nodes(shellOf(editor)?.root as UiNode).flatMap((n) =>
    typeof n.text?.content === "string" ? [n.text.content] : [],
  );

test("the Editor starts in the locale it is given, else the stored language, else the system's, else en-US", async () => {
  const zh = { appearance: { language: "zh-CN" } };
  const start = async (options: Omit<EditorPluginOptions, "connect">) => {
    const { editor, agent } = await editorOf(await editApp(), options);
    return { locale: (await agent.call("editor.state")).locale, texts: texts(editor) };
  };

  expect(await start({})).toEqual({
    locale: { active: "en-US", preference: "system", available: ["en-US", "zh-CN"] },
    texts: expect.arrayContaining(["0 entities", "Hierarchy"]),
  });
  expect(await start({ preferences: memoryStore(zh).store })).toMatchObject({
    locale: { active: "zh-CN", preference: "zh-CN" },
    texts: expect.arrayContaining(["0 个实体", "层级"]),
  });
  expect(await start({ preferences: memoryStore(zh).store, locale: "en-XA" })).toMatchObject({
    locale: { active: "en-XA", preference: "zh-CN" },
  });
  expect(await start({ systemLanguages: ["zh-TW", "zh-Hans-SG", "en-US"] })).toMatchObject({
    locale: { active: "zh-CN", preference: "system" },
  });
  expect(
    await start({
      preferences: memoryStore({ appearance: { language: "en-US" } }).store,
      systemLanguages: ["zh-CN"],
    }),
  ).toMatchObject({ locale: { active: "en-US", preference: "en-US" } });
});

test("a stored language the Editor does not have follows the system, with one warning Toast and the file left as it is", async () => {
  const { store, writes } = memoryStore({ appearance: { language: "fr-FR" } });
  const { agent } = await editorOf(await editApp(), {
    preferences: store,
    systemLanguages: ["zh-CN"],
  });
  const state = await agent.call("editor.state");
  expect(state.locale).toMatchObject({ active: "zh-CN", preference: "system" });
  expect(state.toasts).toEqual([
    {
      id: expect.any(String),
      kind: "warning",
      text: "The language “fr-FR” isn't available — using the system language.",
      actions: [],
    },
  ]);
  expect(writes).toEqual([]);
});

test("view.language switches every text at once and writes the preference, unless persist is false", async () => {
  const { store, settings } = memoryStore();
  const { editor, agent } = await editorOf(await editApp(), {
    preferences: store,
    systemLanguages: ["en-GB"],
  });
  const run = (args: JsonValue) => agent.call("editor.run_command", { id: "view.language", args });

  await run({ language: "zh-CN" });
  expect(texts(editor)).toEqual(expect.arrayContaining(["0 个实体", "层级"]));
  expect(shellOf(editor)?.locale).toBe("zh-CN");
  expect((await agent.call("editor.state")).locale).toMatchObject({
    active: "zh-CN",
    preference: "zh-CN",
  });
  expect(settings()).toEqual({ appearance: { language: "zh-CN" } });

  await run({ language: "system", persist: false });
  expect(texts(editor)).toEqual(expect.arrayContaining(["0 entities", "Hierarchy"]));
  expect((await agent.call("editor.state")).locale).toMatchObject({
    active: "en-US",
    preference: "system",
  });
  expect(settings()).toEqual({ appearance: { language: "zh-CN" } });

  expect(await run({ language: "en-XA" }).catch((e: IcicleError) => e.kind)).toBe(
    "editor.invalid_args",
  );
  expect((await agent.call("editor.commands")).find((c) => c.id === "view.language")).toMatchObject(
    { title: "Change Language…", category: "view", keys: [] },
  );
  expect(
    await agent.call("editor.run_command", { id: "view.language", interactive: true }),
  ).toEqual({ result: { prompted: "quick-pick" } });
});

test("in zh-CN and the pseudo-locale no text of the shell is cut off at the widths it is shot at", async () => {
  for (const locale of ["zh-CN", "en-XA"] as const) {
    const { editor, agent } = await editorOf(await editApp(), { locale });
    await agent.call("editor.run_command", { id: "entity.create-empty" });
    editor.step(1 / 60);
    await new Promise((resolve) => setTimeout(resolve, 0));
    const engine = (editor.world.resource(UiRuntime) as UiRuntime).atlas.engine;
    const tree = shellOf(editor) as UiTree;
    // Down to the smallest window, 960 x 600.
    for (const [width, height] of [
      [1600, 900],
      [1280, 720],
      [960, 600],
    ] as const) {
      tree.setViewport(width, height);
      expect(tree.layout(engine).filter((n) => n.node.text)).not.toEqual([]);
      expect(clipped(tree.layout(engine), engine, tree.locale), `${locale} ${width}`).toEqual([]);
    }
  }
});

test("an edit of settings.toml applies the appearance keys it changed at once, and only those", async () => {
  const { store, edit, listeners } = memoryStore({ appearance: { density: "compact" } });
  const { editor, agent } = await editorOf(await editApp(), {
    preferences: store,
    locale: "en-XA",
  });
  const state = () => agent.call("editor.state");
  await agent.call("editor.run_command", {
    id: "view.theme",
    args: { theme: "basalt", persist: false },
  });

  edit({ appearance: { density: "compact", language: "zh-CN", uiScale: 1.25 } });
  await vi.waitFor(async () => expect((await state()).locale.active).toBe("zh-CN"));
  expect(texts(editor)).toEqual(expect.arrayContaining(["0 个实体", "层级"]));
  expect((await state()).theme).toMatchObject({
    active: "basalt",
    density: "compact",
    uiScale: 1.25,
  });
  expect(shellOf(editor)?.scale).toBe(1.25);

  edit({ appearance: { language: "klingon", uiScale: 1.25 } });
  await vi.waitFor(async () => expect((await state()).toasts).toHaveLength(1));
  expect((await state()).locale).toMatchObject({ active: "en-US", preference: "system" });
  expect((await state()).theme.density).toBe("default");

  await editor.dispose();
  apps.splice(apps.indexOf(editor), 1);
  expect(listeners.size).toBe(0);
});
const fjord = `name = "Fjord"
extends = "glacier"
accent = "oklch(0.72 0.12 200)"

[colors]
"surface.app" = "#ff0000"
`;
const red = [1, 0, 0, 1];

test("a user Theme file is listed in editor.state with its path and diagnostics, and view.theme switches to it", async () => {
  const { store } = memoryStore(
    {},
    { fjord, odd: 'extends = "glacier"\ncontrast = 2\n', bad: "mode =" },
  );
  const { editor, agent } = await editorOf(await editApp(), { preferences: store });
  const { available } = (await agent.call("editor.state")).theme;
  expect(available.map((t) => t.id)).toEqual([
    "glacier",
    "glacier-light",
    "basalt",
    "glacier-contrast",
    "bad",
    "fjord",
    "odd",
  ]);
  expect(available.find((t) => t.id === "fjord")).toEqual({
    id: "fjord",
    name: "Fjord",
    mode: "dark",
    source: "user",
    path: "/config/editor/themes/fjord.toml",
    // Red behind the text is the override's choice: applied, and reported.
    status: "warnings",
    diagnostics: expect.arrayContaining([
      expect.objectContaining({ code: "low-contrast", path: 'colors."surface.app"' }),
    ]),
  });
  expect(available.find((t) => t.id === "odd")).toMatchObject({
    status: "warnings",
    diagnostics: [
      {
        severity: "error",
        code: "out-of-range",
        path: "contrast",
        params: { min: 0, max: 1 },
        message: "Must be a number from 0 to 1.",
      },
    ],
  });
  expect(available.find((t) => t.id === "bad")).toMatchObject({ status: "broken" });

  await agent.call("editor.run_command", { id: "view.theme", args: { theme: "fjord" } });
  expect((await agent.call("editor.state")).theme.active).toBe("fjord");
  expect((await agent.call("editor.state")).status).toBe("Theme: Fjord");
  expect(shellOf(editor)?.root.style?.background).toEqual(red);
  const refused = await agent
    .call("editor.run_command", { id: "view.theme", args: { theme: "bad" } })
    .catch((e: IcicleError) => e);
  expect(refused).toMatchObject({ kind: "editor.invalid_args" });
});

test("a stored Theme that is broken starts in Glacier with an error Toast, keeps the preference, and comes back once its file is fixed", async () => {
  const prefs = memoryStore(
    { appearance: { theme: "fjord" } },
    { fjord: 'extends = "glacier"\nmode = ' },
  );
  const { editor, agent } = await editorOf(await editApp(), { preferences: prefs.store });
  const state = await agent.call("editor.state");
  expect(state.theme.active).toBe("glacier");
  expect(state.toasts).toEqual([
    {
      id: expect.any(String),
      kind: "error",
      text: "“fjord” has 1 error. Fix the theme file to use it.",
      detail: expect.stringMatching(/^The file isn't valid TOML at line 2/),
      actions: [],
    },
  ]);

  prefs.files.set("fjord", fjord);
  await prefs.changed();
  expect((await agent.call("editor.state")).theme.active).toBe("fjord");
  expect(shellOf(editor)?.root.style?.background).toEqual(red);
  expect(prefs.writes).toEqual([]);
});

test("when the Theme in use breaks it keeps its last colors with a Toast, and when its file goes the Editor shows Glacier", async () => {
  const prefs = memoryStore({ appearance: { theme: "fjord" } }, { fjord });
  const { editor, agent } = await editorOf(await editApp(), { preferences: prefs.store });
  expect((await agent.call("editor.state")).toasts).toEqual([]);

  // Setting a key twice is a TOML syntax error, so the whole file is unusable.
  prefs.files.set("fjord", `${fjord}"surface.app" = "#00ff00"\n`);
  await prefs.changed();
  let state = await agent.call("editor.state");
  expect(state.theme.active).toBe("fjord");
  expect(shellOf(editor)?.root.style?.background).toEqual(red);
  expect(state.toasts.map((t) => t.text)).toEqual([
    "“fjord” has 1 error. Keeping its last colors until the theme file is fixed.",
  ]);
  await prefs.changed();
  expect((await agent.call("editor.state")).toasts).toHaveLength(1);

  prefs.files.delete("fjord");
  await prefs.changed();
  state = await agent.call("editor.state");
  expect(state.theme.active).toBe("glacier");
  expect(shellOf(editor)?.root.style?.background).not.toEqual(red);
  expect(prefs.settings()).toEqual({ appearance: { theme: "fjord" } });
});

test("a hand edit to a Theme that is missing keeps the Theme shown with a Toast, and uses it once its file appears", async () => {
  const prefs = memoryStore({ appearance: { theme: "basalt" } });
  const { editor, agent } = await editorOf(await editApp(), { preferences: prefs.store });
  const basalt = shellOf(editor)?.root.style?.background;

  prefs.edit({ appearance: { theme: "fjord" } });
  await prefs.changed();
  let state = await agent.call("editor.state");
  expect(state.theme.active).toBe("basalt");
  expect(shellOf(editor)?.root.style?.background).toEqual(basalt);
  expect(state.toasts.map((t) => t.text)).toEqual([
    "Theme “fjord” isn't available. Check its file name in the themes folder.",
  ]);

  prefs.files.set("fjord", fjord);
  await prefs.changed();
  state = await agent.call("editor.state");
  expect(state.theme.active).toBe("fjord");
  expect(shellOf(editor)?.root.style?.background).toEqual(red);
  expect(state.toasts).toHaveLength(1);
});

test("a preference the store refuses to write still applies, with one error Toast a session", async () => {
  const prefs = memoryStore();
  prefs.state.settings = undefined;
  const { agent } = await editorOf(await editApp(), { preferences: prefs.store });
  await agent.call("editor.run_command", { id: "view.theme", args: { theme: "basalt" } });
  await agent.call("editor.run_command", { id: "view.density" });
  const state = await agent.call("editor.state");
  expect(state.theme).toMatchObject({ active: "basalt", density: "compact" });
  expect(state.toasts).toEqual([
    {
      id: expect.any(String),
      kind: "error",
      text: "Couldn't save settings. Fix the syntax error in settings.toml to save them again.",
      actions: [],
    },
  ]);
});

test("editor.theme gives a Theme's seeds, overrides, every color token, its contrast report and diagnostics, the one in use by default", async () => {
  const { store } = memoryStore({}, { fjord, bad: "mode =" });
  const { agent } = await editorOf(await editApp(), { preferences: store });
  const glacier = await agent.call("editor.theme", {});
  expect(glacier).toMatchObject({
    id: "glacier",
    name: "Glacier",
    source: "builtin",
    status: "ok",
    seeds: { mode: "dark", base: { hue: 250, chroma: 0.01 }, contrast: 0.5 },
    overrides: {},
    diagnostics: [],
  });
  expect(glacier.seeds?.accent).toBe("oklch(0.70 0.14 235)");
  expect(glacier.tokens?.["surface.panel"]).toBe("#181c20ff");
  expect(Object.keys(glacier.tokens ?? {})).toHaveLength(54);
  expect(glacier.contrast).toContainEqual({
    fg: "text.primary",
    bg: "surface.panel",
    ratio: expect.closeTo(14.27, 2),
    floor: 7,
    pass: true,
  });

  expect(await agent.call("editor.theme", { id: "fjord" })).toMatchObject({
    id: "fjord",
    source: "user",
    path: "/config/editor/themes/fjord.toml",
    overrides: { "surface.app": "#ff0000ff" },
    tokens: { "surface.app": "#ff0000ff" },
  });
  const broken = await agent.call("editor.theme", { id: "bad" });
  expect(broken).toMatchObject({ id: "bad", status: "broken", diagnostics: [{ code: "syntax" }] });
  expect(broken.tokens).toBeUndefined();
  const missing = await agent.call("editor.theme", { id: "nope" }).catch((e: IcicleError) => e);
  expect(missing).toMatchObject({ kind: "editor.unknown_theme" });
});

test("view.new-theme writes a Theme's seeds to a new file and switches to it; view.save-theme writes given fields over the file; view.delete-theme removes it", async () => {
  const prefs = memoryStore({}, { fjord });
  const { agent } = await editorOf(await editApp(), { preferences: prefs.store });
  const run = (id: string, args: JsonValue) => agent.call("editor.run_command", { id, args });
  const kind = (id: string, args: JsonValue) =>
    run(id, args).then(
      () => undefined,
      (e: IcicleError) => e.kind,
    );

  await run("view.new-theme", { id: "fjord-2", from: "fjord" });
  expect(parseToml(prefs.files.get("fjord-2") ?? "")).toMatchObject({
    name: "fjord-2",
    mode: "dark",
    colors: { "surface.app": "#ff0000ff" },
  });
  let state = await agent.call("editor.state");
  expect(state.theme.active).toBe("fjord-2");
  expect(prefs.settings()).toEqual({ appearance: { theme: "fjord-2" } });

  prefs.files.set("fjord", `# mine\n${fjord}`);
  const saved = await run("view.save-theme", {
    id: "fjord",
    contrast: 0.8,
    colors: { "text.secondary": "#cccccc" },
  });
  expect(saved.result).toMatchObject({ path: "/config/editor/themes/fjord.toml", status: "ok" });
  expect(parseToml(prefs.files.get("fjord") ?? "")).toEqual({
    name: "Fjord",
    extends: "glacier",
    accent: "oklch(0.72 0.12 200)",
    contrast: 0.8,
    colors: { "text.secondary": "#cccccc" },
  });
  expect((await agent.call("editor.theme", { id: "fjord" })).seeds?.contrast).toBe(0.8);

  expect(await kind("view.save-theme", { id: "glacier", contrast: 1 })).toBe("editor.invalid_args");
  expect(await kind("view.new-theme", { id: "basalt" })).toBe("editor.invalid_args");
  expect(await kind("view.new-theme", { id: "Not An Id" })).toBe("editor.invalid_args");
  expect(await kind("view.new-theme", { id: "fjord" })).toBe("editor.command_failed");
  expect(await kind("view.delete-theme", { id: "glacier" })).toBe("editor.invalid_args");

  await run("view.delete-theme", { id: "fjord-2" });
  expect(prefs.files.has("fjord-2")).toBe(false);
  state = await agent.call("editor.state");
  expect(state.theme.active).toBe("glacier");
  expect(state.theme.available.map((t) => t.id)).not.toContain("fjord-2");
  expect(prefs.settings()).toEqual({ appearance: { theme: "glacier" } });
});
