import type { Nullable, Optional } from "@icicle-engine/types";

/** Modifier bitmask shared across pointer, wheel and keyboard Host Input events. */
export const InputModifier = {
  Shift: 1,
  Control: 2,
  Alt: 4,
  Meta: 8,
} as const;

/** Active IME composition window rectangle in logical window pixels. */
export interface HostImeState {
  readonly rect: readonly [number, number, number, number];
  readonly text?: Optional<string>;
  readonly selection?: Optional<readonly [number, number]>;
}

/** Normalized input event delivered from a Host (browser page bridge, SDL3 desktop or test). */
export type HostInputEvent =
  | {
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
      readonly kind: "focus";
      readonly window: string;
      readonly focused: boolean;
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
  /** Reads plain text from the Host clipboard when supported. */
  readClipboard?(): Promise<string>;
  /** Writes plain text to the Host clipboard when supported. */
  writeClipboard?(text: string): Promise<void>;
}

/**
 * Tracks held keys and pointers per window so a Host can lift them when the window loses system
 * focus (the OS stops sending their releases to an unfocused window).
 */
export function createHeldInputTracker(): {
  /** Records `event`; false for a key or pointer `up` of something not held (drop it). */
  track(event: HostInputEvent): boolean;
  /** Returns a key `up` for every held key and a pointer `cancel` for every held pointer. */
  release(window: string): HostInputEvent[];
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
    release(window) {
      const out: HostInputEvent[] = [];
      for (const [id, e] of keys) {
        if (e.window !== window) continue;
        keys.delete(id);
        out.push({ ...e, phase: "up", repeat: false, modifiers: 0 });
      }
      for (const [id, e] of pointers) {
        if (e.window !== window) continue;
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
