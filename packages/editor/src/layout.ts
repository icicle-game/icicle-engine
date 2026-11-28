/**
 * The Layout file, `.icicle/editor/layout.toml` in the Project: how the Dock's panels, popout
 * windows among them, were arranged when the Editor last saved it, kept on this machine.
 */
import type { Optional } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import type { SerializedDockview } from "dockview-core";
import { parse, stringify } from "smol-toml";
import { type ConsolePrefs, defaultConsolePrefs } from "./console-log.ts";
import { type Preset, presets } from "./editor-camera.ts";
import { defaultGameSettings, type GameSettings, gameScales } from "./game-view.ts";
import type { Messages } from "./i18n/en-US/index.ts";

/**
 * The Dock's panels by panel id, each the only one of its kind, in the order the View menu lists
 * them and Mod+1… show them, with the title of the command that shows each.
 */
export const panelShowTitles = {
  tree: (msg: Messages): string => msg.commands.viewShowPanelTree,
  viewport: (msg: Messages): string => msg.commands.viewShowPanelViewport,
  inspector: (msg: Messages): string => msg.commands.viewShowPanelInspector,
  assets: (msg: Messages): string => msg.commands.viewShowPanelAssets,
  console: (msg: Messages): string => msg.commands.viewShowPanelConsole,
  game: (msg: Messages): string => msg.commands.viewShowPanelGame,
  profiler: (msg: Messages): string => msg.commands.viewShowPanelProfiler,
  timeline: (msg: Messages): string => msg.commands.viewShowPanelTimeline,
  vfx: (msg: Messages): string => msg.commands.viewShowPanelVfx,
  keymap: (msg: Messages): string => msg.commands.viewShowPanelKeymap,
};

export type PanelId = keyof typeof panelShowTitles;

export const panelIds = Object.keys(panelShowTitles) as PanelId[];

/** A panel the Dock can hold. */
export interface PanelDef {
  /** Both its panel id and its dockview component's name. */
  readonly id: PanelId;
  readonly title: (msg: Messages) => string;
  readonly view: () => JSX.Element;
  /** What its Dock group's header holds while it is the group's active panel. */
  readonly actions?: Optional<() => JSX.Element>;
  readonly closable: boolean;
  /** For a panel holding an App's canvas, which must stay in the page while hidden. */
  readonly renderer?: "always";
  /** CSS px. */
  readonly minWidth: number;
  readonly minHeight: number;
  /**
   * Where it opens, in the default Layout and when opened again: beside, or among the tabs of,
   * the first of `near` that is open, the viewport when none is, though among the viewport's tabs
   * only where `near` names it: below it instead. On the Dock's own edge with no `near`. `size` is its width
   * or height across that split, in CSS px.
   */
  readonly home: {
    readonly near: readonly PanelId[];
    readonly direction: "within" | "left" | "right" | "above" | "below";
    readonly size?: number;
  };
  /** Whether the default Layout has it. */
  readonly defaultOpen: boolean;
}

/**
 * The Editor's panels with their views and header actions, in the order the default Layout adds
 * them: the Game view among the viewport's tabs, entities left of them and assets under both with
 * the console and the timeline among their tabs, the inspector the Dock's whole height on the right.
 * The profiler opens among the console's tabs once asked for.
 */
export function editorPanels(
  views: Readonly<Record<PanelId, () => JSX.Element>> & {
    readonly treeActions?: () => JSX.Element;
    readonly viewportActions?: () => JSX.Element;
    readonly gameActions?: () => JSX.Element;
    readonly assetsActions?: () => JSX.Element;
    readonly consoleActions?: () => JSX.Element;
    readonly keymapActions?: () => JSX.Element;
    readonly profilerActions?: () => JSX.Element;
  },
): PanelDef[] {
  return [
    {
      id: "viewport",
      title: (msg) => msg.viewport.title,
      view: views.viewport,
      actions: views.viewportActions,
      closable: false,
      renderer: "always",
      minWidth: 320,
      minHeight: 200,
      home: { near: [], direction: "right" },
      defaultOpen: true,
    },
    {
      id: "game",
      title: (msg) => msg.game.title,
      view: views.game,
      actions: views.gameActions,
      closable: true,
      renderer: "always",
      minWidth: 240,
      minHeight: 160,
      home: { near: ["viewport"], direction: "within" },
      defaultOpen: true,
    },
    {
      id: "assets",
      title: (msg) => msg.assets.title,
      view: views.assets,
      actions: views.assetsActions,
      closable: true,
      minWidth: 160,
      minHeight: 120,
      home: { near: ["viewport"], direction: "below", size: 220 },
      defaultOpen: true,
    },
    {
      id: "tree",
      title: (msg) => msg.tree.title,
      view: views.tree,
      actions: views.treeActions,
      closable: true,
      minWidth: 160,
      minHeight: 96,
      home: { near: ["viewport"], direction: "left", size: 240 },
      defaultOpen: true,
    },
    {
      id: "inspector",
      title: (msg) => msg.inspector.title,
      view: views.inspector,
      closable: true,
      minWidth: 260,
      minHeight: 96,
      home: { near: [], direction: "right", size: 320 },
      defaultOpen: true,
    },
    {
      id: "console",
      title: (msg) => msg.console.title,
      view: views.console,
      actions: views.consoleActions,
      closable: true,
      minWidth: 160,
      minHeight: 120,
      home: { near: ["assets"], direction: "within", size: 220 },
      defaultOpen: true,
    },
    {
      id: "profiler",
      title: (msg) => msg.profiler.title,
      view: views.profiler,
      actions: views.profilerActions,
      closable: true,
      minWidth: 320,
      minHeight: 160,
      home: { near: ["console", "assets"], direction: "within" },
      defaultOpen: false,
    },
    {
      id: "timeline",
      title: (msg) => msg.timeline.title,
      view: views.timeline,
      closable: true,
      minWidth: 320,
      minHeight: 120,
      home: { near: ["console", "assets"], direction: "within", size: 220 },
      defaultOpen: true,
    },
    {
      id: "vfx",
      title: (msg) => msg.vfx.title,
      view: views.vfx,
      closable: true,
      minWidth: 420,
      minHeight: 240,
      home: { near: ["viewport", "assets"], direction: "below", size: 320 },
      defaultOpen: false,
    },
    {
      id: "keymap",
      title: (msg) => msg.keymap.title,
      view: views.keymap,
      actions: views.keymapActions,
      closable: true,
      minWidth: 260,
      minHeight: 120,
      home: { near: ["inspector"], direction: "within" },
      defaultOpen: false,
    },
  ];
}

/** A Layout the Editor comes with, which the user's own named Layouts never replace. */
export interface LayoutPreset {
  readonly id: string;
  readonly title: (msg: Messages) => string;
  /** Which panels it opens, each at its `home`, as the default Layout does. */
  readonly open: (panel: PanelDef) => boolean;
  /** The panel shown in its group, instead of the one added first to it. */
  readonly show?: PanelId;
}

/** The first is the default Layout. */
export const layoutPresets: readonly LayoutPreset[] = [
  { id: "default", title: (msg) => msg.dock.presetDefault, open: (p) => p.defaultOpen },
  {
    id: "profiling",
    title: (msg) => msg.dock.presetProfiling,
    open: (p) => p.defaultOpen || p.id === "profiler",
    show: "profiler",
  },
  {
    id: "animation",
    title: (msg) => msg.dock.presetAnimation,
    open: (p) => p.defaultOpen,
    show: "timeline",
  },
];

/**
 * The file's format; a version that differs makes the Editor show the default Layout. It goes up
 * when a panel is removed or renamed or dockview changes what it serializes, not for a new panel.
 */
export const LAYOUT_VERSION = 2;

/** How many cells the viewport panel is split into. */
export type Split = 1 | 2 | 4;

export const splits: readonly Split[] = [1, 2, 4];

/**
 * The viewport panel's split, its focused cell, which viewport commands act on, and each cell's
 * camera preset.
 */
export interface ViewportLayout {
  readonly split: Split;
  /** 0 to 3: cell 0 is top left, 1 right of it, 2 and 3 below them. */
  readonly focused: number;
  /** One for each cell, in cell order. */
  readonly presets: readonly Preset[];
}

export const defaultViewportLayout: ViewportLayout = {
  split: 1,
  focused: 0,
  presets: ["perspective", "top", "front", "right"],
};

/** The cells a split shows: one cell maximizes the focused one. */
export const shownCells = ({
  split,
  focused,
}: Pick<ViewportLayout, "split" | "focused">): number[] =>
  split === 1 ? [focused] : split === 2 ? [0, 1] : [0, 1, 2, 3];

/** The layout split into `split` cells, the first focused where the focused one is not shown. */
export function splitTo(layout: ViewportLayout, split: Split): ViewportLayout {
  const next = { ...layout, split };
  return shownCells(next).includes(layout.focused) ? next : { ...next, focused: 0 };
}

function parseViewportLayout(value: unknown): ViewportLayout {
  const layout = (value ?? {}) as ViewportLayout;
  const valid =
    splits.includes(layout.split) &&
    [0, 1, 2, 3].includes(layout.focused) &&
    shownCells(layout).includes(layout.focused);
  if (!valid) return defaultViewportLayout;
  const cellPresets =
    Array.isArray(layout.presets) &&
    layout.presets.length === 4 &&
    layout.presets.every((p) => presets.includes(p))
      ? layout.presets
      : defaultViewportLayout.presets;
  return { split: layout.split, focused: layout.focused, presets: cellPresets };
}

function parseConsolePrefs(value: unknown): ConsolePrefs {
  const prefs = (value ?? {}) as ConsolePrefs;
  const levels = (prefs.levels ?? {}) as Record<string, unknown>;
  const valid =
    ["debug", "info", "warn", "error"].every((level) => typeof levels[level] === "boolean") &&
    typeof prefs.collapse === "boolean" &&
    typeof prefs.clearOnPlay === "boolean";
  if (!valid) return defaultConsolePrefs;
  const { debug, info, warn, error } = prefs.levels;
  return {
    levels: { debug, info, warn, error },
    collapse: prefs.collapse,
    clearOnPlay: prefs.clearOnPlay,
  };
}

function parseGameSettings(value: unknown): GameSettings {
  const settings = (value ?? {}) as GameSettings;
  const parts = /^(?:free|(\d{1,5})[:x](\d{1,5}))$/.exec(String(settings.size));
  const valid =
    typeof settings.size === "string" &&
    parts !== null &&
    (parts[1] === undefined || (Number(parts[1]) >= 1 && Number(parts[2]) >= 1)) &&
    gameScales.includes(settings.scale);
  return valid ? { size: settings.size, scale: settings.scale } : defaultGameSettings;
}

export interface LayoutFile {
  readonly version: number;
  /** Every panel the Editor had when it saved, open or not: one missing from it is new since. */
  readonly panels: readonly string[];
  /** dockview's own `toJSON()`, as it gave it. */
  readonly dock: SerializedDockview;
  /** Optional in the file: one missing or not valid reads as the default. */
  readonly viewport: ViewportLayout;
  /** Optional in the file, like `viewport`. */
  readonly console: ConsolePrefs;
  /** Optional in the file, like `viewport`. */
  readonly game: GameSettings;
}

/** Where the Layout file is read and written: the Project, through the page that starts the Editor. */
export interface LayoutStore {
  /** The file's text, none where there is no file. */
  load(): Promise<Optional<string>>;
  save(text: string): Promise<void>;
}

export function serializeLayout(
  panels: readonly string[],
  dock: SerializedDockview,
  viewport: ViewportLayout = defaultViewportLayout,
  console: ConsolePrefs = defaultConsolePrefs,
  game: GameSettings = defaultGameSettings,
): string {
  const file: LayoutFile = { version: LAYOUT_VERSION, panels, dock, viewport, console, game };
  return stringify(file);
}

/**
 * The Layout in `text`, or none where it cannot be restored as written: not TOML, another version,
 * a panel the Editor does not have, or no viewport.
 */
export function parseLayout(text: string, panelIds: readonly string[]): Optional<LayoutFile> {
  let file: Partial<LayoutFile>;
  try {
    file = parse(text) as Partial<LayoutFile>;
  } catch {
    return undefined;
  }
  if (file.version !== LAYOUT_VERSION || !Array.isArray(file.panels)) return undefined;
  const panels = file.dock?.panels;
  if (typeof panels !== "object" || panels === null || !("viewport" in panels)) return undefined;
  const known = Object.entries(panels).every(
    ([id, panel]) => panelIds.includes(id) && panel.contentComponent === id,
  );
  if (!known) return undefined;
  const dock = file.dock as SerializedDockview;
  const viewport = parseViewportLayout(file.viewport);
  const console = parseConsolePrefs(file.console);
  const game = parseGameSettings(file.game);
  return { version: LAYOUT_VERSION, panels: file.panels, dock, viewport, console, game };
}
