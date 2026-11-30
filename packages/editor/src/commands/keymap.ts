import type { JsonObject, Optional } from "@icicle-engine/core";
import { type ContextKeys, parseWhen, type When } from "./when.ts";

const KEY_NAMES = [
  ..."ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789",
  ...Array.from({ length: 24 }, (_, i) => `F${i + 1}`),
  ...["Enter", "Escape", "Space", "Tab", "Backspace", "Delete", "Insert", "Home", "End"],
  ...["PageUp", "PageDown", "Up", "Down", "Left", "Right", "ContextMenu"],
  ...Array.from({ length: 10 }, (_, i) => `Numpad${i}`),
  ...["NumpadAdd", "NumpadSubtract", "NumpadDecimal"],
  ..."=-[];',./\\`",
];
const keyByLower = new Map(KEY_NAMES.map((k) => [k.toLowerCase(), k]));
const MODIFIERS = ["Ctrl", "Alt", "Shift", "Meta"];

/**
 * A Shortcut in its canonical spelling, `[Ctrl+][Alt+][Shift+][Meta+]<Key>` or a lone `Alt`, from
 * one written in any case and modifier order; nothing when it is not a Shortcut.
 */
export function parseChord(text: string): Optional<string> {
  const parts = text.split("+");
  // `Ctrl++` has no `+` key; a trailing empty part is malformed.
  if (parts.some((p) => p === "")) return undefined;
  if (parts.length === 1 && parts[0]?.toLowerCase() === "alt") return "Alt";
  const key = keyByLower.get((parts.pop() as string).toLowerCase());
  if (key === undefined) return undefined;
  const held = new Set<string>();
  for (const part of parts) {
    const modifier = MODIFIERS.find((m) => m.toLowerCase() === part.toLowerCase());
    if (modifier === undefined || held.has(modifier)) return undefined;
    held.add(modifier);
  }
  return [...MODIFIERS.filter((m) => held.has(m)), key].join("+");
}

/** A default binding: the Shortcuts and the When Clause a command takes unless it gives its own. */
export interface DefaultBinding {
  readonly keys: readonly string[];
  readonly when?: Optional<string>;
  /** Whether a held key's repeats run it again. */
  readonly repeat?: Optional<boolean>;
}

const ENTITY = "focusedPanel == 'viewport' || focusedPanel == 'hierarchy'";
const VIEWPORT = "focusedPanel == 'viewport' && !flying";
const panel = (id: string) => `focusedPanel == '${id}'`;
const PANELS = [
  "hierarchy",
  "viewport",
  "game",
  "inspector",
  "assets",
  "console",
  "timeline",
  "vfx-graph",
  "theme-editor",
];

/** The default Keymap, by Editor Command id. */
export const DEFAULT_KEYMAP: Readonly<Record<string, DefaultBinding>> = {
  // Global.
  "palette.open": { keys: ["Ctrl+K", "Ctrl+Shift+P"] },
  "assets.quick-open": { keys: ["Ctrl+P"], when: "projectOpen" },
  "menu.open": { keys: ["Alt", "F10"] },
  "settings.open": { keys: ["Ctrl+,"] },
  "keymap.open": { keys: ["F1"] },
  "app.quit": { keys: ["Ctrl+Q"] },
  "project.open": { keys: ["Ctrl+O"] },
  "scene.save": { keys: ["Ctrl+S"], when: "sceneOpen" },
  "scene.save-as": { keys: ["Ctrl+Shift+S"], when: "sceneOpen" },
  "edit.undo": { keys: ["Ctrl+Z"], when: "!textInputFocus", repeat: true },
  "edit.redo": { keys: ["Ctrl+Shift+Z", "Ctrl+Y"], when: "!textInputFocus", repeat: true },
  "play.toggle": { keys: ["F5"] },
  "play.pause": { keys: ["F7"] },
  "play.step": { keys: ["F8"], repeat: true },
  "entity.create-empty": { keys: ["Ctrl+N"], when: "sceneOpen" },
  "view.zoom-in": { keys: ["Ctrl+=", "Ctrl+Shift+=", "Ctrl+NumpadAdd"] },
  "view.zoom-out": { keys: ["Ctrl+-", "Ctrl+NumpadSubtract"] },
  "view.zoom-reset": { keys: ["Ctrl+0"] },
  "window.toggle-fullscreen": { keys: ["F11"] },
  "dock.toggle-maximize": { keys: ["Shift+Space"], when: "!textInputFocus" },
  "dock.close-tab": { keys: ["Ctrl+W"] },
  "dock.next-tab": { keys: ["Ctrl+PageDown", "Ctrl+Tab"] },
  "dock.previous-tab": { keys: ["Ctrl+PageUp", "Ctrl+Shift+Tab"] },
  "panel.focus-next": { keys: ["F6"] },
  "panel.focus-previous": { keys: ["Shift+F6"] },
  ...Object.fromEntries(PANELS.map((id, i) => [`panel.focus.${id}`, { keys: [`Ctrl+${i + 1}`] }])),
  // Entities, in the Viewport and the Hierarchy.
  "entity.delete": { keys: ["Delete"], when: ENTITY },
  "entity.duplicate": { keys: ["Ctrl+D"], when: ENTITY },
  "entity.copy": { keys: ["Ctrl+C"], when: ENTITY },
  "entity.paste": { keys: ["Ctrl+V"], when: ENTITY },
  "entity.rename": { keys: ["F2"], when: ENTITY },
  "entity.create-child": { keys: ["Ctrl+Shift+N"], when: `(${ENTITY}) && selectionCount > 0` },
  "entity.group": { keys: ["Ctrl+G"], when: ENTITY },
  "entity.move-up": { keys: ["Alt+Up"], when: ENTITY, repeat: true },
  "entity.move-down": { keys: ["Alt+Down"], when: ENTITY, repeat: true },
  "selection.all": { keys: ["Ctrl+A"], when: ENTITY },
  "selection.invert": { keys: ["Ctrl+I"], when: ENTITY },
  "selection.none": { keys: ["Alt+A", "Escape"], when: ENTITY },
  // The Viewport.
  "tool.select": { keys: ["Q"], when: VIEWPORT },
  "tool.move": { keys: ["W"], when: VIEWPORT },
  "tool.rotate": { keys: ["E"], when: VIEWPORT },
  "tool.scale": { keys: ["R"], when: VIEWPORT },
  "viewport.toggle-space": { keys: ["X"], when: VIEWPORT },
  "viewport.frame-selection": { keys: ["F"], when: `${VIEWPORT} && selectionCount > 0` },
  "viewport.frame-all": { keys: ["Shift+F"], when: VIEWPORT },
  "entity.add-menu": { keys: ["Shift+A"], when: VIEWPORT },
  "viewport.view-top": { keys: ["Numpad7"], when: VIEWPORT },
  "viewport.view-bottom": { keys: ["Ctrl+Numpad7"], when: VIEWPORT },
  "viewport.view-front": { keys: ["Numpad1"], when: VIEWPORT },
  "viewport.view-back": { keys: ["Ctrl+Numpad1"], when: VIEWPORT },
  "viewport.view-right": { keys: ["Numpad3"], when: VIEWPORT },
  "viewport.view-left": { keys: ["Ctrl+Numpad3"], when: VIEWPORT },
  "viewport.toggle-projection": { keys: ["Numpad5"], when: VIEWPORT },
  // Panels.
  "hierarchy.filter": { keys: ["Ctrl+F"], when: panel("hierarchy") },
  "inspector.copy-value": { keys: ["Ctrl+C"], when: panel("inspector") },
  "inspector.paste-value": { keys: ["Ctrl+V"], when: panel("inspector") },
  "assets.open": { keys: ["Enter"], when: panel("assets") },
  "assets.rename": { keys: ["F2"], when: panel("assets") },
  "assets.delete": { keys: ["Delete"], when: panel("assets") },
  "assets.duplicate": { keys: ["Ctrl+D"], when: panel("assets") },
  "assets.copy-path": { keys: ["Ctrl+C"], when: panel("assets") },
  "assets.parent-folder": { keys: ["Alt+Up", "Backspace"], when: panel("assets") },
  "assets.back": { keys: ["Alt+Left"], when: panel("assets") },
  "assets.forward": { keys: ["Alt+Right"], when: panel("assets") },
  "assets.new-folder": { keys: ["Ctrl+Shift+N"], when: panel("assets") },
  "assets.filter": { keys: ["Ctrl+F"], when: panel("assets") },
  "console.filter": { keys: ["Ctrl+F"], when: panel("console") },
  "console.clear": { keys: ["Ctrl+L"], when: panel("console") },
  "console.copy": { keys: ["Ctrl+C"], when: panel("console") },
  "console.select-all": { keys: ["Ctrl+A"], when: `${panel("console")} && !textInputFocus` },
  "timeline.toggle-playback": { keys: ["Space"], when: panel("timeline") },
  "timeline.previous-frame": { keys: ["Left"], when: panel("timeline"), repeat: true },
  "timeline.next-frame": { keys: ["Right"], when: panel("timeline"), repeat: true },
  "timeline.back-ten-frames": { keys: ["Shift+Left"], when: panel("timeline"), repeat: true },
  "timeline.forward-ten-frames": { keys: ["Shift+Right"], when: panel("timeline"), repeat: true },
  "timeline.first-frame": { keys: ["Home"], when: panel("timeline") },
  "timeline.last-frame": { keys: ["End"], when: panel("timeline") },
  "timeline.previous-key": { keys: ["Up"], when: panel("timeline") },
  "timeline.next-key": { keys: ["Down"], when: panel("timeline") },
  "timeline.frame-all": { keys: ["F"], when: panel("timeline") },
  "timeline.delete-keys": { keys: ["Delete"], when: panel("timeline") },
  "vfx.add-node": { keys: ["Tab"], when: panel("vfx-graph") },
  "vfx.delete": { keys: ["Delete"], when: panel("vfx-graph") },
  "vfx.frame-all": { keys: ["F"], when: panel("vfx-graph") },
};

/** The Panels a When Clause names as `focusedPanel == '…'`; none for a global binding. */
const panelsOf = (when: Optional<string>): string[] =>
  [...(when ?? "").matchAll(/focusedPanel\s*==\s*'([^']*)'/g)].map((m) => m[1] as string);

/** A command's Shortcuts and When Clause as they are in effect. */
export interface Binding {
  readonly id: string;
  readonly keys: readonly string[];
  readonly when?: Optional<string>;
}

/**
 * Pairs of commands on the same Shortcut whose When Clauses can both hold: both global, or both
 * naming the same focused Panel.
 */
export function keymapConflicts(
  bindings: readonly Binding[],
): { readonly chord: string; readonly ids: readonly [string, string] }[] {
  const byChord = new Map<string, Binding[]>();
  for (const b of bindings) {
    for (const chord of b.keys) byChord.set(chord, [...(byChord.get(chord) ?? []), b]);
  }
  const conflicts: { chord: string; ids: [string, string] }[] = [];
  for (const [chord, on] of byChord) {
    on.forEach((a, i) => {
      for (const b of on.slice(i + 1)) {
        const [pa, pb] = [panelsOf(a.when), panelsOf(b.when)];
        const both = pa.length === 0 ? pb.length === 0 : pa.some((p) => pb.includes(p));
        if (both) conflicts.push({ chord, ids: [a.id, b.id] });
      }
    });
  }
  return conflicts;
}

/** What is wrong with an entry of `keymap.toml`; the entry is left out. */
export type KeymapProblem =
  | { readonly kind: "unknown-command"; readonly id: string }
  | { readonly kind: "bad-shortcut"; readonly id: string; readonly chord: string };

/**
 * The user's bindings from `keymap.toml`'s `[bindings]`: each replaces a command's Shortcuts
 * whole, `[]` unbinding it. An unknown command is left out, and so is a Shortcut that does not
 * parse.
 */
export function readKeymap(
  doc: JsonObject,
  isCommand: (id: string) => boolean,
): { bindings: Record<string, string[]>; problems: KeymapProblem[] } {
  const table = doc.bindings;
  const bindings: Record<string, string[]> = {};
  const problems: KeymapProblem[] = [];
  if (typeof table !== "object" || table === null || Array.isArray(table)) {
    return { bindings, problems };
  }
  for (const [id, value] of Object.entries(table)) {
    if (!isCommand(id)) {
      problems.push({ kind: "unknown-command", id });
      continue;
    }
    if (!Array.isArray(value)) {
      problems.push({ kind: "bad-shortcut", id, chord: String(value) });
      continue;
    }
    const keys: string[] = [];
    for (const written of value) {
      const chord = typeof written === "string" ? parseChord(written) : undefined;
      if (chord === undefined) problems.push({ kind: "bad-shortcut", id, chord: String(written) });
      else keys.push(chord);
    }
    if (keys.length > 0 || value.length === 0) bindings[id] = keys;
  }
  return { bindings, problems };
}

const parsed = new Map<string, When>();
/** Whether `when` holds for `keys`; parsed once per clause. */
export function holds(when: Optional<string>, keys: ContextKeys): boolean {
  if (when === undefined) return true;
  let test = parsed.get(when);
  if (!test) {
    test = parseWhen(when);
    parsed.set(when, test);
  }
  return test(keys);
}

/**
 * The command `chord` runs in one stage of key dispatch: the Panel stage takes the bindings whose
 * When Clause reads `focusedPanel`, the global stage the rest. A user binding comes before a
 * default one, then registration order. Nothing while the Game App has the input.
 */
export function resolveShortcut(
  bindings: readonly (Binding & { readonly user: boolean })[],
  chord: string,
  keys: ContextKeys,
  panelStage: boolean,
): Optional<string> {
  if (keys.inputToGame === true) return undefined;
  const candidates = bindings.filter(
    (b) =>
      b.keys.includes(chord) &&
      (b.when?.includes("focusedPanel") ?? false) === panelStage &&
      holds(b.when, keys),
  );
  return (candidates.find((b) => b.user) ?? candidates[0])?.id;
}
