import { InputModifier, type Nullable, type Optional } from "@icicle-engine/core";
import type {
  DesignTokens,
  UiColor,
  UiKeyEvent,
  UiNode,
  UiStyle,
  UiSurface,
  UiVirtual,
} from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import type { MenuEntry, Menus } from "../menus/menu.ts";
import { createListSelection } from "../selection/list.ts";
import type { Selection } from "../selection/selection.ts";
import { textStyle } from "./controls.ts";

const { Alt: ALT } = InputModifier;

export interface ListOptions<K> {
  readonly panel: string;
  /** The node key of the virtual list or grid, and of what stands for an empty one. */
  readonly key: string;
  /** The rows shown, in order: not those folded away or filtered out. */
  readonly rows: () => readonly K[];
  readonly get: () => Selection<K>;
  readonly set: (next: Selection<K>) => void;
  readonly surface: () => Optional<UiSurface>;
  readonly rebuild: () => void;
  readonly requestFrame: () => void;
  /** What a double click on a row does. */
  readonly activate?: Optional<(id: K) => void>;
  readonly menus?: Optional<Menus>;
  /** The context menu of a row, or of the blank around the rows for null. */
  readonly menu?: Optional<(id: Nullable<K>) => readonly MenuEntry[]>;
  readonly rename?: Optional<{
    /** The accessible name of the field a row is renamed in. */
    readonly label: (m: Messages) => string;
    /** The name the field starts with. */
    readonly name: (id: K) => string;
    /** Gives `id` a name other than its own. */
    readonly commit: (id: K, name: string) => void;
  }>;
}

/** A Panel's list, tree or grid: its Selection, keys, context menu, reveal and inline rename. */
export interface List<K> {
  /**
   * `list`, or what stands for an empty one, with the list's keys, presses and context menu; `keys`
   * takes a key on row `at` first.
   */
  node(list: UiNode, keys?: (e: UiKeyEvent, id: K, at: number) => boolean): UiNode;
  /** `row` as the row of `id`. */
  row(id: K, row: UiNode): UiNode;
  /** The selection color of `id`'s row; nothing when it is not selected. */
  background(t: DesignTokens, id: K): Optional<UiColor>;
  /** Selects `id` alone and focuses its row. */
  go(id: K): void;
  /** Scrolls the row of `id` to the middle, unless it shows, once it is laid out. */
  reveal(id: K): void;
  /** Focuses the row of `id` once it is laid out, or the list, unless it is not. */
  focus(id?: K): void;
  /** The row the keyboard focus is on. */
  readonly focused: Optional<K>;
  /** Reveals the row of `id` and turns its name into a text field: Enter or leaving it commits, Esc drops. */
  startRename(id: K): void;
  /** The field the name of `id` is while it is renamed, in place of its label. */
  renameBox(ctx: BuildContext, id: K, token: "body" | "caption", style: UiStyle): Optional<UiNode>;
  /** Once a frame: scrolls to and focuses what was asked for. */
  frame(): void;
}

export function createList<K>(options: ListOptions<K>): List<K> {
  const { panel, key, rows, get, surface, rebuild, requestFrame, menus, menu, rename } = options;
  const list = createListSelection(options);
  /** What each build of the list shows, so a row is found in the layout it was laid out in. */
  const builds = new WeakMap<UiNode, { readonly n: number; readonly ids: readonly K[] }>();
  let built = 0;
  /** What to scroll to or focus; a row that builds later than `after` do not show is not waited for. */
  let wanted: Optional<{
    readonly id: Optional<K>;
    readonly focus: boolean;
    readonly after: number;
  }>;
  let renaming: Optional<{ readonly id: K; draft: string }>;

  /** The list as last laid out; its rows are virtual, unless it is empty. */
  function laid() {
    const s = surface();
    const box = s?.tree.findKey(key);
    const build = box && builds.get(box.node);
    return s && box && build ? { s, box, virtual: box.node.virtual, ...build } : undefined;
  }
  /** The row the focus is on, in the list as last laid out. */
  function focusedRow() {
    const now = laid();
    const focused = now?.s.state.focusedId;
    const at = focused == null ? undefined : now?.s.tree.virtualIndexOf(focused);
    const id = at === undefined ? undefined : now?.ids[at];
    return now?.virtual && at !== undefined && id !== undefined
      ? { ...now, virtual: now.virtual, at, id }
      : undefined;
  }

  /** Does what is wanted in the layout there is; false while it may yet come. */
  function settle({ id, focus, after }: NonNullable<typeof wanted>): boolean {
    const now = laid();
    if (id === undefined) {
      if (now) now.s.focus(now.box.id);
      return true;
    }
    if (!now) return false;
    const { s, box, virtual } = now;
    const at = now.ids.indexOf(id);
    if (at < 0 || !virtual) return now.n > after;
    if (focus) {
      s.focusIndex(box.id, at);
      return true;
    }
    const { columns, pitch } = spacing(virtual, box.contentWidth);
    const top = Math.floor(at / columns) * pitch;
    const [x, y] = s.tree.scrollPosition(box.id);
    if (top < y || top + virtual.rowHeight > y + box.height) {
      const middle = top + (virtual.rowHeight - box.height) / 2;
      s.tree.scrollTo(box.id, x, Math.max(0, Math.min(box.scrollHeight - box.height, middle)));
      requestFrame();
    }
    return true;
  }
  function want(id: Optional<K>, focus: boolean) {
    const next = { id, focus, after: built };
    wanted = settle(next) ? undefined : next;
    if (!wanted) return;
    rebuild();
    requestFrame();
  }

  /** Ends the rename, `keep`ing what was typed, and `back` puts the focus on its row. */
  function endRename(keep: boolean, back: boolean) {
    const was = renaming;
    if (!was || !rename) return;
    renaming = undefined;
    if (back) want(was.id, true);
    if (keep && was.draft !== "" && was.draft !== rename.name(was.id))
      rename.commit(was.id, was.draft);
    rebuild();
  }

  const openMenu = (id: Nullable<K>, e: Parameters<Menus["context"]>[1]) =>
    menu && menus?.context(menu(id), e);

  function onKeyDown(
    e: UiKeyEvent,
    keys: Optional<(e: UiKeyEvent, id: K, at: number) => boolean>,
  ): void {
    const now = focusedRow();
    if (!now || e.modifiers & ALT) return;
    if (keys?.(e, now.id, now.at)) {
      e.stop();
      return;
    }
    const { s, box, virtual, at } = now;
    const { columns, pitch } = spacing(virtual, box.contentWidth);
    const page = Math.max(1, Math.floor(box.height / pitch) - 1) * columns;
    let { key: pressed } = e;
    let by = page;
    if (virtual.cellWidth !== undefined) {
      // In a grid, Left and Right step one tile as a list steps a row, and Up and Down a row of tiles.
      if (pressed === "ArrowUp" || pressed === "ArrowDown") {
        pressed = pressed === "ArrowUp" ? "PageUp" : "PageDown";
        by = columns;
      } else if (pressed === "ArrowLeft" || pressed === "ArrowRight") {
        pressed = pressed === "ArrowLeft" ? "ArrowUp" : "ArrowDown";
      }
    }
    const to = list.key({ key: pressed, modifiers: e.modifiers }, at, by);
    if (to === undefined) return;
    s.focusIndex(box.id, to);
    e.stop();
  }

  return {
    node(node, keys) {
      const listed: UiNode = {
        ...node,
        focusable: true,
        defaultFocus: true,
        onKeyDown: (e) => onKeyDown(e, keys),
        onPointerDown(e) {
          if (e.targetId === e.nodeId && e.button === 0) list.press(null, e.modifiers);
        },
        ...(menu && {
          onRightClick(e) {
            if (!node.virtual || e.targetId === e.nodeId) openMenu(null, e);
          },
        }),
      };
      builds.set(listed, { n: ++built, ids: rows() });
      return listed;
    },

    row: (id, row) => ({
      ...row,
      states: { ...row.states, selected: get().ids.includes(id) },
      onPointerDown(e) {
        if (e.button === 0) list.press(id, e.modifiers);
      },
      onClick(e) {
        list.release(id, false);
        if (e.clickCount === 2) options.activate?.(id);
      },
      ...(menu && {
        onRightClick(e) {
          if (!get().ids.includes(id)) {
            list.press(id, 0);
            list.release(id, false);
          }
          openMenu(id, e);
        },
      }),
    }),

    background(t, id) {
      if (!get().ids.includes(id)) return undefined;
      return surface()?.focusedPanel() === panel
        ? t.color.selection.focused
        : t.color.selection.unfocused;
    },

    go(id) {
      list.press(id, 0);
      list.release(id, false);
      want(id, true);
    },

    reveal: (id) => want(id, false),

    focus: (id) => want(id, true),

    get focused() {
      return focusedRow()?.id;
    },

    startRename(id) {
      if (!rename) return;
      endRename(true, false);
      renaming = { id, draft: rename.name(id) };
      want(id, false);
      rebuild();
    },

    renameBox({ t, msg }, id, token, style) {
      const now = renaming;
      if (!rename || now?.id !== id) return undefined;
      return {
        key: `${key}-rename`,
        role: "textbox",
        name: rename.label(msg),
        autoFocus: true,
        textInput: {
          value: now.draft,
          style: textStyle(t.type[token]),
          selectOnFocus: true,
          selectionColor: t.color.selection.focused,
          onChange(text) {
            now.draft = text;
            rebuild();
          },
          onSubmit: () => endRename(true, true),
          onEscape: () => endRename(false, true),
        },
        style: {
          minWidth: 0,
          padding: [0, 4],
          radius: t.radius.sm,
          background: t.color.surface.input,
          border: { width: t.stroke.hairline, color: t.color.focus.ring },
          color: t.color.text.primary,
          ...style,
        },
        onBlur() {
          if (renaming === now) endRename(true, false);
        },
      };
    },

    frame() {
      // Only the Active row is renamed.
      if (renaming && get().active !== renaming.id) endRename(false, false);
      if (wanted && settle(wanted)) wanted = undefined;
    },
  };
}

/** The columns a virtual list or grid lays out in `width`, and how far apart its rows are. */
function spacing({ cellWidth, gap = 0, rowHeight }: UiVirtual, width: number) {
  if (cellWidth === undefined) return { columns: 1, pitch: rowHeight };
  return {
    columns: Math.max(1, Math.floor((width + gap) / (cellWidth + gap))),
    pitch: rowHeight + gap,
  };
}
