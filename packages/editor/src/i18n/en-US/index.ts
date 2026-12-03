import { assets, assetTypes } from "./assets.ts";
import { commands } from "./commands.ts";
import { common } from "./common.ts";
import { consolePanel } from "./console.ts";
import { descriptions } from "./descriptions.ts";
import { dnd } from "./dnd.ts";
import { dock } from "./dock.ts";
import { fieldGallery, fields } from "./fields.ts";
import { hierarchy } from "./hierarchy.ts";
import { inspector } from "./inspector.ts";
import { menus } from "./menus.ts";
import { categories, palette } from "./palette.ts";
import { panels } from "./panels.ts";
import { profiler } from "./profiler.ts";
import { settings } from "./settings.ts";
import { shell } from "./shell.ts";
import { start } from "./start.ts";
import { themeDiagnostics } from "./theme-diagnostics.ts";
import { themeEditor } from "./theme-editor.ts";
import { timeline } from "./timeline.ts";
import { vfx, vfxNodes, vfxParams, vfxPins } from "./vfx.ts";
import { viewport } from "./viewport.ts";

/** The en-US Message Catalog, the source every other catalog translates. */
export const enUS: {
  readonly shell: typeof shell;
  readonly start: typeof start;
  readonly panels: typeof panels;
  readonly profiler: typeof profiler;
  readonly dock: typeof dock;
  readonly menus: typeof menus;
  readonly commands: typeof commands;
  readonly descriptions: typeof descriptions;
  readonly settings: typeof settings;
  readonly palette: typeof palette;
  readonly categories: typeof categories;
  readonly themeDiagnostics: typeof themeDiagnostics;
  readonly console: typeof consolePanel;
  readonly hierarchy: typeof hierarchy;
  readonly viewport: typeof viewport;
  readonly fields: typeof fields;
  readonly fieldGallery: typeof fieldGallery;
  readonly common: typeof common;
  readonly themeEditor: typeof themeEditor;
  readonly dnd: typeof dnd;
  readonly inspector: typeof inspector;
  readonly timeline: typeof timeline;
  readonly assets: typeof assets;
  readonly assetTypes: typeof assetTypes;
  readonly vfx: typeof vfx;
  readonly vfxNodes: typeof vfxNodes;
  readonly vfxPins: typeof vfxPins;
  readonly vfxParams: typeof vfxParams;
} = {
  shell,
  start,
  panels,
  profiler,
  dock,
  menus,
  commands,
  descriptions,
  settings,
  palette,
  categories,
  themeDiagnostics,
  console: consolePanel,
  hierarchy,
  viewport,
  fields,
  fieldGallery,
  common,
  themeEditor,
  dnd,
  inspector,
  timeline,
  assets,
  assetTypes,
  vfx,
  vfxNodes,
  vfxPins,
  vfxParams,
};

/** Every text the Editor shows, by section and key; each catalog has exactly these keys. */
export type Messages = typeof enUS;
