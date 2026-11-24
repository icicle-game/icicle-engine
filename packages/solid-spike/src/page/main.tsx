import { render } from "@solidjs/web";
import { Counter } from "../counter.tsx";
import { counterState } from "../counter-state.ts";

/** What the Editor page's entry does: one render() of the Editor into its root. */
export function mount(root: HTMLElement): () => void {
  const state = counterState();
  const unmount = render(() => <Counter state={state} />, root);
  return () => {
    unmount();
    state.dispose();
  };
}
