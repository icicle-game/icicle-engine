/**
 * The source message catalog, one file per section: `shell` for the Editor around its panels,
 * `dock` for the Dock that holds them, and one per Dock panel, named by its panel id. Every other
 * locale's catalog has exactly its shape.
 * Catalog files import nothing but `../format.ts`, so Node and the end-to-end tests load them too.
 */
import { assets } from "./assets.ts";
import { dock } from "./dock.ts";
import { inspector } from "./inspector.ts";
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
} = { shell, dock, tree, viewport, inspector, assets };

export type Messages = typeof enUS;
