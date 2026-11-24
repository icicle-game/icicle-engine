/**
 * The source message catalog, one file per section: `shell` for the Editor around its panels,
 * `dock` for the Dock that holds them, one per Dock panel, named by its panel id, `commands` for
 * Editor Commands, `keys` for shortcuts and `keymap` for the user's own chords. Every other locale's catalog has exactly its shape.
 * Catalog files import nothing but `../format.ts`, so Node and the end-to-end tests load them too.
 */
import { assets } from "./assets.ts";
import { commands } from "./commands.ts";
import { console } from "./console.ts";
import { dock } from "./dock.ts";
import { inspector } from "./inspector.ts";
import { keymap } from "./keymap.ts";
import { keys } from "./keys.ts";
import { profiler } from "./profiler.ts";
import { shell } from "./shell.ts";
import { tree } from "./tree.ts";
import { viewport } from "./viewport.ts";

export const enUS: {
  shell: typeof shell;
  dock: typeof dock;
  tree: typeof tree;
  viewport: typeof viewport;
  inspector: typeof inspector;
  assets: typeof assets;
  console: typeof console;
  profiler: typeof profiler;
  commands: typeof commands;
  keys: typeof keys;
  keymap: typeof keymap;
} = {
  shell,
  dock,
  tree,
  viewport,
  inspector,
  assets,
  console,
  profiler,
  commands,
  keys,
  keymap,
};

export type Messages = typeof enUS;
