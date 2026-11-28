import { InputModifier } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import {
  attachCanvasInput,
  type InputBridgeCanvas,
  type InputBridgeTextarea,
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
  readonly ownerDocument = {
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
}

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
          dy: 120,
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
});
