import {
  type App,
  createApp,
  createInspectionClient,
  type IcicleError,
  InspectionPlugin,
  type JsonObject,
  type JsonValue,
  type Optional,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import {
  builtinTheme,
  resolveDesignTokens,
  type ThemeDefinition,
  type UiNode,
  UiRuntime,
  type UiTextInput,
  type UiTree,
} from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import type { BuildContext } from "./build-context.ts";
import type { CommandRegistry } from "./commands/registry.ts";
import { type EditorPluginOptions, editorPlugin } from "./editor-plugin.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { formatters } from "./i18n/format.ts";
import { createPalette } from "./palette/palette.ts";
import type { PreferenceFile, UserPreferenceStore } from "./preferences.ts";
import { projectEditor } from "./project-editor.fixture.ts";
import type { EditorInputEvent, EditorUiNode } from "./protocol.ts";
import { size } from "./shell.fixture.ts";

const CTRL = 2;
const SHIFT = 1;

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
    async writeSettings(doc, file) {
      files[file] = structuredClone(doc);
      return true;
    },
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
  return { store, writes, files, themeFiles, edit };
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

/** An Editor App 800 x 600 logical pixels, an agent's client of it, and input that waits a frame. */
async function sizedEditor(options: Omit<EditorPluginOptions, "connect"> = {}) {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const toMain = serveInspection(main);
  const editor = await started(
    createApp({
      plugins: [InspectionPlugin, editorPlugin({ ...options, connect: () => toMain })],
    }),
  );
  const tree = editor.world.resource(UiRuntime)?.windowSurface("main")?.tree as UiTree;
  tree.setViewport(800, 600);
  const agent = createInspectionClient(serveInspection(editor));
  /**
   * Frames for the input to land, the command it runs to answer, and the UI to lay out, as the
   * renderer lays it out each frame.
   */
  const frames = async () => {
    for (let i = 0; i < 3; i++) {
      editor.step(1 / 60);
      await new Promise((resolve) => setTimeout(resolve, 0));
      await agent.call("editor.ui_tree", { depth: 0 });
    }
  };
  await frames();
  /** Each event in a frame of its own, so a key lands in the overlay the key before opened. */
  const input = async (...events: EditorInputEvent[]) => {
    for (const event of events) {
      await agent.call("editor.input", { events: [event] });
      await frames();
    }
  };
  const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
    nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);
  /** The Palette's nodes, none while it is closed. */
  const palette = async () => {
    const { nodes } = await agent.call("editor.ui_tree", {});
    return flat(nodes.filter((n) => n.layer === "overlay"));
  };
  const node = async (id: string) => (await palette()).find((n) => n.id === id);
  /** The ids of the commands the Palette lists, in order, and the highlighted one. */
  const rows = async () => {
    const listed = (await palette()).filter((n) => n.role === "listitem");
    const idOf = (n: EditorUiNode) => n.id.slice(n.id.lastIndexOf("/") + 1);
    const highlighted = listed.find((n) => n.states.includes("selected"));
    return { ids: listed.map(idOf), highlighted: highlighted && idOf(highlighted) };
  };
  return { editor, agent, input, frames, palette, node, rows };
}

const key = (k: string, modifiers = 0) => ({
  kind: "key" as const,
  key: k,
  code: k.length === 1 ? `Key${k.toUpperCase()}` : k,
  modifiers,
});
const ctrlK = key("k", CTRL);
const type = (text: string) => ({ kind: "text" as const, text });

test("Ctrl+K opens the Palette below the header, its input 40 high and focused, listing each command as Category: Title with its first Shortcut", async () => {
  const { agent, input, node } = await sizedEditor();
  await input(ctrlK);
  expect((await agent.call("editor.state")).focus.popup).toBe("palette");

  const box = await node("shell/palette/box");
  // min(0.62 x 800, 600) wide, centered, 8 below the header.
  expect(box?.rect).toMatchObject({ x: 152, y: size.header + 8, width: 496 });
  // The list starts below an input row 40 high.
  expect((await node("shell/palette/box/list"))?.rect.y).toBe(size.header + 8 + 40);
  expect((await node("shell/palette/box/input/field"))?.states).toContain("focused");
  await input(type("settings"));
  const row = await node("shell/palette/box/list/settings.open");
  expect(row).toMatchObject({ role: "listitem", name: "Edit: Settings" });
  expect(row?.rect.height).toBe(28);
  expect(row?.children?.map((c) => c.name)).toContain("Ctrl+,");
});

test("typing filters the commands, Down and Up move the highlight round the list, and Enter runs the highlighted one and closes", async () => {
  const { agent, input, rows, palette } = await sizedEditor();
  await input(ctrlK, type("theme"));
  const { ids, highlighted } = await rows();
  // A label is drawn in runs, matched and not; none ends in a space, which layout would drop.
  const runs = (await palette()).filter((n) => n.id.includes("/label/")).map((n) => n.name);
  expect(runs).toContain(" Theme");
  expect(runs.filter((r) => r?.endsWith(" "))).toEqual([]);
  // All match at a word start; the shorter label first.
  expect(ids.slice(0, 3)).toEqual(["view.edit-theme", "view.new-theme", "view.theme"]);
  expect(highlighted).toBe("view.edit-theme");
  await input(key("ArrowDown"));
  expect((await rows()).highlighted).toBe("view.new-theme");
  await input(key("ArrowUp"), key("ArrowUp"));
  expect((await rows()).highlighted).toBe(ids.at(-1));

  await input(key("Escape"), ctrlK, type("density"), key("Enter"));
  expect(await palette()).toEqual([]);
  const state = await agent.call("editor.state");
  expect(state.theme.density).toBe("compact");
  expect(state.focus.popup).toBeNull();
});

test("Esc or a press outside closes the Palette, and the focus goes back where it was", async () => {
  const { agent, input, palette } = await sizedEditor();
  await input(key("F6"), ctrlK);
  expect((await agent.call("editor.state")).focus.panel).toBe("viewport");
  await input(key("Escape"));
  expect(await palette()).toEqual([]);
  expect((await agent.call("editor.state")).focus).toEqual({ panel: "viewport", popup: null });

  await input(ctrlK);
  await input(
    { kind: "pointer", phase: "down", x: 10, y: 590 },
    { kind: "pointer", phase: "up", x: 10, y: 590 },
  );
  expect(await palette()).toEqual([]);
});

test("palette.open opens the Palette with its query typed", async () => {
  const { agent, frames, rows } = await sizedEditor();
  await agent.call("editor.run_command", { id: "palette.open", args: { query: "density" } });
  await frames();
  expect((await rows()).ids).toEqual(["view.density"]);
});

test("the theme Quick Pick starts on the Theme in use, previews each Theme it moves to, Esc goes back, and Enter keeps and writes one", async () => {
  const prefs = memoryStore();
  const { agent, input, frames, rows } = await sizedEditor({ preferences: prefs.store });
  const active = async () => (await agent.call("editor.state")).theme.active;
  const ask = async () => {
    await agent.call("editor.run_command", { id: "view.theme", interactive: true });
    await frames();
  };
  await ask();
  expect(await rows()).toEqual({
    ids: ["glacier", "glacier-light", "basalt", "glacier-contrast"],
    highlighted: "glacier",
  });
  await input(key("ArrowDown"));
  expect(await active()).toBe("glacier-light");
  await input(key("Escape"));
  expect(await active()).toBe("glacier");
  expect((await agent.call("editor.state")).focus.popup).toBeNull();
  expect(prefs.writes).toEqual([]);

  await ask();
  await input(key("ArrowDown"), key("ArrowDown"), key("Enter"));
  expect(await active()).toBe("basalt");
  expect(prefs.writes).toEqual([["appearance", "theme", "basalt", "settings"]]);
});

test("a broken user Theme shows greyed in the theme Quick Pick with its first error as the Tooltip, and is neither previewed nor picked", async () => {
  const prefs = memoryStore({}, { bad: "mode =" });
  const { agent, input, frames, node } = await sizedEditor({ preferences: prefs.store });
  await agent.call("editor.run_command", { id: "view.theme", interactive: true });
  await frames();
  const id = "shell/palette/box/list/bad";
  expect((await node(id))?.states).toEqual(["disabled"]);
  const { diagnostics } = await agent.call("editor.theme", { id: "bad" });
  // A disabled row shows its Tooltip only because it says why.
  expect((await node(id))?.tooltip).toMatchObject({
    description: diagnostics[0]?.message,
    reason: "Requires a fix to its theme file",
  });

  await input(key("End", CTRL), key("Enter"));
  expect((await node(id))?.states).toEqual(["selected", "disabled"]);
  const state = await agent.call("editor.state");
  expect(state.theme.active).toBe("glacier");
  expect(state.focus.popup).toBe("quick-pick");
});

test("an input box shows why its text cannot be entered under it, and Enter waits until it can", async () => {
  const prefs = memoryStore();
  const { agent, input, frames, node } = await sizedEditor({ preferences: prefs.store });
  await agent.call("editor.run_command", { id: "view.new-theme", interactive: true });
  await frames();
  await input(type("Frost"), key("Enter"));
  expect((await node("shell/palette/box/error"))?.name).toBe(
    "Use lowercase letters, digits and hyphens.",
  );
  expect((await agent.call("editor.state")).focus.popup).toBe("quick-pick");

  await input(key("a", CTRL), type("frost"));
  expect(await node("shell/palette/box/error")).toBeUndefined();
  await input(key("Enter"));
  expect((await agent.call("editor.state")).theme.active).toBe("frost");
  expect(prefs.themeFiles.has("frost")).toBe(true);
});

test("the commands last run from the Palette come first under Recently Used, kept in history.toml", async () => {
  const prefs = memoryStore({ history: { palette: { recent: ["view.theme"] } } });
  const { input, rows, palette } = await sizedEditor({ preferences: prefs.store });
  await input(ctrlK);
  expect((await rows()).ids[0]).toBe("view.theme");
  expect((await palette()).map((n) => n.name)).toContain("Recently Used");

  await input(type("density"), key("Enter"), ctrlK);
  expect((await rows()).ids.slice(0, 2)).toEqual(["view.density", "view.theme"]);
  expect(prefs.files.history).toEqual({ palette: { recent: ["view.density", "view.theme"] } });
});

test("keymap.toml replaces a command's Shortcuts, before the defaults; editor.commands shows them, and a bad entry warns once", async () => {
  const prefs = memoryStore({
    keymap: {
      bindings: { "keymap.open": ["ctrl+n"], "palette.open": ["Ctrl+J"], "nope.go": ["F2"] },
    },
  });
  const { agent, input } = await sizedEditor({ preferences: prefs.store });
  const keysOf = async (id: string) =>
    (await agent.call("editor.commands")).find((c) => c.id === id)?.keys;
  expect(await keysOf("keymap.open")).toEqual(["Ctrl+N"]);
  expect(await keysOf("palette.open")).toEqual(["Ctrl+J"]);
  const warning = "“nope.go” in keymap.toml isn't a command — ignoring it.";
  expect((await agent.call("editor.state")).toasts.map((t) => t.text)).toEqual([warning]);

  // The user's Ctrl+N runs before the default one, Create Empty Entity's, registered first.
  await input(key("n", CTRL));
  let state = await agent.call("editor.state");
  expect(state.focus.popup).toBe("modal");
  expect(state.selection.entities).toEqual([]);
  await input(key("Escape"), ctrlK);
  expect((await agent.call("editor.state")).focus.popup).toBeNull();
  await input(key("j", CTRL));
  expect((await agent.call("editor.state")).focus.popup).toBe("palette");
  await input(key("Escape"));

  await prefs.edit("keymap", { bindings: { "nope.go": ["F2"] } });
  expect(await keysOf("palette.open")).toEqual(["Ctrl+K", "Ctrl+Shift+P"]);
  state = await agent.call("editor.state");
  expect(state.toasts.map((t) => t.text)).toEqual([warning]);
});

test("keymap.set and keymap.reset change a command's Shortcuts at once and write keymap.toml", async () => {
  const prefs = memoryStore();
  const { agent, input } = await sizedEditor({ preferences: prefs.store });
  await agent.call("editor.run_command", {
    id: "keymap.set",
    args: { command: "view.density", keys: ["shift+ctrl+d"] },
  });
  await input(key("d", CTRL | SHIFT));
  expect((await agent.call("editor.state")).theme.density).toBe("compact");
  await agent.call("editor.run_command", { id: "keymap.reset", args: {} });
  expect((await agent.call("editor.commands")).find((c) => c.id === "view.density")?.keys).toEqual(
    [],
  );
  expect(prefs.writes.filter((w) => w[3] === "keymap")).toEqual([
    ["bindings", "view.density", ["Ctrl+Shift+D"], "keymap"],
    ["bindings", "view.density", undefined, "keymap"],
  ]);

  for (const args of [
    { command: "nope.go", keys: ["F2"] },
    { command: "view.density", keys: ["Ctrl+Hyper"] },
  ]) {
    const kind = await agent
      .call("editor.run_command", { id: "keymap.set", args })
      .catch((e: IcicleError) => e.kind);
    expect(kind).toBe("editor.invalid_args");
  }
});

test("a held key's repeats run a repeatable command again, such as Undo, and no other", async () => {
  const { agent, input } = await sizedEditor();
  const ctrlN = key("n", CTRL);
  await input(ctrlN, { ...ctrlN, repeat: true });
  expect((await agent.call("editor.state")).undo.depth).toBe(1);
  await input(ctrlN);
  const ctrlZ = key("z", CTRL);
  await input(ctrlZ, { ...ctrlZ, repeat: true });
  expect((await agent.call("editor.state")).undo.depth).toBe(0);
});

test("Ctrl+Tab and Ctrl+Shift+Tab cycle the tabs of the focused group, round its ends", async () => {
  const { agent, input, frames } = await sizedEditor();
  const focus = async () => (await agent.call("editor.state")).focus.panel;
  await agent.call("editor.run_command", { id: "panel.focus.console" });
  await frames();
  expect(await focus()).toBe("console");
  await input(key("Tab", CTRL));
  const next = await focus();
  expect(next).not.toBe("console");
  await input(key("Tab", CTRL | SHIFT));
  expect(await focus()).toBe("console");
  await input(key("Tab", CTRL | SHIFT));
  expect(await focus()).not.toBe("console");
});

test("Shortcuts on two commands that can both run at once warn in the Console as the Editor starts", async () => {
  const prefs = memoryStore({ keymap: { bindings: { "view.density": ["Ctrl+S"] } } });
  const { agent } = await sizedEditor({ preferences: prefs.store });
  const { records } = await agent.call("log.read", {});
  expect(records.filter((r) => r.level === "warn").map((r) => r.msg)).toContain(
    "Ctrl+S runs both Save Scene (scene.save) and Compact Density (view.density).",
  );
});

test("the default Keymap puts no two commands that can both run at once on one Shortcut", async () => {
  const { agent } = await sizedEditor();
  const { records } = await agent.call("log.read", {});
  expect(records.filter((r) => r.level === "warn").map((r) => r.msg)).toEqual([]);
});

test("a command's row in the Palette has its description as its Tooltip", async () => {
  const { input, node } = await sizedEditor();
  await input(ctrlK, type("settings"));
  expect((await node("shell/palette/box/list/settings.open"))?.tooltip).toMatchObject({
    title: "Edit: Settings",
    description: expect.any(String),
  });
});

/** The Project's Editor with the Palette opened on `query`, and the names of its rows. */
async function paletteOn(query: string) {
  const text = 'id = "ather1aaaa"\nformat = "icicle.scene@1"\nentities = []\n';
  const p = await projectEditor({}, {}, 1600, {
    assets: { "assets/notes.txt": "notes", "assets/scenes/other.scene.toml": text },
  });
  await p.frames(4);
  await p.run("palette.open", { query });
  await p.frames(4);
  const names = async () =>
    (await p.nodes())
      .filter((n) => n.layer === "overlay" && n.role === "listitem")
      .map((n) => n.name);
  const enter = async () => {
    await p.agent.call("editor.input", { events: [key("Enter")] });
    await p.frames(6);
  };
  return { ...p, names, enter };
}

test("in the Palette # lists the Project's Assets by path; Enter shows one in its folder, selected, and opens a Scene", async () => {
  const p = await paletteOn("#");
  await expect.poll(p.names).toEqual(["notes, File", "main, Scene", "other, Scene"]);
  await p.run("palette.open", { query: "#notes" });
  await p.frames(2);
  expect((await p.names())[0]).toBe("notes, File");
  await p.enter();
  await expect.poll(async () => (await p.state()).assetSelection).toEqual(["assets/notes.txt"]);
  await p.run("palette.open", { query: "# other" });
  await p.frames(2);
  await p.enter();
  await expect
    .poll(async () => (await p.state()).scene?.path)
    .toBe("assets/scenes/other.scene.toml");
});

test("in the Palette @ lists the Scene's Entities by name, and Enter selects one", async () => {
  const p = await paletteOn("@cu");
  await expect.poll(p.names).toEqual(["cube"]);
  await p.enter();
  expect((await p.state()).selection.entities).toEqual(["cube"]);
  expect((await p.state()).focus.popup).toBeNull();
});

test("in the Palette ? lists the prefixes, and Enter on one types it", async () => {
  const p = await paletteOn("?");
  expect(await p.names()).toEqual(["# Go to Asset", "@ Go to Entity"]);
  await p.agent.call("editor.input", { events: [key("ArrowDown")] });
  await p.frames(2);
  await p.enter();
  expect(await p.names()).toEqual(["cube"]);
  expect((await p.state()).focus.popup).toBe("palette");
});

test("a Quick Pick opened from the Palette after its input lost the focus focuses its input again", async () => {
  const { input, node } = await sizedEditor();
  await input(ctrlK, type("change theme"));
  const row = await node("shell/palette/box/list/view.theme");
  const at = { x: (row?.rect.x ?? 0) + 8, y: (row?.rect.y ?? 0) + 8 };
  // A press on the search icon takes the focus off the input, as a press off any control does.
  const box = await node("shell/palette/box");
  const edge = { x: (box?.rect.x ?? 0) + 14, y: (box?.rect.y ?? 0) + 20 };
  await input(
    { kind: "pointer", phase: "down", ...edge },
    { kind: "pointer", phase: "up", ...edge },
  );
  expect((await node("shell/palette/box/input/field"))?.states).not.toContain("focused");
  await input({ kind: "pointer", phase: "down", ...at }, { kind: "pointer", phase: "up", ...at });
  expect((await node("shell/palette/box/input/field"))?.name).toBe("Search themes");
  expect((await node("shell/palette/box/input/field"))?.states).toContain("focused");
});

test("an edit of keymap.toml checks the Shortcuts again and warns in the Console of each new conflict, once", async () => {
  const prefs = memoryStore();
  const { agent, frames } = await sizedEditor({ preferences: prefs.store });
  const warnings = async () => {
    await frames();
    const { records } = await agent.call("log.read", {});
    return records.filter((r) => r.level === "warn").map((r) => r.msg);
  };
  expect(await warnings()).toEqual([]);
  const conflict = "Ctrl+S runs both Save Scene (scene.save) and Compact Density (view.density).";
  await prefs.edit("keymap", { bindings: { "view.density": ["Ctrl+S"] } });
  expect(await warnings()).toEqual([conflict]);
  await prefs.edit("keymap", { bindings: { "view.density": ["Ctrl+S"] } });
  expect(await warnings()).toEqual([conflict]);
});

test("an Asset Id, its start after #, or a reference finds its Asset in the Palette", async () => {
  for (const query of ["ather1aaaa", "icicle.scene:ather1aaaa", "#ather1", "#scenes/oth"]) {
    const p = await paletteOn(query);
    await expect.poll(p.names).toEqual(["other, Scene"]);
  }
  const p = await paletteOn("ather1aaab");
  expect(await p.names()).toEqual([]);
});

test("a Quick Pick takes what the text entered resolves to when nothing it lists matches", async () => {
  const palette = createPalette({
    registry: {} as CommandRegistry,
    keysOf: () => [],
    recent: () => [],
    run() {},
    rebuild() {},
    reveal() {},
    widthOf: () => undefined,
    focus() {},
    prefixed: () => [],
  });
  const ctx: BuildContext = {
    t: resolveDesignTokens({
      theme: builtinTheme("glacier") as ThemeDefinition,
      density: "default",
      reduceMotion: false,
    }),
    msg: enUS,
    fmt: formatters("en-US"),
    locale: "en-US",
    commandTooltip: (id) => ({ title: id }),
  };
  const all = (n: UiNode): UiNode[] => [n, ...(n.children ?? []).flatMap(all)];
  const box = () =>
    all(palette.node(ctx) as UiNode).find((n) => n.textInput)?.textInput as UiTextInput;
  const answer = palette.quickPick<number>({
    placeholder: () => "Pick",
    items: [{ id: "a", label: "alpha", value: 1 }],
    resolve: async (text) =>
      text.endsWith("/2") ? { id: "b", label: "beta", value: 2 } : undefined,
  });
  const enter = async (text: string) => {
    box().onChange?.(text);
    await Promise.resolve();
    return all(palette.node(ctx) as UiNode).some((n) => n.text?.content === "No matching items");
  };
  expect(await enter("al")).toBe(false);
  expect(await enter("zz")).toBe(true);
  expect(await enter("z/2")).toBe(false);
  // Text typed on no longer stands for it.
  expect(await enter("z/23")).toBe(true);
  await enter("z/2");
  box().onSubmit?.("z/2");
  expect(await answer).toBe(2);
});
