import type { JsonObject } from "@icicle-engine/core";
import { expect, test } from "vitest";
import type { UserPreferenceStore } from "../preferences.ts";
import { projectEditor } from "../project-editor.fixture.ts";
import type { EditorUiNode } from "../protocol.ts";
import { bottomTop, size } from "../shell.fixture.ts";

const box = ({ rect: { x, y, width, height } }: EditorUiNode) => [x, x + width, y, y + height];

/** A UserPreferenceStore in memory with no Themes: each file's values by name. */
function memoryPreferences(
  files: Record<string, JsonObject> = {},
  listeners: (() => void)[] = [],
): UserPreferenceStore {
  return {
    watch(listener) {
      listeners.push(listener);
      return () => {};
    },
    readSettings: async (file = "settings") => structuredClone(files[file] ?? {}),
    async writeSetting(table, key, value, file = "settings") {
      const doc = files[file] ?? {};
      const { [key]: _, ...rows } = (doc[table] ?? {}) as JsonObject;
      files[file] = { ...doc, [table]: value === undefined ? rows : { ...rows, [key]: value } };
      return true;
    },
    writeSettings: async () => true,
    listThemes: async () => [],
    writeTheme: async () => "",
    deleteTheme: async () => {},
  };
}

test("layout.apply shows the Animate and VFX presets at the window's size; a change marks it modified in editor.state and the header, layout.reset applies it again", async () => {
  const { run, state, find, frames } = await projectEditor();
  expect((await state()).layout).toEqual({
    base: "default",
    preset: true,
    modified: false,
    named: [],
  });
  await find("button", "Default");

  await run("layout.apply", { id: "animate" });
  await frames();
  expect(box(await find("group", "Timeline"))).toEqual([268, 1272, bottomTop("animate"), 872]);
  expect(box(await find("group", "Inspector"))).toEqual([1276, 1596, size.header, 872]);
  expect((await state()).layout).toMatchObject({ base: "animate", modified: false });
  await find("button", "Animate");

  // Showing another tab of a group is not a change of the Layout.
  await run("panel.focus.assets");
  expect((await state()).layout.modified).toBe(false);
  await run("dock.close-tab", { panel: "console" });
  await frames();
  expect((await state()).layout).toMatchObject({ base: "animate", modified: true });
  await find("button", "Animate •");

  await run("layout.reset");
  await frames();
  expect((await state()).layout).toMatchObject({ base: "animate", modified: false });
  expect(box(await find("group", "Timeline"))).toEqual([268, 1272, bottomTop("animate"), 872]);

  await run("layout.apply", { id: "vfx" });
  await frames();
  expect(box(await find("group", "VFX Graph"))).toEqual([268, 1272, bottomTop("vfx"), 872]);
  await expect(run("layout.apply", { id: "rigging" })).rejects.toMatchObject({
    kind: "editor.invalid_args",
  });
});

test("layout.save-as keeps the Layout in layouts.toml under its trimmed name, the same name replacing it; another session applies it, and layout.delete removes it", async () => {
  const files: Record<string, JsonObject> = {};
  const first = await projectEditor({ preferences: memoryPreferences(files) });
  await first.run("layout.apply", { id: "animate" });
  await first.run("dock.close-tab", { panel: "console" });
  await first.run("layout.save-as", { name: "  Rigging  " });
  await first.frames();
  expect((await first.state()).layout).toEqual({
    base: "Rigging",
    preset: false,
    modified: false,
    named: ["Rigging"],
  });
  await first.find("button", "Rigging");
  const saved = ((files.layouts as JsonObject).layouts as JsonObject).Rigging as JsonObject;
  expect(saved.version).toBe(3);

  for (const name of ["   ", "x".repeat(65)]) {
    await expect(first.run("layout.save-as", { name })).rejects.toMatchObject({
      kind: "editor.invalid_args",
    });
  }
  await first.run("dock.close-tab", { panel: "assets" });
  await first.run("layout.save-as", { name: "Rigging" });
  expect((await first.state()).layout.named).toEqual(["Rigging"]);

  // A Named Layout may share a preset's name: they are apart.
  await first.run("layout.save-as", { name: "Default" });
  expect((await first.state()).layout).toMatchObject({ base: "Default", preset: false });

  const second = await projectEditor({ preferences: memoryPreferences(files) });
  expect((await second.state()).layout).toMatchObject({
    base: "default",
    preset: true,
    named: ["Rigging", "Default"],
  });
  await second.run("layout.apply", { name: "Rigging" });
  await second.frames();
  expect(box(await second.find("group", "Timeline"))).toEqual([
    268,
    1272,
    bottomTop("animate"),
    872,
  ]);
  await expect(second.find("group", "Assets")).rejects.toThrow();
  expect((await second.state()).layout).toMatchObject({ base: "Rigging", modified: false });

  await second.run("layout.delete", { name: "Rigging" });
  expect((await second.state()).layout).toEqual({
    base: "default",
    preset: true,
    modified: true,
    named: ["Default"],
  });
  expect(Object.keys(files.layouts?.layouts as JsonObject)).toEqual(["Default"]);
  await expect(second.run("layout.delete", { name: "Rigging" })).rejects.toMatchObject({
    kind: "editor.invalid_args",
  });
  await expect(second.run("layout.apply", { name: "Rigging" })).rejects.toMatchObject({
    kind: "editor.invalid_args",
  });
});

test("the header's Layout switcher lists the presets, the Named Layouts and the actions, and picking one applies it", async () => {
  const { run, state, find, click, nodes } = await projectEditor({
    preferences: memoryPreferences(),
  });
  await run("layout.save-as", { name: "Rigging" });
  await run("layout.apply", { id: "default" });
  await click(await find("button", "Default"));
  const shown = (await nodes()).filter((n) => n.layer === "overlay" && n.id.includes("/list/"));
  // Groups name the presets and the Named Layouts; a rule sets the actions apart.
  const rows = shown.filter(
    (n) => n.role === "listitem" || n.role === "separator" || /\/group:\d+\/[^/]+$/.test(n.id),
  );
  expect(rows.map((n) => n.name ?? "—")).toEqual([
    "Presets",
    "Default",
    "Animate",
    "VFX",
    "Saved layouts",
    "Rigging",
    "—",
    "Save Layout As…",
    "Reset to “Default”",
    "Delete Layout…",
  ]);
  await click(await find("listitem", "Animate"));
  expect((await state()).layout).toMatchObject({ base: "animate", modified: false });
  expect((await state()).focus.popup).toBeNull();
});

test("Window › Layout applies each preset and Named Layout, the applied one checked, then saves, resets and deletes", async () => {
  const { run, frames, nodes } = await projectEditor({ preferences: memoryPreferences() });
  await run("layout.save-as", { name: "Rigging" });
  await run("menu.open", { path: ["window", "layout"] });
  await frames();
  const menus = (await nodes()).filter((n) => n.role === "menu");
  const last = menus[menus.length - 1] as EditorUiNode;
  const items = (await nodes())
    .filter((n) => n.role === "menuitem" && n.id.startsWith(`${last.id}/`))
    .map((n) => [n.name, n.states.includes("checked")]);
  expect(items).toEqual([
    ["Default", false],
    ["Animate", false],
    ["VFX", false],
    ["Rigging", true],
    ["Save Layout As…", false],
    ["Reset Layout", false],
    ["Delete Layout…", false],
  ]);
});

test("a hand edit of layouts.toml shows at once in the Named Layouts", async () => {
  const files: Record<string, JsonObject> = {};
  const listeners: (() => void)[] = [];
  const { run, state, frames } = await projectEditor({
    preferences: memoryPreferences(files, listeners),
  });
  await run("layout.save-as", { name: "Rigging" });
  const saved = ((files.layouts as JsonObject).layouts as JsonObject).Rigging as JsonObject;
  files.layouts = { layouts: { Hand: saved } };
  for (const listener of listeners) listener();
  await frames(4);
  expect((await state()).layout.named).toEqual(["Hand"]);
});

test("the header's Layout switcher cuts a long name short, and its Tooltip gives the whole name", async () => {
  const name = "Rigging and Animation Review";
  const { run, nodes } = await projectEditor({ preferences: memoryPreferences() });
  await run("layout.save-as", { name });
  const button = (await nodes()).find((n) => n.role === "button" && n.name === name);
  expect(button?.rect.width).toBeLessThanOrEqual(120);
  expect(button?.tooltip).toMatchObject({ title: "Layout", description: name });
  await run("layout.save-as", { name: "Rig" });
  const short = (await nodes()).find((n) => n.role === "button" && n.name === "Rig");
  expect(short?.tooltip).toEqual({ title: "Layout" });
});

test("a Layout name too long for its menu item is cut short there, and resting on it shows the whole name", async () => {
  const name = "Rigging, Animation and Lighting Review for the Second Act Shots";
  const { run, frames, nodes, agent } = await projectEditor({ preferences: memoryPreferences() });
  await run("layout.save-as", { name });
  await run("menu.open", { path: ["window", "layout"] });
  await frames();
  const item = (await nodes()).find((n) => n.role === "menuitem" && n.name === name);
  expect(item?.rect.width).toBeLessThanOrEqual(360);
  const { x, y, width, height } = (item as EditorUiNode).rect;
  await agent.call("editor.input", {
    events: [{ kind: "pointer", phase: "move", x: x + width / 2, y: y + height / 2 }],
  });
  await frames(1);
  await frames(1, 0.6);
  await frames(1);
  const tip = (await nodes()).find((n) => n.role === "tooltip");
  expect(tip?.name).toBe(name);
});
