import type { Optional } from "@icicle-engine/core";
import {
  type IconName,
  type IconSize,
  icon,
  type UiColor,
  type UiNode,
  type UiPointerEvent,
  type UiText,
  type UiTooltip,
} from "@icicle-engine/ui";
import type { BuildContext } from "./build-context.ts";
import { actionLook, iconButton, textStyle } from "./controls/controls.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { verbatim } from "./i18n/pseudo.ts";
import type { MenuButtonHandlers } from "./menus/menu.ts";
import type { EditorState } from "./protocol.ts";

/** What the header's window controls and drag handle, and the window's edges, ask of the native window. */
export type WindowAction =
  | "minimize"
  | "maximize"
  | "restore"
  | "close"
  | "start_move"
  | "start_resize";
export type WindowEdge = "n" | "s" | "e" | "w" | "nw" | "ne" | "sw" | "se";

/** How thick a window edge's resize grip is, and how long a corner's runs along each side. */
const EDGE = 5;
const CORNER = 10;
const EDGE_CURSOR: Record<WindowEdge, string> = {
  n: "ns-resize",
  s: "ns-resize",
  e: "ew-resize",
  w: "ew-resize",
  nw: "nwse-resize",
  se: "nwse-resize",
  ne: "nesw-resize",
  sw: "nesw-resize",
};

/**
 * The narrow grips along a borderless window's edges and corners, over everything below them,
 * where a press hands the native window's resizing to the system.
 */
export function windowEdges(control: (action: "start_resize", edge: WindowEdge) => void): UiNode[] {
  const along = (edge: WindowEdge) => {
    const v = edge.includes("n") ? { top: 0 } : edge.includes("s") ? { bottom: 0 } : undefined;
    const h = edge.includes("w") ? { left: 0 } : edge.includes("e") ? { right: 0 } : undefined;
    return {
      ...(v ?? { top: CORNER, bottom: CORNER }),
      ...(h ?? { left: CORNER, right: CORNER }),
      ...(v ? { height: h ? CORNER : EDGE } : {}),
      ...(h ? { width: v ? CORNER : EDGE } : {}),
    };
  };
  return (["n", "s", "e", "w", "nw", "ne", "sw", "se"] as const).map((edge) => ({
    key: `resize-${edge}`,
    style: { position: "absolute", ...along(edge), cursor: EDGE_CURSOR[edge] },
    onPointerDown(e: UiPointerEvent) {
      if (e.button === 0) control("start_resize", edge);
    },
  }));
}

/** What the header shows and does. */
export interface HeaderView {
  /** The Project's name and the Scene's; none without a Project. */
  readonly scene: Optional<{
    readonly project: string;
    readonly scene: (msg: Messages) => string;
    /** The Scene's path and Asset Id. */
    readonly data?: Optional<readonly string[]>;
    readonly dirty: boolean;
  }>;
  readonly play: EditorState["play"];
  /** The Play App's simulated seconds and Steps, for the label beside the Play control. */
  readonly clock: { readonly time: number; readonly frame: number };
  /** The Start Screen's header: icicle in place of the Project and Scene, no Play control or Layouts. */
  readonly start?: Optional<boolean>;
  /** The native window; none on a Host without one, which then has no window controls. */
  readonly window: Optional<{ readonly maximized: boolean }>;
  readonly mainMenu: MenuButtonHandlers;
  /** Opens the Project menu; none while no command of it is registered. */
  readonly projectMenu: Optional<MenuButtonHandlers>;
  /** Whether an Editor Command is registered. */
  readonly has: (id: string) => boolean;
  /** Runs an Editor Command as a click on its button `anchor` does. */
  readonly run: (id: string, anchor: string) => void;
  /** The Layout switcher: the name of the Layout applied, a user's as data, and whether it changed since. */
  readonly layout: { readonly name: string; readonly user: boolean; readonly modified: boolean };
  /** Opens the Quick Pick of Layouts below the button `anchor`. */
  readonly layouts: (anchor: string) => void;
  readonly control: (action: WindowAction) => void;
}

/** The window's width, and how text measures so a narrow header can make room. */
export interface HeaderFit {
  readonly width: number;
  readonly measure?: Optional<(text: UiText) => number>;
}

/** The gap between the Main Menu button and the left group. */
const LEFT_GAP = 4;
/** A Project or Scene button beside its name: 8 padding each side, 4 gap and the 14 px chevron. */
const NAME_BUTTON = 34;
/** The `/` between them with its padding, and the Scene's unsaved dot with its gap. */
const SLASH = 16;
const DOT = 10;
const SEGMENT = 32;
/** The widest the Play clock label grows. */
const CLOCK_WIDTH = 160;
const WINDOW_BUTTON = 46;
const PALETTE_WIDTH = 240;
/** The Layout switcher, its name left-aligned in it, so the controls beside it never move. */
const LAYOUT_WIDTH = 112;

/**
 * What a header `width` wide gives up, in order: the Palette entry becomes an icon below 1440,
 * the Layout switcher one below 1200, and when the Project and Scene names (`left`, as measured)
 * start at `start` and reach within 24 of the Play control, the Scene name is cut to 120, then the
 * Project name.
 */
export function headerYield(
  width: number,
  start: number,
  left: { readonly project: number; readonly scene: number },
): { paletteIcon: boolean; layoutIcon: boolean; sceneMax: number; projectMax: number } {
  const room = width / 2 - (3 * SEGMENT) / 2 - 24 - start;
  const need = (projectMax: number, sceneMax: number) =>
    Math.min(left.project, projectMax) +
    Math.min(left.scene, sceneMax) +
    2 * NAME_BUTTON +
    SLASH +
    DOT;
  const sceneMax = need(200, 240) > room ? 120 : 240;
  const projectMax = need(200, sceneMax) > room ? 120 : 200;
  return { paletteIcon: width < 1440, layoutIcon: width < 1200, sceneMax, projectMax };
}

/**
 * The header: the Main Menu, the Project and Scene, the Play control centered on the window,
 * the Palette entry, Layouts, Theme, Settings and the window controls. Its blank space moves the
 * window, and a double click there maximizes or restores it.
 */
export function header(ctx: BuildContext, view: HeaderView, fit: HeaderFit): UiNode {
  const { t, msg } = ctx;
  const control = t.component.header.control;
  const row = { flexDirection: "row", alignItems: "center", flexShrink: 0 } as const;
  const glyph = (name: IconName, size: IconSize, color?: Optional<UiColor>): UiNode => ({
    ...icon(name, size),
    key: name,
    ...(color && { style: { color } }),
  });
  /** A button `control` high; with a Tooltip that gives a reason it is disabled. */
  const headerButton = (
    key: string,
    name: string,
    tooltip: Optional<UiTooltip>,
    children: readonly UiNode[],
    extra: UiNode = {},
  ): UiNode => {
    const look = actionLook(t, {
      tooltip: tooltip ?? { title: name },
      color: t.color.text.secondary,
    });
    return {
      key,
      role: "button",
      name,
      ...(tooltip && { tooltip }),
      // The keyboard reaches the header by Shortcuts; a click leaves the focus in its Panel.
      focusable: false,
      states: look.states,
      ...extra,
      style: {
        ...row,
        height: control,
        justifyContent: "center",
        gap: 4,
        radius: t.radius.sm,
        ...look.style,
        ...extra.style,
      },
      variants: { ...look.variants, ...extra.variants },
      children,
    };
  };
  /** A square button with only an icon, which runs `command`. */
  const iconCommand = (
    key: string,
    command: string,
    name: IconName,
    tooltip: UiTooltip = ctx.commandTooltip(command),
  ): UiNode => ({
    ...iconButton(t, {
      key,
      icon: name,
      tooltip,
      size: control,
      glyph: t.size.iconToolbar,
      onClick: (e) => view.run(command, e.nodeId),
    }),
    focusable: false,
  });
  const measure = fit.measure ?? (() => 0);
  const chevron = glyph("chevron-down", t.size.iconSm, t.color.text.tertiary);

  // Left: the Project and the Scene.
  const { scene } = view;
  const projectName =
    scene && verbatim({ content: scene.project, style: textStyle(t.type.bodyStrong) });
  const sceneName = scene && verbatim({ content: scene.scene(msg), style: textStyle(t.type.body) });
  const fits = headerYield(fit.width, t.size.header + LEFT_GAP, {
    project: projectName ? measure(projectName) : 0,
    scene: sceneName ? measure(sceneName) : 0,
  });
  const left: UiNode[] = [];
  if (view.start) {
    left.push({
      key: "brand",
      text: { content: msg.start.brand, style: textStyle(t.type.bodyStrong) },
      style: { color: t.color.text.primary },
    });
  } else if (scene && projectName && sceneName) {
    const name = (shown: UiText, max: number): UiNode => ({
      key: "name",
      text: shown,
      style: { maxWidth: max, flexShrink: 1, minWidth: 0, color: t.color.text.primary },
    });
    const named = { padding: [0, 8], flexShrink: 1, minWidth: 0 } as const;
    left.push(
      headerButton(
        "project",
        scene.project,
        view.projectMenu ? undefined : { title: msg.shell.project, reason: msg.commands.notYet },
        [name(projectName, fits.projectMax), chevron],
        { style: named, ...view.projectMenu },
      ),
      {
        key: "slash",
        text: { content: msg.shell.pathSeparator, style: textStyle(t.type.body) },
        style: { padding: [0, 4], color: t.color.text.tertiary, flexShrink: 0 },
      },
      headerButton(
        "scene",
        msg.assets.typed({
          name: sceneName.content as string,
          type: msg.assetTypes["icicle.scene"],
        }),
        { ...ctx.commandTooltip("scene.open"), ...(scene.data && { data: scene.data }) },
        [
          name(sceneName, fits.sceneMax),
          ...(scene.dirty
            ? [
                {
                  key: "dirty",
                  style: {
                    width: 6,
                    height: 6,
                    radius: 3,
                    flexShrink: 0,
                    background: t.color.text.secondary,
                  },
                },
              ]
            : []),
          chevron,
        ],
        { style: named, onClick: (e) => view.run("scene.open", e.nodeId) },
      ),
    );
  }

  // Center: the Play control, on the window's middle whatever the sides hold.
  const playing = view.play === "running";
  const paused = view.play === "paused";
  const segment = (command: string, name: IconName, color?: UiColor, down = false): UiNode => {
    const tooltip = ctx.commandTooltip(command);
    return headerButton(command, tooltip.title, tooltip, [glyph(name, t.size.icon, color)], {
      style: { width: SEGMENT, radius: 0, ...(down && { background: t.color.state.press }) },
      onClick: (e) => view.run(command, e.nodeId),
    });
  };
  const play: UiNode = {
    key: "play",
    style: {
      ...row,
      position: "absolute",
      left: fit.width / 2 - (3 * SEGMENT) / 2,
      top: (t.size.header - control) / 2,
      radius: t.radius.sm,
      overflow: "clip",
      background: playing
        ? t.color.accent.muted
        : paused
          ? t.color.status.warningMuted
          : t.component.header.controlBg,
    },
    children: [
      segment("play.toggle", playing ? "stop" : "play", playing ? t.color.accent.base : undefined),
      segment("play.pause", "pause", paused ? t.color.status.warning : undefined, paused),
      segment("play.step", "step"),
    ],
  };

  const clock: UiNode[] =
    view.play === "stopped"
      ? []
      : [
          {
            key: "play-clock",
            text: {
              content: playing
                ? msg.shell.playing({ seconds: view.clock.time })
                : msg.shell.paused({ frame: view.clock.frame }),
              style: { ...textStyle(t.type.body), features: ["tnum"] },
            },
            style: {
              position: "absolute",
              left: fit.width / 2 + (3 * SEGMENT) / 2 + 8,
              top: (t.size.header - t.type.body.lineHeight) / 2,
              maxWidth: CLOCK_WIDTH,
              color: t.color.text.secondary,
            },
          },
        ];

  // Right: the Palette entry, Layouts, Theme, Settings and the window controls.
  const keycap = ctx.commandTooltip("palette.open").shortcut?.replaceAll("+", " ");
  const palette = fits.paletteIcon
    ? { ...iconCommand("palette", "palette.open", "search"), name: msg.shell.searchCommands }
    : headerButton(
        "palette",
        msg.shell.searchCommands,
        ctx.commandTooltip("palette.open"),
        [
          glyph("search", t.size.iconSm, t.color.text.tertiary),
          {
            key: "placeholder",
            text: { content: msg.shell.searchCommands, style: textStyle(t.type.body) },
            style: { flexGrow: 1, color: t.color.text.tertiary },
          },
          ...(keycap
            ? [
                {
                  key: "keycap",
                  text: verbatim({ content: keycap, style: textStyle(t.type.caption) }),
                  style: {
                    padding: [0, 4] as const,
                    radius: t.radius.xs,
                    color: t.color.text.tertiary,
                    border: { width: t.stroke.hairline, color: t.color.border.default },
                  },
                },
              ]
            : []),
        ],
        {
          style: {
            width: PALETTE_WIDTH,
            gap: 8,
            padding: [0, 4, 0, 8],
            justifyContent: "start",
            background: t.color.surface.input,
            border: { width: t.stroke.hairline, color: t.color.border.default },
          },
          onClick: (e) => view.run("palette.open", e.nodeId),
        },
      );
  const applied = view.layout;
  const layoutName = applied.modified
    ? msg.shell.layoutModified({ name: applied.name })
    : applied.name;
  const layoutText = { content: layoutName, style: textStyle(t.type.body) };
  // The name's room: the switcher less its padding, icon, chevron and the gaps between.
  const nameRoom = LAYOUT_WIDTH - 2 * 8 - t.size.icon - t.size.iconSm - 2 * 6;
  const cut = !fits.layoutIcon && measure(layoutText) > nameRoom;
  const layout = headerButton(
    "layout",
    layoutName,
    { title: msg.shell.layout, ...(cut && { description: layoutName }) },
    [
      glyph("layout", t.size.icon),
      ...(fits.layoutIcon
        ? []
        : [
            {
              key: "name",
              text: applied.user && !applied.modified ? verbatim(layoutText) : layoutText,
              style: { color: t.color.text.primary, flexShrink: 1, minWidth: 0 },
            },
            chevron,
          ]),
    ],
    {
      style: fits.layoutIcon
        ? { width: control }
        : { width: LAYOUT_WIDTH, padding: [0, 8], gap: 6, justifyContent: "start" },
      onClick: (e) => view.layouts(e.nodeId),
    },
  );
  const maximized = view.window?.maximized === true;
  const windowButton = (
    title: string,
    name: IconName,
    action: WindowAction,
    danger = false,
  ): UiNode =>
    headerButton(action, title, { title }, [glyph(name, t.size.icon)], {
      style: { width: WINDOW_BUTTON, height: t.size.header, radius: 0 },
      onClick: () => view.control(action),
      ...(danger && {
        variants: {
          hover: { background: t.color.status.danger, color: t.color.text.onAccent },
          press: { background: t.color.status.danger, color: t.color.text.onAccent },
        },
      }),
    });
  const right: UiNode = {
    key: "right",
    style: { ...row, gap: 8, padding: [0, view.window ? 0 : 8, 0, 0] },
    children: [
      palette,
      ...(view.start ? [] : [layout]),
      {
        key: "view",
        style: { ...row, gap: 4 },
        children: [
          iconCommand("theme", "view.theme", "theme"),
          iconCommand("settings", "settings.open", "settings"),
        ],
      },
      ...(view.window
        ? [
            {
              key: "window",
              style: row,
              children: [
                windowButton(msg.shell.minimize, "window-minimize", "minimize"),
                maximized
                  ? windowButton(msg.shell.restore, "window-restore", "restore")
                  : windowButton(msg.shell.maximize, "window-maximize", "maximize"),
                windowButton(msg.shell.close, "close", "close", true),
              ],
            },
          ]
        : []),
    ],
  };

  let pressed: Optional<{ readonly x: number; readonly y: number }>;
  const blank = (e: UiPointerEvent) => e.pressedId === e.nodeId && e.button === 0;
  const menuTip = ctx.commandTooltip("menu.open");
  return {
    key: "header",
    style: { ...row, height: t.size.header },
    onPointerDown(e) {
      if (!blank(e)) return;
      pressed = undefined;
      if (e.clickCount === 2) return view.control(maximized ? "restore" : "maximize");
      pressed = { x: e.x, y: e.y };
      e.capture();
    },
    onPointerMove(e) {
      if (!pressed || Math.hypot(e.x - pressed.x, e.y - pressed.y) <= 3) return;
      pressed = undefined;
      view.control("start_move");
    },
    onPointerUp() {
      pressed = undefined;
    },
    children: [
      headerButton(
        "main-menu",
        msg.shell.mainMenu,
        {
          title: msg.shell.mainMenu,
          ...(menuTip.shortcut !== undefined && { shortcut: menuTip.shortcut }),
        },
        [glyph("brand", t.size.iconToolbar)],
        {
          style: {
            width: t.size.header,
            height: t.size.header,
            radius: 0,
            color: t.color.text.primary,
          },
          ...view.mainMenu,
        },
      ),
      {
        key: "left",
        style: { ...row, margin: [0, 0, 0, LEFT_GAP], flexShrink: 1, minWidth: 0 },
        children: left,
      },
      { key: "space", style: { flexGrow: 1 } },
      right,
      ...(view.start ? [] : [play, ...clock]),
    ],
  };
}
