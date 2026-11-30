import type { JsonValue, Nullable, Optional } from "@icicle-engine/core";
import {
  elevationStyle,
  type IconName,
  icon,
  type UiNode,
  type UiPointerEvent,
} from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import type { CommandRegistry, CommandSource, EditorCommand } from "../commands/registry.ts";
import { textStyle } from "../controls/controls.ts";
import type { Messages } from "../i18n/en-US/index.ts";

/** A line of a menu: a separator, an Editor Command, or a submenu. */
export type MenuEntry = "-" | MenuCommand | MenuSubmenu;

export interface MenuCommand {
  readonly command: string;
  /** The args it runs with, such as the language a choice picks. */
  readonly args?: Optional<JsonValue>;
  /** Its key, unique in its menu; the command id by default. */
  readonly key?: Optional<string>;
  /** Shown over the command's title, such as a choice's own name. */
  readonly label?: Optional<(msg: Messages) => string>;
  /** Shown over the command's icon. */
  readonly icon?: Optional<IconName>;
  /** Whether it shows a check, over the command's own `checked`. */
  readonly checked?: Optional<() => boolean>;
  /** Leaves out its Shortcut, which runs something else where the menu opens. */
  readonly keyless?: Optional<boolean>;
  /** Why it cannot run with these args, over the command's own `enabled`. */
  readonly disabledReason?: Optional<(msg: Messages) => string>;
}

export interface MenuSubmenu {
  readonly submenu: string;
  readonly title: (msg: Messages) => string;
  readonly items: readonly MenuEntry[];
}

/** A line as a menu shows it: what is not registered is left out. */
type Line =
  | { readonly kind: "separator"; readonly key: string }
  | {
      readonly kind: "command";
      readonly key: string;
      readonly entry: MenuCommand;
      readonly command: EditorCommand<never>;
    }
  | {
      readonly kind: "submenu";
      readonly key: string;
      readonly entry: MenuSubmenu;
      readonly lines: readonly Line[];
    };

/**
 * The lines of `entries` a menu shows: commands not registered yet left out, then submenus left
 * empty, then separators with nothing to separate.
 */
function menuLines(entries: readonly MenuEntry[], registry: CommandRegistry): Line[] {
  const lines: Line[] = [];
  for (const entry of entries) {
    if (entry === "-") {
      const last = lines[lines.length - 1];
      if (last && last.kind !== "separator")
        lines.push({ kind: "separator", key: `-${lines.length}` });
    } else if ("submenu" in entry) {
      const inner = menuLines(entry.items, registry);
      if (inner.length > 0)
        lines.push({ kind: "submenu", key: entry.submenu, entry, lines: inner });
    } else {
      const command = registry.get(entry.command);
      if (command) lines.push({ kind: "command", key: entry.key ?? entry.command, entry, command });
    }
  }
  if (lines[lines.length - 1]?.kind === "separator") lines.pop();
  return lines;
}

/** Where and how a menu opens. */
export interface MenuSpec {
  readonly entries: readonly MenuEntry[];
  /** A node id, or a point in window logical pixels such as a right-click's. */
  readonly anchor: string | readonly [number, number];
  /** Opened from the keyboard: its first item is highlighted. */
  readonly keyboard: boolean;
  readonly source: Extract<CommandSource, "menu" | "context-menu">;
  /** Submenu keys to open on the way, such as `["view"]`. */
  readonly path?: Optional<readonly string[]>;
  /** The item highlighted first, such as a dropdown's current value. */
  readonly active?: Optional<string>;
}

/** What the menus read and do outside themselves. */
export interface MenuHost {
  readonly registry: CommandRegistry;
  /** A command's Shortcuts in effect, the user's or its defaults. */
  keysOf(command: EditorCommand<never>): readonly string[];
  rebuild(): void;
  /** Moves the keyboard focus to the node `id`, as the pointer does. */
  focus(id: string): void;
  /** The id of the topmost node at a window point. */
  pick(x: number, y: number): Optional<string>;
  /** Milliseconds of the UI frame clock. */
  now(): number;
  /** Fades the Portal `id` in, or out once closed. */
  fade(id: string, open: boolean): void;
}

interface Level {
  readonly lines: readonly Line[];
  highlight: Optional<string>;
  /** The item that takes the focus as the level appears. */
  readonly focus: Optional<string>;
}

/** Where a context menu is asked for, and whether from the keyboard. */
type ContextPress = Pick<UiPointerEvent, "x" | "y" | "keyboard">;

/** Handlers that open a menu on a button's press. */
export type MenuButtonHandlers = Required<
  Pick<UiNode, "onClick" | "onPointerDown" | "onPointerMove" | "onPointerUp">
>;

/** The menus that are open: at most one chain of a menu and its submenus. */
export interface Menus {
  /** Opens a menu, closing any chain that is open; a path that names no submenu throws. */
  open(spec: MenuSpec): void;
  close(): void;
  /** What is open, as `editor.state.focus.popup` gives it. */
  readonly popup: Nullable<"menu">;
  /** Opens a context menu where a right click, or Shift+F10 on the focused node, was. */
  context(entries: readonly MenuEntry[], e: ContextPress): void;
  /**
   * Handlers for a button that opens a menu below it on press: dragging onto an item and releasing
   * there runs it, while a quick click leaves the menu open.
   */
  button(entries: () => readonly MenuEntry[]): MenuButtonHandlers;
  /** Drops the levels that have faded out; called once a frame. */
  frame(): void;
  /** The open levels' Portals, and those still fading out. */
  nodes(ctx: BuildContext): UiNode[];
}

/** The id of the Portal of menu level `n`, under the shell. */
export const menuId = (n: number): string => `shell/menu-${n}`;

/**
 * Menus: the Main Menu, context menus and dropdowns, one chain open at a time. Each level is an
 * `overlay` Portal; an item runs its Editor Command and closes the chain.
 */
export function createMenus(host: MenuHost): Menus {
  let chain: Optional<{ readonly spec: MenuSpec; readonly levels: Level[] }>;
  /** Levels that closed, fading out until `until` on the UI clock. */
  let leaving: { readonly node: UiNode; readonly until: number }[] = [];
  /** The last build of each open level, which fades out when it closes. */
  let built: UiNode[] = [];
  let exitMs = 0;
  let dragSelectMs = 300;

  const levelOf = (lines: readonly Line[], keyboard: boolean, active?: Optional<string>): Level => {
    const first = active ?? (keyboard ? lines.find((l) => l.kind !== "separator")?.key : undefined);
    return { lines, highlight: first, focus: first };
  };

  /** Closes level `n` and the ones it opened. */
  function closeFrom(n: number) {
    if (!chain) return;
    const now = host.now();
    for (const [i, node] of built.slice(n).entries()) {
      host.fade(menuId(n + i), false);
      leaving.push({
        node: { ...node, pointerEvents: "none", autoFocus: false, portal: { layer: "overlay" } },
        until: now + exitMs,
      });
    }
    built = built.slice(0, n);
    chain.levels.length = Math.min(chain.levels.length, n);
    if (n === 0) chain = undefined;
    host.rebuild();
  }

  function openSubmenu(n: number, line: Extract<Line, { kind: "submenu" }>, keyboard: boolean) {
    const levels = chain?.levels;
    const level = levels?.[n];
    if (!levels || !level) return;
    const opened = levels[n + 1];
    if (opened && level.highlight === line.key) {
      const first = opened.lines.find((l) => l.kind !== "separator");
      if (keyboard && first) host.focus(`${menuId(n + 1)}/${first.key}`);
      return;
    }
    level.highlight = line.key;
    closeFrom(n + 1);
    levels.push(levelOf(line.lines, keyboard));
    host.rebuild();
  }

  function activate(n: number, line: Line, keyboard: boolean) {
    if (!chain || line.kind === "separator") return;
    if (line.kind === "submenu") return openSubmenu(n, line, keyboard);
    const ctx = host.registry.context(chain.spec.source, true);
    if ((line.entry.disabledReason ?? line.command.enabled?.(ctx)) !== undefined) return;
    const { source } = chain.spec;
    closeFrom(0);
    void host.registry.run(line.command.id, line.entry.args, source, true);
  }

  /** The item of an open level at `id`, if it is one. */
  function itemAt(id: Optional<string>): Optional<{ n: number; line: Line }> {
    const levels = chain?.levels ?? [];
    for (let n = 0; n < levels.length; n++) {
      const prefix = `${menuId(n)}/`;
      if (!id?.startsWith(prefix)) continue;
      const key = id.slice(prefix.length).split("/")[0];
      const line = levels[n]?.lines.find((l) => l.key === key);
      return line && { n, line };
    }
    return undefined;
  }

  function levelNode(ctx: BuildContext, n: number, level: Level, spec: MenuSpec): UiNode {
    const { t, msg } = ctx;
    const commandCtx = host.registry.context(spec.source, true);
    const next = chain?.levels[n + 1];
    const iconSlot = level.lines.some(
      (l) =>
        l.kind === "command" &&
        (l.command.icon !== undefined || l.command.checked || l.entry.checked),
    );
    const caption = textStyle(t.type.caption);
    const item = (line: Exclude<Line, { kind: "separator" }>): UiNode => {
      const id = `${menuId(n)}/${line.key}`;
      const on = level.highlight === line.key;
      const opened = line.kind === "submenu" && next !== undefined && on;
      let label: string;
      let glyph: Optional<IconName>;
      let disabled: Optional<string>;
      let checked = false;
      let shortcut: Optional<string>;
      if (line.kind === "submenu") {
        label = line.entry.title(msg);
      } else {
        const c = line.command;
        label = line.entry.label?.(msg) ?? c.title(msg);
        glyph = line.entry.icon ?? c.icon;
        disabled = (line.entry.disabledReason ?? c.enabled?.(commandCtx))?.(msg);
        checked = line.entry.checked?.() ?? c.checked?.(commandCtx) ?? false;
        shortcut = line.entry.keyless ? undefined : host.keysOf(c)[0];
      }
      const color = disabled === undefined ? t.color.text.primary : t.color.text.disabled;
      const subOpen = next !== undefined;
      return {
        key: line.key,
        role: "menuitem",
        name: label,
        focusable: true,
        autoFocus: level.focus === line.key,
        states: {
          selected: on,
          ...(checked && { checked }),
          ...(disabled !== undefined && { disabled: true }),
          ...(line.kind === "submenu" && { expanded: opened }),
        },
        ...(disabled !== undefined && { tooltip: { title: label, reason: disabled } }),
        style: {
          flexDirection: "row",
          alignItems: "center",
          flexShrink: 0,
          gap: t.space[2],
          height: t.size.row,
          margin: [0, t.space[1]],
          padding: [0, t.space[2]],
          radius: t.radius.sm,
          cursor: "default",
          ...(on && { background: t.color.state.press }),
        },
        onFocus() {
          if (chain?.levels[n] !== level || level.highlight === line.key) return;
          level.highlight = line.key;
          // Moving off a submenu's item from the keyboard closes that submenu.
          if (subOpen) closeFrom(n + 1);
          host.rebuild();
        },
        onPointerMove() {
          // While a submenu is open its siblings wait for their hover intent: the safe triangle.
          if (!subOpen && !on) host.focus(id);
        },
        hoverIntent:
          line.kind === "submenu"
            ? {
                delay: t.motion.delay.submenu,
                onIntent: () => {
                  host.focus(id);
                  openSubmenu(n, line, false);
                },
                ...(opened && { safeTriangle: menuId(n + 1) }),
              }
            : subOpen
              ? {
                  delay: 0,
                  onIntent: () => {
                    closeFrom(n + 1);
                    host.focus(id);
                  },
                }
              : undefined,
        onClick: () => activate(n, line, false),
        children: [
          ...(iconSlot
            ? [
                {
                  key: "icon",
                  style: {
                    width: 16,
                    height: 16,
                    flexShrink: 0,
                    alignItems: "center" as const,
                    justifyContent: "center" as const,
                    color: disabled === undefined ? t.color.text.secondary : t.color.text.disabled,
                  },
                  children: checked
                    ? [{ ...icon("check", 14), style: { color } }]
                    : glyph
                      ? [icon(glyph, t.size.icon)]
                      : [],
                },
              ]
            : []),
          {
            key: "label",
            text: {
              content: label,
              style: textStyle(t.type.body),
            },
            style: { color, flexGrow: 1, flexShrink: 1, minWidth: 0 },
          },
          ...(shortcut !== undefined
            ? [
                {
                  key: "keys",
                  text: { content: shortcut, style: caption },
                  style: {
                    color: t.color.text.tertiary,
                    flexShrink: 0,
                    padding: [0, 0, 0, 16] as const,
                  },
                },
              ]
            : []),
          ...(line.kind === "submenu"
            ? [
                {
                  key: "chevron",
                  style: {
                    width: 16,
                    height: 16,
                    flexShrink: 0,
                    alignItems: "center" as const,
                    justifyContent: "center" as const,
                    color: t.color.text.tertiary,
                  },
                  children: [icon("chevron-right", 14)],
                },
                {
                  // The submenu's anchor: the menu's edges beside the item, a padding above it,
                  // so the submenu's first item lines up with this one.
                  key: "anchor",
                  pointerEvents: "none" as const,
                  style: {
                    position: "absolute" as const,
                    left: -t.space[1],
                    right: -t.space[1],
                    top: -t.space[1],
                    bottom: 0,
                  },
                },
              ]
            : []),
        ],
      };
    };
    return {
      key: `menu-${n}`,
      role: "menu",
      focusable: true,
      // Opened by the pointer, the menu itself takes the focus, so keys reach it unhighlighted.
      autoFocus: n === 0 && !spec.keyboard,
      presence: n === 0 ? "fade-slide" : "fade",
      portal: {
        layer: "overlay",
        anchor:
          n === 0
            ? {
                to: spec.anchor,
                placement: "bottom-start",
                offset: typeof spec.anchor === "string" ? t.space[1] : 2,
              }
            : {
                to: `${menuId(n - 1)}/${chain?.levels[n - 1]?.highlight}/anchor`,
                placement: "right-start",
                offset: t.space[1],
              },
        onDismiss: (reason) => closeFrom(reason === "escape" ? n : 0),
      },
      style: {
        flexDirection: "column",
        minWidth: 200,
        maxWidth: 360,
        // Too tall for the window, which keeps it 8 from its edges, it scrolls.
        overflow: "scroll",
        scrollAxis: "y",
        padding: [t.space[1], 0],
        background: t.color.surface.overlay,
        radius: t.radius.md,
        border: { width: t.stroke.hairline, color: t.color.border.default },
        ...elevationStyle(t, "mid"),
      },
      onKeyDown(e) {
        const line = level.lines.find((l) => l.key === level.highlight);
        if (e.chord === "Right" || e.chord === "Enter" || e.chord === "Space") {
          if (!line) return;
          e.stop();
          activate(n, line, true);
        } else if (e.chord === "Left" && n > 0) {
          e.stop();
          closeFrom(n);
        } else if (e.chord === "Tab" || e.chord === "Shift+Tab") {
          e.stop();
          closeFrom(0);
        }
      },
      children: level.lines.map((line) =>
        line.kind === "separator"
          ? {
              key: line.key,
              style: { height: t.space[2], flexShrink: 0, justifyContent: "center" },
              children: [
                {
                  key: "rule",
                  style: { height: t.stroke.hairline, background: t.color.border.subtle },
                },
              ],
            }
          : item(line),
      ),
    };
  }

  /** Where a press on a menu button began, so a drag onto an item and a release runs it. */
  let pressed: Optional<{ readonly x: number; readonly y: number; readonly at: number }>;

  /** Opens a menu, closing any chain that is open; a path that names no submenu throws. */
  function open(spec: MenuSpec): void {
    const root = levelOf(menuLines(spec.entries, host.registry), spec.keyboard, spec.active);
    const levels = [root];
    for (const key of spec.path ?? []) {
      const parent = levels[levels.length - 1] as Level;
      const line = parent.lines.find((l) => l.kind === "submenu" && l.key === key);
      if (line?.kind !== "submenu") throw new Error(`No submenu "${key}" in this menu.`);
      levels[levels.length - 1] = { ...parent, highlight: key, focus: undefined };
      levels.push(levelOf(line.lines, true));
    }
    closeFrom(0);
    if (root.lines.length === 0) return;
    chain = { spec, levels };
    host.rebuild();
  }

  return {
    open,

    close(): void {
      closeFrom(0);
    },

    get popup(): Nullable<"menu"> {
      return chain ? "menu" : null;
    },

    context(entries, { x, y, keyboard }) {
      open({ entries, anchor: [x, y], keyboard: keyboard === true, source: "context-menu" });
    },

    button(entries) {
      const below = (anchor: string, keyboard: boolean) =>
        open({ entries: entries(), anchor, keyboard, source: "menu" });
      return {
        onClick(e: UiPointerEvent) {
          // A press has opened it already.
          if (e.keyboard) below(e.nodeId, true);
        },
        onPointerDown(e: UiPointerEvent) {
          if (e.button !== 0) return;
          pressed = { x: e.x, y: e.y, at: host.now() };
          // Opened by the pointer: nothing is highlighted until the pointer or a key moves.
          below(e.nodeId, false);
        },
        onPointerMove(e: UiPointerEvent) {
          const found = pressed && itemAt(host.pick(e.x, e.y));
          if (found) host.focus(`${menuId(found.n)}/${found.line.key}`);
        },
        onPointerUp(e: UiPointerEvent) {
          const from = pressed;
          pressed = undefined;
          if (!from) return;
          const held =
            Math.hypot(e.x - from.x, e.y - from.y) > 4 || host.now() - from.at > dragSelectMs;
          const found = held ? itemAt(host.pick(e.x, e.y)) : undefined;
          if (found) activate(found.n, found.line, false);
        },
      };
    },

    frame(): void {
      const now = host.now();
      const kept = leaving.filter((l) => l.until > now);
      if (kept.length === leaving.length) return;
      leaving = kept;
      host.rebuild();
    },

    nodes(ctx: BuildContext): UiNode[] {
      exitMs = ctx.t.motion.exit.durationMs;
      dragSelectMs = ctx.t.motion.delay.menuDragSelect;
      const current = chain;
      built = current
        ? current.levels.map((level, n) => {
            host.fade(menuId(n), true);
            return levelNode(ctx, n, level, current.spec);
          })
        : [];
      const keys = new Set(built.map((b) => b.key));
      return [...leaving.filter((l) => !keys.has(l.node.key)).map((l) => l.node), ...built];
    },
  };
}
