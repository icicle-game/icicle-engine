import { fireEvent, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { expect, test } from "vitest";
import { Counter } from "./counter.tsx";
import { counterState } from "./counter-state.ts";

test("a Solid component renders and updates on a click", async () => {
  const state = counterState();
  render(() => <Counter state={state} />);
  const button = screen.getByRole("button");
  expect(button.textContent).toBe("0 × 2 = 0");
  fireEvent.click(button);
  // Writes apply on the next microtask; flush() applies them now.
  flush();
  expect(button.textContent).toBe("1 × 2 = 2");
  state.dispose();
});
