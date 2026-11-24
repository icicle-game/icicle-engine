import { type Accessor, createMemo, createRoot, createSignal } from "solid-js";

export interface CounterState {
  readonly count: Accessor<number>;
  readonly doubled: Accessor<number>;
  increment(): void;
  dispose(): void;
}

/** Long-lived state made outside any component, as the Editor's logic modules are. */
export function counterState(): CounterState {
  return createRoot((dispose) => {
    const [count, setCount] = createSignal(0);
    const doubled = createMemo(() => count() * 2);
    return { count, doubled, increment: () => setCount((c) => c + 1), dispose };
  });
}
