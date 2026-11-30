import type { Nullable } from "@icicle-engine/core";
import type { WorkerMessageScope } from "./files.ts";
import type { InputBridgeCanvas, InputBridgeTextarea } from "./input-bridge.ts";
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
  devicePixelRatio = 1;
  readonly #queries: { readonly query: string; readonly target: FakeTarget }[] = [];

  matchMedia(query: string): FakeTarget {
    const target = new FakeTarget();
    this.#queries.push({ query, target });
    return target;
  }

  /** The window moves to a display of another scale, or the page is zoomed. */
  rescale(scale: number): void {
    const changed = [this.devicePixelRatio, scale].map((s) => `(resolution: ${s}dppx)`);
    this.devicePixelRatio = scale;
    for (const { query, target } of [...this.#queries]) {
      if (changed.includes(query)) target.dispatch("change");
    }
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

/** A canvas of 800 x 600 at (100, 50) of its page. */
export class FakeCanvas extends FakeElement implements InputBridgeCanvas {
  #captured: unknown;

  get view(): FakeView {
    return this.ownerDocument.defaultView;
  }

  get textareas(): FakeTextarea[] {
    return this.ownerDocument.textareas;
  }

  getBoundingClientRect(): { readonly left: number; readonly top: number } {
    return { left: 100, top: 50 };
  }

  requestPointerLock(): void {
    this.ownerDocument.pointerLockElement = this;
  }

  setPointerCapture(pointerId: number): void {
    this.#captured = pointerId;
  }

  /** The mouse at a point of the page, which the canvas hears of inside it or while it captures it. */
  mouse(phase: "down" | "move" | "up", x: number, y: number): void {
    const inside = x >= 100 && y >= 50 && x < 900 && y < 650;
    if (!inside && this.#captured !== 1) return;
    const buttons = phase === "up" ? 0 : 1;
    this.dispatch(`pointer${phase}`, { clientX: x, clientY: y, pointerId: 1, button: 0, buttons });
    if (phase === "up") this.#captured = undefined;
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
