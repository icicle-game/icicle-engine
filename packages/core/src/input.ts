import type { Nullable, Optional } from "@icicle-engine/types";

/** Standard gamepad button bitmask (matches W3C Standard Gamepad and GLFW Gamepad mapping). */
export const GamepadButton = {
  A: 1,
  B: 2,
  X: 4,
  Y: 8,
  LeftBumper: 16,
  RightBumper: 32,
  Back: 64,
  Start: 128,
  Guide: 256,
  LeftStick: 512,
  RightStick: 1024,
  DpadUp: 2048,
  DpadRight: 4096,
  DpadDown: 8192,
  DpadLeft: 16384,
} as const;

/** Standard gamepad axis indices: sticks in [-1, 1], triggers normalized in [0, 1]. */
export const GamepadAxis = {
  LeftX: 0,
  LeftY: 1,
  RightX: 2,
  RightY: 3,
  LeftTrigger: 4,
  RightTrigger: 5,
} as const;

/** Modifier bitmask shared across pointer, wheel and keyboard Host Input events. */
export const InputModifier = {
  Shift: 1,
  Control: 2,
  Alt: 4,
  Meta: 8,
} as const;

/** The text field the Host's IME composes into; `rect` is in the Window's pixels, as the pointer's. */
export interface HostImeState {
  readonly rect: readonly [number, number, number, number];
  readonly text?: Optional<string>;
  readonly selection?: Optional<readonly [number, number]>;
}

/** Normalized input event delivered from a Host (browser page, desktop window or test). */
export type HostInputEvent =
  | {
      /**
       * In pixels of the Window, however large the system shows them. Each button has its `down`
       * and `up`, also while another is held; a `move` is `button` -1.
       */
      readonly kind: "pointer";
      readonly window: string;
      readonly phase: "down" | "move" | "up" | "cancel";
      readonly pointerId: number;
      readonly x: number;
      readonly y: number;
      readonly button: number;
      readonly buttons: number;
      readonly modifiers: number;
      /** Relative motion while the pointer is locked; `x, y` then stay at the lock point. */
      readonly dx?: Optional<number>;
      readonly dy?: Optional<number>;
    }
  | {
      /**
       * In wheel notches (lines), whatever the Host: positive `dy` turns the wheel away from the
       * user, scrolling content toward its top; a trackpad gives fractions.
       */
      readonly kind: "wheel";
      readonly window: string;
      readonly x: number;
      readonly y: number;
      readonly dx: number;
      readonly dy: number;
      readonly modifiers: number;
    }
  | {
      readonly kind: "key";
      readonly window: string;
      readonly phase: "down" | "up";
      readonly code: string;
      readonly key: string;
      readonly repeat: boolean;
      readonly modifiers: number;
    }
  | {
      readonly kind: "text";
      readonly window: string;
      readonly text: string;
    }
  | {
      readonly kind: "ime";
      readonly window: string;
      readonly phase: "start" | "update" | "commit" | "cancel";
      readonly text: string;
      readonly cursor?: Optional<number>;
    }
  | {
      /** Files dropped from the system onto the window, at the point they landed. */
      readonly kind: "drop";
      readonly window: string;
      readonly x: number;
      readonly y: number;
      readonly paths: readonly string[];
    }
  | {
      /**
       * The OS window, in a browser the page, gained or lost the system focus, or the App gained or
       * lost the Input Focus on it. Losing it first lifts every held key and pointer. Within the
       * window nothing moves it: neither a text field taking the IME nor another element of the page.
       */
      readonly kind: "focus";
      readonly window: string;
      readonly focused: boolean;
    }
  | {
      /**
       * Normalized gamepad state snapshot delivered whenever a controller connects, disconnects,
       * or changes buttons/axes. `axes`: `[leftX, leftY, rightX, rightY, leftTrigger, rightTrigger]`.
       */
      readonly kind: "gamepad";
      readonly window: string;
      readonly gamepadId: number;
      readonly connected: boolean;
      readonly buttons: number;
      readonly axes: readonly [number, number, number, number, number, number];
    }
  | {
      /** Multi-touch contact event in Window pixel coordinates. */
      readonly kind: "touch";
      readonly window: string;
      readonly phase: "start" | "move" | "end" | "cancel";
      readonly touchId: number;
      readonly x: number;
      readonly y: number;
    };

/**
 * Host input and IME bridge consumed by the App Thread via pull-based draining so worker-hosted
 * and headless deterministic runs stay lock-free and reproducible.
 */
export interface HostInput {
  /** Drains all normalized input events queued since the previous call, in chronological order. */
  drain(): readonly HostInputEvent[];
  /** Activates, repositions or dismisses the Host's OS IME candidate window for `window`. */
  setImeState?(window: string, state: Nullable<HostImeState>): void;
  /** Requests a cursor shape (`default`, `pointer`, `text`, etc.) for `window`. */
  setCursor?(window: string, cursor: string): void;
  /**
   * Hides the cursor and reports relative pointer motion (`dx, dy`) for `window` while locked;
   * unlocking shows the cursor again at the point where the lock began.
   */
  setPointerLock?(window: string, locked: boolean): void;
  /** The system clipboard's plain text, "" when it has none; rejects when the system refuses. */
  readClipboard?(): Promise<string>;
  /** Puts plain text on the system clipboard; rejects when the system refuses. */
  writeClipboard?(text: string): Promise<void>;
}

/**
 * Tracks held keys and pointers per window so a Host can lift them when the window loses system
 * focus (the OS stops sending their releases to an unfocused window).
 */
export function createHeldInputTracker(): {
  /** Records `event`; false for a key or pointer `up` of something not held (drop it). */
  track(event: HostInputEvent): boolean;
  /**
   * Returns a key `up` for every held key and, unless `keysOnly`, a pointer `cancel` for every held
   * pointer.
   */
  release(window: string, keysOnly?: boolean): HostInputEvent[];
} {
  const keys = new Map<string, Extract<HostInputEvent, { kind: "key" }>>();
  const pointers = new Map<string, Extract<HostInputEvent, { kind: "pointer" }>>();
  return {
    track(event) {
      if (event.kind === "key") {
        const id = `${event.window}\0${event.code}`;
        if (event.phase === "down") {
          keys.set(id, event);
          return true;
        }
        return keys.delete(id);
      }
      if (event.kind === "pointer") {
        const id = `${event.window}\0${event.pointerId}`;
        if (event.phase === "move") {
          if (pointers.has(id)) pointers.set(id, event);
          return true;
        }
        if (event.phase === "down") {
          pointers.set(id, event);
          return true;
        }
        if (event.phase === "cancel") {
          pointers.delete(id);
          return true;
        }
        if (!pointers.has(id)) return false;
        if (event.buttons !== 0) pointers.set(id, event);
        else pointers.delete(id);
        return true;
      }
      return true;
    },
    release(window, keysOnly = false) {
      const out: HostInputEvent[] = [];
      for (const [id, e] of keys) {
        if (e.window !== window) continue;
        keys.delete(id);
        out.push({ ...e, phase: "up", repeat: false, modifiers: 0 });
      }
      for (const [id, e] of pointers) {
        if (keysOnly || e.window !== window) continue;
        pointers.delete(id);
        out.push({
          kind: "pointer",
          window,
          phase: "cancel",
          pointerId: e.pointerId,
          x: e.x,
          y: e.y,
          button: e.button,
          buttons: 0,
          modifiers: 0,
        });
      }
      return out;
    },
  };
}

/** Raw polled gamepad state supplied by a Host adapter to `createGamepadTracker`. */
export interface GamepadPollState {
  readonly gamepadId: number;
  readonly buttons: number;
  readonly axes: readonly [number, number, number, number, number, number];
}

/** Tracks connected gamepads across polls and emits normalized change/disconnect events. */
export interface GamepadTracker {
  /** Compares `snapshots` against the previous poll for `window` and returns only changed or disconnected events. */
  diff(window: string, snapshots: readonly GamepadPollState[]): HostInputEvent[];
  /** True while at least one gamepad is currently connected. */
  hasConnected(): boolean;
  /** Disconnects every tracked gamepad and returns the resulting disconnect events for `window`. */
  release(window: string): HostInputEvent[];
}

/**
 * Diffs polled gamepad snapshots across frames so Desktop Host and Browser Host share one axis
 * epsilon, button change detection, and disconnect-synthesis seam.
 */
export function createGamepadTracker(
  options: { readonly axisEpsilon?: Optional<number> } = {},
): GamepadTracker {
  const epsilon = options.axisEpsilon ?? 1e-4;
  const previous = new Map<
    number,
    {
      readonly buttons: number;
      readonly axes: readonly [number, number, number, number, number, number];
    }
  >();
  return {
    diff(window, snapshots) {
      const events: HostInputEvent[] = [];
      const seen = new Set<number>();
      for (const snap of snapshots) {
        const { gamepadId, buttons, axes } = snap;
        seen.add(gamepadId);
        const prev = previous.get(gamepadId);
        const changed =
          !prev ||
          prev.buttons !== buttons ||
          axes.some((v, idx) => Math.abs(v - (prev.axes[idx] ?? 0)) > epsilon);
        if (changed) {
          previous.set(gamepadId, { buttons, axes });
          events.push({
            kind: "gamepad",
            window,
            gamepadId,
            connected: true,
            buttons,
            axes,
          });
        }
      }
      for (const oldId of [...previous.keys()]) {
        if (!seen.has(oldId)) {
          previous.delete(oldId);
          events.push({
            kind: "gamepad",
            window,
            gamepadId: oldId,
            connected: false,
            buttons: 0,
            axes: [0, 0, 0, 0, 0, 0],
          });
        }
      }
      return events;
    },
    hasConnected() {
      return previous.size > 0;
    },
    release(window) {
      const events: HostInputEvent[] = [];
      for (const oldId of [...previous.keys()]) {
        previous.delete(oldId);
        events.push({
          kind: "gamepad",
          window,
          gamepadId: oldId,
          connected: false,
          buttons: 0,
          axes: [0, 0, 0, 0, 0, 0],
        });
      }
      return events;
    },
  };
}

/**
 * Deterministic in-memory `HostInput` queue for tests, replay and headless driving.
 */
export function createHostInputQueue(): HostInput & {
  push(...events: readonly HostInputEvent[]): void;
  readonly imeStates: ReadonlyMap<string, Nullable<HostImeState>>;
  readonly cursors: ReadonlyMap<string, string>;
  readonly pointerLocks: ReadonlyMap<string, boolean>;
} {
  const queue: HostInputEvent[] = [];
  const imeStates = new Map<string, Nullable<HostImeState>>();
  const cursors = new Map<string, string>();
  const pointerLocks = new Map<string, boolean>();
  return {
    push(...events) {
      queue.push(...events);
    },
    drain() {
      if (queue.length === 0) return [];
      return queue.splice(0, queue.length);
    },
    setImeState(window, state) {
      imeStates.set(window, state);
    },
    setCursor(window, cursor) {
      cursors.set(window, cursor);
    },
    setPointerLock(window, locked) {
      pointerLocks.set(window, locked);
    },
    imeStates,
    cursors,
    pointerLocks,
  };
}
