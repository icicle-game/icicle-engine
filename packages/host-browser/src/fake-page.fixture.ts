import type { Nullable } from "@icicle-engine/core";
import type { WorkerMessageScope } from "./files.ts";
import type { InputBridgeCanvas, InputBridgeTextarea, InputBridgeView } from "./input-bridge.ts";
import type { BridgeWorker } from "./page-bridge.ts";
import type { PageToWorker, WorkerToPage } from "./worker-protocol.ts";

class FakeTarget {
  readonly #listeners = new Map<string, Set<(event: unknown) => void>>();

  addEventListener(type: string, listener: (event: unknown) => void): void {
    const set = this.#listeners.get(type) ?? new Set();
    this.#listeners.set(type, set.add(listener));
  }

  removeEventListener(type: string, listener: (event: unknown) => void): void {
    this.#listeners.get(type)?.delete(listener);
  }

  dispatch(type: string, event: Record<string, unknown> = {}): void {
    for (const fn of [...(this.#listeners.get(type) ?? [])]) fn(event);
  }
}

class FakeView extends FakeTarget {
  readonly #observers = new Set<() => void>();
  readonly ResizeObserver: NonNullable<InputBridgeView["ResizeObserver"]>;

  constructor() {
    super();
    const observers = this.#observers;
    this.ResizeObserver = class {
      readonly #callback: () => void;

      constructor(callback: () => void) {
        this.#callback = callback;
      }

      observe(): void {
        observers.add(this.#callback);
        this.#callback();
      }

      disconnect(): void {
        observers.delete(this.#callback);
      }
    };
  }

  /** The page lays out what is observed anew. */
  resized(): void {
    for (const fn of this.#observers) fn();
  }
}

/** A page's document, which one element has the keyboard of. */
class FakeDocument {
  active: Nullable<FakeElement> = null;
  pointerLockElement: unknown = null;
  readonly defaultView: FakeView = new FakeView();
  readonly textareas: FakeTextarea[] = [];
  readonly body: { appendChild(node: InputBridgeTextarea): void } = {
    appendChild: (_: InputBridgeTextarea) => {},
  };

  get activeElement(): unknown {
    return this.active;
  }

  createElement(tag: string): FakeTextarea {
    if (tag !== "textarea") throw new Error(`unexpected tag ${tag}`);
    const textarea = new FakeTextarea(this);
    this.textareas.push(textarea);
    return textarea;
  }

  exitPointerLock(): void {
    this.pointerLockElement = null;
  }

  move(to: Nullable<FakeElement>): void {
    const from = this.active;
    if (to === from) return;
    this.active = to;
    from?.dispatch("blur", { relatedTarget: to });
    to?.dispatch("focus", { relatedTarget: from });
  }
}

export class FakeElement extends FakeTarget {
  readonly style: Record<string, string> = {};
  readonly ownerDocument: FakeDocument;

  constructor(ownerDocument: FakeDocument = new FakeDocument()) {
    super();
    this.ownerDocument = ownerDocument;
  }

  focus(): void {
    this.ownerDocument.move(this);
  }

  blur(): void {
    if (this.ownerDocument.active === this) this.ownerDocument.move(null);
  }
}

export class FakeTextarea extends FakeElement implements InputBridgeTextarea {
  value = "";
  removed = false;

  get focused(): boolean {
    return this.ownerDocument.active === this;
  }

  remove(): void {
    this.removed = true;
  }
}

/** A canvas of 800 x 600 pixels at (100, 50) of its page. */
export class FakeCanvas extends FakeElement implements InputBridgeCanvas {
  readonly width = 800;
  readonly height = 600;
  #shown: { readonly width: number; readonly height: number } = { width: 800, height: 600 };
  #captured: unknown;
  #buttons = 0;

  get view(): FakeView {
    return this.ownerDocument.defaultView;
  }

  get textareas(): FakeTextarea[] {
    return this.ownerDocument.textareas;
  }

  getBoundingClientRect(): {
    readonly left: number;
    readonly top: number;
    readonly width: number;
    readonly height: number;
  } {
    return { left: 100, top: 50, ...this.#shown };
  }

  /** The page shows the canvas at another size. */
  show(width: number, height: number): void {
    this.#shown = { width, height };
    this.view.resized();
  }

  requestPointerLock(): void {
    this.ownerDocument.pointerLockElement = this;
  }

  setPointerCapture(pointerId: number): void {
    this.#captured = pointerId;
  }

  /** The mouse at a point of the page, which the canvas hears of inside it or while it captures it. */
  mouse(phase: "down" | "move" | "up", x: number, y: number, pressed = 0): void {
    const inside =
      x >= 100 && y >= 50 && x < 100 + this.#shown.width && y < 50 + this.#shown.height;
    if (!inside && this.#captured !== 1) return;
    const others = this.#buttons;
    const bit = [1, 4, 2][pressed] ?? 0;
    if (phase === "down") this.#buttons |= bit;
    if (phase === "up") this.#buttons &= ~bit;
    // Only the first button down and the last one up have events of their own.
    const type = phase === "down" ? others === 0 : phase === "up" ? this.#buttons === 0 : false;
    this.dispatch(`pointer${type ? phase : "move"}`, {
      clientX: x,
      clientY: y,
      pointerId: 1,
      button: phase === "move" ? -1 : pressed,
      buttons: this.#buttons,
    });
    if (this.#buttons === 0) this.#captured = undefined;
  }
}

/** The page's end of a message channel to an App Worker, whose messages arrive at once. */
export class FakeBridgeWorker implements BridgeWorker {
  readonly sent: PageToWorker[] = [];
  readonly #page = new FakeTarget();
  readonly #scope = new FakeTarget();
  /** The App Worker's end. */
  readonly scope: WorkerMessageScope = {
    postMessage: (data, ports = []) => this.#page.dispatch("message", { data, ports }),
    addEventListener: (type, listener) =>
      this.#scope.addEventListener(type, listener as (event: unknown) => void),
    removeEventListener: (type, listener) =>
      this.#scope.removeEventListener(type, listener as (event: unknown) => void),
  };

  postMessage(data: PageToWorker): void {
    this.sent.push(data);
    this.#scope.dispatch("message", { data, ports: [] });
  }

  addEventListener(type: "message" | "error", listener: unknown): void {
    this.#page.addEventListener(type, listener as (event: unknown) => void);
  }

  removeEventListener(type: "message" | "error", listener: unknown): void {
    this.#page.removeEventListener(type, listener as (event: unknown) => void);
  }

  emit(data: WorkerToPage): void {
    this.scope.postMessage(data);
  }

  terminate(): void {}
}
