import {
  createHeldInputTracker,
  type HostInput,
  type HostInputEvent,
  InputModifier,
  type Optional,
} from "@icicle-engine/core";

export interface InputFocusRect {
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
}

export interface InputFocus {
  readonly appId: string;
  readonly window: string;
  /** Where the Window shows in the native window, in logical pixels. */
  readonly rect?: Optional<InputFocusRect>;
}

export interface InputRouter {
  readonly focus: InputFocus;
  /** Whether a pointer button is held on the native window. */
  readonly pointerHeld: boolean;
  /** The Host Input of the App `appId`: the native events routed to it, as its Windows'. */
  input(appId: string): HostInput;
  /** Hands each native event to the Input Focus. */
  route(events: readonly HostInputEvent[]): void;
  setFocus(focus: InputFocus): void;
  /** Forgets the Apps not in `appIds`; input focused on one goes back to the presenter. */
  retain(appIds: ReadonlySet<string>): void;
}

const isHandback = (e: HostInputEvent) =>
  e.kind === "key" &&
  e.phase === "down" &&
  e.code === "F1" &&
  (e.modifiers & InputModifier.Shift) !== 0;

/**
 * Routes one native window's input to the App Window with the Input Focus, by default Window
 * `main` of `presenter`, the App that presents the native window. Shift+F1 is the Host's: it
 * reaches no App and hands the input back to the presenter, as a pointer press outside the focused
 * Window's rect does. Each App sees a focus event as it gains or loses the Input Focus, after the
 * release of every key and pointer it held.
 */
export function createInputRouter(
  presenter: string,
  native: HostInput,
  /** The pixel size of an App Window, which pointer coordinates in its rect are scaled to. */
  windowSize: (appId: string, window: string) => Optional<{ width: number; height: number }>,
): InputRouter {
  const home: InputFocus = { appId: presenter, window: "main" };
  let focus = home;
  let buttons = 0;
  let locked = false;
  const queues = new Map<string, HostInputEvent[]>();
  const held = new Map<string, ReturnType<typeof createHeldInputTracker>>();
  const queue = (appId: string) => {
    const q = queues.get(appId) ?? [];
    queues.set(appId, q);
    return q;
  };
  const tracker = (appId: string) => {
    const t = held.get(appId) ?? createHeldInputTracker();
    held.set(appId, t);
    return t;
  };

  const mapped = (e: HostInputEvent): HostInputEvent => {
    const { rect, appId, window } = focus;
    if (!rect || (e.kind !== "pointer" && e.kind !== "wheel" && e.kind !== "drop")) {
      return { ...e, window };
    }
    const size = windowSize(appId, window);
    const sx = size ? size.width / rect.width : 1;
    const sy = size ? size.height / rect.height : 1;
    return { ...e, window, x: (e.x - rect.x) * sx, y: (e.y - rect.y) * sy };
  };
  const deliver = (e: HostInputEvent) => {
    const event = mapped(e);
    if (tracker(focus.appId).track(event)) queue(focus.appId).push(event);
  };
  const outside = (e: HostInputEvent) => {
    const { rect } = focus;
    if (!rect || e.kind !== "pointer" || e.phase !== "down") return false;
    return (
      e.x < rect.x || e.y < rect.y || e.x >= rect.x + rect.width || e.y >= rect.y + rect.height
    );
  };

  // A pointer the losing App locked would stay hidden from the App that gains the input.
  const unlock = () => {
    if (locked) native.setPointerLock?.("main", false);
    locked = false;
  };
  const blur = () => {
    const { appId, window } = focus;
    queue(appId).push(...tracker(appId).release(window), { kind: "focus", window, focused: false });
    unlock();
  };
  const enter = (next: InputFocus) => {
    focus = next;
    queue(next.appId).push({ kind: "focus", window: next.window, focused: true });
  };
  const setFocus = (next: InputFocus) => {
    if (next.appId === focus.appId && next.window === focus.window) {
      focus = next;
      return;
    }
    blur();
    enter(next);
  };

  return {
    get focus() {
      return focus;
    },
    get pointerHeld() {
      return buttons !== 0;
    },
    input(appId) {
      const focused = () => focus.appId === appId;
      return {
        drain: () => queue(appId).splice(0),
        setImeState(_window, state) {
          if (focused()) native.setImeState?.("main", state);
        },
        setCursor(_window, cursor) {
          if (focused()) native.setCursor?.("main", cursor);
        },
        setPointerLock(_window, lock) {
          if (!focused()) return;
          locked = lock;
          native.setPointerLock?.("main", lock);
        },
      };
    },
    route(events) {
      for (const e of events) {
        if (e.kind === "pointer") buttons = e.buttons;
        if (isHandback(e)) {
          setFocus(home);
          continue;
        }
        if (outside(e)) setFocus(home);
        deliver(e);
      }
    },
    setFocus,
    retain(appIds) {
      for (const appId of [...queues.keys(), ...held.keys()]) {
        if (appIds.has(appId)) continue;
        queues.delete(appId);
        held.delete(appId);
      }
      if (appIds.has(focus.appId)) return;
      unlock();
      enter(home);
    },
  };
}
