import { describe, expect, test } from "vitest";
import { createApp } from "./app.ts";
import { createHostInputQueue, GamepadAxis, GamepadButton } from "./input.ts";
import { InputActions, InputPlugin, InputState } from "./input-actions.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { createInspectionClient } from "./protocol-client.ts";

describe("InputPlugin & Action Map", () => {
  test("evaluates keyboard, mouse, gamepad buttons/axes with deadzones, 2D normalized axes, and touch", async () => {
    const queue = createHostInputQueue();
    const app = createApp({
      plugins: [InspectionPlugin, InputPlugin],
      host: {
        sharedMemory: false,
        threads: false,
        canBlock: false,
        coreBudget: 1,
        input: queue,
      },
    });
    await app.start();

    const state = app.world.resource(InputState);
    const actions = app.world.resource(InputActions);
    expect(state).toBeDefined();
    expect(actions).toBeDefined();
    if (!state || !actions) return;
    actions.load({
      actions: {
        jump: [
          { kind: "key", code: "Space" },
          { kind: "gamepadButton", button: GamepadButton.A },
        ],
        moveX: [
          { kind: "key", code: "KeyA", scale: -1 },
          { kind: "key", code: "KeyD", scale: 1 },
          { kind: "gamepadAxis", axis: GamepadAxis.LeftX, deadzone: 0.2 },
        ],
        moveY: [
          { kind: "key", code: "KeyS", scale: -1 },
          { kind: "key", code: "KeyW", scale: 1 },
        ],
      },
      axes2d: {
        move: { x: "moveX", y: "moveY", normalize: true },
      },
    });

    // Step 1: press W + D (diagonal) and Space
    queue.push(
      {
        kind: "key",
        window: "main",
        phase: "down",
        code: "KeyW",
        key: "w",
        repeat: false,
        modifiers: 0,
      },
      {
        kind: "key",
        window: "main",
        phase: "down",
        code: "KeyD",
        key: "d",
        repeat: false,
        modifiers: 0,
      },
      {
        kind: "key",
        window: "main",
        phase: "down",
        code: "Space",
        key: " ",
        repeat: false,
        modifiers: 0,
      },
      { kind: "touch", window: "main", phase: "start", touchId: 7, x: 100, y: 200 },
    );
    app.step(1 / 60);

    expect(state.isPressed("jump")).toBe(true);
    expect(state.justPressed("jump")).toBe(true);
    expect(state.justReleased("jump")).toBe(false);
    expect(state.isKeyDown("KeyW")).toBe(true);
    expect(state.isKeyJustPressed("KeyW")).toBe(true);
    const [mx, my] = state.axis2d("move");
    expect(Math.hypot(mx, my)).toBeCloseTo(1, 5);
    expect(mx).toBeCloseTo(Math.SQRT1_2, 5);
    expect(my).toBeCloseTo(Math.SQRT1_2, 5);
    expect(state.touches()).toEqual([{ touchId: 7, x: 100, y: 200 }]);

    // Step 2: hold Space, release W+D, connect gamepad with stick inside deadzone -> 0
    queue.push(
      {
        kind: "key",
        window: "main",
        phase: "up",
        code: "KeyW",
        key: "w",
        repeat: false,
        modifiers: 0,
      },
      {
        kind: "key",
        window: "main",
        phase: "up",
        code: "KeyD",
        key: "d",
        repeat: false,
        modifiers: 0,
      },
      {
        kind: "gamepad",
        window: "main",
        gamepadId: 0,
        connected: true,
        buttons: 0,
        axes: [0.1, 0, 0, 0, 0, 0],
      },
      { kind: "touch", window: "main", phase: "end", touchId: 7, x: 100, y: 200 },
    );
    app.step(1 / 60);

    expect(state.isPressed("jump")).toBe(true);
    expect(state.justPressed("jump")).toBe(false);
    expect(state.actionValue("moveX")).toBe(0);
    expect(state.touches()).toEqual([]);

    // Step 3: release Space, push gamepad stick past deadzone (0.6 -> (0.6 - 0.2) / 0.8 = 0.5)
    queue.push(
      {
        kind: "key",
        window: "main",
        phase: "up",
        code: "Space",
        key: " ",
        repeat: false,
        modifiers: 0,
      },
      {
        kind: "gamepad",
        window: "main",
        gamepadId: 0,
        connected: true,
        buttons: GamepadButton.A,
        axes: [0.6, 0, 0, 0, 0, 0],
      },
    );
    app.step(1 / 60);

    // Jump remains pressed because GamepadButton.A took over!
    expect(state.isPressed("jump")).toBe(true);
    expect(state.actionValue("moveX")).toBeCloseTo(0.5, 4);

    // Runtime rebinding via Inspection Protocol (`input.bind` & `input.state`)
    const client = createInspectionClient(serveInspection(app));
    const rebind = await client.call("input.bind", {
      action: "jump",
      bindings: [{ kind: "key", code: "KeyJ" }],
    });
    expect(rebind).toEqual({ action: "jump", count: 1 });
    app.step(1 / 60);
    expect(state.isPressed("jump")).toBe(false);
    expect(state.justReleased("jump")).toBe(true);

    const snap = await client.call("input.state", {});
    expect(snap.gamepads).toHaveLength(1);
    expect(snap.actions.moveX).toBeCloseTo(0.5, 4);

    // Serialization round-trip
    const json = actions.toJSON();
    expect(json.actions?.jump).toEqual([{ kind: "key", code: "KeyJ" }]);

    await app.dispose();
  });
});
