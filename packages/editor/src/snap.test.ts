import { expect, test } from "vitest";
import { activeSnap, defaultSnap } from "./snap.ts";

const keys = (held: Partial<{ ctrlKey: boolean; metaKey: boolean; shiftKey: boolean }> = {}) => ({
  ctrlKey: false,
  metaKey: false,
  shiftKey: false,
  ...held,
});

test("a drag snaps while snapping is on or Mod is held, not both; Mod is ⌘ on macOS, where Ctrl is not", () => {
  expect(activeSnap(false, defaultSnap, keys(), false)).toBeUndefined();
  expect(activeSnap(false, defaultSnap, keys({ ctrlKey: true }), false)).toEqual(defaultSnap);
  expect(activeSnap(true, defaultSnap, keys(), false)).toEqual(defaultSnap);
  expect(activeSnap(true, defaultSnap, keys({ ctrlKey: true }), false)).toBeUndefined();

  expect(activeSnap(false, defaultSnap, keys({ metaKey: true }), true)).toEqual(defaultSnap);
  expect(activeSnap(false, defaultSnap, keys({ ctrlKey: true }), true)).toBeUndefined();
  expect(activeSnap(false, defaultSnap, keys({ metaKey: true }), false)).toBeUndefined();
});

test("the default steps are a meter, 15° and 0.1; Shift makes them finer: 0.1, 5° and 0.05", () => {
  expect(defaultSnap).toEqual({ translate: 1, rotate: 15, scale: 0.1 });
  const fine = activeSnap(true, defaultSnap, keys({ shiftKey: true }), false);
  expect(fine?.translate).toBeCloseTo(0.1, 12);
  expect(fine?.rotate).toBeCloseTo(5, 12);
  expect(fine?.scale).toBeCloseTo(0.05, 12);
  expect(activeSnap(false, defaultSnap, keys({ shiftKey: true }), false)).toBeUndefined();
});
