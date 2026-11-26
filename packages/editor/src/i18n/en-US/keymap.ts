import { formatters } from "../format.ts";

const { list, plural } = formatters("en-US");

/** The Keymap: the user's own chords for Editor Commands, and the panel that edits them. */
export const keymap = {
  title: "Keyboard Shortcuts",
  search: "Search commands or keys",
  clearSearch: "Clear search",
  scopeGlobal: "Anywhere",
  scopeEditor: "Editor",
  scopePanels: (p: { panels: readonly string[] }): string => `In ${list(p.panels)}`,
  /** Under Undo and Redo, which act on what has the focus. */
  followsFocus: "Acts on the material editor while it has the focus, else on the World",
  add: (p: { title: string }): string => `Add a shortcut for ${p.title}`,
  remove: (p: { chord: string }): string => `Remove ${p.chord}`,
  reset: "Reset",
  resetAll: "Reset All…",
  resetAllConfirm: "Reset every shortcut to its default?",
  recording: "Press a key combination. Esc cancels.",
  /** One of the commands in `conflict`. */
  clashWith: (p: { title: string; scope: string }): string => `“${p.title}” (${p.scope})`,
  conflict: (p: { chord: string; titles: readonly string[] }): string =>
    `${p.chord} is also bound to ${list(p.titles)}.`,
  shadowed: "The command listed later won't run on this key.",
  bindAnyway: "Bind Anyway",
  rebind: "Bind and Remove from Others",
  cancel: "Cancel",
  needsModifier: "A command that works anywhere needs Ctrl, Alt or a function key.",
  modified: "Changed",
  none: "No shortcut",
  invalidEntries: (p: { count: number }): string =>
    plural(p.count, {
      one: "# entry in keymap.toml isn't a key combination and was left out.",
      other: "# entries in keymap.toml aren't key combinations and were left out.",
    }),
};
