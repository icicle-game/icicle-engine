import type { Optional } from "@icicle-engine/core/protocol-client";
import { parse } from "smol-toml";
import { afterEach, expect, test, vi } from "vitest";
import type { CommandId, EditorCommand, EditorCommands } from "./editor-commands.ts";
import { enUS } from "./i18n/en-US/index.ts";
import {
  ariaChord,
  attachKeymap,
  bindable,
  chordOf,
  chordsOf,
  clashes,
  conflicts,
  followFocus,
  formatChord,
  type KeyOverrides,
  normalize,
  parseKeymap,
  readKeymap,
  userKeymap,
} from "./keymap.ts";
import { userFiles } from "./user-files.ts";

const press = (key: string, code: string, mods: Partial<KeyboardEvent> = {}) =>
  ({ key, code, ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, ...mods }) as const;

test.each([
  ["Ctrl+Z", press("z", "KeyZ", { ctrlKey: true }), false, "Mod+Z"],
  [
    "Z on an AZERTY keyboard, where it sits at W",
    press("z", "KeyW", { ctrlKey: true }),
    false,
    "Mod+Z",
  ],
  ["Z on a Cyrillic layout", press("я", "KeyZ", { ctrlKey: true }), false, "Mod+Z"],
  ["Option+I on macOS", press("ˆ", "KeyI", { metaKey: true, altKey: true }), true, "Mod+Alt+I"],
  ["Shift+1", press("!", "Digit1", { shiftKey: true }), false, "Shift+1"],
  ["the space bar", press(" ", "Space"), false, "Space"],
  ["Ctrl on macOS, which is not ⌘", press("p", "KeyP", { ctrlKey: true }), true, "Ctrl+P"],
  ["Delete", press("Delete", "Delete"), false, "Delete"],
  ["F5", press("F5", "F5"), false, "F5"],
])("the chord of %s", (_, event, mac, chord) => {
  expect(chordOf(event, mac)).toBe(chord);
});

test("a modifier pressed alone is no chord", () => {
  for (const key of ["Shift", "Control", "Alt", "Meta"]) {
    expect(chordOf(press(key, `${key}Left`, { shiftKey: key === "Shift" }), false)).toBeUndefined();
  }
});

test("a chord's modifiers come in one order however it is written", () => {
  expect(normalize("Shift+Alt+Mod+k", false)).toBe("Mod+Alt+Shift+K");
  expect(normalize("Shift+Mod+P", true)).toBe("Mod+Shift+P");
});

test("Ctrl is Mod except on macOS, where it is the Control key", () => {
  expect(normalize("Ctrl+Y", false)).toBe("Mod+Y");
  expect(normalize("Ctrl+Y", true)).toBe("Ctrl+Y");
});

test("a chord shows as macOS symbols on macOS, and as key names joined by + elsewhere", () => {
  expect(formatChord("Mod+Shift+P", true, enUS)).toBe("⇧⌘P");
  expect(formatChord("Shift+Ctrl+Alt+Mod+K", true, enUS)).toBe("⌃⌥⇧⌘K");
  expect(formatChord("Backspace", true, enUS)).toBe("⌫");
  expect(formatChord("Mod+Shift+P", false, enUS)).toBe("Ctrl+Shift+P");
  expect(formatChord("Alt+Delete", false, enUS)).toBe("Alt+Delete");
  expect(formatChord("Ctrl+Backspace", false, enUS)).toBe("Ctrl+Backspace");
  expect(formatChord("F5", false, enUS)).toBe("F5");
});

test("a chord's key names come from the message catalog", () => {
  const keys = { ctrl: "Strg", alt: "Alt", shift: "Umschalt", delete: "Entf", backspace: "Rück" };
  expect(formatChord("Mod+Shift+Delete", false, { ...enUS, keys })).toBe("Strg+Umschalt+Entf");
});

test("aria-keyshortcuts names Mod Meta on macOS and Control elsewhere", () => {
  expect(ariaChord("Mod+Shift+P", true)).toBe("Meta+Shift+P");
  expect(ariaChord("Mod+Shift+P", false)).toBe("Control+Shift+P");
  expect(ariaChord("Ctrl+P", true)).toBe("Control+P");
});

// Stand-in commands go by made-up ids.
const command = (id: string, more: Partial<EditorCommand> = {}): EditorCommand => ({
  id: id as CommandId,
  title: () => id,
  run: () => {},
  ...more,
});

test("two bindings of one chord conflict where their scopes overlap", () => {
  const list = [
    command("a", { keys: ["Mod+D"] }),
    command("b", { keys: ["Ctrl+D"], scope: ["tree"] }),
    command("c", { keys: ["Delete"], scope: ["tree"] }),
    command("d", { keys: ["Delete"], scope: ["assets"] }),
    command("e", { keys: ["F1"], scope: "global" }),
    command("f", { keys: ["F1"], scope: ["console"] }),
  ];
  expect(conflicts(list, false)).toEqual([
    { chord: "Mod+D", ids: ["a", "b"] },
    { chord: "F1", ids: ["e", "f"] },
  ]);
});

test("on macOS a command's mac chords stand in for its keys", () => {
  const list = [
    command("a", { keys: ["Ctrl+Y"], mac: ["Mod+Shift+Z"] }),
    command("b", { keys: ["Mod+Y"] }),
  ];
  expect(conflicts(list, false)).toEqual([{ chord: "Mod+Y", ids: ["a", "b"] }]);
  expect(conflicts(list, true)).toEqual([]);
});

test("a user's chords replace a command's defaults whole, on macOS too; an empty list leaves it none", () => {
  const save = command("scene.save", { keys: ["Mod+S"] });
  const redo = command("edit.redo", { keys: ["Mod+Shift+Z", "Ctrl+Y"], mac: ["Mod+Shift+Z"] });
  const step = command("run.step", { keys: ["F7"] });
  const overrides: KeyOverrides = { "scene.save": ["Mod+Alt+S", "F2"], "run.step": [] };
  expect(chordsOf(save, false, overrides)).toEqual(["Mod+Alt+S", "F2"]);
  expect(chordsOf(save, true, overrides)).toEqual(["Mod+Alt+S", "F2"]);
  expect(chordsOf(step, false, overrides)).toEqual([]);
  expect(chordsOf(redo, false, overrides)).toEqual(["Mod+Shift+Z", "Mod+Y"]);
  expect(chordsOf(redo, true, overrides)).toEqual(["Mod+Shift+Z"]);
});

test("keymap.toml's bindings become overrides in one form; ids no command has are kept to no effect", () => {
  const doc = {
    bindings: { "scene.save": ["Shift+Alt+Mod+s"], "edit.redo": ["Ctrl+Y"], "no.such": ["Mod+K"] },
  };
  expect(parseKeymap(doc, false)).toEqual({
    overrides: { "scene.save": ["Mod+Alt+Shift+S"], "edit.redo": ["Mod+Y"], "no.such": ["Mod+K"] },
    invalid: [],
  });
  expect(parseKeymap(doc, true).overrides["edit.redo"]).toEqual(["Ctrl+Y"]);
  expect(parseKeymap({}, false)).toEqual({ overrides: {}, invalid: [] });
  const list = [command("scene.save", { keys: ["Mod+S"] })];
  expect(conflicts(list, false, parseKeymap(doc, false).overrides)).toEqual([]);
});

test("entries of keymap.toml that are no key combinations are left out", () => {
  const doc = {
    bindings: {
      "scene.save": ["Hyper+S", "Shift+Shift+S", "Ctrl+Mod+S", "Mod+Alt", "", "Mod+Alt+S"],
      "run.step": "F7",
      "run.toggle": [5],
    },
  };
  expect(parseKeymap(doc, false)).toEqual({
    overrides: { "scene.save": ["Mod+Alt+S"] },
    invalid: ["Hyper+S", "Shift+Shift+S", "Ctrl+Mod+S", "Mod+Alt", "", "F7", "5"],
  });
  // On macOS Ctrl is a key of its own.
  expect(parseKeymap({ bindings: { "scene.save": ["Ctrl+Mod+S"] } }, true)).toEqual({
    overrides: { "scene.save": ["Mod+Ctrl+S"] },
    invalid: [],
  });
});

test("reading keymap.toml reports its entries that are no key combinations once", async () => {
  const text = '[bindings]\n"scene.save" = ["Hyper+S", "Mod+Alt+S"]\n"run.step" = "F7"\n';
  const messages: string[] = [];
  const files = userFiles(
    { load: async () => text, save: async () => {} },
    (e) => void messages.push(e.message),
  );
  const report = (e: Error) => void messages.push(e.message);
  expect(await readKeymap(files, false, report)).toEqual({ "scene.save": ["Mod+Alt+S"] });
  expect(messages).toEqual(["2 entries in keymap.toml aren't key combinations and were left out."]);
});

test("one entry of keymap.toml that is no key combination is reported in the singular", async () => {
  const messages: string[] = [];
  const files = userFiles(
    { load: async () => '[bindings]\n"scene.save" = ["Hyper+S"]\n', save: async () => {} },
    (e) => void messages.push(e.message),
  );
  await readKeymap(files, false, (e) => void messages.push(e.message));
  expect(messages).toEqual(["1 entry in keymap.toml isn't a key combination and was left out."]);
});

/** keymap.toml in memory; a load while `gate` is set gives the text of then once it opens. */
function keymapFile(text: Optional<string>) {
  const file = {
    text,
    gate: undefined as Optional<Promise<void>>,
    store: {
      load: async () => {
        const then = file.text;
        await file.gate;
        return then;
      },
      save: async (_: string, text: string) => {
        file.text = text;
      },
    },
  };
  return file;
}

test("a change to the user's chords writes only those commands' entries, keeping ids no command has", async () => {
  const file = keymapFile('[bindings]\n"no.such" = ["Mod+K"]\n"run.step" = []\n');
  const keymap = userKeymap(userFiles(file.store, vi.fn()), false, vi.fn());
  await keymap.set({ "scene.save": ["Mod+Alt+S"], "run.step": undefined });
  expect(parseKeymap(parse(file.text as string), false).overrides).toEqual({
    "no.such": ["Mod+K"],
    "scene.save": ["Mod+Alt+S"],
  });
  expect(keymap.overrides.get()).toEqual({ "no.such": ["Mod+K"], "scene.save": ["Mod+Alt+S"] });
});

test("resetting every command leaves keymap.toml no bindings", async () => {
  const file = keymapFile('theme = 1\n[bindings]\n"scene.save" = ["Mod+Alt+S"]\n');
  const keymap = userKeymap(userFiles(file.store, vi.fn()), false, vi.fn());
  await keymap.resetAll();
  expect(file.text).toBe("theme = 1\n");
  expect(keymap.overrides.get()).toEqual({});
});

test("keymap.toml read late at start does not undo a change the user made meanwhile", async () => {
  const file = keymapFile('[bindings]\n"scene.save" = ["Mod+Alt+S"]\n');
  let open = () => {};
  file.gate = new Promise((resolve) => (open = resolve));
  const keymap = userKeymap(userFiles(file.store, vi.fn()), false, vi.fn());
  file.gate = undefined;
  await keymap.set({ "entity.duplicate": ["Mod+J"] });
  open();
  await new Promise((resolve) => setTimeout(resolve));
  expect(keymap.overrides.get()).toEqual({
    "scene.save": ["Mod+Alt+S"],
    "entity.duplicate": ["Mod+J"],
  });
});

test("a change shows at once, before keymap.toml is written", () => {
  const keymap = userKeymap(userFiles(keymapFile(undefined).store, vi.fn()), false, vi.fn());
  void keymap.set({ "scene.save": ["Mod+Alt+S"] });
  expect(keymap.overrides.get()).toEqual({ "scene.save": ["Mod+Alt+S"] });
});

test("a chord clashes with the other commands that bind it in a scope overlapping the command's", () => {
  const list = [
    command("entity.duplicate", { keys: ["Mod+D"] }),
    command("a", { keys: ["Mod+D"], scope: ["tree"] }),
    command("b", { keys: ["Mod+D"], scope: "global" }),
    command("c", { keys: ["Delete"], scope: ["tree"] }),
    command("d", { keys: ["Delete"], scope: ["assets"] }),
    command("e", { keys: ["Mod+E"] }),
  ];
  const ids = (found: EditorCommand[]) => found.map((c) => c.id);
  expect(ids(clashes(list, false, {}, "entity.duplicate", "Ctrl+D"))).toEqual(["a", "b"]);
  expect(ids(clashes(list, false, {}, "c" as CommandId, "Delete"))).toEqual([]);
  expect(ids(clashes(list, false, {}, "d" as CommandId, "Mod+D"))).toEqual([
    "entity.duplicate",
    "b",
  ]);
  expect(ids(clashes(list, false, { a: [] } as KeyOverrides, "entity.duplicate", "Mod+D"))).toEqual(
    ["b"],
  );
  expect(ids(clashes(list, false, { e: ["F9"] } as KeyOverrides, "b" as CommandId, "F9"))).toEqual([
    "e",
  ]);
});

test("the user's chords count in conflicts", () => {
  const list = [command("a", { keys: ["Mod+D"] }), command("b", { keys: ["Mod+E"] })];
  expect(conflicts(list, false, { b: ["Ctrl+D"] } as KeyOverrides)).toEqual([
    { chord: "Mod+D", ids: ["a", "b"] },
  ]);
  expect(conflicts(list, false, { a: [] } as KeyOverrides)).toEqual([]);
});

test("a command that works anywhere binds only chords with Ctrl, Alt or ⌘, or function keys", () => {
  expect(bindable("S", "global")).toBe(false);
  expect(bindable("Shift+S", "global")).toBe(false);
  expect(bindable("Delete", "global")).toBe(false);
  expect(bindable("F5", "global")).toBe(true);
  expect(bindable("F24", "global")).toBe(true);
  expect(bindable("F25", "global")).toBe(false);
  expect(bindable("Mod+S", "global")).toBe(true);
  expect(bindable("Ctrl+S", "global")).toBe(true);
  expect(bindable("Meta+S", "global")).toBe(true);
  expect(bindable("Alt+S", "global")).toBe(true);
  expect(bindable("S", ["viewport"])).toBe(true);
  expect(bindable("S", "editor")).toBe(true);
});

/** Commands that note each one run, and the page they listen on. */
function setUp(list: EditorCommand[], overrides: KeyOverrides = {}) {
  document.body.innerHTML = `
    <section data-panel="tree"><button id="row">crate</button><input id="name" type="text"></section>
    <section data-panel="assets"><button id="asset">a.png</button></section>
    <div data-panel="viewport"><canvas id="canvas" tabindex="0"></canvas></div>
    <div data-panel="game"><canvas id="game" tabindex="0"></canvas></div>`;
  const ran: string[] = [];
  const commands: EditorCommands = {
    list,
    get: (id) => list.find((c) => c.id === id) as EditorCommand,
    chords: (id) => chordsOf(list.find((c) => c.id === id) as EditorCommand, false, overrides),
    execute: (id) => void ran.push(id),
  };
  detach = attachKeymap(document, commands, false);
  return ran;
}
let detach = () => {};
afterEach(() => detach());

/** Presses the chord with focus on `#id`, as the dispatcher sees it; returns the event. */
function pressOn(id: string, key: string, init: KeyboardEventInit = {}): KeyboardEvent {
  const target = document.getElementById(id) as HTMLElement;
  target.focus();
  const code = /^[a-z]$/i.test(key) ? `Key${key.toUpperCase()}` : key;
  const event = new KeyboardEvent("keydown", {
    key,
    code,
    bubbles: true,
    cancelable: true,
    ...init,
  });
  target.dispatchEvent(event);
  return event;
}

test("an editor binding does not fire in a text field, which keeps the key", () => {
  const ran = setUp([command("edit.undo", { keys: ["Mod+Z"] })]);
  expect(pressOn("name", "z", { ctrlKey: true }).defaultPrevented).toBe(false);
  expect(ran).toEqual([]);
  expect(pressOn("row", "z", { ctrlKey: true }).defaultPrevented).toBe(true);
  expect(ran).toEqual(["edit.undo"]);
});

test("a global binding fires in a text field once the field has given up focus, which commits it, and taken it back", () => {
  const blurred = vi.fn();
  const ran = setUp([command("scene.save", { keys: ["Mod+S"], scope: "global", run: () => {} })]);
  const name = document.getElementById("name") as HTMLElement;
  name.focus();
  name.addEventListener("blur", () => blurred(ran.length));
  name.addEventListener("focus", () => blurred("back", ran.length));
  pressOn("name", "s", { ctrlKey: true });
  expect(blurred.mock.calls).toEqual([[0], ["back", 0]]);
  expect(ran).toEqual(["scene.save"]);
});

test("a panel binding fires only with focus in one of its panels", () => {
  const ran = setUp([command("entity.despawn", { keys: ["Delete"], scope: ["tree", "viewport"] })]);
  pressOn("asset", "Delete");
  pressOn("name", "Delete");
  expect(ran).toEqual([]);
  pressOn("row", "Delete");
  expect(ran).toEqual(["entity.despawn"]);
});

test("with the focus in the Game view only global bindings fire; the Game keeps every other key", () => {
  const ran = setUp([
    command("view.focusSelection", { keys: ["F"], scope: ["viewport", "game"] }),
    command("edit.undo", { keys: ["Mod+Z"] }),
    command("run.toggle", { keys: ["F5"], scope: "global" }),
  ]);
  expect(pressOn("game", "f").defaultPrevented).toBe(false);
  expect(pressOn("game", "z", { ctrlKey: true }).defaultPrevented).toBe(false);
  expect(ran).toEqual([]);
  pressOn("game", "F5");
  pressOn("canvas", "f");
  expect(ran).toEqual(["run.toggle", "view.focusSelection"]);
});

test("a disabled command's chord is kept from the page but runs nothing", () => {
  const ran = setUp([
    command("scene.save", { keys: ["Mod+S"], scope: "global", enabled: () => false }),
  ]);
  expect(pressOn("row", "s", { ctrlKey: true }).defaultPrevented).toBe(true);
  expect(ran).toEqual([]);
});

test("a hidden command leaves its chord to the page", () => {
  const ran = setUp([
    command("help.toggleDevTools", {
      keys: ["Ctrl+Shift+I"],
      scope: "global",
      visible: () => false,
    }),
  ]);
  expect(pressOn("row", "I", { ctrlKey: true, shiftKey: true }).defaultPrevented).toBe(false);
  expect(ran).toEqual([]);
});

test("a key press handled already, held down, or composing text fires nothing", () => {
  const ran = setUp([command("entity.spawn", { keys: ["Mod+Shift+N"] })]);
  const target = document.getElementById("row") as HTMLElement;
  target.addEventListener("keydown", (e) => e.preventDefault(), { once: true });
  pressOn("row", "N", { ctrlKey: true, shiftKey: true });
  pressOn("row", "N", { ctrlKey: true, shiftKey: true, repeat: true });
  pressOn("row", "N", { ctrlKey: true, shiftKey: true, isComposing: true });
  expect(ran).toEqual([]);
  pressOn("row", "N", { ctrlKey: true, shiftKey: true });
  expect(ran).toEqual(["entity.spawn"]);
});

test("a detached keymap fires nothing", () => {
  const ran = setUp([command("entity.spawn", { keys: ["Mod+Shift+N"] })]);
  detach();
  pressOn("row", "N", { ctrlKey: true, shiftKey: true });
  expect(ran).toEqual([]);
});

test("a key fires the command the user bound it to, and no longer the one it was bound to before", () => {
  const ran = setUp([command("scene.save", { keys: ["Mod+S"], scope: "global" })], {
    "scene.save": ["Mod+Alt+S"],
  });
  pressOn("row", "s", { ctrlKey: true });
  expect(ran).toEqual([]);
  pressOn("row", "s", { ctrlKey: true, altKey: true });
  expect(ran).toEqual(["scene.save"]);
});

test("the focus is followed into a document when an element in it is focused, its window's or not, and when its window has it; until stopped", () => {
  const popout = document.implementation.createHTMLDocument();
  const field = popout.createElement("input");
  popout.body.append(field);
  let active: Document = document;
  const stopPopout = followFocus(popout, () => {
    active = popout;
  });
  const stopPage = followFocus(document, () => {
    active = document;
  });

  // An element of a popout is focused while the page's window keeps the focus.
  field.dispatchEvent(new FocusEvent("focusin", { bubbles: true }));
  expect(active).toBe(popout);
  // The page's window has the focus again, though no element of it is focused.
  document.dispatchEvent(new FocusEvent("focus"));
  expect(active).toBe(document);

  stopPage();
  stopPopout();
  popout.dispatchEvent(new FocusEvent("focus"));
  field.dispatchEvent(new FocusEvent("focusin", { bubbles: true }));
  expect(active).toBe(document);
});
