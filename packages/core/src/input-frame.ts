import type { Optional } from "@icicle-engine/types";
import type { HostInput, HostInputEvent } from "./input.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import { defineObjectResource, type ObjectResource } from "./resource.ts";
import { First } from "./schedule.ts";
import { defineSystem, defineSystemSet, type PlacedSystem, res, type SystemSet } from "./system.ts";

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
 * Registers the shared `InputFrame` resource, `InputConsumeSet`, and `drainHostInput` System so
 * `UiPlugin`, `InputPlugin`, and gameplay Systems share one per-Step Host Input intake.
 */
export const HostInputPlugin: Plugin = definePlugin({
  name: "icicle.hostInput",
  register: [InputFrame, InputConsumeSet, drainHostInput],
  start({ world, host }) {
    world.insertResource(InputFrame, createInputFrame(host.input));
  },
});
