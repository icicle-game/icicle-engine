import { describe, expect, test } from "vitest";
import { createApp } from "./app.ts";
import { createGamepadTracker, createHostInputQueue, GamepadAxis, GamepadButton } from "./input.ts";
import { InputActions, InputPlugin, InputState } from "./input-actions.ts";
import { drainHostInput, HostInputPlugin, InputConsumeSet, InputFrame } from "./input-frame.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { First } from "./schedule.ts";
import { defineSystem, res } from "./system.ts";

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

  test("shares one InputFrame drain across consumers, respects consumed presses, and releases held keys", async () => {
    const queue = createHostInputQueue();
    const seenByUi: string[] = [];
    const fakeUiPlugin = definePlugin({
      name: "test.uiConsumer",
      requires: [HostInputPlugin],
      register: [
        defineSystem({
          id: "test.uiInput",
          on: First,
          in: [InputConsumeSet],
          after: [drainHostInput],
          params: { frame: res(InputFrame) },
          run({ frame }) {
            frame.events.forEach((ev, idx) => {
              seenByUi.push(`${ev.kind}:${ev.kind === "key" ? ev.code : ev.kind}`);
              // Simulate a UI text box consuming KeyU press (and later its release).
              if (ev.kind === "key" && ev.code === "KeyU") frame.consume(idx);
              // Simulate UI consuming a mouse button press at x < 100.
              if (ev.kind === "pointer" && ev.x < 100) frame.consume(idx);
            });
          },
        }),
      ],
    });

    const app = createApp({
      plugins: [fakeUiPlugin, InputPlugin],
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
    expect(state).toBeDefined();
    if (!state) return;

    // Verify icicle.input.step is NOT an Exclusive System.
    const first = app.scheduleReport().schedules.find((s) => s.id === "icicle.first");
    const stepSys = first?.systems.find((s) => s.id === "icicle.input.step");
    expect(stepSys?.exclusive).toBe(false);

    // Push KeyG (gameplay) + KeyU (UI-consumed) + pointer inside UI.
    queue.push(
      {
        kind: "key",
        window: "main",
        phase: "down",
        code: "KeyG",
        key: "g",
        repeat: false,
        modifiers: 0,
      },
      {
        kind: "key",
        window: "main",
        phase: "down",
        code: "KeyU",
        key: "u",
        repeat: false,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: 50,
        y: 20,
        button: 0,
        buttons: 1,
        modifiers: 0,
      },
    );
    app.step(1 / 60);

    // Both consumers saw the HostInput queue (no destructive drain theft).
    expect(seenByUi).toEqual(["key:KeyG", "key:KeyU", "pointer:pointer"]);
    expect(state.isKeyDown("KeyG")).toBe(true);
    // UI-consumed presses do not activate gameplay state.
    expect(state.isKeyDown("KeyU")).toBe(false);
    expect(state.isMouseDown(0)).toBe(false);

    // Gameplay starts holding mouse button outside UI, then releases over UI -> must still release!
    queue.push({
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: 300,
      y: 200,
      button: 0,
      buttons: 1,
      modifiers: 0,
    });
    app.step(1 / 60);
    expect(state.isMouseDown(0)).toBe(true);

    queue.push({
      kind: "pointer",
      window: "main",
      phase: "up",
      pointerId: 1,
      x: 20,
      y: 20,
      button: 0,
      buttons: 0,
      modifiers: 0,
    });
    app.step(1 / 60);
    expect(state.isMouseDown(0)).toBe(false);
    expect(state.isMouseJustReleased(0)).toBe(true);

    await app.dispose();
  });

  test("createGamepadTracker diffs button/axis changes within epsilon and synthesizes disconnects", () => {
    const tracker = createGamepadTracker();
    expect(tracker.hasConnected()).toBe(false);

    const e1 = tracker.diff("main", [
      { gamepadId: 0, buttons: GamepadButton.A, axes: [0.5, 0, 0, 0, 0, 0] },
    ]);
    expect(e1).toHaveLength(1);
    expect(tracker.hasConnected()).toBe(true);

    // Noise below 1e-4 epsilon produces no event.
    expect(
      tracker.diff("main", [
        { gamepadId: 0, buttons: GamepadButton.A, axes: [0.50001, 0, 0, 0, 0, 0] },
      ]),
    ).toEqual([]);

    // Disappearing gamepad emits connected: false.
    const e2 = tracker.diff("main", []);
    expect(e2).toMatchObject([{ kind: "gamepad", gamepadId: 0, connected: false, buttons: 0 }]);
    expect(tracker.hasConnected()).toBe(false);
  });
});
