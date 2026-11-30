import { InputModifier, type Nullable } from "@icicle-engine/core";

const { Shift: SHIFT, Control: CTRL } = InputModifier;

/** An ordered set of ids, the Selection by Selection id or an Asset Selection, and its Active one. */
export interface Selection<K = string> {
  readonly ids: readonly K[];
  /** One of `ids`; null only when there are none. */
  readonly active: Nullable<K>;
}

export const NO_SELECTION: Selection<never> = { ids: [], active: null };

/** `ids` without repeats; `active` when it is one of them, else the last. */
export function selectionOf<K>(ids: readonly K[], active?: Nullable<K>): Selection<K> {
  const unique = [...new Set(ids)];
  const kept = active != null && unique.includes(active) ? active : (unique.at(-1) ?? null);
  return { ids: unique, active: kept };
}

/** `s` and `ids` after it; the last of `ids` becomes Active, already selected or not. */
export function withAdded<K>(s: Selection<K>, ids: readonly K[]): Selection<K> {
  return selectionOf([...s.ids, ...ids], ids.at(-1) ?? s.active);
}

/** `s` without `ids`; when the Active one goes, the last one left is Active. */
export function withRemoved<K>(s: Selection<K>, ids: readonly K[]): Selection<K> {
  return selectionOf(
    s.ids.filter((id) => !ids.includes(id)),
    s.active,
  );
}

/** `s` with each id as `to` gives it; `s` itself when none changes. */
export function withRenamed<K>(s: Selection<K>, to: (id: K) => K): Selection<K> {
  return s.ids.every((id) => to(id) === id)
    ? s
    : selectionOf(s.ids.map(to), s.active === null ? null : to(s.active));
}

/** `s` with `id` added and Active, or removed when it was selected. */
export function withToggled<K>(s: Selection<K>, id: K): Selection<K> {
  return s.ids.includes(id) ? withRemoved(s, [id]) : withAdded(s, [id]);
}

/** After a Viewport click on `id` (null for nothing): replaced; Shift adds or makes Active; Ctrl toggles. */
export function clicked<K>(s: Selection<K>, id: Nullable<K>, modifiers: number): Selection<K> {
  if (id === null) return modifiers & (SHIFT | CTRL) ? s : NO_SELECTION;
  if (modifiers & SHIFT) return withAdded(s, [id]);
  if (modifiers & CTRL) return withToggled(s, id);
  return selectionOf([id]);
}

/**
 * After a Viewport box found `ids`, most pixels first: replaced, Shift adds, Ctrl subtracts. The
 * Active one stays while it is selected, else the first found that is.
 */
export function boxed<K>(s: Selection<K>, ids: readonly K[], modifiers: number): Selection<K> {
  const next =
    modifiers & SHIFT
      ? [...s.ids, ...ids]
      : modifiers & CTRL
        ? s.ids.filter((id) => !ids.includes(id))
        : ids;
  const active =
    s.active !== null && next.includes(s.active) ? s.active : ids.find((id) => next.includes(id));
  return selectionOf(next, active);
}

/** Every one of `all` that `s` does not hold. */
export function inverted<K>(s: Selection<K>, all: readonly K[]): Selection<K> {
  return selectionOf(all.filter((id) => !s.ids.includes(id)));
}
