import * as fs from "node:fs";
import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { parseToml } from "@icicle-engine/core";
import { expect, onTestFinished, test, vi } from "vitest";
import { createUserPreferenceStore, systemLanguages, userConfigDir } from "./index.ts";

vi.mock("node:fs", async (original) => {
  const real = await original<typeof fs>();
  return { ...real, watch: vi.fn(real.watch) };
});

async function tempDir() {
  const dir = await mkdtemp(join(tmpdir(), "icicle-node-io-user-config-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

test("userConfigDir is ICICLE_CONFIG_DIR, else the OS user config directory's icicle folder", () => {
  expect(userConfigDir({ ICICLE_CONFIG_DIR: "/cfg" }, "linux", "/home/u")).toBe("/cfg");
  expect(userConfigDir({}, "linux", "/home/u")).toBe("/home/u/.config/icicle");
  expect(userConfigDir({ XDG_CONFIG_HOME: "/xdg" }, "linux", "/home/u")).toBe("/xdg/icicle");
  expect(userConfigDir({}, "darwin", "/Users/u")).toBe(
    "/Users/u/Library/Application Support/icicle",
  );
  expect(
    userConfigDir({ APPDATA: "C:\\Users\\u\\AppData\\Roaming" }, "win32", "C:\\Users\\u"),
  ).toBe(join("C:\\Users\\u\\AppData\\Roaming", "icicle"));
});

test("a setting written to a missing settings.toml reads back, and a second write keeps the first and the user's other keys", async () => {
  const dir = await tempDir();
  const store = createUserPreferenceStore(dir);
  expect(await store.readSettings()).toEqual({});

  expect(await store.writeSetting("appearance", "theme", "basalt")).toBe(true);
  const file = join(dir, "editor", "settings.toml");
  await writeFile(file, `${await readFile(file, "utf8")}\n[keymap]\nprofile = "mine"\n`);
  await Promise.all([
    store.writeSetting("appearance", "density", "compact"),
    store.writeSetting("appearance", "uiScale", 1.25),
  ]);

  expect(parseToml(await readFile(file, "utf8"))).toEqual({
    appearance: { theme: "basalt", density: "compact", uiScale: 1.25 },
    keymap: { profile: "mine" },
  });
  expect(await createUserPreferenceStore(dir).readSettings()).toEqual({
    appearance: { theme: "basalt", density: "compact", uiScale: 1.25 },
    keymap: { profile: "mine" },
  });
});

test("a settings.toml that does not parse reads as empty and is never written over", async () => {
  const dir = await tempDir();
  await mkdir(join(dir, "editor"));
  const file = join(dir, "editor", "settings.toml");
  const broken = '[appearance\ntheme = "basalt"\n';
  await writeFile(file, broken);
  const store = createUserPreferenceStore(dir);

  expect(await store.readSettings()).toEqual({});
  expect(await store.writeSetting("appearance", "theme", "glacier-light")).toBe(false);
  expect(await readFile(file, "utf8")).toBe(broken);
});

test("systemLanguages lists LANGUAGE, LC_ALL, LC_MESSAGES and LANG as language tags, then the runtime's locale", () => {
  const runtime = Intl.DateTimeFormat().resolvedOptions().locale;
  expect(
    systemLanguages({
      LANGUAGE: "zh_CN:en_GB",
      LC_ALL: "",
      LC_MESSAGES: "C.UTF-8",
      LANG: "de_DE.UTF-8@euro",
    }),
  ).toEqual(["zh-CN", "en-GB", "de-DE", runtime]);
  expect(systemLanguages({ LC_ALL: "POSIX", LANG: "C" })).toEqual([runtime]);
});

const settle = () => new Promise((resolve) => setTimeout(resolve, 300));

test("watch tells of each hand edit of settings.toml once it settles, never of the store's own writes", async () => {
  const dir = await tempDir();
  const store = createUserPreferenceStore(dir);
  await store.writeSetting("appearance", "theme", "basalt");
  let edits = 0;
  const unwatch = store.watch(() => edits++);
  onTestFinished(unwatch);

  const file = join(dir, "editor", "settings.toml");
  await writeFile(file, '[appearance]\nlanguage = "zh-CN"\n');
  await writeFile(file, '[appearance]\nlanguage = "zh-CN"\ntheme = "basalt"\n');
  await vi.waitFor(() => expect(edits).toBe(1));

  await store.writeSetting("appearance", "density", "compact");
  await settle();
  expect(edits).toBe(1);
  unwatch();
  await writeFile(file, "");
  await settle();
  expect(edits).toBe(1);
});

test("watch tells of a hand edit of keymap.toml and layouts.toml too", async () => {
  const dir = await tempDir();
  const store = createUserPreferenceStore(dir);
  await store.writeSetting("appearance", "theme", "basalt");
  let edits = 0;
  const unwatch = store.watch(() => edits++);
  onTestFinished(unwatch);
  await writeFile(join(dir, "editor", "keymap.toml"), '[bindings]\n"palette.open" = ["F3"]\n');
  await vi.waitFor(() => expect(edits).toBe(1));
  await writeFile(join(dir, "editor", "layouts.toml"), "[layouts]\n");
  await vi.waitFor(() => expect(edits).toBe(2));
});

test("watch works before the settings folder exists", async () => {
  const dir = await tempDir();
  let edits = 0;
  const unwatch = createUserPreferenceStore(dir).watch(() => edits++);
  onTestFinished(unwatch);
  await mkdir(join(dir, "editor"), { recursive: true });
  await writeFile(join(dir, "editor", "settings.toml"), '[appearance]\nlanguage = "zh-CN"\n');
  await vi.waitFor(() => expect(edits).toBe(1));
});

test("a folder the system has no watcher left for is not followed; the other one is", async () => {
  const dir = await tempDir();
  vi.mocked(fs.watch).mockImplementationOnce(() => {
    throw Object.assign(new Error("EMFILE: too many open files, watch"), { code: "EMFILE" });
  });
  let edits = 0;
  const unwatch = createUserPreferenceStore(dir).watch(() => edits++);
  onTestFinished(unwatch);
  await writeFile(join(dir, "editor", "themes", "fjord.toml"), "contrast = 1\n");
  await vi.waitFor(() => expect(edits).toBe(1));
});

/** A config directory in the repository's scratch folder, removed after the test. */
async function scratchDir() {
  const scratch = join(import.meta.dirname, "..", "..", "..", ".icicle", "scratch");
  await mkdir(scratch, { recursive: true });
  const dir = await mkdtemp(join(scratch, "user-config-"));
  onTestFinished(() => rm(dir, { recursive: true, force: true }));
  return dir;
}

test("theme files are listed by id from themes/, written whole and deleted", async () => {
  const dir = await scratchDir();
  const store = createUserPreferenceStore(dir);
  expect(await store.listThemes()).toEqual([]);

  const path = await store.writeTheme("fjord", 'mode = "dark"\n');
  expect(path).toBe(join(dir, "editor", "themes", "fjord.toml"));
  await writeFile(join(dir, "editor", "themes", "notes.txt"), "not a theme");
  expect(await store.listThemes()).toEqual([{ id: "fjord", path, text: 'mode = "dark"\n' }]);

  await store.deleteTheme("fjord");
  expect(await store.listThemes()).toEqual([]);
});

test("watch makes themes/ and tells once, after the edits settle, of each change to a theme file", async () => {
  const dir = await scratchDir();
  const store = createUserPreferenceStore(dir);
  let edits = 0;
  const unwatch = store.watch(() => edits++);
  onTestFinished(unwatch);
  const fjord = join(dir, "editor", "themes", "fjord.toml");

  for (let i = 0; i < 5; i++) await writeFile(fjord, `contrast = 0.${i}\n`);
  await vi.waitFor(() => expect(edits).toBe(1));
  await store.writeTheme("fjord", "contrast = 1\n");
  await vi.waitFor(() => expect(edits).toBe(2));
  await rm(fjord);
  await vi.waitFor(() => expect(edits).toBe(3));
  await settle();
  expect(edits).toBe(3);
});

test("keymap.toml and history.toml read and write like settings.toml, and a key written as nothing goes", async () => {
  const dir = await scratchDir();
  const store = createUserPreferenceStore(dir);
  expect(await store.readSettings("keymap")).toEqual({});
  expect(await store.writeSetting("bindings", "edit.redo", ["Ctrl+Shift+Z"], "keymap")).toBe(true);
  expect(await store.writeSetting("bindings", "scene.save", [], "keymap")).toBe(true);
  expect(await store.writeSetting("bindings", "edit.redo", undefined, "keymap")).toBe(true);
  expect(await store.writeSetting("palette", "recent", ["view.theme"], "history")).toBe(true);
  expect(parseToml(await readFile(join(dir, "editor", "keymap.toml"), "utf8"))).toEqual({
    bindings: { "scene.save": [] },
  });
  expect(await store.readSettings("history")).toEqual({ palette: { recent: ["view.theme"] } });
  expect(await store.readSettings()).toEqual({});
});

test("layouts.toml keeps each Named Layout's tree as a table under its name, spaces and dots and all", async () => {
  const dir = await scratchDir();
  const store = createUserPreferenceStore(dir);
  const layout = {
    version: 3,
    root: {
      kind: "split",
      axis: "row",
      size: 0,
      children: [
        { kind: "group", id: "viewport", panels: ["viewport"], active: "viewport", size: 0 },
      ],
    },
  };
  expect(await store.writeSetting("layouts", "My v1.2 layout", layout, "layouts")).toBe(true);
  expect(parseToml(await readFile(join(dir, "editor", "layouts.toml"), "utf8"))).toEqual({
    layouts: { "My v1.2 layout": layout },
  });
});

test("recent.toml is written whole, its list of tables as [[projects]] entries, and reads back", async () => {
  const dir = await scratchDir();
  const store = createUserPreferenceStore(dir);
  const projects = [
    { path: "/games/a", opened: "2026-11-29T10:00:00.000Z" },
    { path: "/games/b", opened: "2026-11-28T10:00:00.000Z" },
  ];
  expect(await store.writeSettings({ projects }, "recent")).toBe(true);
  const text = await readFile(join(dir, "editor", "recent.toml"), "utf8");
  expect(text.match(/^\[\[projects\]\]$/gm)).toHaveLength(2);
  expect(await store.readSettings("recent")).toEqual({ projects });
  expect(await store.writeSettings({ projects: [] }, "recent")).toBe(true);
  expect(await store.readSettings("recent")).toEqual({ projects: [] });
});

test("watch tells of a hand edit of keymap.toml, never of history.toml or the store's own writes", async () => {
  const dir = await scratchDir();
  const store = createUserPreferenceStore(dir);
  let edits = 0;
  const unwatch = store.watch(() => edits++);
  onTestFinished(unwatch);
  await writeFile(join(dir, "editor", "keymap.toml"), '[bindings]\n"edit.redo" = ["Ctrl+Y"]\n');
  await vi.waitFor(() => expect(edits).toBe(1));
  await store.writeSetting("bindings", "edit.undo", ["Ctrl+Z"], "keymap");
  await store.writeSetting("palette", "recent", ["view.theme"], "history");
  await writeFile(join(dir, "editor", "history.toml"), "[palette]\nrecent = []\n");
  await settle();
  expect(edits).toBe(1);
});
