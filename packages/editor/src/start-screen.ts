import type { Optional } from "@icicle-engine/core";
import {
  type DesignTokens,
  type IconName,
  icon,
  type UiColor,
  type UiNode,
  type UiStyle,
  type UiText,
} from "@icicle-engine/ui";
import type { BuildContext } from "./build-context.ts";
import { textStyle } from "./controls/controls.ts";
import { verbatim } from "./i18n/pseudo.ts";

/** What the Start Screen shows and does. */
export interface StartScreenView {
  readonly templates: readonly {
    readonly id: string;
    readonly name: string;
    /** What the template holds, for the built-in ones. */
    readonly hint?: Optional<string>;
  }[];
  readonly template: string;
  readonly name: string;
  readonly location: string;
  /** What the last open or create failed on, and where it shows: under the form or the list. */
  readonly problem: Optional<{ readonly text: string; readonly at: "form" | "list" }>;
  readonly recent: readonly {
    readonly path: string;
    /** The path as it shows, `~` for the home folder. */
    readonly shown: string;
    readonly name: string;
    /** When it was last opened, as the locale writes it. */
    readonly when: string;
    readonly exists: boolean;
  }[];
  /** The recent path under the pointer, whose row shows Remove. */
  readonly hovered: Optional<string>;
  /** Open…'s Shortcut, as the Keymap has it. */
  readonly openKeys: Optional<string>;
  /** How wide text lays out, so a long path is cut in its middle; none leaves it whole. */
  readonly measure?: Optional<(text: UiText) => number>;
  pick(template: string): void;
  setName(text: string): void;
  setLocation(text: string): void;
  hover(path: Optional<string>): void;
  browse(): void;
  create(): void;
  open(): void;
  openRecent(path: string): void;
  remove(path: string): void;
}

/** The width of the two columns and the gap between them: 880 in all, centered. */
const NEW_WIDTH = 320;
const RECENT_WIDTH = 520;
const COLUMN_GAP = 40;
/** How far below the header the columns start, at least MIN_TOP in a short window. */
const TOP = 96;
const MIN_TOP = 16;
/** Room around what scrolls for the focus rings inside it. */
const RING = 4;
/** A template's row in New Project and the gap between rows. */
const TEMPLATE_ROW = 44;
const TEMPLATE_GAP = 4;
const ROW = 40;
const LABEL = 64;

const TEMPLATE_ICONS: Readonly<Record<string, IconName>> = {
  "3d": "mesh",
  "2d": "sprite",
  "virtual-geometry": "model",
  "realtime-gi": "light-directional",
  particles: "vfx",
  showcase: "scene",
  crowd: "avatar",
  orrery: "orbit",
  swarm: "force-field",
  "physics-pile": "rigid-body",
};

/** `text` with its middle cut to `…` until it measures at most `max`, keeping more of its end. */
export function middleEllipsis(text: string, max: number, measure: (s: string) => number): string {
  if (measure(text) <= max) return text;
  const cut = (kept: number) => {
    const head = Math.floor(kept * 0.4);
    return `${text.slice(0, head)}…${text.slice(text.length - (kept - head))}`;
  };
  let lo = 0;
  let hi = text.length - 1;
  while (lo < hi) {
    const mid = Math.ceil((lo + hi) / 2);
    if (measure(cut(mid)) <= max) lo = mid;
    else hi = mid - 1;
  }
  return cut(lo);
}

/**
 * The window's content while no Project is open: one island with New Project on the left and
 * Recent Projects on the right.
 */
export function startScreen(ctx: BuildContext, view: StartScreenView): UiNode {
  const { t, msg } = ctx;
  const label = (
    key: string,
    content: string,
    token: DesignTokens["type"]["body"],
    color: UiColor,
    style: UiStyle = {},
  ): UiNode => ({
    key,
    text: { content, style: textStyle(token) },
    style: { color, flexShrink: 0, ...style },
  });
  const data = (key: string, text: UiText, color: UiColor, style: UiStyle = {}): UiNode => ({
    key,
    text: verbatim(text),
    style: { color, minWidth: 0, ...style },
  });
  const ring = { outline: { width: t.stroke.focus, offset: 1, color: t.color.focus.ring } };
  const pushButton = (
    key: string,
    name: string,
    onClick: () => void,
    look: "primary" | "secondary",
  ): UiNode => {
    const fill = look === "primary" ? t.component.buttonPrimary : t.component.button;
    return {
      key,
      role: "button",
      name,
      onClick,
      style: {
        height: 24,
        padding: [0, 12],
        radius: t.radius.sm,
        alignItems: "center",
        justifyContent: "center",
        flexShrink: 0,
        background: fill.fill,
        color: fill.text,
      },
      variants: {
        hover: { background: fill.hover },
        press: { background: fill.press },
        focusVisible: ring,
      },
      children: [label("label", name, t.type.bodyStrong, fill.text)],
    };
  };
  const heading = (key: string, content: string, style: UiStyle = {}): UiNode =>
    label(key, content, t.type.heading, t.color.text.primary, style);
  const entry = (key: string, name: string, value: string, onChange: (v: string) => void) =>
    ({
      key,
      role: "textbox",
      name,
      textInput: {
        value,
        style: textStyle(t.type.body),
        selectionColor: t.color.selection.focused,
        onChange,
      },
      style: {
        height: 24,
        flexGrow: 1,
        flexBasis: 0,
        minWidth: 0,
        padding: [0, 8],
        alignItems: "center",
        radius: t.radius.sm,
        color: t.color.text.primary,
        background: t.color.surface.input,
        border: { width: t.stroke.hairline, color: t.color.border.default },
      },
      variants: {
        hover: { border: { width: t.stroke.hairline, color: t.color.border.strong } },
        focusVisible: ring,
      },
    }) satisfies UiNode;
  const field = (key: string, name: string, control: UiNode, extra: UiNode[] = []): UiNode => ({
    key,
    style: { flexDirection: "row", alignItems: "center", gap: 8, height: 28 },
    children: [
      label("label", name, t.type.body, t.color.text.secondary, { width: LABEL }),
      control,
      ...extra,
    ],
  });
  const problem = (at: "form" | "list"): UiNode[] =>
    view.problem?.at === at
      ? [
          {
            key: "problem",
            style: { flexDirection: "row", alignItems: "center", gap: 6, margin: [12, 0, 0, 0] },
            children: [
              { ...icon("warning", 14), key: "icon", style: { color: t.color.status.warning } },
              data(
                "text",
                { content: view.problem.text, style: textStyle(t.type.body) },
                t.color.status.warning,
                { flexShrink: 1 },
              ),
            ],
          },
        ]
      : [];

  const cards: UiNode = {
    key: "templates",
    style: {
      flexDirection: "column",
      gap: TEMPLATE_GAP,
      margin: [-RING, -RING, 16 - RING, -RING],
      padding: RING,
      minHeight: TEMPLATE_ROW,
      flexShrink: 1,
      overflow: "scroll",
      scrollAxis: "y",
    },
    children: view.templates.map(({ id, name, hint }) => {
      const picked = id === view.template;
      return {
        key: id,
        role: "button",
        name,
        states: { selected: picked },
        onClick: () => view.pick(id),
        style: {
          height: TEMPLATE_ROW,
          flexShrink: 0,
          padding: [0, 12],
          flexDirection: "row",
          alignItems: "center",
          gap: 12,
          radius: t.radius.md,
          color: picked ? t.color.accent.base : t.color.text.secondary,
          background: picked ? t.color.accent.muted : t.color.surface.raised,
          border: {
            width: t.stroke.hairline,
            color: picked ? t.color.accent.base : t.color.border.subtle,
          },
        },
        variants: {
          ...(!picked && { hover: { background: t.color.state.hover } }),
          focusVisible: ring,
        },
        children: [
          { ...icon(TEMPLATE_ICONS[id] ?? "folder", 20), key: "icon" },
          {
            key: "text",
            style: { flexDirection: "column", gap: 2, minWidth: 0, flexShrink: 1 },
            children: [
              label("name", name, t.type.bodyStrong, t.color.text.primary),
              ...(hint === undefined
                ? []
                : [
                    label(
                      "hint",
                      hint,
                      t.type.caption,
                      picked ? t.color.text.secondary : t.color.text.tertiary,
                    ),
                  ]),
            ],
          },
        ],
      };
    }),
  };
  const create: UiNode = {
    key: "new",
    style: { flexDirection: "column", width: NEW_WIDTH, flexShrink: 0 },
    children: [
      heading("heading", msg.start.newProject, { margin: [0, 0, 12, 0] }),
      cards,
      {
        key: "fields",
        style: { flexDirection: "column", gap: 8, flexShrink: 0 },
        children: [
          field("name", msg.start.name, entry("input", msg.start.name, view.name, view.setName)),
          field(
            "location",
            msg.start.location,
            entry("input", msg.start.location, view.location, view.setLocation),
            [pushButton("browse", msg.start.browse, view.browse, "secondary")],
          ),
        ],
      },
      ...problem("form"),
      {
        key: "actions",
        style: {
          flexDirection: "row",
          justifyContent: "end",
          margin: [16, 0, 0, 0],
          flexShrink: 0,
        },
        children: [pushButton("create", msg.start.create, view.create, "primary")],
      },
    ],
  };

  const row = (p: StartScreenView["recent"][number], i: number): UiNode => {
    const hovered = view.hovered === p.path;
    const remove: UiNode = {
      ...label("remove", msg.start.remove, t.type.body, t.color.text.secondary),
      role: "button",
      name: msg.start.remove,
      onClick: () => view.remove(p.path),
      variants: { hover: { color: t.color.text.primary }, focusVisible: ring },
    };
    const width = (content: string, token = t.type.body) =>
      view.measure?.({ content, style: textStyle(token) }) ?? 0;
    const trailing = p.exists
      ? width(hovered ? msg.start.remove : p.when)
      : 14 + 6 + width(msg.start.notFound) + 12 + width(msg.start.remove);
    // The row's content less the icon, the name and three gaps.
    const room = RECENT_WIDTH - 16 - 120 - 3 * 12 - trailing;
    const shown = view.measure
      ? middleEllipsis(
          p.shown,
          room,
          (s) => view.measure?.(verbatim({ content: s, style: textStyle(t.type.body) })) ?? 0,
        )
      : p.shown;
    const path = data(
      "path",
      { content: shown, style: textStyle(t.type.body) },
      t.color.text.tertiary,
      {
        flexGrow: 1,
        flexShrink: 1,
        flexBasis: 0,
      },
    );
    const missing: UiNode = {
      key: "missing",
      style: { flexDirection: "row", alignItems: "center", gap: 6, flexShrink: 0 },
      children: [
        { ...icon("warning", 14), key: "icon", style: { color: t.color.status.warning } },
        label("text", msg.start.notFound, t.type.body, t.color.status.warning),
      ],
    };
    return {
      key: `row-${i}`,
      role: "button",
      name: p.name,
      ...(p.exists && { onClick: () => view.openRecent(p.path) }),
      onPointerEnter: () => view.hover(p.path),
      onPointerLeave: () => view.hover(undefined),
      style: {
        height: ROW,
        flexShrink: 0,
        margin: [0, -8],
        padding: [0, 8],
        gap: 12,
        radius: t.radius.sm,
        flexDirection: "row",
        alignItems: "center",
        ...(hovered && { background: t.color.state.hover }),
      },
      variants: { focusVisible: ring },
      children: [
        { ...icon("folder", 16), key: "icon", style: { color: t.color.text.secondary } },
        data("name", { content: p.name, style: textStyle(t.type.body) }, t.color.text.primary, {
          width: 120,
          flexShrink: 0,
        }),
        ...(p.exists
          ? [
              path,
              hovered
                ? remove
                : data(
                    "when",
                    { content: p.when, style: textStyle(t.type.body) },
                    t.color.text.tertiary,
                    {
                      flexShrink: 0,
                    },
                  ),
            ]
          : [missing, path, remove]),
      ],
    };
  };
  const openLink: UiNode = {
    key: "open",
    role: "button",
    name: msg.start.open,
    onClick: view.open,
    style: {
      height: 20,
      padding: [0, 4],
      margin: [0, -4, 0, 0],
      gap: 6,
      radius: t.radius.sm,
      flexDirection: "row",
      alignItems: "center",
      color: t.color.text.secondary,
    },
    variants: { hover: { background: t.color.state.hover }, focusVisible: ring },
    children: [
      { ...icon("folder-open", 16), key: "icon" },
      label("label", msg.start.open, t.type.body, t.color.text.primary),
      ...(view.openKeys
        ? [
            data(
              "keys",
              { content: view.openKeys, style: textStyle(t.type.caption) },
              t.color.text.tertiary,
            ),
          ]
        : []),
    ],
  };
  const recents: UiNode = {
    key: "recent",
    style: {
      flexDirection: "column",
      // With the rows' margins, which it would cut off.
      width: RECENT_WIDTH + 16,
      margin: [-RING, -8],
      padding: [RING, 8],
      flexShrink: 0,
      overflow: "scroll",
      scrollAxis: "y",
    },
    children: [
      {
        key: "title",
        style: {
          flexDirection: "row",
          alignItems: "center",
          margin: [0, 0, 12, 0],
          flexShrink: 0,
        },
        children: [heading("heading", msg.start.recentProjects, { flexGrow: 1 }), openLink],
      },
      ...(view.recent.length > 0
        ? view.recent.map(row)
        : [
            label("empty", msg.start.noRecentProjects, t.type.body, t.color.text.tertiary, {
              height: ROW,
            }),
          ]),
      ...problem("list"),
    ],
  };

  return {
    key: "start",
    style: {
      flexGrow: 1,
      flexBasis: 0,
      minHeight: 0,
      margin: [0, t.size.island.gap, t.size.island.gap, t.size.island.gap],
      padding: [0, 0, 16, 0],
      flexDirection: "column",
      alignItems: "center",
      radius: t.size.island.radius,
      overflow: "clip",
      background: t.color.surface.panel,
    },
    children: [
      // Goes first as the window gets too short for the columns.
      { key: "top", style: { height: TOP, minHeight: MIN_TOP, flexShrink: 1000 } },
      {
        key: "columns",
        style: {
          flexDirection: "row",
          gap: COLUMN_GAP,
          alignItems: "stretch",
          minHeight: 0,
          flexShrink: 1,
        },
        children: [create, recents],
      },
    ],
  };
}
