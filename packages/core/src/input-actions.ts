import type { Optional } from "@icicle-engine/types";
import type { HostInput, HostInputEvent } from "./input.ts";
import {
  drainHostInput,
  HostInputPlugin,
  InputConsumeSet,
  InputFrame,
  type InputFrameStore,
} from "./input-frame.ts";
import { defineMethod, type MethodOf } from "./inspection.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import { IcicleError } from "./protocol-client.ts";
import { defineObjectResource, type ObjectResource } from "./resource.ts";
import { First } from "./schedule.ts";
import { schema } from "./schema.ts";
import { defineSystem, type PlacedSystem, res } from "./system.ts";

/** One hardware source mapped onto a semantic input action. */
export type InputBinding =
  | { readonly kind: "key"; readonly code: string; readonly scale?: Optional<number> }
  | { readonly kind: "mouseButton"; readonly button: number; readonly scale?: Optional<number> }
  | {
      readonly kind: "gamepadButton";
      readonly button: number;
      readonly gamepad?: Optional<number>;
      readonly scale?: Optional<number>;
    }
  | {
      readonly kind: "gamepadAxis";
      readonly axis: number;
      readonly gamepad?: Optional<number>;
      readonly deadzone?: Optional<number>;
      readonly scale?: Optional<number>;
      readonly invert?: Optional<boolean>;
    };

/** Composite 2D vector built from two named 1D actions (`x` and `y`). */
export interface Axis2dBinding {
  readonly x: string;
  readonly y: string;
  readonly normalize?: Optional<boolean>;
}

/** Serializable action map configuration. */
export interface ActionMapConfig {
  readonly actions?: Optional<Readonly<Record<string, readonly InputBinding[]>>>;
  readonly axes2d?: Optional<Readonly<Record<string, Axis2dBinding>>>;
}

/** Live snapshot of one connected gamepad. */
export interface GamepadSnapshot {
  readonly gamepadId: number;
  readonly buttons: number;
  readonly axes: readonly [number, number, number, number, number, number];
}

/** Live contact point of an active touch. */
export interface TouchPoint {
  readonly touchId: number;
  readonly x: number;
  readonly y: number;
}

/** Runtime binding registry supporting dynamic rebinding and JSON serialization. */
export interface InputActionsStore {
  bind(action: string, bindings: readonly InputBinding[]): void;
  addBinding(action: string, binding: InputBinding): void;
  clear(action: string): void;
  bindAxis2d(name: string, binding: Axis2dBinding): void;
  bindingsOf(action: string): readonly InputBinding[];
  axis2dOf(name: string): Optional<Axis2dBinding>;
  actionNames(): readonly string[];
  toJSON(): ActionMapConfig;
  load(config: ActionMapConfig): void;
}

/** Per-step evaluated input state for raw devices and semantic actions. */
export interface InputStateStore {
  /** Feed raw events directly (useful in deterministic tests without a HostInput). */
  pushEvents(events: readonly HostInputEvent[]): void;
  /** Advance one Step: consume an `InputFrameStore` (or drain a `HostInput`) + pushed events and evaluate all actions. */
  step(source: Optional<HostInput | InputFrameStore>, actions: InputActionsStore): void;

  // Raw keyboard / mouse / touch / gamepad queries
  isKeyDown(code: string): boolean;
  isKeyJustPressed(code: string): boolean;
  isKeyJustReleased(code: string): boolean;
  isMouseDown(button: number): boolean;
  isMouseJustPressed(button: number): boolean;
  isMouseJustReleased(button: number): boolean;
  mousePosition(): readonly [number, number];
  mouseDelta(): readonly [number, number];
  wheelDelta(): readonly [number, number];
  gamepad(gamepadId?: number): Optional<GamepadSnapshot>;
  connectedGamepads(): readonly GamepadSnapshot[];
  touches(): readonly TouchPoint[];
  pressedKeys(): readonly string[];
  pressedMouseButtons(): readonly number[];

  // Semantic action queries
  actionValue(action: string): number;
  isPressed(action: string): boolean;
  justPressed(action: string): boolean;
  justReleased(action: string): boolean;
  axis2d(name: string): readonly [number, number];
}

export const InputActions: ObjectResource<InputActionsStore> =
  defineObjectResource<InputActionsStore>("icicle.InputActions", { state: false });

export const InputState: ObjectResource<InputStateStore> = defineObjectResource<InputStateStore>(
  "icicle.InputState",
  { state: false },
);

/** Creates an isolated `InputActionsStore` preloaded with optional `config`. */
export function createInputActions(config?: ActionMapConfig): InputActionsStore {
  const actions = new Map<string, InputBinding[]>();
  const axes2d = new Map<string, Axis2dBinding>();

  const store: InputActionsStore = {
    bind(action, bindings) {
      actions.set(action, [...bindings]);
    },
    addBinding(action, binding) {
      const list = actions.get(action);
      if (list) list.push(binding);
      else actions.set(action, [binding]);
    },
    clear(action) {
      actions.delete(action);
    },
    bindAxis2d(name, binding) {
      axes2d.set(name, { ...binding });
    },
    bindingsOf(action) {
      return actions.get(action) ?? [];
    },
    axis2dOf(name) {
      return axes2d.get(name);
    },
    actionNames() {
      return [...actions.keys()];
    },
    toJSON() {
      const outActions: Record<string, readonly InputBinding[]> = {};
      for (const [k, v] of actions) outActions[k] = [...v];
      const outAxes: Record<string, Axis2dBinding> = {};
      for (const [k, v] of axes2d) outAxes[k] = { ...v };
      return { actions: outActions, axes2d: outAxes };
    },
    load(cfg) {
      actions.clear();
      axes2d.clear();
      if (cfg.actions) {
        for (const [name, list] of Object.entries(cfg.actions)) {
          actions.set(name, [...list]);
        }
      }
      if (cfg.axes2d) {
        for (const [name, axis] of Object.entries(cfg.axes2d)) {
          axes2d.set(name, { ...axis });
        }
      }
    },
  };
  if (config) store.load(config);
  return store;
}

function applyDeadzone(raw: number, deadzone: number): number {
  const dz = Math.max(0, Math.min(0.95, deadzone));
  const abs = Math.abs(raw);
  if (abs <= dz) return 0;
  return Math.sign(raw) * ((abs - dz) / (1 - dz));
}

/** Creates a per-step `InputStateStore`. */
export function createInputState(): InputStateStore {
  const queued: HostInputEvent[] = [];
  const keysDown = new Set<string>();
  let keysJustPressed = new Set<string>();
  let keysJustReleased = new Set<string>();
  const mouseDown = new Set<number>();
  let mouseJustPressed = new Set<number>();
  let mouseJustReleased = new Set<number>();
  let mouseX = 0;
  let mouseY = 0;
  let mouseDx = 0;
  let mouseDy = 0;
  let wheelDx = 0;
  let wheelDy = 0;
  const gamepads = new Map<number, GamepadSnapshot>();
  const activeTouches = new Map<number, TouchPoint>();
  const actionValues = new Map<string, number>();
  const prevPressed = new Set<string>();
  const currPressed = new Set<string>();
  let lastActions: Optional<InputActionsStore>;

  function evalBinding(b: InputBinding): number {
    const scale = b.scale ?? 1;
    switch (b.kind) {
      case "key":
        return keysDown.has(b.code) ? scale : 0;
      case "mouseButton":
        return mouseDown.has(b.button) ? scale : 0;
      case "gamepadButton": {
        if (b.gamepad !== undefined) {
          const gp = gamepads.get(b.gamepad);
          return gp && (gp.buttons & b.button) !== 0 ? scale : 0;
        }
        for (const gp of gamepads.values()) {
          if ((gp.buttons & b.button) !== 0) return scale;
        }
        return 0;
      }
      case "gamepadAxis": {
        const dz = b.deadzone ?? 0.15;
        const sign = b.invert ? -1 : 1;
        const readGp = (gp: GamepadSnapshot): number => {
          const raw = gp.axes[b.axis] ?? 0;
          return applyDeadzone(raw, dz) * scale * sign;
        };
        if (b.gamepad !== undefined) {
          const gp = gamepads.get(b.gamepad);
          return gp ? readGp(gp) : 0;
        }
        let best = 0;
        for (const gp of gamepads.values()) {
          const v = readGp(gp);
          if (Math.abs(v) > Math.abs(best)) best = v;
        }
        return best;
      }
    }
  }

  return {
    pushEvents(events) {
      queued.push(...events);
    },
    step(source, actions) {
      lastActions = actions;
      keysJustPressed = new Set();
      keysJustReleased = new Set();
      mouseJustPressed = new Set();
      mouseJustReleased = new Set();
      mouseDx = 0;
      mouseDy = 0;
      wheelDx = 0;
      wheelDy = 0;

      const batch: { readonly event: HostInputEvent; readonly consumed: boolean }[] = [];
      if (source && "events" in source) {
        const events = source.events;
        for (let i = 0; i < events.length; i++) {
          const event = events[i];
          if (event) batch.push({ event, consumed: source.isConsumed(i) });
        }
      } else if (source) {
        for (const event of source.drain()) batch.push({ event, consumed: false });
      }
      if (queued.length > 0) {
        for (const event of queued.splice(0)) batch.push({ event, consumed: false });
      }

      for (const { event: ev, consumed } of batch) {
        switch (ev.kind) {
          case "key":
            if (ev.phase === "down") {
              if (consumed) break;
              if (!keysDown.has(ev.code)) keysJustPressed.add(ev.code);
              keysDown.add(ev.code);
            } else {
              if (keysDown.delete(ev.code)) keysJustReleased.add(ev.code);
            }
            break;
          case "pointer":
            if (consumed) {
              if (ev.phase === "up" && ev.button >= 0) {
                if (mouseDown.delete(ev.button)) mouseJustReleased.add(ev.button);
              } else if (ev.phase === "cancel") {
                for (const b of mouseDown) mouseJustReleased.add(b);
                mouseDown.clear();
              }
              break;
            }
            if (ev.dx !== undefined || ev.dy !== undefined) {
              mouseDx += ev.dx ?? 0;
              mouseDy += ev.dy ?? 0;
            } else {
              mouseDx += ev.x - mouseX;
              mouseDy += ev.y - mouseY;
            }
            mouseX = ev.x;
            mouseY = ev.y;
            if (ev.phase === "down" && ev.button >= 0) {
              if (!mouseDown.has(ev.button)) mouseJustPressed.add(ev.button);
              mouseDown.add(ev.button);
            } else if (ev.phase === "up" && ev.button >= 0) {
              if (mouseDown.delete(ev.button)) mouseJustReleased.add(ev.button);
            } else if (ev.phase === "cancel") {
              for (const b of mouseDown) mouseJustReleased.add(b);
              mouseDown.clear();
            }
            break;
          case "wheel":
            if (consumed) break;
            wheelDx += ev.dx;
            wheelDy += ev.dy;
            break;
          case "gamepad":
            if (ev.connected) {
              gamepads.set(ev.gamepadId, {
                gamepadId: ev.gamepadId,
                buttons: ev.buttons,
                axes: ev.axes,
              });
            } else {
              gamepads.delete(ev.gamepadId);
            }
            break;
          case "touch":
            if (ev.phase === "start" || ev.phase === "move") {
              if (consumed) break;
              activeTouches.set(ev.touchId, { touchId: ev.touchId, x: ev.x, y: ev.y });
            } else {
              activeTouches.delete(ev.touchId);
            }
            break;
          case "focus":
            if (!ev.focused) {
              for (const k of keysDown) keysJustReleased.add(k);
              keysDown.clear();
              for (const b of mouseDown) mouseJustReleased.add(b);
              mouseDown.clear();
              activeTouches.clear();
            }
            break;
        }
      }

      prevPressed.clear();
      for (const a of currPressed) prevPressed.add(a);
      currPressed.clear();
      actionValues.clear();

      for (const name of actions.actionNames()) {
        let sum = 0;
        for (const b of actions.bindingsOf(name)) {
          sum += evalBinding(b);
        }
        const clamped = Math.max(-1, Math.min(1, sum));
        actionValues.set(name, clamped);
        if (Math.abs(clamped) > 0.5) currPressed.add(name);
      }
    },
    isKeyDown: (code) => keysDown.has(code),
    isKeyJustPressed: (code) => keysJustPressed.has(code),
    isKeyJustReleased: (code) => keysJustReleased.has(code),
    isMouseDown: (button) => mouseDown.has(button),
    isMouseJustPressed: (button) => mouseJustPressed.has(button),
    isMouseJustReleased: (button) => mouseJustReleased.has(button),
    mousePosition: () => [mouseX, mouseY],
    mouseDelta: () => [mouseDx, mouseDy],
    wheelDelta: () => [wheelDx, wheelDy],
    gamepad: (gamepadId = 0) => gamepads.get(gamepadId),
    connectedGamepads: () => [...gamepads.values()].sort((a, b) => a.gamepadId - b.gamepadId),
    touches: () => [...activeTouches.values()].sort((a, b) => a.touchId - b.touchId),
    pressedKeys: () => [...keysDown].sort(),
    pressedMouseButtons: () => [...mouseDown].sort((a, b) => a - b),
    actionValue: (action) => actionValues.get(action) ?? 0,
    isPressed: (action) => currPressed.has(action),
    justPressed: (action) => currPressed.has(action) && !prevPressed.has(action),
    justReleased: (action) => !currPressed.has(action) && prevPressed.has(action),
    axis2d(name) {
      const def = lastActions?.axis2dOf(name);
      if (!def) return [0, 0];
      const x = actionValues.get(def.x) ?? 0;
      const y = actionValues.get(def.y) ?? 0;
      if (def.normalize !== false) {
        const len = Math.hypot(x, y);
        if (len > 1) return [x / len, y / len];
      }
      return [x, y];
    },
  };
}

declare module "./protocol-client.ts" {
  interface InspectionMethods {
    "input.state": {
      readonly params: Record<string, never>;
      readonly result: {
        readonly pressedKeys: string[];
        readonly mouse: {
          readonly position: number[];
          readonly delta: number[];
          readonly wheel: number[];
          readonly buttons: number[];
        };
        readonly actions: Record<string, number>;
        readonly axes2d: Record<string, number[]>;
        readonly gamepads: {
          readonly gamepadId: number;
          readonly buttons: number;
          readonly axes: number[];
        }[];
        readonly touches: {
          readonly touchId: number;
          readonly x: number;
          readonly y: number;
        }[];
      };
    };
    "input.bindings": {
      readonly params: Record<string, never>;
      readonly result: ActionMapConfig;
    };
    "input.bind": {
      readonly params: {
        readonly action: string;
        readonly bindings?: Optional<
          {
            readonly kind: "key" | "mouseButton" | "gamepadButton" | "gamepadAxis";
            readonly code?: Optional<string>;
            readonly button?: Optional<number>;
            readonly axis?: Optional<number>;
            readonly gamepad?: Optional<number>;
            readonly deadzone?: Optional<number>;
            readonly scale?: Optional<number>;
            readonly invert?: Optional<boolean>;
          }[]
        >;
        readonly axis2d?: Optional<Axis2dBinding>;
        readonly clear?: Optional<boolean>;
      };
      readonly result: { readonly action: string; readonly count: number };
    };
  }
}

const bindingSchema = schema.object({
  kind: schema.enum("key", "mouseButton", "gamepadButton", "gamepadAxis"),
  code: schema.optional(schema.string()),
  button: schema.optional(schema.number()),
  axis: schema.optional(schema.number()),
  gamepad: schema.optional(schema.number()),
  deadzone: schema.optional(schema.number()),
  scale: schema.optional(schema.number()),
  invert: schema.optional(schema.boolean()),
});

const axis2dSchema = schema.object({
  x: schema.string(),
  y: schema.string(),
  normalize: schema.optional(schema.boolean()),
});

export const inputStateMethod: MethodOf<"input.state"> = defineMethod({
  id: "input.state",
  summary:
    "Returns currently pressed keys, mouse/wheel state, evaluated actions and 2D axes, connected gamepads, and touches.",
  effect: "read",
  params: schema.object({}),
  result: schema.object({
    pressedKeys: schema.array(schema.string()),
    mouse: schema.object({
      position: schema.array(schema.number()),
      delta: schema.array(schema.number()),
      wheel: schema.array(schema.number()),
      buttons: schema.array(schema.integer()),
    }),
    actions: schema.record(schema.number()),
    axes2d: schema.record(schema.array(schema.number())),
    gamepads: schema.array(
      schema.object({
        gamepadId: schema.number(),
        buttons: schema.number(),
        axes: schema.array(schema.number()),
      }),
    ),
    touches: schema.array(
      schema.object({
        touchId: schema.number(),
        x: schema.number(),
        y: schema.number(),
      }),
    ),
  }),
  handle(_params, app) {
    const state = app.world.resource(InputState);
    const actions = app.world.resource(InputActions);
    const values: Record<string, number> = {};
    const axes2d: Record<string, [number, number]> = {};
    if (state && actions) {
      for (const name of actions.actionNames()) {
        values[name] = state.actionValue(name);
      }
      for (const name of Object.keys(actions.toJSON().axes2d ?? {})) {
        const [x, y] = state.axis2d(name);
        axes2d[name] = [x, y];
      }
    }
    const pos = state ? state.mousePosition() : ([0, 0] as const);
    const delta = state ? state.mouseDelta() : ([0, 0] as const);
    const wheel = state ? state.wheelDelta() : ([0, 0] as const);
    return {
      pressedKeys: state ? [...state.pressedKeys()] : [],
      mouse: {
        position: [pos[0], pos[1]],
        delta: [delta[0], delta[1]],
        wheel: [wheel[0], wheel[1]],
        buttons: state ? [...state.pressedMouseButtons()] : [],
      },
      actions: values,
      axes2d,
      gamepads: state
        ? state.connectedGamepads().map((g) => ({
            gamepadId: g.gamepadId,
            buttons: g.buttons,
            axes: [...g.axes],
          }))
        : [],
      touches: state ? state.touches().map((t) => ({ touchId: t.touchId, x: t.x, y: t.y })) : [],
    };
  },
});

export const inputBindingsMethod: MethodOf<"input.bindings"> = defineMethod({
  id: "input.bindings",
  summary: "Returns all configured semantic input action bindings and 2D composite axes.",
  effect: "read",
  params: schema.object({}),
  result: schema.raw<ActionMapConfig>({ type: "object" }),
  handle(_params, app) {
    const actions = app.world.resource(InputActions);
    if (!actions) throw new IcicleError("icicle.bad_state", "InputPlugin has not started.");
    return actions.toJSON();
  },
});

export const inputBindMethod: MethodOf<"input.bind"> = defineMethod({
  id: "input.bind",
  summary:
    "Replaces or clears the bindings of a named semantic input action or 2D composite axis at runtime.",
  effect: "write",
  params: schema.object({
    action: schema.string(),
    bindings: schema.optional(schema.array(bindingSchema)),
    axis2d: schema.optional(axis2dSchema),
    clear: schema.optional(schema.boolean()),
  }),
  result: schema.object({
    action: schema.string(),
    count: schema.number(),
  }),
  handle(params, app) {
    const actions = app.world.resource(InputActions);
    if (!actions) throw new IcicleError("icicle.bad_state", "InputPlugin has not started.");
    if (params.clear) {
      actions.clear(params.action);
      return { action: params.action, count: 0 };
    }
    if (params.axis2d) {
      actions.bindAxis2d(params.action, params.axis2d);
      return { action: params.action, count: 1 };
    }
    const list = params.bindings ?? [];
    actions.bind(params.action, list as readonly InputBinding[]);
    return { action: params.action, count: list.length };
  },
});

export const stepInput: PlacedSystem = defineSystem({
  id: "icicle.input.step",
  on: First,
  after: [drainHostInput, InputConsumeSet],
  edit: "skip",
  pinned: true,
  params: { frame: res(InputFrame), state: res(InputState), actions: res(InputActions) },
  run({ frame, state, actions }) {
    state.step(frame, actions);
  },
});

/**
 * Registers `InputActions`, `InputState`, per-step input evaluation (`stepInput` in `First`
 * reading from `InputFrame`), and the `input.state` / `input.bindings` / `input.bind` Inspection Methods.
 */
export const InputPlugin: Plugin = definePlugin({
  name: "icicle.input",
  requires: [HostInputPlugin],
  register: [
    InputActions,
    InputState,
    stepInput,
    inputStateMethod,
    inputBindingsMethod,
    inputBindMethod,
  ],
  start({ world }) {
    world.insertResource(InputActions, createInputActions());
    world.insertResource(InputState, createInputState());
  },
});
