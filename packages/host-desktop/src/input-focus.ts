import {
  createHeldInputTracker,
  type HostImeState,
  type HostInput,
  type HostInputEvent,
  InputModifier,
  type Nullable,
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
  /** The Host Input of the App `appId`: the native events routed to it, as its Windows'. */
  input(appId: string): HostInput;
  /** Hands each native event to the Input Focus. */
  route(events: readonly HostInputEvent[]): void;
  setFocus(focus: InputFocus): void;
  /**
   * The Apps are now `apps`: forgets those gone, whose input goes back to the presenter, and what
   * a replaced one held and asked for, as the App with its appId starts anew.
   */
  retain(apps: Iterable<{ readonly appId: string; readonly instance: string }>): void;
}

/** What an App asked its Host Input to show. */
interface HostOutput {
  readonly cursor: string;
  readonly ime: Nullable<HostImeState>;
  readonly locked: boolean;
}

const noOutput: HostOutput = { cursor: "default", ime: null, locked: false };

const isHandback = (e: HostInputEvent) =>
  e.kind === "key" &&
  e.phase === "down" &&
  e.code === "F1" &&
  (e.modifiers & InputModifier.Shift) !== 0;

/**
 * Routes one native window's input to the App Window with the Input Focus, by default Window
 * `main` of `presenter`, the App that presents the native window. Shift+F1 is the Host's: it
 * reaches no App and hands the input back to the presenter, as a pointer press outside the focused
 * Window's rect does. An App has the focus while the native window has the system's and it has the
 * Input Focus: it sees a focus event as either changes that, losing it after the release of every
 * key and pointer it held. The native window shows the cursor, IME state and pointer lock the App
 * with the Input Focus last asked for; every App has the system clipboard.
 */
export function createInputRouter(
  presenter: string,
  native: HostInput,
  /** The pixel size of an App Window, which pointer coordinates in its rect are scaled to. */
  windowSize: (appId: string, window: string) => Optional<{ width: number; height: number }>,
): InputRouter {
  const home: InputFocus = { appId: presenter, window: "main" };
  let focus = home;
  let windowFocused = true;
  let shown = noOutput;
  let instances: ReadonlyMap<string, string> = new Map();
  const outputs = new Map<string, HostOutput>();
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

  const show = (next: HostOutput) => {
    if (next.locked !== shown.locked) native.setPointerLock?.("main", next.locked);
    if (next.cursor !== shown.cursor) native.setCursor?.("main", next.cursor);
    if (next.ime !== shown.ime) native.setImeState?.("main", next.ime);
    shown = next;
  };
  const output = (appId: string, change: Partial<HostOutput>) => {
    const next = { ...(outputs.get(appId) ?? noOutput), ...change };
    outputs.set(appId, next);
    if (focus.appId === appId) show(next);
  };
  const notice = (focused: boolean) => {
    const { appId, window } = focus;
    if (windowFocused) queue(appId).push({ kind: "focus", window, focused });
  };
  const blur = () => {
    const { appId, window } = focus;
    queue(appId).push(...tracker(appId).release(window));
    notice(false);
  };
  const enter = (next: InputFocus) => {
    // Ends a composition into the App that loses the input, even when the next one has the IME too.
    show({ ...shown, ime: null });
    focus = next;
    show(outputs.get(next.appId) ?? noOutput);
    notice(true);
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
    input(appId) {
      return {
        drain: () => queue(appId).splice(0),
        setImeState: (_window, ime) => output(appId, { ime }),
        setCursor: (_window, cursor) => output(appId, { cursor }),
        setPointerLock: (_window, locked) => output(appId, { locked }),
        ...(native.readClipboard && { readClipboard: native.readClipboard.bind(native) }),
        ...(native.writeClipboard && { writeClipboard: native.writeClipboard.bind(native) }),
      };
    },
    route(events) {
      for (const e of events) {
        if (e.kind === "focus") windowFocused = e.focused;
        if (isHandback(e)) {
          setFocus(home);
          continue;
        }
        if (outside(e)) setFocus(home);
        deliver(e);
      }
    },
    setFocus,
    retain(apps) {
      const was = instances;
      instances = new Map([...apps].map((a) => [a.appId, a.instance]));
      const gone = (appId: string) =>
        !instances.has(appId) || (was.has(appId) && was.get(appId) !== instances.get(appId));
      for (const map of [queues, held, outputs]) {
        for (const appId of map.keys()) if (gone(appId)) map.delete(appId);
      }
      if (gone(focus.appId)) enter(instances.has(focus.appId) ? focus : home);
    },
  };
}
