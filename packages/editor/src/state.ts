import { createSignal, getObserver } from "solid-js";

/**
 * State the Editor's logic writes and reads back at once; reads in a reactive scope track it.
 *
 * Rules for the Editor's logic modules (`.ts`, no JSX):
 * - Observable state is `state()` alone, and derived values are plain functions, never memos: a
 *   memo holds the value of the last flush, so a read right after a write would see the old one.
 *   A read right after a write, or a read-modify-write, always sees the latest value.
 * - Logic methods are called from event handlers, effects' apply functions, after an `await`, or
 *   outside any owner: a write in a component body or a memo's compute throws. Factories give
 *   initial values to `state(initial)` and never `set` while they construct.
 * - A component's own UI state (open or closed, hover, a draft in an input) uses `createSignal`;
 *   only what the logic reads back is `state()`, and UI state that must outlive the component,
 *   kept on a Session-level object with `keptWith`, since each component made again reads it.
 * - No async memos or transitions: they rely on committed values, and `state()` reads the latest.
 */
export interface State<T> {
  readonly get: () => T;
  set(value: T): void;
}

/**
 * One value per `owner`, made by `make` on first use and kept for as long as `owner` lasts: a
 * panel's view kept on an object of its Session that outlives the panel, such as the Undo stack
 * through the App's rebuilds, so the panel made again shows what it left.
 */
export function keptWith<K extends object, V>(make: () => V): (owner: K) => V {
  const kept = new WeakMap<K, V>();
  return (owner) => {
    let value = kept.get(owner);
    if (value === undefined) {
      value = make();
      kept.set(owner, value);
    }
    return value;
  };
}

export function state<T>(initial: T): State<T> {
  let now = initial;
  const [version, bump] = createSignal(0);
  return {
    get: () => {
      // Logic reads its state where nothing tracks, an effect's apply among them, on purpose.
      if (getObserver()) version();
      return now;
    },
    set(value) {
      if (Object.is(value, now)) return;
      now = value;
      bump((v) => v + 1);
    },
  };
}
