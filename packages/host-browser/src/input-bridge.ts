import {
  createHeldInputTracker,
  type HostImeState,
  type HostInputEvent,
  InputModifier,
  type Nullable,
  type Optional,
} from "@icicle-engine/core";
import { describe } from "./errors.ts";
import type { BridgeWorker } from "./page-bridge.ts";
import type { ClipboardReply, WorkerToPage } from "./worker-protocol.ts";

/** Minimal DOM surface required from a hidden `<textarea>` used for OS IME composition. */
export interface InputBridgeTextarea {
  value: string;
  readonly style: Record<string, string>;
  addEventListener(type: string, listener: (event: unknown) => void): void;
  removeEventListener(type: string, listener: (event: unknown) => void): void;
  focus(): void;
  blur(): void;
  remove(): void;
}

interface InputBridgeListenable {
  addEventListener?(type: string, listener: (event: unknown) => void): void;
  removeEventListener?(type: string, listener: (event: unknown) => void): void;
}

/** Minimal DOM surface required from the page's window. */
export interface InputBridgeView extends InputBridgeListenable {
  readonly ResizeObserver?: Optional<
    new (
      callback: () => void,
    ) => { observe(target: InputBridgeCanvas): void; disconnect(): void }
  >;
}

/** Minimal DOM surface required from a presented canvas to capture pointer/wheel/key events. */
export interface InputBridgeCanvas {
  readonly style?: Optional<Record<string, string>>;
  addEventListener?(type: string, listener: (event: unknown) => void): void;
  removeEventListener?(type: string, listener: (event: unknown) => void): void;
  /** The Window's size in pixels, which the App sets. */
  readonly width: number;
  readonly height: number;
  getBoundingClientRect?(): {
    readonly left: number;
    readonly top: number;
    readonly width: number;
    readonly height: number;
  };
  focus?(options?: { readonly preventScroll?: Optional<boolean> }): void;
  requestPointerLock?(): unknown;
  setPointerCapture?(pointerId: number): void;
  readonly ownerDocument?: Optional<{
    createElement(tag: string): unknown;
    readonly body?: Optional<{ appendChild(node: InputBridgeTextarea): void }>;
    readonly defaultView?: Optional<Nullable<InputBridgeView>>;
    readonly activeElement?: Optional<unknown>;
    readonly pointerLockElement?: Optional<unknown>;
    exitPointerLock?(): void;
  }>;
}

export interface BrowserGamepadLike {
  readonly index: number;
  readonly connected: boolean;
  readonly buttons: readonly { readonly pressed: boolean; readonly value: number }[];
  readonly axes: readonly number[];
}

export interface CanvasInputOptions {
  readonly scheduleFlush?: Optional<(flush: () => void) => void>;
  readonly getGamepads?: Optional<() => readonly Nullable<BrowserGamepadLike>[]>;
}

export interface CanvasInputHandle {
  flush(): void;
  dispose(): void;
}

interface DomModifierEvent {
  readonly shiftKey?: Optional<boolean>;
  readonly ctrlKey?: Optional<boolean>;
  readonly altKey?: Optional<boolean>;
  readonly metaKey?: Optional<boolean>;
}

function modifiersOf(event: DomModifierEvent): number {
  return (
    (event.shiftKey ? InputModifier.Shift : 0) |
    (event.ctrlKey ? InputModifier.Control : 0) |
    (event.altKey ? InputModifier.Alt : 0) |
    (event.metaKey ? InputModifier.Meta : 0)
  );
}

/** The DOM's `buttons` bit of its first `button`s; the bits of later ones are in order. */
const BUTTON_BITS = [1, 4, 2];
const buttonBit = (button: number): number => BUTTON_BITS[button] ?? 1 << button;

/** Pixels a browser scrolls for one wheel notch, and lines (Firefox's `deltaMode` 1). */
const PIXELS_PER_NOTCH = 100;
const LINES_PER_NOTCH = 3;

/**
 * A DOM wheel delta in the Host's notches: the DOM counts pixels, lines or pages toward the
 * bottom, a notch is one wheel step toward the top.
 */
export function wheelNotches(delta: number, deltaMode: number): number {
  const per = deltaMode === 1 ? LINES_PER_NOTCH : deltaMode === 2 ? 1 : PIXELS_PER_NOTCH;
  return delta === 0 ? 0 : -delta / per;
}

/**
 * Answers the App Worker's clipboard messages with `clipboard`, the page's; returns what stops it.
 */
export function serveClipboard(
  worker: BridgeWorker,
  clipboard: Optional<Pick<Clipboard, "readText" | "writeText">>,
): () => void {
  const answer = async (write: Optional<string>): Promise<ClipboardReply> => {
    try {
      if (!clipboard) throw new Error("Only a page in a secure context has the clipboard.");
      if (write !== undefined) await clipboard.writeText(write);
      return { text: write ?? (await clipboard.readText()) };
    } catch (e) {
      return { error: describe(e) };
    }
  };
  const onMessage = ({ data, ports }: MessageEvent<WorkerToPage>): void => {
    if (data?.kind !== "clipboard") return;
    void answer(data.write).then((reply) => ports[0]?.postMessage(reply));
  };
  worker.addEventListener("message", onMessage);
  return () => worker.removeEventListener("message", onMessage);
}

/**
 * Attaches DOM pointer, wheel, keyboard, focus, cursor, size, and hidden-`<textarea>` IME bridging
 * between a Window's canvas on the page main thread and its App Worker. The keyboard is the
 * canvas's, which takes a `tabindex`, or while the App has the IME the textarea's.
 */
export function attachCanvasInput(
  worker: BridgeWorker,
  windowId: string,
  canvas: InputBridgeCanvas,
  options: CanvasInputOptions = {},
): CanvasInputHandle {
  const pending: HostInputEvent[] = [];
  let flushScheduled = false;
  let disposed = false;
  let composing = false;
  let imeOn = false;
  let pasteKey = false;
  let textarea: Nullable<InputBridgeTextarea> = null;
  let lastPointer: readonly [number, number] = [0, 0];
  let lockPoint: Nullable<readonly [number, number]> = null;
  const held = createHeldInputTracker();
  const cleanups: (() => void)[] = [];

  const scheduleFlush =
    options.scheduleFlush ??
    (typeof globalThis.requestAnimationFrame === "function"
      ? (fn: () => void) => {
          globalThis.requestAnimationFrame(fn);
        }
      : (fn: () => void) => {
          queueMicrotask(fn);
        });

  // Standard W3C Gamepad button index -> GamepadButton bitmask bit (matches GLFW mapping).
  const W3C_BUTTON_MAP: readonly (readonly [number, number])[] = [
    [0, 1], // A
    [1, 2], // B
    [2, 4], // X
    [3, 8], // Y
    [4, 16], // LeftBumper
    [5, 32], // RightBumper
    [8, 64], // Back
    [9, 128], // Start
    [16, 256], // Guide
    [10, 512], // LeftStick
    [11, 1024], // RightStick
    [12, 2048], // DpadUp
    [15, 4096], // DpadRight
    [13, 8192], // DpadDown
    [14, 16384], // DpadLeft
  ];
  const prevGamepads = new Map<
    number,
    { buttons: number; axes: readonly [number, number, number, number, number, number] }
  >();
  const readGamepads =
    options.getGamepads ??
    (typeof globalThis.navigator?.getGamepads === "function"
      ? () =>
          globalThis.navigator.getGamepads() as unknown as readonly Nullable<BrowserGamepadLike>[]
      : undefined);

  const pollGamepads = (): void => {
    if (!readGamepads) return;
    let list: readonly Nullable<BrowserGamepadLike>[];
    try {
      list = readGamepads();
    } catch {
      return;
    }
    const seen = new Set<number>();
    for (let i = 0; i < list.length; i++) {
      const gp = list[i];
      if (!gp?.connected) continue;
      const id = gp.index ?? i;
      seen.add(id);
      let buttons = 0;
      for (const [w3cIdx, bit] of W3C_BUTTON_MAP) {
        if (gp.buttons[w3cIdx]?.pressed) buttons |= bit;
      }
      const axes: readonly [number, number, number, number, number, number] = [
        gp.axes[0] ?? 0,
        gp.axes[1] ?? 0,
        gp.axes[2] ?? 0,
        gp.axes[3] ?? 0,
        gp.buttons[6]?.value ?? 0,
        gp.buttons[7]?.value ?? 0,
      ];
      const prev = prevGamepads.get(id);
      const changed =
        !prev ||
        prev.buttons !== buttons ||
        axes.some((v, idx) => Math.abs(v - (prev.axes[idx] ?? 0)) > 1e-4);
      if (changed) {
        prevGamepads.set(id, { buttons, axes });
        pending.push({
          kind: "gamepad",
          window: windowId,
          gamepadId: id,
          connected: true,
          buttons,
          axes,
        });
      }
    }
    for (const oldId of [...prevGamepads.keys()]) {
      if (!seen.has(oldId)) {
        prevGamepads.delete(oldId);
        pending.push({
          kind: "gamepad",
          window: windowId,
          gamepadId: oldId,
          connected: false,
          buttons: 0,
          axes: [0, 0, 0, 0, 0, 0],
        });
      }
    }
  };

  const flush = (): void => {
    flushScheduled = false;
    if (disposed) return;
    pollGamepads();
    if (pending.length === 0) return;
    const batch = pending.splice(0, pending.length);
    worker.postMessage({ kind: "input-events", events: batch });
  };

  const send = (event: HostInputEvent): void => {
    if (disposed) return;
    pending.push(event);
    if (!flushScheduled) {
      flushScheduled = true;
      scheduleFlush(flush);
    }
  };
  const enqueue = (event: HostInputEvent): void => {
    if (held.track(event)) send(event);
  };

  /** Where the page shows the canvas, and how many of the Window's pixels a CSS pixel of it is. */
  const shown = () => {
    const { left, top, width, height } = canvas.getBoundingClientRect?.() ?? {
      left: 0,
      top: 0,
      width: 0,
      height: 0,
    };
    const sx = width > 0 ? canvas.width / width : 1;
    const sy = height > 0 ? canvas.height / height : 1;
    return { left, top, width, sx, sy };
  };
  const pointOf = (e: Record<string, unknown>): readonly [number, number] => {
    const { left, top, sx, sy } = shown();
    return [(Number(e.clientX ?? 0) - left) * sx, (Number(e.clientY ?? 0) - top) * sy];
  };

  const listen = (
    target: InputBridgeListenable,
    type: string,
    handler: (event: Record<string, unknown>) => void,
  ): void => {
    if (!target.addEventListener) return;
    const listener = (e: unknown) => handler((e ?? {}) as Record<string, unknown>);
    target.addEventListener(type, listener);
    cleanups.push(() => target.removeEventListener?.(type, listener));
  };

  const pointerEvent = (
    phase: "down" | "move" | "up" | "cancel",
    e: Record<string, unknown>,
  ): void => {
    const locked = lockPoint !== null && canvas.ownerDocument?.pointerLockElement === canvas;
    if (!locked) lastPointer = pointOf(e);
    const [x, y] = locked && lockPoint ? lockPoint : lastPointer;
    const { sx, sy } = shown();
    enqueue({
      kind: "pointer",
      window: windowId,
      phase,
      pointerId: Number(e.pointerId ?? 1),
      x,
      y,
      button: Number(e.button ?? 0),
      buttons: Number(e.buttons ?? 0),
      modifiers: modifiersOf(e as DomModifierEvent),
      ...(locked ? { dx: Number(e.movementX ?? 0) * sx, dy: Number(e.movementY ?? 0) * sy } : {}),
    });
  };

  const setPointerLock = (locked: boolean): void => {
    const doc = canvas.ownerDocument;
    if (locked) {
      lockPoint = lastPointer;
      // Refused locks (no user activation, unsupported) leave events without `dx, dy`.
      Promise.resolve(canvas.requestPointerLock?.()).catch(() => {});
      return;
    }
    lockPoint = null;
    if (doc?.pointerLockElement === canvas) doc.exitPointerLock?.();
  };

  const keyEvent = (phase: "down" | "up", e: Record<string, unknown>): void => {
    pasteKey = phase === "down" && e.ctrlKey === true && String(e.key).toLowerCase() === "v";
    // The input method consumed this key for its composition (keyCode 229 is "Process").
    if (e.isComposing || e.keyCode === 229) return;
    enqueue({
      kind: "key",
      window: windowId,
      phase,
      code: String(e.code ?? ""),
      key: String(e.key ?? ""),
      repeat: Boolean(e.repeat),
      modifiers: modifiersOf(e as DomModifierEvent),
    });
  };

  // The App asks for the clipboard as it gets the Ctrl+V; the page's paste hands it over unprompted.
  const pasteEvent = (e: Record<string, unknown>): void => {
    const data = e.clipboardData as Optional<{ getData(type: string): string }>;
    if (!pasteKey || !data) return;
    (e.preventDefault as Optional<() => void>)?.();
    worker.postMessage({ kind: "pasted", text: data.getData("text/plain") });
  };

  const release = (keysOnly = false): void => {
    for (const e of held.release(windowId, keysOnly)) send(e);
  };
  // The releases of keys go where the keyboard went; a pointer's stay with the canvas.
  const blurEvent = (e: Record<string, unknown>): void => {
    if (e.relatedTarget !== canvas && (textarea === null || e.relatedTarget !== textarea)) {
      release(true);
    }
  };

  listen(canvas, "pointerdown", (e) => {
    pointerEvent("down", e);
    try {
      // Moves and the release outside the canvas stay this drag's.
      canvas.setPointerCapture?.(Number(e.pointerId ?? 1));
    } catch {
      // A pointer that is locked or already gone cannot be captured.
    }
  });
  listen(canvas, "pointermove", (e) => {
    const button = Number(e.button ?? -1);
    // A button pressed or let go while another is held comes as a move that names it.
    if (button < 0) pointerEvent("move", e);
    else pointerEvent(Number(e.buttons ?? 0) & buttonBit(button) ? "down" : "up", e);
  });
  listen(canvas, "pointerup", (e) => pointerEvent("up", e));
  listen(canvas, "pointercancel", (e) => pointerEvent("cancel", e));
  // The page goes back or forward as a side button comes up; a chorded one has no pointerup.
  listen(canvas, "mouseup", (e) => {
    if (Number(e.button ?? 0) >= 3) (e.preventDefault as Optional<() => void>)?.();
  });
  listen(canvas, "wheel", (e) => {
    const [x, y] = pointOf(e);
    enqueue({
      kind: "wheel",
      window: windowId,
      x,
      y,
      dx: wheelNotches(Number(e.deltaX ?? 0), Number(e.deltaMode ?? 0)),
      dy: wheelNotches(Number(e.deltaY ?? 0), Number(e.deltaMode ?? 0)),
      modifiers: modifiersOf(e as DomModifierEvent),
    });
  });
  // A page takes a drop only when its dragover is cancelled.
  listen(canvas, "dragover", (e) => (e.preventDefault as Optional<() => void>)?.());
  listen(canvas, "drop", (e) => {
    (e.preventDefault as Optional<() => void>)?.();
    const files = (e.dataTransfer as Optional<{ files?: ArrayLike<{ name: string }> }>)?.files;
    if (!files || files.length === 0) return;
    const [x, y] = pointOf(e);
    send({
      kind: "drop",
      window: windowId,
      x,
      y,
      // A page sees no file system paths, only the dropped files' names.
      paths: Array.from(files, (f) => f.name),
    });
  });
  listen(canvas, "keydown", (e) => keyEvent("down", e));
  listen(canvas, "keyup", (e) => keyEvent("up", e));
  listen(canvas, "paste", pasteEvent);
  listen(canvas, "blur", blurEvent);
  // A press on the canvas takes the keyboard from the textarea, which types while the IME is on.
  listen(canvas, "focus", () => {
    if (imeOn) textarea?.focus();
  });
  const view = canvas.ownerDocument?.defaultView;
  if (view) {
    listen(view, "focus", () => send({ kind: "focus", window: windowId, focused: true }));
    listen(view, "blur", () => {
      release();
      send({ kind: "focus", window: windowId, focused: false });
    });
  }
  if (view?.ResizeObserver) {
    const observer = new view.ResizeObserver(() =>
      worker.postMessage({ kind: "window-shown", window: windowId, width: shown().width }),
    );
    observer.observe(canvas);
    cleanups.push(() => observer.disconnect());
  }

  const ensureTextarea = (): Nullable<InputBridgeTextarea> => {
    if (textarea !== null) return textarea;
    const doc = canvas.ownerDocument;
    if (!doc) return null;
    const el = doc.createElement("textarea") as InputBridgeTextarea;
    el.style.position = "fixed";
    el.style.opacity = "0";
    el.style.pointerEvents = "none";
    el.style.border = "0";
    el.style.padding = "0";
    el.style.margin = "0";
    el.style.resize = "none";
    el.style.zIndex = "-1";
    doc.body?.appendChild(el);

    listen(el, "compositionstart", (e) => {
      composing = true;
      enqueue({ kind: "ime", window: windowId, phase: "start", text: String(e.data ?? "") });
    });
    listen(el, "compositionupdate", (e) => {
      composing = true;
      const text = String(e.data ?? "");
      enqueue({ kind: "ime", window: windowId, phase: "update", text, cursor: text.length });
    });
    listen(el, "compositionend", (e) => {
      // One the App ended has `composing` false already: what it composed is of a field left.
      const text = composing ? String(e.data ?? "") : "";
      composing = false;
      enqueue({
        kind: "ime",
        window: windowId,
        phase: text.length > 0 ? "commit" : "cancel",
        text,
      });
      el.value = "";
    });
    listen(el, "input", (e) => {
      if (composing || e.isComposing) return;
      const text = typeof e.data === "string" ? e.data : el.value;
      if (text.length > 0) {
        enqueue({ kind: "text", window: windowId, text });
      }
      el.value = "";
    });
    listen(el, "keydown", (e) => keyEvent("down", e));
    listen(el, "keyup", (e) => keyEvent("up", e));
    listen(el, "paste", pasteEvent);
    listen(el, "blur", blurEvent);

    textarea = el;
    return el;
  };

  const applyImeState = (state: Nullable<HostImeState>): void => {
    const wasOn = imeOn;
    imeOn = state !== null;
    if (state === null) {
      composing = false;
      if (textarea) {
        // Back to the canvas; one that cannot have it leaves the keyboard to the page.
        if (canvas.ownerDocument?.activeElement === textarea) {
          canvas.focus?.({ preventScroll: true });
        }
        textarea.blur();
        textarea.value = "";
        textarea.style.left = "-9999px";
        textarea.style.top = "-9999px";
      }
      return;
    }
    const el = ensureTextarea();
    if (!el) return;
    const { left, top, sx, sy } = shown();
    const [x, y, width, height] = state.rect;
    el.style.left = `${Math.round(left + x / sx)}px`;
    el.style.top = `${Math.round(top + y / sy)}px`;
    el.style.width = `${Math.max(1, Math.round(width / sx))}px`;
    el.style.height = `${Math.max(1, Math.round(height / sy))}px`;
    // Clearing the value would end a composition under way.
    if (!composing) el.value = "";
    // An IME that only moves leaves the keyboard with the page's element that has it.
    const { activeElement: active, body } = canvas.ownerDocument ?? {};
    if (!wasOn || !active || active === body || active === canvas) el.focus();
  };

  const touchEvent = (phase: "start" | "move" | "end" | "cancel", e: Record<string, unknown>) => {
    const changed = e.changedTouches as Optional<ArrayLike<Record<string, unknown>>>;
    if (!changed) return;
    for (let i = 0; i < changed.length; i++) {
      const t = changed[i];
      if (!t) continue;
      const [x, y] = pointOf(t);
      enqueue({
        kind: "touch",
        window: windowId,
        phase,
        touchId: Number(t.identifier ?? i),
        x,
        y,
      });
    }
  };
  listen(canvas, "touchstart", (e) => touchEvent("start", e));
  listen(canvas, "touchmove", (e) => touchEvent("move", e));
  listen(canvas, "touchend", (e) => touchEvent("end", e));
  listen(canvas, "touchcancel", (e) => touchEvent("cancel", e));
  if (view) {
    listen(view, "gamepadconnected", () => {
      pollGamepads();
      if (pending.length > 0 && !flushScheduled) {
        flushScheduled = true;
        scheduleFlush(flush);
      }
    });
    listen(view, "gamepaddisconnected", () => {
      pollGamepads();
      if (pending.length > 0 && !flushScheduled) {
        flushScheduled = true;
        scheduleFlush(flush);
      }
    });
  }

  const onWorkerMessage = ({ data }: MessageEvent<WorkerToPage>): void => {
    if (disposed || !data || typeof data !== "object") return;
    if (data.kind === "cursor" && data.window === windowId) {
      if (canvas.style) canvas.style.cursor = data.cursor;
    } else if (data.kind === "ime-state" && data.window === windowId) {
      applyImeState(data.state);
    } else if (data.kind === "pointer-lock" && data.window === windowId) {
      setPointerLock(data.locked);
    }
  };
  worker.addEventListener("message", onWorkerMessage);
  cleanups.push(() => worker.removeEventListener("message", onWorkerMessage));

  return {
    flush,
    dispose() {
      if (disposed) return;
      setPointerLock(false);
      disposed = true;
      pending.length = 0;
      for (const cleanup of cleanups.splice(0)) cleanup();
      textarea?.remove();
      textarea = null;
    },
  };
}
