import type { JSX } from "@solidjs/web";
import type { CounterState } from "./counter-state.ts";

export function Counter(props: { state: CounterState }): JSX.Element {
  return (
    <button type="button" onClick={() => props.state.increment()}>
      {props.state.count()} × 2 = {props.state.doubled()}
    </button>
  );
}
