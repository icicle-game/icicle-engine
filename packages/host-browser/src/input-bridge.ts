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
interface InputBridgeView extends InputBridgeListenable {
  readonly devicePixelRatio?: Optional<number>;
  matchMedia?(query: string): InputBridgeListenable;
}

/** Minimal DOM surface required from a presented canvas to capture pointer/wheel/key events. */
export interface InputBridgeCanvas {
  readonly style?: Optional<Record<string, string>>;
  addEventListener?(type: string, listener: (event: unknown) => void): void;
  removeEventListener?(type: string, listener: (event: unknown) => void): void;
  getBoundingClientRect?(): { readonly left: number; readonly top: number };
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

export interface CanvasInputOptions {
  readonly scheduleFlush?: Optional<(flush: () => void) => void>;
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
 * Attaches DOM pointer, wheel, keyboard, focus, cursor, scale, and hidden-`<textarea>` IME bridging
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

  const flush = (): void => {
    flushScheduled = false;
    if (disposed || pending.length === 0) return;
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

  const canvasOrigin = (): readonly [number, number] => {
    const rect = canvas.getBoundingClientRect?.();
    return rect ? [rect.left, rect.top] : [0, 0];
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
    const [ox, oy] = canvasOrigin();
    const locked = lockPoint !== null && canvas.ownerDocument?.pointerLockElement === canvas;
    if (!locked) lastPointer = [Number(e.clientX ?? 0) - ox, Number(e.clientY ?? 0) - oy];
    const [x, y] = locked && lockPoint ? lockPoint : lastPointer;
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
      ...(locked ? { dx: Number(e.movementX ?? 0), dy: Number(e.movementY ?? 0) } : {}),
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
  listen(canvas, "pointermove", (e) => pointerEvent("move", e));
  listen(canvas, "pointerup", (e) => pointerEvent("up", e));
  listen(canvas, "pointercancel", (e) => pointerEvent("cancel", e));
  listen(canvas, "wheel", (e) => {
    const [ox, oy] = canvasOrigin();
    enqueue({
      kind: "wheel",
      window: windowId,
      x: Number(e.clientX ?? 0) - ox,
      y: Number(e.clientY ?? 0) - oy,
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
    const [ox, oy] = canvasOrigin();
    send({
      kind: "drop",
      window: windowId,
      x: Number(e.clientX ?? 0) - ox,
      y: Number(e.clientY ?? 0) - oy,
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
  let unfollow = (): void => {};
  const followScale = (): void => {
    unfollow();
    const scaleFactor = view?.devicePixelRatio;
    if (scaleFactor === undefined) return;
    worker.postMessage({ kind: "window-scale", window: windowId, scaleFactor });
    // A query of the one resolution changes as the scale leaves it.
    const query = view?.matchMedia?.(`(resolution: ${scaleFactor}dppx)`);
    query?.addEventListener?.("change", followScale);
    unfollow = () => query?.removeEventListener?.("change", followScale);
  };
  followScale();
  cleanups.push(() => unfollow());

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
    const [ox, oy] = canvasOrigin();
    el.style.left = `${Math.round(ox + state.rect[0])}px`;
    el.style.top = `${Math.round(oy + state.rect[1])}px`;
    el.style.width = `${Math.max(1, Math.round(state.rect[2]))}px`;
    el.style.height = `${Math.max(1, Math.round(state.rect[3]))}px`;
    // Clearing the value would end a composition under way.
    if (!composing) el.value = "";
    el.focus();
  };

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
