import type { Nullable, Optional } from "@icicle-engine/types";
import { defineMethod, type MethodOf } from "./inspection-method.ts";
import type { ScreenColor, ScreenMessage } from "./protocol-client.ts";
import type { RegisterItem } from "./registry.ts";
import { defineObjectResource, type ObjectResource } from "./resource.ts";
import { schema } from "./schema.ts";

export interface ScreenPrintOptions {
  /** A message with the same key is replaced in place. */
  readonly key?: Optional<string>;
  /**
   * Seconds it shows, 2 by default: of Steps while they run, of the Host clock in Edit Mode and
   * while a Driver has paused the App. 0 shows it until the next Step, null until it is replaced
   * or cleared.
   */
  readonly duration?: Optional<Nullable<number>>;
  /** White by default. */
  readonly color?: Optional<ScreenColor>;
  /** The Window it shows in; every Window by default. */
  readonly window?: Optional<string>;
}

/** Prints texts over the picture of the App's Windows. */
export interface ScreenPrinter {
  print(text: string, options?: ScreenPrintOptions): void;
  /** Removes the message of `key`; every message without one. */
  clear(key?: string): void;
}

/**
 * The texts shown over the picture of the App's Windows, as the Renderer draws them. Machine state:
 * never in a Scene or a World Hash.
 */
export interface ScreenMessages extends ScreenPrinter {
  /** How many it removed. */
  clear(key?: string): number;
  /**
   * Those showing now, top first: the ones with a key in the order first printed, then the others,
   * newest first.
   */
  read(): readonly ScreenMessage[];
}

export const ScreenMessages: ObjectResource<ScreenMessages> = defineObjectResource<ScreenMessages>(
  "icicle.ScreenMessages",
  { state: false },
);

const DURATION = 2;
/** The most messages kept; past it the oldest without a key goes, then the oldest with one. */
const CAPACITY = 32;
const TEXT_LENGTH = 1000;
const WHITE: ScreenColor = [1, 1, 1];
/** The shortest wait between two looks for messages that ended, in milliseconds. */
const MIN_WAIT = 20;

interface Entry {
  readonly message: Omit<ScreenMessage, "remaining">;
  /** 0 from the start: until the next Step. */
  readonly duration: number;
  /** Seconds left, Infinity until cleared. */
  remaining: number;
}

export interface ScreenState extends ScreenMessages {
  /** A Step of `dt` seconds begins. */
  step(dt: number): void;
  dispose(): void;
}

export interface ScreenOptions {
  /** The Host clock in milliseconds. */
  readonly now: Optional<() => number>;
  /** Whether a Driver drives the App, and whether real time passes for it now. */
  readonly driven: () => boolean;
  readonly realTime: () => boolean;
  /** Hears messages change. */
  readonly changed: () => void;
}

export function createScreen({ now, driven, realTime, changed }: ScreenOptions): ScreenState {
  const keyed = new Map<string, Entry>();
  /** Newest first. */
  let others: Entry[] = [];
  let timer: Optional<ReturnType<typeof setTimeout>>;
  let timerAt = Infinity;
  /** When on the Host clock the remaining times were last brought up to now. */
  let at: Optional<number>;

  const entries = () => [...keyed.values(), ...others];
  const keep = (stays: (e: Entry) => boolean) => {
    const before = keyed.size + others.length;
    for (const [key, e] of keyed) if (!stays(e)) keyed.delete(key);
    others = others.filter(stays);
    return before - keyed.size - others.length;
  };
  const age = (seconds: number) => {
    for (const e of entries()) e.remaining -= seconds;
    return keep((e) => e.duration === 0 || e.remaining > 1e-9);
  };
  /** Takes off the real time that passed. */
  const settle = (): number => {
    const t = now?.();
    const passed = t !== undefined && at !== undefined && realTime() ? (t - at) / 1000 : 0;
    at = t;
    return passed > 0 ? age(passed) : 0;
  };
  /** Wakes as the next message ends in real time, so a paused App drops it from its picture. */
  const arm = () => {
    if (!now || !driven()) return;
    const next = Math.min(...entries().map((e) => (e.duration === 0 ? Infinity : e.remaining)));
    const due = now() + Math.max(MIN_WAIT, Math.ceil(next * 1000));
    if (due >= timerAt || next === Infinity) return;
    clearTimeout(timer);
    timerAt = due;
    timer = setTimeout(() => {
      timer = undefined;
      timerAt = Infinity;
      if (settle() > 0) changed();
      arm();
    }, due - now());
    // A pending message never keeps the process running.
    (timer as { unref?(): void }).unref?.();
  };

  return {
    print(text, options = {}) {
      settle();
      const { key, duration = DURATION, color = WHITE, window } = options;
      const shown = text.length > TEXT_LENGTH ? `${text.slice(0, TEXT_LENGTH - 1)}…` : text;
      const seconds = duration ?? Infinity;
      const entry: Entry = {
        message: {
          ...(key !== undefined && { key }),
          text: shown,
          color,
          ...(window !== undefined && { window }),
        },
        duration: seconds,
        remaining: seconds,
      };
      if (key === undefined) others.unshift(entry);
      else keyed.set(key, entry);
      if (keyed.size + others.length > CAPACITY) {
        if (others.length > (key === undefined ? 1 : 0)) others.pop();
        else keyed.delete(keyed.keys().next().value as string);
      }
      arm();
      changed();
    },
    clear(key) {
      settle();
      const cleared = keep((e) => key !== undefined && e.message.key !== key);
      if (cleared > 0) changed();
      return cleared;
    },
    read() {
      settle();
      // A Driver may have come since they were printed.
      arm();
      return entries().map(({ message, remaining }) => ({
        ...message,
        remaining: remaining === Infinity ? null : remaining,
      }));
    },
    step(dt) {
      settle();
      keep((e) => e.duration !== 0);
      if (dt > 0) age(dt);
    },
    dispose() {
      clearTimeout(timer);
      timerAt = -Infinity;
    },
  };
}

const color = schema.raw<ScreenColor>(
  { type: "array", items: { type: "number", minimum: 0, maximum: 1 }, minItems: 3, maxItems: 3 },
  (value, path) =>
    Array.isArray(value) &&
    value.length === 3 &&
    value.every((v) => typeof v === "number" && v >= 0 && v <= 1)
      ? undefined
      : { path, message: "must be an array of 3 numbers in [0, 1]" },
);
const seconds = schema.raw<number>({ type: "number", minimum: 0 }, (value, path) =>
  typeof value === "number" && value >= 0 ? undefined : { path, message: "must be a number >= 0" },
);

const print: MethodOf<"screen.print"> = defineMethod({
  id: "screen.print",
  summary:
    "Shows a text over the picture of the App's Windows, or of one Window, for `duration` seconds, 2 by default: 0 until the next Step, null until it is replaced or cleared. The seconds are of Steps while they run, and of real time in Edit Mode and while the App is paused. A `key` replaces the message with that key in place. `color` is sRGB, each 0 to 1, white by default. At most 32 messages show, the oldest without a key going first, and a text past 1000 characters is cut. The World is unchanged.",
  effect: "control",
  params: schema.object({
    text: schema.string(),
    key: schema.optional(schema.string()),
    duration: schema.optional(schema.union(seconds, schema.null())),
    color: schema.optional(color),
    window: schema.optional(schema.string()),
  }),
  result: schema.empty(),
  handle({ text, ...options }, app) {
    app.world.resource(ScreenMessages)?.print(text, options);
    return {};
  },
});

const clear: MethodOf<"screen.clear"> = defineMethod({
  id: "screen.clear",
  summary:
    "Removes the message with `key` from the screen, every message without one, and tells how many. The World is unchanged.",
  effect: "control",
  params: schema.object({ key: schema.optional(schema.string()) }),
  result: schema.object({ cleared: schema.integer() }),
  handle({ key }, app) {
    return { cleared: app.world.resource(ScreenMessages)?.clear(key) ?? 0 };
  },
});

const read: MethodOf<"screen.read"> = defineMethod({
  id: "screen.read",
  summary:
    "The messages showing over the picture of the App's Windows, top first: those with a key in the order first printed, then the others, newest first. `remaining` is the seconds each still shows, null until it is replaced or cleared.",
  effect: "read",
  params: schema.empty(),
  result: schema.object({
    messages: schema.array(
      schema.object({
        key: schema.optional(schema.string()),
        text: schema.string(),
        color,
        window: schema.optional(schema.string()),
        remaining: schema.union(schema.number(), schema.null()),
      }),
    ),
  }),
  handle: (_, app) => ({ messages: [...(app.world.resource(ScreenMessages)?.read() ?? [])] }),
});

export const screenMethods: readonly RegisterItem[] = [print, clear, read];
