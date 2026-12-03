import type { Optional } from "@icicle-engine/types";
import { RedrawRequest } from "./driver.ts";
import type { HostInput, HostInputEvent } from "./input.ts";
import { defineMethod, type MethodOf } from "./inspection.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import { IcicleError } from "./protocol-client.ts";
import { defineObjectResource, type ObjectResource } from "./resource.ts";
import { First } from "./schedule.ts";
import { type Schema, schema } from "./schema.ts";
import { defineSystem, defineSystemSet, type PlacedSystem, res, type SystemSet } from "./system.ts";

type HostEventKind<K extends HostInputEvent["kind"]> = Extract<HostInputEvent, { kind: K }>;
type Defaulted<E, D extends string> = E extends unknown
  ? Omit<E, D> & { readonly [P in keyof E & D]?: Optional<E[P]> }
  : never;

/**
 * One input event accepted by `input.send` (and `editor.input`): any of the 9 `HostInputEvent`
 * kinds with sensible defaults for fields an agent omits (`window: "main"`, `modifiers: 0`, etc.).
 */
export type HostInputEventInput =
  | Defaulted<HostEventKind<"pointer">, "window" | "button" | "buttons" | "pointerId" | "modifiers">
  | Defaulted<HostEventKind<"wheel">, "window" | "dx" | "dy" | "modifiers">
  | Defaulted<HostEventKind<"key">, "window" | "phase" | "code" | "repeat" | "modifiers">
  | Defaulted<HostEventKind<"text" | "ime" | "drop" | "focus">, "window">
  | Defaulted<HostEventKind<"gamepad">, "window" | "gamepadId" | "connected" | "buttons" | "axes">
  | Defaulted<HostEventKind<"touch">, "window" | "touchId">;

const winField = schema.optional(schema.string());
const modField = schema.optional(schema.integer());
const xyFields = { x: schema.number(), y: schema.number() };

/** JSON Schema & validator for `HostInputEventInput`, shared by `input.send` and `editor.input`. */
export const hostInputEventSchema: Schema<HostInputEventInput> = schema.union(
  schema.object({
    kind: schema.literal("pointer"),
    window: winField,
    phase: schema.enum("down", "move", "up", "cancel"),
    ...xyFields,
    button: schema.optional(schema.integer()),
    buttons: schema.optional(schema.integer()),
    pointerId: schema.optional(schema.integer()),
    modifiers: modField,
    dx: schema.optional(schema.number()),
    dy: schema.optional(schema.number()),
  }),
  schema.object({
    kind: schema.literal("wheel"),
    window: winField,
    ...xyFields,
    dx: schema.optional(schema.number()),
    dy: schema.optional(schema.number()),
    modifiers: modField,
  }),
  schema.object({
    kind: schema.literal("key"),
    window: winField,
    phase: schema.optional(schema.enum("down", "up")),
    key: schema.string(),
    code: schema.optional(schema.string()),
    repeat: schema.optional(schema.boolean()),
    modifiers: modField,
  }),
  schema.object({ kind: schema.literal("text"), window: winField, text: schema.string() }),
  schema.object({
    kind: schema.literal("ime"),
    window: winField,
    phase: schema.enum("start", "update", "commit", "cancel"),
    text: schema.string(),
    cursor: schema.optional(schema.integer()),
  }),
  schema.object({
    kind: schema.literal("drop"),
    window: winField,
    ...xyFields,
    paths: schema.array(schema.string()),
  }),
  schema.object({ kind: schema.literal("focus"), window: winField, focused: schema.boolean() }),
  schema.object({
    kind: schema.literal("gamepad"),
    window: winField,
    gamepadId: schema.optional(schema.integer()),
    connected: schema.optional(schema.boolean()),
    buttons: schema.optional(schema.integer()),
    axes: schema.optional(schema.array(schema.number())),
  }),
  schema.object({
    kind: schema.literal("touch"),
    window: winField,
    phase: schema.enum("start", "move", "end", "cancel"),
    touchId: schema.optional(schema.integer()),
    ...xyFields,
  }),
) as Schema<HostInputEventInput>;

const BUTTON_BITS: Readonly<Record<number, number>> = { 0: 1, 1: 4, 2: 2 };

/** Normalizes a defaulted `HostInputEventInput` into a canonical `HostInputEvent`. */
export function normalizeHostInputEvent(e: HostInputEventInput): HostInputEvent {
  const window = e.window ?? "main";
  switch (e.kind) {
    case "pointer": {
      const button = e.button ?? (e.phase === "move" ? -1 : 0);
      return {
        kind: "pointer",
        window,
        phase: e.phase,
        pointerId: e.pointerId ?? 0,
        x: e.x,
        y: e.y,
        button,
        buttons: e.buttons ?? (e.phase === "down" ? (BUTTON_BITS[button] ?? 1) : 0),
        modifiers: e.modifiers ?? 0,
        ...(e.dx !== undefined && { dx: e.dx }),
        ...(e.dy !== undefined && { dy: e.dy }),
      };
    }
    case "wheel":
      return {
        kind: "wheel",
        window,
        x: e.x,
        y: e.y,
        dx: e.dx ?? 0,
        dy: e.dy ?? 0,
        modifiers: e.modifiers ?? 0,
      };
    case "key":
      return {
        kind: "key",
        window,
        phase: e.phase ?? "down",
        key: e.key,
        code: e.code ?? (e.key.length > 1 ? e.key : ""),
        repeat: e.repeat ?? false,
        modifiers: e.modifiers ?? 0,
      };
    case "text":
      return { kind: "text", window, text: e.text };
    case "ime":
      return {
        kind: "ime",
        window,
        phase: e.phase,
        text: e.text,
        ...(e.cursor !== undefined && { cursor: e.cursor }),
      };
    case "drop":
      return { kind: "drop", window, x: e.x, y: e.y, paths: e.paths };
    case "focus":
      return { kind: "focus", window, focused: e.focused };
    case "gamepad": {
      const raw = e.axes ?? [];
      return {
        kind: "gamepad",
        window,
        gamepadId: e.gamepadId ?? 0,
        connected: e.connected ?? true,
        buttons: e.buttons ?? 0,
        axes: [raw[0] ?? 0, raw[1] ?? 0, raw[2] ?? 0, raw[3] ?? 0, raw[4] ?? 0, raw[5] ?? 0],
      };
    }
    case "touch":
      return {
        kind: "touch",
        window,
        phase: e.phase,
        touchId: e.touchId ?? 0,
        x: e.x,
        y: e.y,
      };
  }
}

declare module "./protocol-client.ts" {
  interface InspectionMethods {
    "input.send": {
      readonly params: { readonly events: readonly HostInputEventInput[] };
      readonly result: { readonly queued: number };
    };
  }
}

/**
 * Per-Step Host Input intake shared by every consumer (`UiPlugin`, `InputPlugin`, and gameplay
 * Systems). Drains `HostInput.drain()` exactly once per Step so multiple consumers never steal
 * events from each other, and lets higher-priority consumers (such as GPU UI) mark events consumed.
 */
export interface InputFrameStore {
  /** Events drained for the current Step in chronological order. */
  readonly events: readonly HostInputEvent[];
  /** Underlying Host Input bridge (for cursor, IME, pointer lock, and clipboard pass-through). */
  readonly hostInput: Optional<HostInput>;
  /** Queues synthetic events to be merged into the next Step after `HostInput.drain()`. */
  queue(events: readonly HostInputEvent[]): number;
  /** Marks the event at `index` in `events` as consumed by a higher-priority consumer (e.g. UI). */
  consume(index: number): void;
  /** Whether the event at `index` in `events` has been consumed this Step. */
  isConsumed(index: number): boolean;
  /**
   * Drains `hostInput` (defaulting to the attached `HostInput`) plus any queued synthetic events
   * into `events` and resets per-Step consumption marks.
   */
  step(hostInput?: Optional<HostInput>): readonly HostInputEvent[];
}

export const InputFrame: ObjectResource<InputFrameStore> = defineObjectResource<InputFrameStore>(
  "icicle.InputFrame",
  { state: false },
);

/** Creates an isolated `InputFrameStore` bound to an optional `HostInput`. */
export function createInputFrame(hostInput?: Optional<HostInput>): InputFrameStore {
  const queued: HostInputEvent[] = [];
  let current: HostInputEvent[] = [];
  const consumed = new Set<number>();
  return {
    get events() {
      return current;
    },
    hostInput,
    queue(events) {
      queued.push(...events);
      return queued.length;
    },
    consume(index) {
      if (index >= 0 && index < current.length) consumed.add(index);
    },
    isConsumed(index) {
      return consumed.has(index);
    },
    step(override) {
      consumed.clear();
      const source = override ?? hostInput;
      const batch: HostInputEvent[] = [];
      if (source) batch.push(...source.drain());
      if (queued.length > 0) batch.push(...queued.splice(0, queued.length));
      current = batch;
      return current;
    },
  };
}

/** Queues normalized Host Input events into the App's `InputFrame` for the next Step. */
export const inputSendMethod: MethodOf<"input.send"> = defineMethod({
  id: "input.send",
  summary:
    "Queues synthetic Host Input events (pointer, wheel, key, text, ime, drop, focus, gamepad, touch) for the next Step.",
  effect: "control",
  params: schema.object({ events: schema.array(hostInputEventSchema) }),
  result: schema.object({ queued: schema.integer() }),
  handle(params, app) {
    const frame = app.world.resource(InputFrame);
    if (!frame) throw new IcicleError("icicle.bad_state", "HostInputPlugin has not started.");
    const queued = frame.queue(params.events.map(normalizeHostInputEvent));
    app.world.resource(RedrawRequest)?.request();
    return { queued };
  },
});

/** System Set in `First` for high-priority Host Input consumers (such as GPU UI) running before gameplay `InputPlugin`. */
export const InputConsumeSet: SystemSet = defineSystemSet("icicle.input.consume");

/** Sole per-Step `HostInput.drain()` System, running in `First` after Scene/Asset startup in both Edit and Play. */
export const drainHostInput: PlacedSystem = defineSystem({
  id: "icicle.input.drain",
  on: First,
  after: ["icicle.spawnSceneInstances"],
  edit: "run",
  pinned: true,
  params: { frame: res(InputFrame) },
  run({ frame }) {
    frame.step();
  },
});

/**
 * Registers the shared `InputFrame` resource, `InputConsumeSet`, `drainHostInput`, and `input.send`
 * so `UiPlugin`, `InputPlugin`, gameplay Systems, and Agents share one per-Step Host Input intake.
 */
export const HostInputPlugin: Plugin = definePlugin({
  name: "icicle.hostInput",
  register: [InputFrame, InputConsumeSet, drainHostInput, inputSendMethod],
  start({ world, host }) {
    world.insertResource(InputFrame, createInputFrame(host.input));
  },
});
