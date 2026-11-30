import {
  type App,
  createApp,
  createInspectionClient,
  type IcicleError,
  InspectionPlugin,
  type JsonObject,
  parseToml,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { UiRuntime, type UiTree } from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import { type EditorPluginOptions, editorPlugin } from "../editor-plugin.ts";
import type { UserPreferenceStore } from "../preferences.ts";
import type { EditorUiNode } from "../protocol.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(app: App): Promise<App> {
  apps.push(app);
  await app.start();
  return app;
}

/** A UserPreferenceStore in memory: `settings.toml` and the Theme files. */
function memoryStore(settings: JsonObject, themes: Record<string, string> = {}) {
  const state = { settings };
  const files = new Map(Object.entries(themes));
  const pathOf = (id: string) => `/config/editor/themes/${id}.toml`;
  const store: UserPreferenceStore = {
    readSettings: async (file = "settings") =>
      file === "settings" ? structuredClone(state.settings) : {},
    async writeSetting(table, key, value) {
      state.settings = {
        ...state.settings,
        [table]: { ...(state.settings[table] as JsonObject), [key]: value ?? null },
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
  };
  return { store, files, settings: () => state.settings };
}

type InputEvent = {
  readonly kind: "pointer" | "wheel" | "key" | "text" | "ime" | "drop" | "focus";
} & Record<string, unknown>;

/** An Editor App 1600 x 900 logical pixels with the Theme Editor open, and an agent's client of it. */
async function themeEditor(options: Omit<EditorPluginOptions, "connect"> = {}) {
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
  tree.setViewport(1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  const frames = async () => {
    for (let i = 0; i < 3; i++) {
      editor.step(1 / 60);
      await new Promise((resolve) => setTimeout(resolve, 0));
      await agent.call("editor.ui_tree", { depth: 0 });
    }
  };
  await frames();
  const run = async (id: string, args?: JsonObject) => {
    const result = await agent.call("editor.run_command", args ? { id, args } : { id });
    await frames();
    return result;
  };
  const input = async (...events: InputEvent[]) => {
    for (const event of events) {
      await agent.call("editor.input", { events: [event] });
      await frames();
    }
  };
  const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
    nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);
  const all = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  /** The node with this role and name; the first when there are several. */
  const find = async (role: string, name: string) =>
    (await all()).find((n) => n.role === role && n.name === name);
  const click = async (role: string, name: string) => {
    const node = await find(role, name);
    if (!node) throw new Error(`No ${role} "${name}" on screen.`);
    const x = node.rect.x + node.rect.width / 2;
    const y = node.rect.y + node.rect.height / 2;
    await input({ kind: "pointer", phase: "down", x, y }, { kind: "pointer", phase: "up", x, y });
  };
  const background = () => tree.root.style?.background;
  const shown = () => agent.call("editor.theme", {});
  await run("view.edit-theme");
  return { editor, agent, run, input, find, click, all, background, shown, frames };
}

const key = (k: string) => ({
  kind: "key" as const,
  key: k,
  code: k.length === 1 ? `Key${k}` : k,
});
const type = (text: string) => ({ kind: "text" as const, text });

const fjord = 'name = "Fjord"\nextends = "glacier"\n';

test("an edit of a seed in the Theme Editor shows on the whole Editor at once, and Save writes the Theme file, which the Editor reloads", async () => {
  const prefs = memoryStore({ appearance: { theme: "fjord" } }, { fjord });
  const { click, input, background, shown, find } = await themeEditor({
    preferences: prefs.store,
  });
  expect(await find("slider", "Base Hue")).toBeDefined();
  const before = background();

  await click("slider", "Base Hue");
  await input(type("200"), key("Enter"));
  const draft = await shown();
  expect(draft).toMatchObject({ id: "fjord", unsaved: true, seeds: { base: { hue: 200 } } });
  expect(background()).not.toEqual(before);
  expect(await find("group", "Unsaved changes")).toBeDefined();
  expect(prefs.files.get("fjord")).toBe(fjord);

  await click("button", "Save");
  expect(parseToml(prefs.files.get("fjord") ?? "")).toEqual({
    name: "Fjord",
    extends: "glacier",
    mode: "dark",
    base: { hue: 200, chroma: 0.01 },
    accent: "oklch(0.70 0.14 235)",
    highlight: draft.seeds?.highlight,
    contrast: 0.5,
  });
  const saved = await shown();
  expect(saved.unsaved).toBeUndefined();
  expect(saved.seeds?.base.hue).toBe(200);
  // The file keeps the seeds the draft had; its colors, written in 8 bits, round the same.
  expect(saved.tokens?.["surface.app"]).toBe(draft.tokens?.["surface.app"]);
  expect(await find("group", "Unsaved changes")).toBeUndefined();
});

test("Base Chroma shows three decimals, as 0.010, and so does the color picker's C", async () => {
  const { all, click } = await themeEditor();
  /** The text a number box named `name` shows. */
  const shown = async (name: string) => {
    const nodes = await all();
    const box = nodes.find((n) => n.role === "slider" && n.name === name && n.id.endsWith("/box"));
    return nodes.find((n) => n.id === `${box?.id}/value`)?.name;
  };
  expect(await shown("Base Chroma")).toBe("0.010");
  await click("button", "Accent");
  expect(await shown("C")).toBe("0.140");
});

test("a built-in Theme is only saved as a new user Theme; Esc and Revert put the draft back", async () => {
  const prefs = memoryStore({});
  const { click, input, shown, find, background, agent } = await themeEditor({
    preferences: prefs.store,
  });
  const dark = background();
  expect(await find("button", "Save")).toBeUndefined();
  expect(await find("button", "Delete")).toBeUndefined();

  await click("radio", "Light");
  expect(await shown()).toMatchObject({ id: "glacier", unsaved: true, seeds: { mode: "light" } });
  expect(background()).not.toEqual(dark);
  await input(key("Escape"));
  expect(await shown()).toMatchObject({ seeds: { mode: "dark" } });
  expect((await shown()).unsaved).toBeUndefined();
  expect(background()).toEqual(dark);

  await click("radio", "Light");
  await click("button", "Revert");
  expect((await shown()).unsaved).toBeUndefined();

  await click("radio", "Light");
  await click("button", "Save As…");
  await input(type("dawn"), key("Enter"));
  expect(parseToml(prefs.files.get("dawn") ?? "")).toMatchObject({ name: "dawn", mode: "light" });
  expect((await agent.call("editor.state")).theme.active).toBe("dawn");
  expect(prefs.settings()).toEqual({ appearance: { theme: "dawn" } });
  expect(await shown()).toMatchObject({ id: "dawn", source: "user", seeds: { mode: "light" } });
  expect((await shown()).unsaved).toBeUndefined();
});

test("closing the Theme Editor with unsaved changes discards them with a Toast", async () => {
  const { click, run, shown, agent, background } = await themeEditor();
  const dark = background();
  await click("radio", "Light");
  await run("dock.close-tab", { panel: "theme-editor" });
  expect((await shown()).unsaved).toBeUndefined();
  expect(background()).toEqual(dark);
  expect((await agent.call("editor.state")).toasts.map((t) => t.text)).toEqual([
    "Discarded the unsaved changes to “Glacier”.",
  ]);
});

test("the Theme Editor lists a Theme's color overrides; one can be removed and one added, and the contrast report puts the pairs below their floor first", async () => {
  const red = 'name = "Fjord"\nextends = "glacier"\n\n[colors]\n"surface.app" = "#ff0000"\n';
  const prefs = memoryStore({ appearance: { theme: "fjord" } }, { fjord: red });
  const { click, input, shown, find, all } = await themeEditor({ preferences: prefs.store });
  const report = async () => (await all()).filter((n) => n.id.includes("/report/"));
  expect((await report())[0]?.name).toMatch(/ on surface\.app · [\d.]+:1 · needs /);
  expect(await find("button", "Remove Override")).toBeDefined();

  await click("button", "Remove Override");
  expect((await shown()).overrides).toEqual({});
  expect((await report())[0]?.name).toMatch(/ · meets /);
  expect(await find("group", "No color overrides in this theme.")).toBeDefined();

  await click("button", "Add Override…");
  await input(type("surface.panel"), key("Enter"));
  const added = await shown();
  expect(Object.keys(added.overrides ?? {})).toEqual(["surface.panel"]);
  expect(added.overrides?.["surface.panel"]).toBe(added.tokens?.["surface.panel"]);

  await click("button", "Save");
  expect(parseToml(prefs.files.get("fjord") ?? "")).toMatchObject({
    colors: { "surface.panel": added.overrides?.["surface.panel"] },
  });
});

test("Delete asks first, then removes a user Theme's file and goes back to Glacier", async () => {
  const prefs = memoryStore({ appearance: { theme: "fjord" } }, { fjord });
  const { click, agent } = await themeEditor({ preferences: prefs.store });
  await click("button", "Delete");
  expect(prefs.files.has("fjord")).toBe(true);
  await click("button", "Delete Theme");
  expect(prefs.files.has("fjord")).toBe(false);
  expect((await agent.call("editor.state")).theme.active).toBe("glacier");
});

test("view.edit-theme switches to the Theme it names and opens the Theme Editor on it", async () => {
  const { run, agent, find } = await themeEditor();
  await run("dock.close-tab", { panel: "theme-editor" });
  expect(await find("textbox", "Name")).toBeUndefined();
  await run("view.edit-theme", { theme: "basalt" });
  expect((await agent.call("editor.state")).theme.active).toBe("basalt");
  expect(await find("radio", "Dark")).toBeDefined();
  const refused = await agent
    .call("editor.run_command", { id: "view.edit-theme", args: { theme: "nope" } })
    .catch((e: IcicleError) => e.kind);
  expect(refused).toBe("editor.invalid_args");
});
