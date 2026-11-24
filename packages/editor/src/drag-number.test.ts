import { afterEach, expect, test } from "vitest";
import { dragNumber } from "./drag-number.ts";

const pointer = (type: string, clientX: number, init: PointerEventInit = {}) =>
  new PointerEvent(type, { clientX, bubbles: true, ...init });

/** Drags from x 100 through `moves`, then lets go; the values written, and their gestures. */
function drag(
  value: number,
  step: number,
  moves: (number | [number, PointerEventInit])[],
  options: { integer?: boolean; click?: () => void } = {},
) {
  const writes: { value: number; gesture: object }[] = [];
  const target = document.createElement("input");
  document.body.append(target);
  const down = pointer("pointerdown", 100);
  Object.defineProperty(down, "target", { value: target });
  dragNumber(value, step, (value, gesture) => writes.push({ value, gesture }), options)(down);
  for (const move of moves) {
    const [x, init] = typeof move === "number" ? [move, {}] : move;
    dispatchEvent(pointer("pointermove", x, init));
  }
  return { writes, up: () => dispatchEvent(pointer("pointerup", 0)) };
}

afterEach(() => document.body.replaceChildren());

test("a drag writes nothing until the pointer has moved a few pixels, then one step a pixel", () => {
  const { writes, up } = drag(1, 0.1, [101, 102, 110]);
  up();
  expect(writes.map((w) => w.value)).toEqual([2]);
});

test("every write of one drag passes the same gesture, and the next drag another", () => {
  const first = drag(0, 1, [110, 120]);
  first.up();
  const second = drag(0, 1, [110]);
  second.up();
  expect(first.writes[0]?.gesture).toBe(first.writes[1]?.gesture);
  expect(second.writes[0]?.gesture).not.toBe(first.writes[0]?.gesture);
});

test("Shift drags ten times finer", () => {
  const { writes, up } = drag(0, 0.1, [[150, { shiftKey: true }]]);
  up();
  expect(writes.map((w) => w.value)).toEqual([0.5]);
});

test("Ctrl or Cmd snaps to whole steps", () => {
  const { writes, up } = drag(0.04, 0.1, [
    [127, { ctrlKey: true }],
    [137, { metaKey: true }],
  ]);
  up();
  expect(writes.map((w) => w.value)).toEqual([2.7, 3.7]);
});

test("an integer field always snaps to whole numbers", () => {
  const { writes, up } = drag(2, 1, [[115, { shiftKey: true }]], { integer: true });
  up();
  expect(writes.map((w) => w.value)).toEqual([4]);
});

test("Esc puts back the value the drag began from, in the same gesture, and ends the drag", () => {
  const { writes } = drag(1, 1, [110]);
  dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }));
  dispatchEvent(pointer("pointermove", 150));
  expect(writes.map((w) => w.value)).toEqual([11, 1]);
  expect(writes[1]?.gesture).toBe(writes[0]?.gesture);
});

test("the page shows the drag cursor while a drag goes on", () => {
  const { up } = drag(0, 1, [110]);
  expect(document.body.dataset.dragging).toBe("number");
  up();
  expect(document.body.dataset.dragging).toBeUndefined();
});

test("a plain click, never dragged, writes nothing and is told as a click", () => {
  let clicks = 0;
  const { writes, up } = drag(0, 1, [101], { click: () => clicks++ });
  up();
  expect(writes).toEqual([]);
  expect(clicks).toBe(1);
  expect(document.body.dataset.dragging).toBeUndefined();
});

test("a drag is no click", () => {
  let clicks = 0;
  const { up } = drag(0, 1, [110], { click: () => clicks++ });
  up();
  expect(clicks).toBe(0);
});
