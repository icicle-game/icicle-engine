import type { Optional } from "@icicle-engine/core/protocol-client";
import { createEffect, createRoot, flush } from "solid-js";
import { expect, onTestFinished, test, vi } from "vitest";
import { state } from "./state.ts";

/** Runs `effect` with whatever `read` returns after each flush, until the test ends. */
function watch<T>(read: () => T, effect: (value: T) => void): void {
  createRoot((dispose) => {
    onTestFinished(dispose);
    createEffect(read, effect);
  });
  flush();
}

test("a value set is read back at once, before any flush", () => {
  const count = state(1);
  count.set(2);
  expect(count.get()).toBe(2);
});

test("a reactive read hears each new value, but not one equal to the last", () => {
  const count = state(1);
  const heard: number[] = [];
  watch(count.get, (value) => void heard.push(value));

  count.set(2);
  flush();
  count.set(2);
  flush();
  count.set(3);
  flush();

  expect(heard).toEqual([1, 2, 3]);
});

test("values set in one tick reach a reactive read once, as the last of them", () => {
  const count = state(1);
  const heard: number[] = [];
  watch(count.get, (value) => void heard.push(value));

  count.set(2);
  count.set(3);
  flush();

  expect(heard).toEqual([1, 3]);
});

test("logic called from an effect reads a value with no warning that it will not update", () => {
  const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
  onTestFinished(() => warn.mockRestore());
  const source = state(1);
  const other = state("logic's own");
  let read: Optional<string>;
  watch(source.get, () => {
    read = other.get();
  });

  expect(read).toBe("logic's own");
  expect(warn).not.toHaveBeenCalled();
});

test("an effect sets a value from another it reads", () => {
  const source = state(1);
  const copy = state(0);
  watch(source.get, (value) => copy.set(value));

  source.set(2);
  flush();

  expect(copy.get()).toBe(2);
});
