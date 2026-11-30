import { InputModifier, type Nullable, type Optional } from "@icicle-engine/core";
import { type Selection, selectionOf, withAdded, withToggled } from "./selection.ts";

const { Shift: SHIFT, Control: CTRL } = InputModifier;

export interface ListSelectionOptions<K> {
  /** The rows shown, in order: not those folded away or filtered out. */
  readonly rows: () => readonly K[];
  readonly get: () => Selection<K>;
  readonly set: (next: Selection<K>) => void;
}

/** How a list's clicks and keys change its Selection; a Panel calls it from its rows' events. */
export interface ListSelection<K> {
  /** The row a Shift run starts from. */
  readonly anchor: Nullable<K>;
  /** A press on a row, or on the list's empty space for null. */
  press(id: Nullable<K>, modifiers: number): void;
  /** The press on `id` ends; `dragged` when it became a drag. */
  release(id: K, dragged: boolean): void;
  /**
   * A key on the row at index `focus` of `rows`: arrows, Home, End and PageUp / PageDown by `page`
   * rows move and select, Shift extends from the anchor, Ctrl only moves; Space selects the row,
   * Ctrl+Space toggles it. The index to focus next, or nothing for a key it does not take.
   */
  key(
    e: { readonly key: string; readonly modifiers: number },
    focus: number,
    page: number,
  ): Optional<number>;
}

export function createListSelection<K>(options: ListSelectionOptions<K>): ListSelection<K> {
  const { rows, get, set } = options;
  let anchor: Nullable<K> = null;
  /** A selected row pressed without a modifier, which a release without a drag selects alone. */
  let pending: Nullable<K> = null;

  const only = (id: K) => {
    anchor = id;
    set(selectionOf([id]));
  };
  /** The rows from the anchor to `id`, `id` last; just `id` when the anchor is not shown. */
  const run = (id: K): K[] => {
    const shown = rows();
    const from = anchor === null ? -1 : shown.indexOf(anchor);
    const to = shown.indexOf(id);
    if (from < 0 || to < 0) return [id];
    const step = from <= to ? 1 : -1;
    const out: K[] = [];
    for (let i = from; i !== to + step; i += step) out.push(shown[i] as K);
    return out;
  };
  const extend = (id: K, add: boolean) => {
    anchor ??= id;
    const span = run(id);
    set(add ? withAdded(get(), span) : selectionOf(span));
  };

  return {
    get anchor() {
      return anchor;
    },
    press(id, modifiers) {
      pending = null;
      if (id === null) {
        if (!(modifiers & (SHIFT | CTRL))) set(selectionOf<K>([]));
        return;
      }
      if (modifiers & SHIFT) return extend(id, (modifiers & CTRL) !== 0);
      if (modifiers & CTRL) {
        anchor = id;
        return set(withToggled(get(), id));
      }
      // A press on a selected row waits for its release, so the rows can be dragged together.
      if (get().ids.includes(id)) pending = id;
      else only(id);
    },
    release(id, dragged) {
      if (pending === id && !dragged) only(id);
      pending = null;
    },
    key({ key, modifiers }, focus, page) {
      const shown = rows();
      const last = shown.length - 1;
      const to: Optional<number> = {
        ArrowUp: focus - 1,
        ArrowDown: focus + 1,
        Home: 0,
        End: last,
        PageUp: focus - page,
        PageDown: focus + page,
      }[key];
      if (to !== undefined) {
        const at = Math.max(0, Math.min(last, to));
        const id = shown[at];
        if (id === undefined) return undefined;
        if (modifiers & SHIFT) extend(id, (modifiers & CTRL) !== 0);
        else if (!(modifiers & CTRL)) only(id);
        return at;
      }
      const id = shown[focus];
      if (key !== " " || id === undefined || modifiers & SHIFT) return undefined;
      if (modifiers & CTRL) {
        anchor = id;
        set(withToggled(get(), id));
      } else only(id);
      return focus;
    },
  };
}
