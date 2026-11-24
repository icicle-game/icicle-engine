import { signal } from "@preact/signals";

/**
 * State the Editor's logic writes and reads back at once; reads in a reactive scope track it.
 *
 * Logic modules keep their observable state in `state()` alone and write derived values as plain
 * functions, so a read right after a write, or a read-modify-write, always sees the latest value.
 */
export interface State<T> {
  readonly get: () => T;
  set(value: T): void;
}

export function state<T>(initial: T): State<T> {
  let now = initial;
  const version = signal(0);
  return {
    get: () => {
      void version.value;
      return now;
    },
    set(value) {
      if (Object.is(value, now)) return;
      now = value;
      // `peek`, so a set inside an effect does not subscribe that effect to its own write.
      version.value = version.peek() + 1;
    },
  };
}
