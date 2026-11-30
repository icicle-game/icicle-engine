import { describe, expect, test } from "vitest";
import { createHeldInputTracker, type HostInputEvent } from "./input.ts";

const key = (phase: "down" | "up", code: string, window = "main"): HostInputEvent => ({
  kind: "key",
  window,
  phase,
  code,
  key: code,
  repeat: false,
  modifiers: 0,
});

const pointer = (
  phase: "down" | "move" | "up" | "cancel",
  buttons: number,
  window = "main",
): HostInputEvent => ({
  kind: "pointer",
  window,
  phase,
  pointerId: 1,
  x: 10,
  y: 20,
  button: 0,
  buttons,
  modifiers: 0,
});

describe("held input tracker", () => {
  test("releasing a window lifts every held key and cancels a held pointer of that window only", () => {
    const tracker = createHeldInputTracker();
    for (const e of [
      key("down", "KeyW"),
      key("down", "ShiftLeft"),
      key("down", "KeyA"),
      key("up", "KeyA"),
      key("down", "KeyQ", "other"),
      pointer("down", 1),
      pointer("move", 1),
    ]) {
      expect(tracker.track(e)).toBe(true);
    }

    expect(tracker.release("main")).toEqual([
      {
        kind: "key",
        window: "main",
        phase: "up",
        code: "KeyW",
        key: "KeyW",
        repeat: false,
        modifiers: 0,
      },
      {
        kind: "key",
        window: "main",
        phase: "up",
        code: "ShiftLeft",
        key: "ShiftLeft",
        repeat: false,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "cancel",
        pointerId: 1,
        x: 10,
        y: 20,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
    ]);
    expect(tracker.release("main")).toEqual([]);
    expect(tracker.release("other").map((e) => e.kind === "key" && e.code)).toEqual(["KeyQ"]);
  });

  test("drops the late releases of keys and pointers that were already released", () => {
    const tracker = createHeldInputTracker();
    tracker.track(key("down", "KeyW"));
    tracker.track(pointer("down", 1));
    tracker.release("main");

    expect(tracker.track(key("up", "KeyW"))).toBe(false);
    expect(tracker.track(pointer("up", 0))).toBe(false);
    expect(tracker.track(pointer("move", 0))).toBe(true);
    expect(tracker.track(pointer("cancel", 0))).toBe(true);
  });

  test("a pointer stays held until its last button goes up", () => {
    const tracker = createHeldInputTracker();
    tracker.track(pointer("down", 1));
    tracker.track(pointer("down", 3));
    tracker.track(pointer("up", 2));
    expect(tracker.release("main").map((e) => e.kind === "pointer" && e.phase)).toEqual(["cancel"]);

    tracker.track(pointer("down", 1));
    tracker.track(pointer("up", 0));
    expect(tracker.release("main")).toEqual([]);
  });
});
