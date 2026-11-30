import { InputModifier } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import {
  attachCanvasInput,
  type InputBridgeCanvas,
  type InputBridgeTextarea,
  wheelNotches,
} from "./input-bridge.ts";
import type { BridgeWorker } from "./page-bridge.ts";
import type { PageToWorker, WorkerToPage } from "./worker-protocol.ts";

class FakeTarget {
  readonly listeners = new Map<string, Set<(event: unknown) => void>>();

  addEventListener(type: string, listener: (event: unknown) => void): void {
    let set = this.listeners.get(type);
    if (!set) {
      set = new Set();
      this.listeners.set(type, set);
    }
    set.add(listener);
  }

  removeEventListener(type: string, listener: (event: unknown) => void): void {
    this.listeners.get(type)?.delete(listener);
  }

  dispatch(type: string, event: Record<string, unknown>): void {
    for (const fn of [...(this.listeners.get(type) ?? [])]) fn(event);
  }
}

class FakeTextarea extends FakeTarget implements InputBridgeTextarea {
  value = "";
  readonly style: Record<string, string> = {};
  focused = false;
  removed = false;

  focus(): void {
    this.focused = true;
  }

  blur(): void {
    this.focused = false;
  }

  remove(): void {
    this.removed = true;
  }
}

class FakeCanvas extends FakeTarget implements InputBridgeCanvas {
  readonly style: Record<string, string> = {};
  readonly textareas: FakeTextarea[] = [];
  readonly view = new FakeTarget();
  readonly ownerDocument = {
    defaultView: this.view,
    pointerLockElement: null as unknown,
    exitPointerLock: () => {
      this.ownerDocument.pointerLockElement = null;
    },
    createElement: (tag: string) => {
      if (tag !== "textarea") throw new Error(`unexpected tag ${tag}`);
      const ta = new FakeTextarea();
      this.textareas.push(ta);
      return ta;
    },
    body: {
      appendChild: (_node: InputBridgeTextarea) => {},
    },
  };

  getBoundingClientRect(): { readonly left: number; readonly top: number } {
    return { left: 100, top: 50 };
  }

  requestPointerLock(): void {
    this.ownerDocument.pointerLockElement = this;
  }
}

const sentEvents = (worker: FakeBridgeWorker) =>
  worker.sent
    .filter((m): m is Extract<PageToWorker, { kind: "input-events" }> => m.kind === "input-events")
    .flatMap((m) => m.events);

class FakeBridgeWorker implements BridgeWorker {
  readonly sent: PageToWorker[] = [];
  readonly #listeners = new Set<(e: MessageEvent<WorkerToPage>) => void>();

  postMessage(message: PageToWorker): void {
    this.sent.push(message);
  }

  addEventListener(type: "message" | "error", listener: unknown): void {
    if (type === "message") {
      this.#listeners.add(listener as (e: MessageEvent<WorkerToPage>) => void);
    }
  }

  removeEventListener(type: "message" | "error", listener: unknown): void {
    if (type === "message") {
      this.#listeners.delete(listener as (e: MessageEvent<WorkerToPage>) => void);
    }
  }

  emit(data: WorkerToPage): void {
    for (const l of [...this.#listeners]) l({ data } as MessageEvent<WorkerToPage>);
  }

  terminate(): void {}
}

describe("host-browser canvas input and IME bridge", () => {
  test("batches pointer, wheel, and key events with canvas-local coordinates and modifier bits", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const flushes: (() => void)[] = [];
    const handle = attachCanvasInput(worker, "main", canvas, {
      scheduleFlush: (fn) => {
        flushes.push(fn);
      },
      scaleFactor: 2,
    });

    // Initial window-scale message is sent immediately.
    expect(worker.sent[0]).toEqual({ kind: "window-scale", window: "main", scaleFactor: 2 });

    canvas.dispatch("pointerdown", {
      clientX: 130,
      clientY: 75,
      pointerId: 1,
      button: 0,
      buttons: 1,
      shiftKey: true,
      ctrlKey: false,
      altKey: false,
      metaKey: false,
    });
    canvas.dispatch("wheel", {
      clientX: 140,
      clientY: 80,
      deltaX: 0,
      deltaY: 120,
      shiftKey: false,
      ctrlKey: true,
      altKey: false,
      metaKey: false,
    });
    canvas.dispatch("keydown", {
      code: "KeyA",
      key: "a",
      repeat: false,
      shiftKey: false,
      ctrlKey: false,
      altKey: false,
      metaKey: false,
    });

    // All three events are batched until the scheduled flush executes.
    expect(worker.sent.length).toBe(1);
    expect(flushes.length).toBe(1);
    flushes[0]?.();

    const batch = worker.sent[1];
    expect(batch).toEqual({
      kind: "input-events",
      events: [
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: 30,
          y: 25,
          button: 0,
          buttons: 1,
          modifiers: InputModifier.Shift,
        },
        {
          kind: "wheel",
          window: "main",
          x: 40,
          y: 30,
          dx: 0,
          dy: -1.2,
          modifiers: InputModifier.Control,
        },
        {
          kind: "key",
          window: "main",
          phase: "down",
          code: "KeyA",
          key: "a",
          repeat: false,
          modifiers: 0,
        },
      ],
    });

    handle.dispose();
  });

  test("handles cursor updates and hidden textarea IME composition lifecycle", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const handle = attachCanvasInput(worker, "main", canvas, {
      scheduleFlush: (fn) => fn(),
    });

    worker.emit({ kind: "cursor", window: "main", cursor: "pointer" });
    expect(canvas.style.cursor).toBe("pointer");

    // Activating IME creates, positions, and focuses the hidden textarea.
    worker.emit({
      kind: "ime-state",
      window: "main",
      state: { rect: [20, 40, 180, 32], text: "", selection: [0, 0] },
    });
    expect(canvas.textareas.length).toBe(1);
    const ta = canvas.textareas[0] as FakeTextarea;
    expect(ta.focused).toBe(true);
    expect(ta.style.left).toBe("120px");
    expect(ta.style.top).toBe("90px");

    // Simulate Chinese IME compositionstart -> compositionupdate -> compositionend + direct text input.
    ta.dispatch("compositionstart", { data: "" });
    ta.dispatch("compositionupdate", { data: "zhong'wen" });
    ta.dispatch("compositionend", { data: "中文" });
    ta.value = "!";
    ta.dispatch("input", { data: "!", isComposing: false });

    const events = worker.sent
      .filter(
        (m): m is Extract<PageToWorker, { kind: "input-events" }> => m.kind === "input-events",
      )
      .flatMap((m) => m.events);
    expect(events).toEqual([
      { kind: "ime", window: "main", phase: "start", text: "" },
      { kind: "ime", window: "main", phase: "update", text: "zhong'wen", cursor: 9 },
      { kind: "ime", window: "main", phase: "commit", text: "中文" },
      { kind: "text", window: "main", text: "!" },
    ]);

    // Dismissing IME blurs textarea; dispose removes it.
    worker.emit({ kind: "ime-state", window: "main", state: null });
    expect(ta.focused).toBe(false);

    handle.dispose();
    expect(ta.removed).toBe(true);
  });

  test("a moved IME rect leaves a composition running, and ending it cancels what it composed", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const handle = attachCanvasInput(worker, "main", canvas, { scheduleFlush: (fn) => fn() });
    const place = (x: number) =>
      worker.emit({ kind: "ime-state", window: "main", state: { rect: [x, 0, 1, 16] } });
    place(10);
    const ta = canvas.textareas[0] as FakeTextarea;
    // A blurred field ends its composition with the text composed so far.
    ta.blur = () => ta.dispatch("compositionend", { data: ta.value });
    ta.dispatch("compositionstart", { data: "" });
    ta.value = "ni";
    ta.dispatch("compositionupdate", { data: "ni" });
    place(30);
    expect([ta.style.left, ta.value]).toEqual(["130px", "ni"]);
    worker.emit({ kind: "ime-state", window: "main", state: null });
    expect(sentEvents(worker).slice(2)).toMatchObject([{ kind: "ime", phase: "cancel" }]);
    expect(ta.value).toBe("");
    handle.dispose();
  });

  test("the page window losing focus lifts held keys and cancels the held pointer", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const handle = attachCanvasInput(worker, "main", canvas, { scheduleFlush: (fn) => fn() });

    canvas.dispatch("keydown", { code: "KeyW", key: "w" });
    canvas.dispatch("pointerdown", { clientX: 110, clientY: 60, pointerId: 1, buttons: 1 });
    canvas.view.dispatch("blur", {});

    expect(sentEvents(worker).slice(2)).toEqual([
      {
        kind: "key",
        window: "main",
        phase: "up",
        code: "KeyW",
        key: "w",
        repeat: false,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "cancel",
        pointerId: 1,
        x: 10,
        y: 10,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
    ]);
    handle.dispose();
  });

  test("pointer lock reports relative motion at the lock point and exits on unlock", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const handle = attachCanvasInput(worker, "main", canvas, { scheduleFlush: (fn) => fn() });

    canvas.dispatch("pointerdown", { clientX: 130, clientY: 75, pointerId: 1, buttons: 1 });
    worker.emit({ kind: "pointer-lock", window: "main", locked: true });
    expect(canvas.ownerDocument.pointerLockElement).toBe(canvas);
    canvas.dispatch("pointermove", {
      clientX: 400,
      clientY: 300,
      movementX: 7,
      movementY: -2,
      pointerId: 1,
      buttons: 1,
    });
    worker.emit({ kind: "pointer-lock", window: "main", locked: false });
    expect(canvas.ownerDocument.pointerLockElement).toBe(null);
    canvas.dispatch("pointermove", { clientX: 131, clientY: 75, movementX: 1, pointerId: 1 });

    const [, locked, unlocked] = sentEvents(worker);
    expect(locked).toMatchObject({ phase: "move", x: 30, y: 25, dx: 7, dy: -2 });
    expect(unlocked).toMatchObject({ phase: "move", x: 31, y: 25 });
    expect(unlocked).not.toHaveProperty("dx");
    handle.dispose();
  });

  test("files dropped on the canvas arrive as a drop event at the canvas-local drop point", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const handle = attachCanvasInput(worker, "main", canvas, { scheduleFlush: (fn) => fn() });
    let allowed = false;
    canvas.dispatch("dragover", { preventDefault: () => (allowed = true) });
    expect(allowed).toBe(true);

    let handled = false;
    canvas.dispatch("drop", {
      clientX: 220,
      clientY: 98,
      preventDefault: () => (handled = true),
      dataTransfer: { files: [{ name: "rock.glb" }, { name: "moss.png" }] },
    });
    expect(handled).toBe(true);
    expect(sentEvents(worker)).toEqual([
      { kind: "drop", window: "main", x: 120, y: 48, paths: ["rock.glb", "moss.png"] },
    ]);
    handle.dispose();
  });

  test("key events the input method consumes while composing are not delivered", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const handle = attachCanvasInput(worker, "main", canvas, { scheduleFlush: (fn) => fn() });
    worker.emit({ kind: "ime-state", window: "main", state: { rect: [0, 0, 10, 10] } });
    const ta = canvas.textareas[0] as FakeTextarea;

    ta.dispatch("keydown", { code: "Enter", key: "Enter", isComposing: true });
    ta.dispatch("keydown", { code: "KeyN", key: "Process", keyCode: 229 });
    ta.dispatch("keydown", { code: "Enter", key: "Enter" });

    expect(sentEvents(worker).map((e) => e.kind === "key" && e.key)).toEqual(["Enter"]);
    handle.dispose();
  });

  test("wheel deltas arrive in notches toward the top, as the Desktop Host gives them, whatever the DOM's unit", () => {
    // One notch down: 100 pixels in Chromium, 3 lines in Firefox.
    expect(wheelNotches(100, 0)).toBe(-1);
    expect(wheelNotches(3, 1)).toBe(-1);
    expect(wheelNotches(-1, 2)).toBe(1);
    // A trackpad's small pixel steps stay fractions.
    expect(wheelNotches(-12, 0)).toBe(0.12);
    expect(wheelNotches(0, 0)).toBe(0);
  });
});
