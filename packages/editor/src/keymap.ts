/**
 * Key chords of Editor Commands: written `Mod+Alt+Shift+K`, where `Mod` is ⌘ on macOS and Ctrl
 * elsewhere; elsewhere `Ctrl` is `Mod` too, and on macOS it is the Control key.
 */
import type { Optional } from "@icicle-engine/core/protocol-client";
import type { CommandId, EditorCommand, EditorCommands } from "./editor-commands.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { m } from "./i18n/i18n.ts";
import type { PanelId } from "./layout.ts";
import { type State, state } from "./state.ts";
import type { UserFiles } from "./user-files.ts";

/** Where a key binding fires: anywhere, outside text entry, or with focus inside one of these panels. */
export type KeyScope = "global" | "editor" | readonly PanelId[];

const modifierOrder = ["Mod", "Ctrl", "Meta", "Alt", "Shift"];

/** The chord with its modifiers in one order and a letter key upper case. */
export function normalize(chord: string, mac: boolean): string {
  const parts = chord.split("+");
  const key = parts.pop() as string;
  const mods = new Set(parts.map((p) => (!mac && p === "Ctrl" ? "Mod" : p)));
  return [
    ...modifierOrder.filter((m) => mods.has(m)),
    key.length === 1 ? key.toUpperCase() : key,
  ].join("+");
}

const modifierKeys = new Set(["Shift", "Control", "Alt", "Meta"]);

type KeyPress = Pick<KeyboardEvent, "key" | "code" | "ctrlKey" | "metaKey" | "altKey" | "shiftKey">;

/**
 * The chord a key press makes, none for a modifier alone. The key is the character the key is
 * labelled with where that is a Latin letter or a digit, else its place on a US keyboard where it
 * has a letter or digit there (other alphabets, Option on macOS, Shift with a digit).
 */
export function chordOf(e: KeyPress, mac: boolean): Optional<string> {
  if (modifierKeys.has(e.key)) return undefined;
  const place = /^(?:Key|Digit)(.)$/.exec(e.code)?.[1];
  const key = /^[a-z0-9]$/i.test(e.key)
    ? e.key.toUpperCase()
    : (place ?? (e.key === " " ? "Space" : e.key));
  const mods = [
    (mac ? e.metaKey : e.ctrlKey) && "Mod",
    mac && e.ctrlKey && "Ctrl",
    !mac && e.metaKey && "Meta",
    e.altKey && "Alt",
    e.shiftKey && "Shift",
  ].filter((m) => m !== false);
  return [...mods, key].join("+");
}

const macSymbols: Readonly<Record<string, string>> = {
  Ctrl: "⌃",
  Alt: "⌥",
  Shift: "⇧",
  Mod: "⌘",
  Delete: "⌦",
  Backspace: "⌫",
};
const macOrder = ["Ctrl", "Alt", "Shift", "Mod"];

/** Each by its own selector, so the unused-message test sees every key read. */
const keyNames: Readonly<Record<string, (msg: Messages) => string>> = {
  Mod: (msg) => msg.keys.ctrl,
  Alt: (msg) => msg.keys.alt,
  Shift: (msg) => msg.keys.shift,
  Delete: (msg) => msg.keys.delete,
  Backspace: (msg) => msg.keys.backspace,
};

/** The chord as the Editor shows it: macOS symbols, or elsewhere key names joined by `+`. */
export function formatChord(chord: string, mac: boolean, msg: Messages): string {
  const parts = normalize(chord, mac).split("+");
  const key = parts.pop() as string;
  if (mac)
    return [...macOrder.filter((m) => parts.includes(m)), key]
      .map((p) => macSymbols[p] ?? p)
      .join("");
  return [...parts, key].map((p) => keyNames[p]?.(msg) ?? p).join("+");
}

/** The chord as `aria-keyshortcuts` writes it. */
export function ariaChord(chord: string, mac: boolean): string {
  return normalize(chord, mac)
    .split("+")
    .map((p) => (p === "Mod" ? (mac ? "Meta" : "Control") : p === "Ctrl" ? "Control" : p))
    .join("+");
}

/** The user's chords of the commands they rebound, which replace those commands' defaults whole. */
export type KeyOverrides = Readonly<Partial<Record<CommandId, readonly string[]>>>;

/** The command's chords on the platform, the one shown first: the user's where they set them, else the defaults. */
export const chordsOf = (c: EditorCommand, mac: boolean, overrides?: KeyOverrides): string[] =>
  (overrides?.[c.id] ?? (mac ? (c.mac ?? c.keys) : c.keys) ?? []).map((k) => normalize(k, mac));

/** Whether `chord` has known modifiers, none twice, and a key that is no modifier. */
function isChord(chord: string, mac: boolean): boolean {
  const parts = chord.split("+");
  const key = parts.pop() as string;
  const mods = parts.map((p) => (!mac && p === "Ctrl" ? "Mod" : p));
  return (
    key !== "" &&
    !modifierOrder.includes(key) &&
    mods.every((p) => modifierOrder.includes(p)) &&
    new Set(mods).size === mods.length
  );
}

/** The overrides in keymap.toml's table, and the entries left out as not chords. */
export function parseKeymap(
  doc: Record<string, unknown>,
  mac: boolean,
): { overrides: KeyOverrides; invalid: string[] } {
  const overrides: Record<string, string[]> = {};
  const invalid: string[] = [];
  const bindings = doc.bindings;
  if (typeof bindings !== "object" || bindings === null) return { overrides, invalid };
  for (const [id, value] of Object.entries(bindings)) {
    if (!Array.isArray(value)) {
      invalid.push(String(value));
      continue;
    }
    const chords = value.filter((c) => typeof c === "string" && isChord(c, mac)) as string[];
    invalid.push(...value.filter((c) => !chords.includes(c)).map(String));
    // A list whose every chord was left out keeps the defaults rather than unbinding the command.
    if (chords.length > 0 || value.length === 0)
      overrides[id] = chords.map((c) => normalize(c, mac));
  }
  return { overrides, invalid };
}

/** The user's overrides from keymap.toml, reporting once the entries left out as not chords. */
export async function readKeymap(
  files: UserFiles,
  mac: boolean,
  report: (e: Error) => void,
): Promise<KeyOverrides> {
  const { overrides, invalid } = parseKeymap(await files.read("keymap.toml"), mac);
  if (invalid.length > 0) report(new Error(m().keymap.invalidEntries({ count: invalid.length })));
  return overrides;
}

/** The user's chords as keymap.toml has them, and changes to them, each written back to it. */
export interface UserKeymap {
  /** The defaults until keymap.toml is read. */
  readonly overrides: State<KeyOverrides>;
  /** Gives each command these chords, or with none its defaults again; shown at once. */
  set(changes: Partial<Record<CommandId, Optional<readonly string[]>>>): Promise<void>;
  /** Gives every command its defaults again. */
  resetAll(): Promise<void>;
}

/** The user's keymap in keymap.toml, which keeps the entries of ids no command has. */
export function userKeymap(files: UserFiles, mac: boolean, report: (e: Error) => void): UserKeymap {
  const overrides = state<KeyOverrides>({});
  let edits = 0;
  // A change made before the file is read has read it again itself.
  void readKeymap(files, mac, report).then((read) => {
    if (edits === 0) overrides.set(read);
  });
  async function edit(change: (bindings: Record<string, unknown>) => void): Promise<void> {
    const mine = ++edits;
    const shown: Record<string, unknown> = { ...overrides.get() };
    change(shown);
    overrides.set(shown as KeyOverrides);
    let written: Optional<KeyOverrides>;
    await files.update("keymap.toml", (doc) => {
      const bindings =
        typeof doc.bindings === "object" && doc.bindings !== null ? doc.bindings : {};
      change(bindings as Record<string, unknown>);
      if (Object.keys(bindings).length > 0) doc.bindings = bindings;
      else delete doc.bindings;
      written = parseKeymap(doc, mac).overrides;
    });
    if (written && mine === edits) overrides.set(written);
  }
  return {
    overrides,
    set: (changes) =>
      edit((bindings) => {
        for (const [id, chords] of Object.entries(changes)) {
          if (chords === undefined) delete bindings[id];
          else bindings[id] = [...chords];
        }
      }),
    resetAll: () =>
      edit((bindings) => {
        for (const id of Object.keys(bindings)) delete bindings[id];
      }),
  };
}

/** Whether `chord` may be bound in `scope`: a global command needs Mod, Ctrl, Alt or Meta, or a key F1–F24. */
export function bindable(chord: string, scope: KeyScope): boolean {
  if (scope !== "global") return true;
  const parts = chord.split("+");
  const key = parts.pop() as string;
  return parts.some((p) => p !== "Shift") || /^F(?:[1-9]|1\d|2[0-4])$/.test(key);
}

const overlap = (a: KeyScope = "editor", b: KeyScope = "editor") =>
  a === "global" ||
  b === "global" ||
  a === "editor" ||
  b === "editor" ||
  a.some((p) => b.includes(p));

/** Every two commands that bind one chord in overlapping scopes. */
export function conflicts(
  list: readonly EditorCommand[],
  mac: boolean,
  overrides: KeyOverrides = {},
): { chord: string; ids: [string, string] }[] {
  const found: { chord: string; ids: [string, string] }[] = [];
  for (const [i, a] of list.entries()) {
    for (const b of list.slice(i + 1)) {
      if (!overlap(a.scope, b.scope)) continue;
      for (const chord of chordsOf(a, mac, overrides)) {
        if (chordsOf(b, mac, overrides).includes(chord)) found.push({ chord, ids: [a.id, b.id] });
      }
    }
  }
  return found;
}

/** The other commands that bind `chord` in a scope overlapping `id`'s. */
export function clashes(
  list: readonly EditorCommand[],
  mac: boolean,
  overrides: KeyOverrides,
  id: CommandId,
  chord: string,
): EditorCommand[] {
  const scope = list.find((c) => c.id === id)?.scope;
  const wanted = normalize(chord, mac);
  return list.filter(
    (c) => c.id !== id && overlap(scope, c.scope) && chordsOf(c, mac, overrides).includes(wanted),
  );
}

const textEntry =
  "input:not([type=button],[type=checkbox],[type=radio],[type=range],[type=color],[type=submit],[type=reset]), textarea, select, [contenteditable]:not([contenteditable=false])";
/** Where keys belong to the element: text entry, and widgets that move by keys of their own. */
const editing = `${textEntry}, [role=menu], [role=menubar], [role=dialog]`;

function scopeMatches(scope: KeyScope, target: Element): boolean {
  if (scope === "global") return true;
  const panel = target.closest<HTMLElement>("[data-panel]")?.dataset.panel as Optional<PanelId>;
  // The Game view's keys are the Game's.
  if (target.closest(editing) || panel === "game") return false;
  if (scope === "editor") return true;
  return panel !== undefined && scope.includes(panel);
}

/**
 * Runs the command whose chord a key press on `doc` makes: the first in the list that is visible
 * and whose scope holds the focus; with the focus in the Game view, only a global one. A disabled one takes the key and runs nothing. A global one
 * first commits a text field with the focus by taking the focus from it and giving it back. Key presses handled already, held
 * down or composing text go by. Returns a function that detaches it.
 */
export function attachKeymap(doc: Document, commands: EditorCommands, mac: boolean): () => void {
  const listener = (e: KeyboardEvent) => {
    if (e.defaultPrevented || e.isComposing || e.repeat) return;
    const chord = chordOf(e, mac);
    const target = e.target as Element;
    const found =
      chord &&
      commands.list.find(
        (c) =>
          (c.visible?.() ?? true) &&
          commands.chords(c.id).includes(chord) &&
          scopeMatches(c.scope ?? "editor", target),
      );
    if (!found) return;
    e.preventDefault();
    if (!(found.enabled?.() ?? true)) return;
    if (found.scope === "global" && target.closest(textEntry)) {
      // Leaving commits what is typed; coming back keeps the focus where the user was.
      (target as HTMLElement).blur();
      (target as HTMLElement).focus();
    }
    commands.execute(found.id);
  };
  doc.addEventListener("keydown", listener);
  return () => doc.removeEventListener("keydown", listener);
}

/**
 * Calls `focused` whenever the focus comes to `doc`: to its window, or to an element in it. An
 * element in a popout can be focused while its window has not the focus. Returns a function that
 * stops that.
 */
export function followFocus(doc: Document, focused: () => void): () => void {
  doc.addEventListener("focusin", focused);
  doc.addEventListener("focus", focused);
  return () => {
    doc.removeEventListener("focusin", focused);
    doc.removeEventListener("focus", focused);
  };
}
