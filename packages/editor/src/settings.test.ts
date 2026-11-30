import {
  type App,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type JsonObject,
  type JsonValue,
  type Optional,
  type Send,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { UiRuntime, type UiTree } from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import { type EditorPluginOptions, editorPlugin } from "./editor-plugin.ts";
import type { PreferenceFile, UserPreferenceStore } from "./preferences.ts";
import type { EditorInputEvent, EditorUiNode } from "./protocol.ts";

const CTRL = 2;

/** A UserPreferenceStore in memory: each file's values, the Theme files, and every write. */
function memoryStore(
  initial: Partial<Record<PreferenceFile, JsonObject>> = {},
  themes: Record<string, string> = {},
) {
  const files: Partial<Record<PreferenceFile, JsonObject>> = structuredClone(initial);
  const writes: [string, string, Optional<JsonValue>, PreferenceFile][] = [];
  const listeners = new Set<() => void>();
  const themeFiles = new Map(Object.entries(themes));
  const pathOf = (id: string) => `/config/editor/themes/${id}.toml`;
  const store: UserPreferenceStore = {
    readSettings: async (file = "settings") => structuredClone(files[file] ?? {}),
    async writeSetting(table, key, value, file = "settings") {
      writes.push([table, key, value, file]);
      const doc = files[file] ?? {};
      const { [key]: _, ...rows } = (doc[table] ?? {}) as JsonObject;
      files[file] = { ...doc, [table]: value === undefined ? rows : { ...rows, [key]: value } };
      return true;
    },
    writeSettings: async () => true,
    listThemes: async () => [...themeFiles].map(([id, text]) => ({ id, path: pathOf(id), text })),
    async writeTheme(id, text) {
      themeFiles.set(id, text);
      return pathOf(id);
    },
    async deleteTheme(id) {
      themeFiles.delete(id);
    },
    watch(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
  };
  /** Replaces a file as a hand edit would, and tells the Editor. */
  const edit = async (file: PreferenceFile, doc: JsonObject) => {
    files[file] = doc;
    for (const listener of listeners) listener();
    await new Promise((resolve) => setTimeout(resolve, 0));
  };
  return { store, writes, files, edit };
}

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(app: App): Promise<App> {
  apps.push(app);
  await app.start();
  return app;
}

const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
  nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);

/** What a stand-in for a rendering `main` answers a method with; a throw answers an error. */
type Answers = Record<string, (params: JsonObject) => JsonValue>;

/**
 * An Editor App in a 1600 x 900 window editing `main`, which also answers `answers`; an agent's
 * client of it, and input a frame apart.
 */
async function settingsEditor(
  options: Omit<EditorPluginOptions, "connect"> = {},
  answers: Answers = {},
) {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const toMain = serveInspection(main);
  const send: Send = async (message, signal) => {
    const { id, method, params } = JSON.parse(message);
    const answer = answers[method];
    if (!answer) return toMain(message, signal);
    try {
      return JSON.stringify({ jsonrpc: "2.0", id, result: answer(params ?? {}) });
    } catch (e) {
      const error = {
        code: -32000,
        message: (e as Error).message,
        data: { kind: "icicle.bad_state" },
      };
      return JSON.stringify({ jsonrpc: "2.0", id, error });
    }
  };
  const editor = await started(
    createApp({
      plugins: [InspectionPlugin, editorPlugin({ ...options, connect: () => send })],
    }),
  );
  const tree = editor.world.resource(UiRuntime)?.windowSurface("main")?.tree as UiTree;
  tree.setViewport(1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  /** Frames for input to land, the command it runs to answer, and the UI to lay out. */
  const frames = async () => {
    for (let i = 0; i < 3; i++) {
      editor.step(1 / 60);
      await new Promise((resolve) => setTimeout(resolve, 0));
      await agent.call("editor.ui_tree", { depth: 0 });
    }
  };
  await frames();
  const input = async (...events: EditorInputEvent[]) => {
    for (const event of events) {
      await agent.call("editor.input", { events: [event] });
      await frames();
    }
  };
  const run = async (id: string, args?: JsonValue) => {
    await agent.call("editor.run_command", { id, ...(args !== undefined && { args }) });
    await frames();
  };
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  /** The Settings modal's nodes, none while it is closed. */
  const settings = async () => (await nodes()).filter((n) => n.id.startsWith("shell/settings"));
  /** The node of `role` named `name`, the topmost when there are more. */
  const find = async (role: string, name: string) =>
    (await nodes()).findLast((n) => n.role === role && n.name === name);
  const click = async (role: string, name: string) => {
    const found = await find(role, name);
    if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
    const { x, y, width, height } = found.rect;
    const { scale } = await agent.call("editor.ui_tree", { depth: 0 });
    // editor.input points in Window pixels, the logical rect times the UI scale.
    const at = { x: (x + width / 2) * scale, y: (y + height / 2) * scale };
    await input({ kind: "pointer", phase: "down", ...at }, { kind: "pointer", phase: "up", ...at });
  };
  /** The page tabs by name, and the selected one. */
  const pages = async () => {
    const tabs = (await settings()).filter((n) => n.role === "tab");
    return {
      names: tabs.map((n) => n.name),
      selected: tabs.find((n) => n.states.includes("selected"))?.name,
    };
  };
  return { editor, agent, input, frames, run, nodes, settings, find, click, pages };
}

const key = (k: string, modifiers = 0) => ({
  kind: "key" as const,
  key: k,
  code: k.length === 1 ? `Key${k.toUpperCase()}` : k,
  modifiers,
});
const ctrlComma = { kind: "key" as const, key: ",", code: "Comma", modifiers: CTRL };

test("Ctrl+, opens Settings centered over a scrim on its Appearance page, its pages in a list; Esc closes it", async () => {
  const { agent, input, settings, pages } = await settingsEditor();
  await input(ctrlComma);
  expect((await agent.call("editor.state")).focus.popup).toBe("modal");
  const dialog = (await settings()).find((n) => n.role === "dialog");
  expect(dialog?.name).toBe("Settings");
  // 800 x 600, centered in the 1600 x 900 window.
  expect(dialog?.rect).toEqual({ x: 400, y: 150, width: 800, height: 600 });
  expect(await pages()).toEqual({
    names: ["Appearance", "Keymap", "Viewport", "Upscaling"],
    selected: "Appearance",
  });
  const tab = (await settings()).find((n) => n.role === "tab" && n.name === "Appearance");
  expect(tab?.states).toContain("focused");

  await input(key("Escape"));
  expect(await settings()).toEqual([]);
  expect((await agent.call("editor.state")).focus.popup).toBeNull();
});

test("the Appearance page shows a card per Theme, built-in then the user's; a click applies and writes it, and a broken one is disabled with its diagnostics", async () => {
  const prefs = memoryStore({}, { fjord: 'extends = "basalt"\nname = "Fjord"', bad: "mode =" });
  const { agent, run, settings, click } = await settingsEditor({ preferences: prefs.store });
  await run("settings.open");
  const cards = async () =>
    (await settings())
      .filter((n) => n.role === "radio" && n.id.includes("/cards/"))
      .map((n) => ({
        name: n.name,
        states: n.states.filter((s) => s !== "hovered" && s !== "focused"),
      }));
  expect(await cards()).toEqual([
    { name: "Glacier", states: ["selected", "checked"] },
    { name: "Glacier Light", states: [] },
    { name: "Basalt", states: [] },
    { name: "Glacier High Contrast", states: [] },
    { name: "bad", states: ["disabled"] },
    { name: "Fjord", states: [] },
  ]);
  const bad = (await settings()).find((n) => n.role === "radio" && n.name === "bad");
  expect(bad?.tooltip?.reason).toBe("Requires a fix to its theme file");
  expect(bad?.tooltip?.description).toBeTruthy();

  await click("radio", "Fjord");
  expect((await agent.call("editor.state")).theme.active).toBe("fjord");
  expect((await cards()).find((c) => c.name === "Fjord")?.states).toEqual(["selected", "checked"]);
  await click("radio", "bad");
  expect((await agent.call("editor.state")).theme.active).toBe("fjord");
  expect(prefs.writes).toEqual([["appearance", "theme", "fjord", "settings"]]);
});

test("the header's Settings button opens Settings, and Edit Theme closes it for the Theme Editor on the picked Theme", async () => {
  const { agent, click, settings } = await settingsEditor();
  await click("button", "Settings");
  await click("radio", "Basalt");
  await click("button", "Edit Theme");
  expect(await settings()).toEqual([]);
  const state = await agent.call("editor.state");
  expect(state.theme.active).toBe("basalt");
  expect(state.focus.panel).toBe("theme-editor");
});

test("Density, UI Scale and Reduce Motion apply at once and are written", async () => {
  const prefs = memoryStore();
  const { agent, run, click, find } = await settingsEditor({ preferences: prefs.store });
  await run("settings.open");
  await click("button", "Density");
  await click("menuitem", "Compact");
  await click("button", "UI Scale");
  await click("menuitem", "125%");
  await click("switch", "Reduce Motion");
  const { theme } = await agent.call("editor.state");
  expect(theme).toMatchObject({ density: "compact", uiScale: 1.25, reduceMotion: true });
  expect((await find("switch", "Reduce Motion"))?.states).toContain("checked");
  expect(prefs.writes).toEqual([
    ["appearance", "density", "compact", "settings"],
    ["appearance", "uiScale", 1.25, "settings"],
    ["appearance", "reduceMotion", true, "settings"],
  ]);
});

test("Zoom In and Zoom Out step through the UI scales up to the ends, and Reset Zoom goes back to 100%", async () => {
  const prefs = memoryStore();
  const { agent, run, input } = await settingsEditor({ preferences: prefs.store });
  const scale = async () => (await agent.call("editor.state")).theme.uiScale;
  const press = (code: string) => input({ kind: "key", key: code, code, modifiers: CTRL });
  await press("Equal");
  expect(await scale()).toBe(1.25);
  await press("Minus");
  await press("Minus");
  expect(await scale()).toBe(0.75);
  await expect(run("view.zoom-out")).rejects.toMatchObject({
    kind: "editor.command_disabled",
    message: "Available above the smallest UI scale",
  });
  await press("Digit0");
  expect(await scale()).toBe(1);
  expect(prefs.writes.map((w) => w[2])).toEqual([1.25, 1, 0.75, 1]);
  await run("view.ui-scale", { scale: 2 });
  await expect(run("view.zoom-in")).rejects.toMatchObject({ kind: "editor.command_disabled" });
});

test("the Language dropdown lists the View menu's languages, and picking one changes the language at once", async () => {
  const { agent, run, click, nodes, find } = await settingsEditor({ systemLanguages: ["en-US"] });
  await run("settings.open");
  const shown = (await nodes()).find((n) =>
    n.id.endsWith("/language/row/control-slot/control/dropdown/value"),
  );
  expect(shown?.name).toBe("System (English (US))");
  await click("button", "Language");
  const items = (await nodes()).filter((n) => n.role === "menuitem").map((n) => n.name);
  expect(items).toEqual(["System (English (US))", "English (US)", "简体中文"]);
  await click("menuitem", "简体中文");
  expect((await agent.call("editor.state")).locale.active).toBe("zh-CN");
  expect((await find("dialog", "设置"))?.role).toBe("dialog");
});

test("Up and Down in the page list move between pages, Esc gives the focus back, and F1 opens the Keymap page", async () => {
  const { agent, input, pages, run, find } = await settingsEditor();
  await input(key("F6"));
  expect((await agent.call("editor.state")).focus.panel).toBe("viewport");
  await input(ctrlComma, key("ArrowDown"), key("ArrowDown"));
  expect((await pages()).selected).toBe("Viewport");
  expect((await find("tab", "Viewport"))?.states).toContain("focused");
  await input(key("ArrowUp"), key("ArrowUp"), key("ArrowUp"));
  expect((await pages()).selected).toBe("Upscaling");
  await input(key("Escape"));
  expect((await agent.call("editor.state")).focus).toEqual({ panel: "viewport", popup: null });

  await input(key("F1"));
  expect((await pages()).selected).toBe("Keymap");
  await input(key("Escape"));
  await run("settings.open", { page: "upscaling" });
  expect((await pages()).selected).toBe("Upscaling");
});

const type = (text: string) => ({ kind: "text" as const, text });

/** The Keymap page's rows: each command's title and the Shortcuts it shows. */
async function keymapRows(settings: () => Promise<EditorUiNode[]>) {
  const all = await settings();
  return all
    .filter((n) => n.role === "listitem")
    .map((row) => ({
      id: row.id.slice(row.id.lastIndexOf("/") + 1),
      name: row.name,
      keys: all.filter((n) => n.id.startsWith(`${row.id}/line/keys/`) && n.name).map((n) => n.name),
    }));
}

test("keymap.open opens the Keymap page with its search focused: a row per command with its Shortcuts, filtered by title, id or Shortcut", async () => {
  const { run, input, settings, find } = await settingsEditor();
  await run("keymap.open");
  expect((await find("textbox", "Search keymap"))?.states).toContain("focused");
  const rows = await keymapRows(settings);
  expect(rows.find((r) => r.id === "palette.open")).toEqual({
    id: "palette.open",
    name: "Show All Commands",
    keys: ["Ctrl+K", "Ctrl+Shift+P"],
  });
  expect(rows.map((r) => r.id)).toContain("settings.open");

  await input(type("density"));
  expect((await keymapRows(settings)).map((r) => r.id)).toEqual(["view.density"]);
  await input(key("a", CTRL), type("ctrl+shift+p"));
  expect((await keymapRows(settings)).map((r) => r.id)).toEqual(["palette.open"]);
  await input(key("a", CTRL), type("menu.open"));
  expect((await keymapRows(settings)).map((r) => r.id)).toEqual(["menu.open"]);
});

test("a click on a row records its Shortcut: a free one binds at once and is written, and Esc stops recording without closing", async () => {
  const prefs = memoryStore();
  const { agent, run, input, settings, click } = await settingsEditor({ preferences: prefs.store });
  await run("keymap.open");
  await input(type("density"));
  await click("listitem", "Compact Density");
  let row = (await keymapRows(settings)).find((r) => r.id === "view.density");
  expect(row?.keys).toEqual(["Press a shortcut"]);
  await input(key("Escape"));
  expect((await agent.call("editor.state")).focus.popup).toBe("modal");
  row = (await keymapRows(settings)).find((r) => r.id === "view.density");
  expect(row?.keys).toEqual([]);

  await click("listitem", "Compact Density");
  await input({ kind: "key", key: "Control", code: "ControlLeft", modifiers: CTRL });
  await input(key("j", CTRL | 1));
  row = (await keymapRows(settings)).find((r) => r.id === "view.density");
  expect(row?.keys).toEqual(["Ctrl+Shift+J"]);
  expect(prefs.writes).toEqual([["bindings", "view.density", ["Ctrl+Shift+J"], "keymap"]]);
});

test("a Shortcut another command uses waits on the conflict: Cancel keeps both, Bind Anyway binds both and marks the row, Bind and Remove from Other takes it; resets put the defaults back", async () => {
  const prefs = memoryStore();
  const { agent, run, input, settings, click, find } = await settingsEditor({
    preferences: prefs.store,
  });
  const keysOf = async (id: string) =>
    (await agent.call("editor.commands")).find((c) => c.id === id)?.keys;
  const ctrlK = key("k", CTRL);
  await run("keymap.open");
  await input(type("density"));
  await click("listitem", "Compact Density");
  await input(ctrlK);
  const why = (await settings()).find((n) => n.id.endsWith("/conflict/why/text"));
  expect(why?.name).toBe("Ctrl+K is also used by “Show All Commands”");
  await click("button", "Cancel");
  expect(prefs.writes).toEqual([]);
  expect((await agent.call("editor.state")).focus.popup).toBe("modal");

  await click("listitem", "Compact Density");
  await input(ctrlK);
  await click("button", "Bind Anyway");
  expect(await keysOf("view.density")).toEqual(["Ctrl+K"]);
  expect(await keysOf("palette.open")).toEqual(["Ctrl+K", "Ctrl+Shift+P"]);
  const conflict = (await settings()).find((n) => n.id.endsWith("view.density/line/conflict"));
  expect(conflict?.tooltip).toMatchObject({
    title: "Shortcut Conflict",
    description: "Ctrl+K is also used by “Show All Commands”",
  });

  await click("button", "Reset to Default");
  expect(await keysOf("view.density")).toEqual([]);
  await click("listitem", "Compact Density");
  await input(ctrlK);
  await click("button", "Bind and Remove from Other");
  expect(await keysOf("view.density")).toEqual(["Ctrl+K"]);
  expect(await keysOf("palette.open")).toEqual(["Ctrl+Shift+P"]);
  expect(await find("button", "Reset to Default")).toBeDefined();

  await click("button", "Reset All");
  expect(await keysOf("view.density")).toEqual([]);
  expect(await keysOf("palette.open")).toEqual(["Ctrl+K", "Ctrl+Shift+P"]);
  expect(prefs.files.keymap).toEqual({ bindings: {} });
});

test("the Viewport page sets the focused Viewport's View Mode, snapping and what it shows", async () => {
  const { agent, run, click, find } = await settingsEditor();
  await run("settings.open", { page: "viewport" });
  await click("button", "View Mode");
  await click("menuitem", "Unlit");
  await click("button", "Snap Step");
  await click("menuitem", "1 m");
  await click("switch", "Snap Rotation");
  await click("button", "Rotation Snap Step");
  await click("menuitem", "45°");
  await click("switch", "Show Grid");
  const state = await agent.call("editor.state");
  expect(state.viewports[0]?.mode).toBe("unlit");
  expect(state.snap).toEqual({
    move: { enabled: false, step: 1 },
    rotate: { enabled: true, step: 45 },
  });
  expect(state.show.grid).toBe(false);
  expect((await find("switch", "Show Grid"))?.states).not.toContain("checked");
  expect((await find("switch", "Snap Rotation"))?.states).toContain("checked");
});

test("the Viewport page's View Mode, Camera Speed and what it shows are written to settings.toml's [viewport], which the next session starts with", async () => {
  const prefs = memoryStore();
  const first = await settingsEditor({ preferences: prefs.store }, renderingMain().answers);
  await first.frames();
  await first.run("settings.open", { page: "viewport" });
  await first.click("switch", "Show Grid");
  await first.click("button", "View Mode");
  await first.click("menuitem", "Unlit");
  await first.click("slider", "Camera Speed");
  await first.input({ kind: "text", text: "8" }, key("Enter"));
  expect((await first.agent.call("editor.state")).viewports[0]?.camera?.speed).toBe(8);
  expect(prefs.writes).toEqual([
    ["viewport", "grid", false, "settings"],
    ["viewport", "viewMode", "unlit", "settings"],
    ["viewport", "cameraSpeed", 8, "settings"],
  ]);

  const next = await settingsEditor({ preferences: prefs.store }, renderingMain().answers);
  await next.frames();
  const state = await next.agent.call("editor.state");
  expect(state.show.grid).toBe(false);
  expect(state.viewports[0]).toMatchObject({ mode: "unlit", camera: { speed: 8 } });
});

test("a hand edit of settings.toml's [viewport] takes effect at once, and the Viewport's own writes change no other View", async () => {
  const prefs = memoryStore();
  const s = await settingsEditor({ preferences: prefs.store }, renderingMain().answers);
  await s.frames();
  await s.run("viewport.cells", { count: 2 });
  await s.run("viewport.view-mode", { mode: "wireframe" });
  await s.frames();
  const state = async () => {
    await s.frames();
    return s.agent.call("editor.state");
  };
  // The watcher also tells of the Editor's own write, which leaves the other View as it is.
  await prefs.edit("settings", prefs.files.settings ?? {});
  expect((await state()).viewports.map((v) => v.mode)).toEqual(["wireframe", "lit"]);

  await prefs.edit("settings", { viewport: { grid: false, viewMode: "unlit", cameraSpeed: 9 } });
  const edited = await state();
  expect(edited.show.grid).toBe(false);
  expect(edited.viewports.map((v) => v.mode)).toEqual(["unlit", "unlit"]);
  expect(edited.viewports[0]?.camera?.speed).toBe(9);
});

test("a key deleted from settings.toml's [viewport] goes back to its default at once", async () => {
  const prefs = memoryStore();
  const s = await settingsEditor({ preferences: prefs.store }, renderingMain().answers);
  await s.frames();
  const state = async () => {
    await s.frames();
    return s.agent.call("editor.state");
  };
  await prefs.edit("settings", { viewport: { grid: false, viewMode: "unlit", cameraSpeed: 9 } });
  expect((await state()).show.grid).toBe(false);
  await prefs.edit("settings", { viewport: {} });
  const back = await state();
  expect(back.show.grid).toBe(true);
  expect(back.viewports[0]?.mode).toBe("lit");
  expect(back.viewports[0]?.camera?.speed).toBe(4);
});

test("at twice the UI scale, Settings shrinks to fit the window with a margin and keeps its pages", async () => {
  const { editor, run, settings, pages } = await settingsEditor();
  await run("view.ui-scale", { scale: 2 });
  // Painting lays the 1600 x 900 window out in 800 x 450 logical pixels at 200%.
  const tree = editor.world.resource(UiRuntime)?.windowSurface("main")?.tree as UiTree;
  tree.setViewport(800, 450);
  await run("settings.open");
  const dialog = (await settings()).find((n) => n.role === "dialog");
  const { x, y, width, height } = dialog?.rect ?? { x: 0, y: 0, width: 0, height: 0 };
  expect(x).toBeGreaterThanOrEqual(16);
  expect(y).toBeGreaterThanOrEqual(16);
  expect(x + width).toBeLessThanOrEqual(800 - 16);
  expect(y + height).toBeLessThanOrEqual(450 - 16);
  expect((await pages()).names).toHaveLength(4);
});

test("the Viewport page's Play section turns off bringing Game to the front on Play", async () => {
  const { agent, run, click, find } = await settingsEditor();
  await run("settings.open", { page: "viewport" });
  expect((await find("switch", "Focus Game View on Play"))?.states).toContain("checked");
  await click("switch", "Focus Game View on Play");
  expect((await find("switch", "Focus Game View on Play"))?.states).not.toContain("checked");
  const commands = await agent.call("editor.commands", {});
  expect(commands.find((c) => c.id === "play.toggle-focus-game-view")?.checked).toBe(false);
});

/** A `main` that renders: FSR at 67% on an Intel Arc, with no native upscaler. */
function renderingMain() {
  let requested: JsonObject = {
    enabled: true,
    backend: "auto",
    quality: "quality",
    sharpness: 0.2,
  };
  const calls: JsonObject[] = [];
  const answers: Answers = {
    "render.device_info": () => ({
      adapter: {
        vendor: "intel",
        architecture: "",
        device: "intel-r-arc-tm-b580-graphics-bmg-g21-",
        description: "Intel open-source Mesa driver",
        fallback: false,
      },
      backend: "vulkan",
      tier: "T2",
    }),
    "render.view_info": () => ({
      views: [
        {
          window: "main",
          view: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -5, 1],
          projection: [1.5, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, -1, 0, 0, 0.1, 0],
          ...(requested.enabled === true
            ? {
                upscaler: {
                  backend: "wgsl-fsr",
                  quality: requested.quality ?? null,
                  renderScale: 0.67,
                },
              }
            : {}),
        },
      ],
      windows: [{ id: "main", upscaling: requested }],
    }),
    "render.set_upscaling": (params) => {
      calls.push(params);
      if (params.backend === "fsr3") {
        throw new Error(
          'Upscaler "fsr3" is unavailable (no native upscaler is loaded on this host). Available backends: wgsl-fsr, wgsl-fsr1. Please choose another upscaler.',
        );
      }
      requested = { ...requested, ...params };
      return {};
    },
  };
  return { answers, calls };
}

test("the Upscaling page shows what main requested and runs, sets it through render.set_upscaling, and shows why an upscaler main lacks fails", async () => {
  const main = renderingMain();
  const { agent, run, click, find, settings, frames } = await settingsEditor({}, main.answers);
  await frames();
  await run("settings.open", { page: "upscaling" });
  const text = async (suffix: string) =>
    (await settings()).find((n) => n.id.endsWith(suffix))?.name;
  expect((await find("switch", "Upscale the Viewport"))?.states).toContain("checked");
  const shown = (key: string) => text(`/${key}/row/control-slot/control/dropdown/value`);
  expect(await shown("upscaler")).toBe("Auto");
  expect(await shown("quality")).toBe("Quality");
  expect(await text("/running/value")).toBe("FSR 67%");
  expect(await text("/gpu/value")).toBe("Intel Arc B580 · T2");

  await click("button", "Quality");
  await click("menuitem", "Performance");
  expect(main.calls.at(-1)).toEqual({
    window: "main",
    enabled: true,
    backend: "auto",
    quality: "performance",
  });
  await click("button", "Upscaler");
  await click("menuitem", "FSR3");
  expect(await text("/error/text")).toMatch(/^Upscaler "fsr3" is unavailable/);
  const { toasts } = await agent.call("editor.state");
  expect(toasts.map((t) => t.text)).toEqual(["Couldn't run Set Upscaling."]);
  expect(await shown("upscaler")).toBe("Auto");

  await click("switch", "Upscale the Viewport");
  expect(main.calls.at(-1)).toMatchObject({ window: "main", enabled: false });
  expect(await text("/error/text")).toBeUndefined();
  expect(await text("/running/value")).toBe("Off");
});

const ALT = 4;
const altDown = { kind: "key" as const, key: "Alt", code: "AltLeft", modifiers: ALT };
const altUp = { ...altDown, phase: "up" as const, modifiers: 0 };

test("Alt pressed and let go alone opens the Main Menu; Alt held for another key does not", async () => {
  const { agent, input } = await settingsEditor();
  await input(altDown, key("a", ALT), altUp);
  expect((await agent.call("editor.state")).focus.popup).toBeNull();
  await input(altDown, altUp);
  expect((await agent.call("editor.state")).focus.popup).toBe("menu");
});

test("the Keymap records Alt pressed and let go alone as the Shortcut Alt", async () => {
  const { run, input, settings, click } = await settingsEditor();
  // Alt is the Main Menu's; free it so the recording binds at once.
  await run("keymap.set", { command: "menu.open", keys: ["F10"] });
  await run("keymap.open");
  await input(type("density"));
  await click("listitem", "Compact Density");
  await input(altDown);
  const row = async () => (await keymapRows(settings)).find((r) => r.id === "view.density");
  expect((await row())?.keys).toEqual(["Press a shortcut"]);
  await input(altUp);
  expect((await row())?.keys).toEqual(["Alt"]);
});

test("Search by Shortcut lists the commands on the Shortcut pressed, and Esc goes back to the text search", async () => {
  const { run, input, settings, click, find } = await settingsEditor();
  await run("keymap.open");
  await click("button", "Search by Shortcut");
  await input(key("k", CTRL));
  expect((await keymapRows(settings)).map((r) => r.id)).toEqual(["palette.open"]);
  await input(key("Delete"));
  expect((await keymapRows(settings)).map((r) => r.id)).toEqual([
    "entity.delete",
    "assets.delete",
    "vfx.delete",
    "timeline.delete-keys",
  ]);
  await input(key("Escape"));
  expect((await find("textbox", "Search keymap"))?.states).toContain("focused");
  expect((await keymapRows(settings)).length).toBeGreaterThan(4);
});

test("Esc clears the Keymap's search, then closes Settings", async () => {
  const { run, input, settings, find } = await settingsEditor();
  await run("keymap.open");
  await input({ kind: "text", text: "undo" });
  expect((await keymapRows(settings)).map((r) => r.id)).toEqual(["edit.undo"]);
  await input(key("Escape"));
  expect((await keymapRows(settings)).length).toBeGreaterThan(4);
  expect((await find("textbox", "Search keymap"))?.states).toContain("focused");
  await input(key("Escape"));
  expect(await settings()).toEqual([]);
});

test("an edit of settings.toml outside the Editor folds and unfolds Inspector cards and sets whether Play brings Game to the front", async () => {
  const { store, edit } = memoryStore();
  const { run, find, frames, agent } = await settingsEditor({ preferences: store });
  await run("entity.create-empty");
  const open = async () => (await find("button", "Transform"))?.states.includes("expanded");
  const focuses = async () =>
    (await agent.call("editor.commands")).find((c) => c.id === "play.toggle-focus-game-view")
      ?.checked;
  expect([await open(), await focuses()]).toEqual([true, true]);
  await edit("settings", {
    inspector: { collapsed: ["icicle.Transform"] },
    play: { focusGameView: false },
  });
  await frames();
  expect([await open(), await focuses()]).toEqual([false, false]);
  await edit("settings", { appearance: { density: "compact" } });
  await frames();
  expect([await open(), await focuses()]).toEqual([true, true]);
});
