import { expect, test } from "vitest";
import { mainMenu } from "../menus/main-menu.ts";
import type { MenuEntry } from "../menus/menu.ts";
import { projectsEditor } from "../projects.fixture.ts";
import { DEFAULT_KEYMAP, keymapConflicts, parseChord, readKeymap } from "./keymap.ts";

test("a Shortcut parses in any case and modifier order to its canonical spelling", () => {
  expect(parseChord("ctrl+shift+z")).toBe("Ctrl+Shift+Z");
  expect(parseChord("Shift+Ctrl+pagedown")).toBe("Ctrl+Shift+PageDown");
  expect(parseChord("meta+alt+numpadadd")).toBe("Alt+Meta+NumpadAdd");
  expect(parseChord("Ctrl+=")).toBe("Ctrl+=");
  expect(parseChord("alt")).toBe("Alt");
  expect(parseChord("f24")).toBe("F24");
  for (const bad of ["", "Ctrl", "Ctrl+Shift", "Ctrl+F25", "Ctrl+Ctrl+S", "Hyper+S", "Ctrl+SS"]) {
    expect(parseChord(bad), bad).toBeUndefined();
  }
});

test("the default Keymap binds Play F5, Pause F7 and Step F8, every Shortcut canonical", () => {
  expect(DEFAULT_KEYMAP["play.toggle"]?.keys).toEqual(["F5"]);
  expect(DEFAULT_KEYMAP["play.pause"]?.keys).toEqual(["F7"]);
  expect(DEFAULT_KEYMAP["play.step"]?.keys).toEqual(["F8"]);
  expect(DEFAULT_KEYMAP["palette.open"]?.keys).toEqual(["Ctrl+K", "Ctrl+Shift+P"]);
  for (const [id, { keys }] of Object.entries(DEFAULT_KEYMAP)) {
    for (const chord of keys) expect(parseChord(chord), `${id} ${chord}`).toBe(chord);
  }
});

test("every command the default Keymap binds is registered", async () => {
  const { agent } = await projectsEditor({ open: "/work/my-game" });
  const ids = new Set((await agent.call("editor.commands")).map((c) => c.id));
  expect(Object.keys(DEFAULT_KEYMAP).filter((id) => !ids.has(id))).toEqual([]);
});

test("every command of the Main Menu is registered", async () => {
  const { agent } = await projectsEditor({ open: "/work/my-game" });
  const ids = new Set((await agent.call("editor.commands")).map((c) => c.id));
  const commands = (entries: readonly MenuEntry[]): string[] =>
    entries.flatMap((e) => (e === "-" ? [] : "submenu" in e ? commands(e.items) : [e.command]));
  expect(commands(mainMenu([], [], [])).filter((id) => !ids.has(id))).toEqual([]);
});

test("two commands on one Shortcut conflict when both are global or share a focused Panel", () => {
  expect(keymapConflicts(Object.entries(DEFAULT_KEYMAP).map(([id, b]) => ({ id, ...b })))).toEqual(
    [],
  );
  expect(
    keymapConflicts([
      { id: "scene.save", keys: ["Ctrl+S"] },
      { id: "assets.save", keys: ["Ctrl+S"], when: "focusedPanel == 'assets'" },
      { id: "view.save", keys: ["Ctrl+S"], when: "sceneOpen" },
      {
        id: "entity.copy",
        keys: ["Ctrl+C"],
        when: "focusedPanel == 'viewport' || focusedPanel == 'hierarchy'",
      },
      { id: "console.copy", keys: ["Ctrl+C"], when: "focusedPanel == 'console'" },
      { id: "hierarchy.copy", keys: ["Ctrl+C"], when: "focusedPanel == 'hierarchy'" },
    ]),
  ).toEqual([
    { chord: "Ctrl+S", ids: ["scene.save", "view.save"] },
    { chord: "Ctrl+C", ids: ["entity.copy", "hierarchy.copy"] },
  ]);
});

test("keymap.toml replaces a command's Shortcuts whole, an empty list unbinds, and a bad entry is a problem left out", () => {
  const known = new Set(["edit.redo", "viewport.frame-selection", "scene.save"]);
  expect(
    readKeymap(
      {
        bindings: {
          "edit.redo": ["ctrl+shift+z"],
          "viewport.frame-selection": [],
          "nope.go": ["F2"],
          "scene.save": ["Ctrl+S", "Ctrl+Hyper"],
        },
      },
      (id) => known.has(id),
    ),
  ).toEqual({
    bindings: {
      "edit.redo": ["Ctrl+Shift+Z"],
      "viewport.frame-selection": [],
      "scene.save": ["Ctrl+S"],
    },
    problems: [
      { kind: "unknown-command", id: "nope.go" },
      { kind: "bad-shortcut", id: "scene.save", chord: "Ctrl+Hyper" },
    ],
  });
  expect(readKeymap({}, () => true)).toEqual({ bindings: {}, problems: [] });
  expect(readKeymap({ bindings: { "scene.save": "Ctrl+S" } }, () => true)).toEqual({
    bindings: {},
    problems: [{ kind: "bad-shortcut", id: "scene.save", chord: "Ctrl+S" }],
  });
});
