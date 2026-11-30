import type { WorldOp } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { enUS } from "../i18n/en-US/index.ts";
import { NO_SELECTION } from "../selection/selection.ts";
import { createUndoStack, type UndoGesture } from "../undo.ts";
import type { FieldPhase } from "./fields.ts";
import { createFieldGestures } from "./gesture.ts";

/** A number field `value` whose writes go to a file, as the undo actions `log` tells of. */
function numberField() {
  const log: string[] = [];
  let file = 1;
  let clock = 0;
  /** What the next writes wait for. */
  let held: Promise<void> = Promise.resolve();
  const undo = createUndoStack({
    apply: async (_ops: readonly WorldOp[]) => ({ results: [], inverse: [] }) as never,
    selection: { current: NO_SELECTION, set: () => {} },
  });
  const gestures = createFieldGestures({ now: () => clock, keyBurst: () => 500 });
  const edit = (phase: FieldPhase, apply: (v: number) => number, key = "a") =>
    gestures.edit<number, number, number>(
      {
        key,
        label: () => `Change ${key}`,
        undo,
        start: () => file,
        next: (from, apply) => apply(from),
        preview: (v) => void log.push(`preview ${v}`),
        async write(v, group: UndoGesture) {
          const before = file;
          file = v;
          log.push(`write ${v}`);
          await held;
          group.record({
            undo: async () => {
              file = before;
            },
            redo: async () => {
              file = v;
            },
          });
        },
        revert: () => void log.push("revert"),
      },
      { phase, apply },
    );
  return {
    log,
    undo,
    gestures,
    edit,
    file: () => file,
    wait: (ms: number) => {
      clock += ms;
    },
    hold() {
      const { promise, resolve } = Promise.withResolvers<void>();
      held = promise;
      return resolve;
    },
  };
}

const add = (n: number) => (v: number) => v + n;

test("a drag previews each frame from the value it began with and writes once at its end, as one Undo Group", async () => {
  const f = numberField();
  f.edit("drag", add(1));
  f.edit("drag", add(2));
  expect(f.gestures.active).toBe(true);
  expect(f.undo.depth).toBe(0);
  await f.edit("end", add(3));
  expect(f.log).toEqual(["preview 2", "preview 3", "write 4"]);
  expect([f.gestures.active, f.undo.depth, f.undo.undoLabel?.(enUS)]).toEqual([
    false,
    1,
    "Change a",
  ]);
  await f.undo.undo();
  expect(f.file()).toBe(1);
});

test("a whole edit is one Undo Group; steps of one field within a burst join, another field's or a later step does not", async () => {
  const f = numberField();
  await f.edit("set", () => 10);
  for (let i = 0; i < 3; i++) {
    await f.edit("step", add(1));
    f.wait(400);
  }
  expect([f.file(), f.undo.depth]).toEqual([13, 2]);
  f.wait(200);
  await f.edit("step", add(1));
  await f.edit("step", add(1), "b");
  expect(f.undo.depth).toBe(4);
});

test("a cancelled drag is reverted and leaves no Undo Group", async () => {
  const f = numberField();
  f.edit("drag", add(1));
  await f.edit("cancel", add(0));
  expect(f.log).toEqual(["preview 2", "revert"]);
  expect([f.gestures.active, f.undo.depth, f.file()]).toEqual([false, 0, 1]);
  await f.edit("cancel", add(0));
  expect(f.log).toHaveLength(2);
});

test("cancelling the stack's gestures reverts the drag under way, and the next drag starts afresh", async () => {
  const f = numberField();
  f.edit("drag", add(1));
  await f.undo.cancel();
  expect([f.log.at(-1), f.gestures.active]).toEqual(["revert", false]);
  f.edit("drag", add(5));
  await f.edit("end", add(5));
  expect([f.file(), f.undo.depth]).toEqual([6, 1]);
});

test("a drag let go of is written whatever cancels the stack's gestures meanwhile", async () => {
  const f = numberField();
  const go = f.hold();
  f.edit("drag", add(1));
  const done = f.edit("end", add(1));
  await f.undo.cancel();
  go();
  await done;
  expect([f.file(), f.undo.depth, f.log]).toEqual([2, 1, ["preview 2", "write 2"]]);
});

test("a drag of another field reverts one that never ended", async () => {
  const f = numberField();
  f.edit("drag", add(1));
  f.edit("drag", add(2), "b");
  await f.edit("end", add(2), "b");
  expect(f.log).toEqual(["preview 2", "revert", "preview 3", "write 3"]);
  expect([f.undo.depth, f.undo.undoLabel?.(enUS)]).toEqual([1, "Change b"]);
});
