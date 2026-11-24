import { effect } from "@preact/signals";
import { expect, onTestFinished, test } from "vitest";
import { state } from "./state.ts";

test("a value set is read back at once", () => {
  const count = state(1);
  count.set(2);
  expect(count.get()).toBe(2);
});

test("a reactive read hears each new value, but not one equal to the last", () => {
  const count = state(1);
  const heard: number[] = [];
  onTestFinished(effect(() => void heard.push(count.get())));

  count.set(2);
  count.set(2);
  count.set(3);

  expect(heard).toEqual([1, 2, 3]);
});

test("a value set where it is read reactively does not make that read hear itself", () => {
  const source = state(1);
  const copy = state(0);
  let runs = 0;
  onTestFinished(
    effect(() => {
      runs++;
      copy.set(source.get());
    }),
  );

  source.set(2);

  expect(copy.get()).toBe(2);
  expect(runs).toBe(2);
});
