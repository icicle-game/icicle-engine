import type { JsonObject, Optional } from "@icicle-engine/core";
import type { IconName, UiNode } from "@icicle-engine/ui";
import type { BuildContext } from "./build-context.ts";
import type { CommandRegistry } from "./commands/registry.ts";
import type { PanelHome } from "./dock/model.ts";
import type { Messages } from "./i18n/en-US/index.ts";

/** What the Editor App asks of each Panel and tells it, the same of every one. */
export interface Panel {
  build(ctx: BuildContext): UiNode;
  /** Its icon buttons on the tab strip while it is the active tab, three at most. */
  actions?(ctx: BuildContext): readonly UiNode[];
  /** Registers its Editor Commands. */
  register?(commands: CommandRegistry): void;
  /**
   * The Editor starts, or another Project, or none, comes in the last one's place: drops what was
   * of the last one at once, then reads what the Project keeps for the Panel.
   */
  opened?(): void | Promise<void>;
  /** Takes the user's `settings.toml`, at start and after each edit of it outside the Editor. */
  configure?(settings: JsonObject): void;
  /**
   * Once a frame while a Project is open: `dt` seconds after the last, at `now` milliseconds of the
   * UI frame clock.
   */
  frame?(dt: number, now: number): void;
}

export type PanelId =
  | "hierarchy"
  | "viewport"
  | "game"
  | "inspector"
  | "assets"
  | "console"
  | "timeline"
  | "vfx-graph"
  | "profiler"
  | "theme-editor"
  | "field-gallery";

/** A dockable Panel: what its tab shows, where it opens and how small it gets. */
export interface PanelSpec {
  readonly id: PanelId;
  readonly title: (msg: Messages) => string;
  readonly icon: IconName;
  readonly home: PanelHome;
  readonly closable: boolean;
  /** Logical pixels, width and height, its content needs. */
  readonly min: readonly [number, number];
  /** Content drawn straight on the window color as a rounded picture, with no island body. */
  readonly bare?: Optional<boolean>;
  /** Whether it follows the Play App, which its tab shows with a dot in the Play color. */
  readonly followsPlay?: Optional<boolean>;
}

/** The App the Editor edits. */
export const EDITED_APP = "main";

/** Every Panel, in the order of their Ctrl+1 … Ctrl+9 Shortcuts. */
export const PANELS: readonly PanelSpec[] = [
  {
    id: "hierarchy",
    title: (m) => m.panels.hierarchy,
    icon: "hierarchy",
    home: "left",
    closable: true,
    min: [200, 160],
    followsPlay: true,
  },
  {
    id: "viewport",
    title: (m) => m.panels.viewport,
    icon: "viewport",
    home: "center",
    closable: false,
    min: [320, 200],
    bare: true,
  },
  {
    id: "game",
    title: (m) => m.panels.game,
    icon: "game",
    home: "center",
    closable: true,
    min: [320, 200],
    bare: true,
  },
  {
    id: "inspector",
    title: (m) => m.panels.inspector,
    icon: "inspector",
    home: "right",
    closable: true,
    min: [260, 160],
    followsPlay: true,
  },
  {
    id: "assets",
    title: (m) => m.panels.assets,
    icon: "folder",
    home: "bottom",
    closable: true,
    min: [320, 120],
  },
  {
    id: "console",
    title: (m) => m.panels.console,
    icon: "console",
    home: "bottom",
    closable: true,
    min: [280, 100],
  },
  {
    id: "timeline",
    title: (m) => m.panels.timeline,
    icon: "animation",
    home: "bottom",
    closable: true,
    min: [480, 140],
  },
  {
    id: "vfx-graph",
    title: (m) => m.panels.vfxGraph,
    icon: "vfx",
    home: "bottom",
    closable: true,
    min: [480, 240],
  },
  {
    id: "profiler",
    title: (m) => m.panels.profiler,
    icon: "profiler",
    home: "bottom",
    closable: true,
    min: [360, 140],
    followsPlay: true,
  },
  {
    id: "theme-editor",
    title: (m) => m.panels.themeEditor,
    icon: "theme-editor",
    home: "right",
    closable: true,
    min: [300, 240],
  },
  /** Every Inspector field in every state, for visual review. */
  {
    id: "field-gallery",
    title: (m) => m.panels.fieldGallery,
    icon: "inspector",
    home: "center",
    closable: true,
    min: [320, 200],
  },
];
