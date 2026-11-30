import type { HostInputEvent, World } from "@icicle-engine/core";
import { RenderViews } from "@icicle-engine/render";
import { describe, expect, test } from "vitest";
import type { GlyphAtlas } from "./text/glyph-atlas.ts";
import { UiRuntimeState } from "./ui-plugin.ts";
import { type UiNode, UiTree } from "./ui-tree.ts";

const atlas = { engine: { onFacesChanged: () => () => {} } } as unknown as GlyphAtlas;

describe("the UI frame clock", () => {
  test("follows Step time while Steps move it, and the Host clock while they do not", () => {
    let now = 1000;
    const runtime = new UiRuntimeState({ atlas, now: () => now });
    runtime.tick(5);
    now += 500;
    runtime.tick(5 + 1 / 60);
    expect(runtime.time).toBeCloseTo(1 / 60, 9);
    // An Edit Mode Step or a Redraw leaves Time where it was.
    now += 50;
    runtime.tick(5 + 1 / 60);
    expect(runtime.time).toBeCloseTo(1 / 60 + 0.05, 9);
  });

  test("without a Host clock a frame that Time does not move has no time, so transitions land", () => {
    const runtime = new UiRuntimeState({ atlas });
    runtime.tick(0);
    runtime.tick(0.5);
    expect(runtime.time).toBeCloseTo(0.5, 9);
    runtime.tick(0.5);
    expect(runtime.time).toBeUndefined();
  });
});

describe("UI on a world panel", () => {
  /** Looks along -Z with an orthographic 200 x 200 px view of 2 m, so 1 m of panel is 100 px. */
  const view = {
    window: "main",
    viewport: [0, 0, 200, 200],
    projection: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
    transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 5],
    path: { id: "3d" },
  };
  const world = {
    resource: (r: unknown) => (r === RenderViews ? { views: [view] } : undefined),
  } as unknown as World;

  const pointer = (
    phase: "down" | "move" | "up" | "cancel",
    x: number,
    buttons = 0,
  ): HostInputEvent => ({
    kind: "pointer",
    window: "main",
    phase,
    pointerId: 1,
    x,
    y: 100,
    button: phase === "move" ? -1 : 0,
    buttons,
    modifiers: 0,
  });

  /** A 1 m panel with a button filling it, centred `x` metres from the view's middle. */
  function setup(panels: readonly number[], hud?: UiNode) {
    const log: string[] = [];
    const runtime = new UiRuntimeState({ atlas, world });
    panels.forEach((x, i) => {
      const tree = new UiTree(
        {
          key: "root",
          interactive: true,
          style: { width: 100, height: 100 },
          onPointerEnter: () => log.push(`${i} enter`),
          onPointerLeave: () => log.push(`${i} leave`),
          onDrag: (e) => log.push(`${i} drag ${e.dx}`),
          onPointerUp: () => log.push(`${i} up`),
          onClick: () => log.push(`${i} click`),
        },
        100,
        100,
      );
      tree.layout();
      runtime.setImageUi(i, tree);
      runtime.registerWorldSurface(`panel-${i}`, {
        image: i,
        transform: [1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0],
        width: 1,
        height: 1,
      });
    });
    if (hud) {
      const tree = new UiTree(hud, 200, 200);
      tree.layout();
      runtime.setWindowUi("main", tree);
    }
    const send = (...events: HostInputEvent[]) => {
      log.length = 0;
      runtime.queueInput(events);
      runtime.drainHostInput();
      return [...log];
    };
    return { send, runtime };
  }

  test("a ray that misses the panel leaves it", () => {
    const { send, runtime } = setup([0]);
    expect(send(pointer("move", 100))).toEqual(["0 enter"]);
    expect(send(pointer("move", 10))).toEqual(["0 leave"]);
    expect(runtime.imageSurface(0)?.state.hovered.size).toBe(0);
    expect(send(pointer("move", 5))).toEqual([]);
  });

  test("a ray that moves on to another panel, or to the HUD, leaves the panel it was on", () => {
    const hud: UiNode = {
      key: "hud",
      style: { width: 200, height: 200 },
      children: [{ key: "bar", style: { width: 20, height: 200, background: [0, 0, 0, 1] } }],
    };
    const { send } = setup([-0.5, 0.5], hud);
    expect(send(pointer("move", 80))).toEqual(["0 enter"]);
    expect(send(pointer("move", 120))).toEqual(["0 leave", "1 enter"]);
    expect(send(pointer("move", 80))).toEqual(["1 leave", "0 enter"]);
    expect(send(pointer("move", 10))).toEqual(["0 leave"]);
  });

  test("a gesture waits while the pointer is off its panel and ends, without a click, where it is let go", () => {
    const { send, runtime } = setup([-0.5, 0.5]);
    expect(send(pointer("down", 80, 1), pointer("move", 90, 1))).toEqual(["0 enter", "0 drag 10"]);
    // Over the other panel, which the button was not pressed on.
    expect(send(pointer("move", 120, 1))).toEqual([]);
    expect(send(pointer("move", 70, 1))).toEqual(["0 drag -20"]);
    expect(send(pointer("move", 120, 1), pointer("up", 120))).toEqual([
      "0 up",
      "0 leave",
      "1 enter",
    ]);
    expect(runtime.imageSurface(0)?.holdsPointer).toBe(false);
    expect(send(pointer("move", 80))).toEqual(["1 leave", "0 enter"]);
  });

  test("the window losing focus ends a panel's gesture", () => {
    const { send, runtime } = setup([0]);
    send(pointer("down", 100, 1));
    expect(runtime.imageSurface(0)?.holdsPointer).toBe(true);
    expect(send({ kind: "focus", window: "main", focused: false })).toEqual(["0 up"]);
  });
});
