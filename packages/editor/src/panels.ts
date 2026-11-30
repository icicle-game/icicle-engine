import type { Optional } from "@icicle-engine/core";
import type { IconName, UiNode } from "@icicle-engine/ui";
import type { BuildContext } from "./build-context.ts";
import type { PanelHome } from "./dock/model.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import type { EditorState } from "./protocol.ts";

/** A dockable Panel: what its tab shows, where it opens, how small it gets and its content. */
export interface PanelSpec {
  readonly id: string;
  readonly title: (msg: Messages) => string;
  readonly icon: IconName;
  readonly home: PanelHome;
  readonly closable: boolean;
  /** Logical pixels, width and height, its content needs. */
  readonly min: readonly [number, number];
  /** Content drawn straight on the window color as a rounded picture, with no island body. */
  readonly bare?: Optional<boolean>;
  /** The content; a placeholder until the Panel is built. */
  readonly build?: Optional<(ctx: BuildContext) => UiNode>;
  /** Its icon buttons on the tab strip while it is the active tab, three at most. */
  readonly actions?: Optional<(ctx: BuildContext) => readonly UiNode[]>;
  /**
   * The Play state when the Panel follows the Play App, which its tab shows with a dot in the
   * Play color while playing.
   */
  readonly play?: Optional<() => EditorState["play"]>;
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

/** What a Panel shows before it is built: one quiet line in its middle. */
export const placeholder = ({ t, msg }: BuildContext): UiNode => ({
  key: "placeholder",
  style: {
    flexGrow: 1,
    alignItems: "center",
    justifyContent: "center",
    color: t.color.text.tertiary,
    padding: t.size.pad.panel,
  },
  children: [
    {
      text: {
        content: msg.dock.notBuilt,
        style: {
          family: "ui",
          size: t.type.body.fontSize,
          lineHeight: t.type.body.lineHeight,
        },
      },
    },
  ],
});
