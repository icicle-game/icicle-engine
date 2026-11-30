import { InputModifier } from "@icicle-engine/core";
import { describe, expect, onTestFinished, test, vi } from "vitest";
import {
  FakeBridgeWorker,
  FakeCanvas,
  FakeElement,
  type FakeTextarea,
} from "./fake-page.fixture.ts";
import { attachCanvasInput, serveClipboard, wheelNotches } from "./input-bridge.ts";
import { workerInput } from "./worker-input.ts";
import type { PageToWorker } from "./worker-protocol.ts";

const sentEvents = (worker: FakeBridgeWorker) =>
  worker.sent
    .filter((m): m is Extract<PageToWorker, { kind: "input-events" }> => m.kind === "input-events")
    .flatMap((m) => m.events);

describe("host-browser canvas input and IME bridge", () => {
  test("batches pointer, wheel, and key events with canvas-local coordinates and modifier bits", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const flushes: (() => void)[] = [];
    const handle = attachCanvasInput(worker, "main", canvas, {
      scheduleFlush: (fn) => {
        flushes.push(fn);
      },
    });

    expect(worker.sent[0]).toEqual({ kind: "window-shown", window: "main", width: 800 });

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

  test("a moved IME rect leaves the keyboard with the page's element that has it", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const { ownerDocument: doc } = canvas;
    const handle = attachCanvasInput(worker, "main", canvas, { scheduleFlush: (fn) => fn() });
    const place = (x: number) =>
      worker.emit({ kind: "ime-state", window: "main", state: { rect: [x, 0, 1, 16] } });
    place(10);
    const ta = canvas.textareas[0] as FakeTextarea;
    const other = new FakeElement(doc);
    other.focus();
    place(30);
    expect([doc.active, ta.style.left]).toEqual([other, "130px"]);
    // A press on a canvas that takes no keyboard leaves it with the page.
    other.blur();
    place(40);
    expect(doc.active).toBe(ta);
    handle.dispose();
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
    ta.addEventListener("blur", () => ta.dispatch("compositionend", { data: ta.value }));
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

  test("pointer lock reports relative motion at the lock point and exits on unlock", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    canvas.show(400, 300);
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
    expect(locked).toMatchObject({ phase: "move", x: 60, y: 50, dx: 14, dy: -4 });
    expect(unlocked).toMatchObject({ phase: "move", x: 62, y: 50 });
    expect(unlocked).not.toHaveProperty("dx");
    handle.dispose();
  });

  test("the side mouse buttons are the App's, not the page's back and forward", () => {
    const canvas = new FakeCanvas();
    attachCanvasInput(new FakeBridgeWorker(), "main", canvas);
    const prevented = [0, 1, 2, 3, 4].filter((button) => {
      const preventDefault = vi.fn();
      canvas.dispatch("mouseup", { button, preventDefault });
      return preventDefault.mock.calls.length > 0;
    });
    expect(prevented).toEqual([3, 4]);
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

  test("the App Worker hears how wide the page shows the Window", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const handle = attachCanvasInput(worker, "main", canvas, { scheduleFlush: (fn) => fn() });
    canvas.show(400, 300);
    handle.dispose();
    canvas.show(200, 150);
    expect(worker.sent.map((m) => m.kind === "window-shown" && m.width)).toEqual([800, 400]);
  });

  test("keys held as another element of the page takes the keyboard are lifted, a drag goes on", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const handle = attachCanvasInput(worker, "main", canvas, { scheduleFlush: (fn) => fn() });
    canvas.focus();
    canvas.dispatch("keydown", { code: "KeyW", key: "w" });
    canvas.mouse("down", 130, 75);
    new FakeElement(canvas.ownerDocument).focus();
    canvas.mouse("up", 130, 75);
    expect(sentEvents(worker).map((e) => ("phase" in e ? `${e.kind} ${e.phase}` : e.kind))).toEqual(
      ["key down", "pointer down", "key up", "pointer up"],
    );
    handle.dispose();
  });

  test("a press on the canvas leaves the keyboard with the text field, and leaving the field gives it back", () => {
    const worker = new FakeBridgeWorker();
    const canvas = new FakeCanvas();
    const handle = attachCanvasInput(worker, "main", canvas, { scheduleFlush: (fn) => fn() });
    const { ownerDocument: doc } = canvas;
    canvas.focus();
    worker.emit({ kind: "ime-state", window: "main", state: { rect: [0, 0, 10, 10] } });
    canvas.focus();
    expect(doc.active).toBe(canvas.textareas[0]);
    worker.emit({ kind: "ime-state", window: "main", state: null });
    expect(doc.active).toBe(canvas);
    // An IME that ends while another element of the page has the keyboard leaves it there.
    worker.emit({ kind: "ime-state", window: "main", state: { rect: [0, 0, 10, 10] } });
    const other = new FakeElement(doc);
    other.focus();
    worker.emit({ kind: "ime-state", window: "main", state: null });
    expect(doc.active).toBe(other);
    handle.dispose();
  });

  describe("the clipboard", () => {
    const paste = (text: string) => {
      const event = {
        prevented: false,
        clipboardData: { getData: () => text },
        preventDefault() {
          event.prevented = true;
        },
      };
      return event;
    };
    function setup(clipboard?: Parameters<typeof serveClipboard>[1]) {
      const worker = new FakeBridgeWorker();
      const canvas = new FakeCanvas();
      const input = workerInput(worker.scope);
      attachCanvasInput(worker, "main", canvas, { scheduleFlush: (fn) => fn() });
      const stop = serveClipboard(worker, clipboard);
      worker.emit({ kind: "ime-state", window: "main", state: { rect: [0, 0, 10, 10] } });
      return { input, canvas, stop, ta: canvas.textareas[0] as FakeTextarea };
    }
    const refuses = {
      readText: () => Promise.reject(new Error("Read permission denied.")),
      writeText: () => Promise.reject(new Error("Write permission denied.")),
    };

    test("Ctrl+V reads what the page's paste brings, once and without asking for permission", async () => {
      const { input, canvas, ta } = setup(refuses);
      for (const target of [ta, canvas]) {
        target.dispatch("keydown", { code: "KeyV", key: "v", ctrlKey: true });
        const event = paste("pasted");
        target.dispatch("paste", event);
        // Else the textarea would type the paste too.
        expect(event.prevented).toBe(true);
        expect(await input.readClipboard?.()).toBe("pasted");
        await expect(input.readClipboard?.()).rejects.toThrow("Read permission denied.");
      }
    });

    test("a paste nobody typed Ctrl+V for, such as a menu's, is typed", async () => {
      const { input, ta } = setup(refuses);
      ta.dispatch("keydown", { code: "KeyV", key: "v", ctrlKey: true });
      ta.dispatch("keyup", { code: "KeyV", key: "v", ctrlKey: true });
      const event = paste("pasted");
      ta.dispatch("paste", event);
      expect(event.prevented).toBe(false);
      await expect(input.readClipboard?.()).rejects.toThrow("Read permission denied.");
    });

    test("a paste the App leaves unread for a second is dropped", async () => {
      const { input, ta } = setup(refuses);
      const now = vi.spyOn(performance, "now").mockReturnValue(5000);
      onTestFinished(() => now.mockRestore());
      ta.dispatch("keydown", { code: "KeyV", key: "v", ctrlKey: true });
      ta.dispatch("paste", paste("pasted"));
      now.mockReturnValue(6000);
      await expect(input.readClipboard?.()).rejects.toThrow("Read permission denied.");
    });

    test("a copy after a paste the App left unread is what it reads", async () => {
      let text = "";
      const { input, ta } = setup({
        readText: async () => text,
        writeText: async (t) => {
          text = t;
        },
      });
      ta.dispatch("keydown", { code: "KeyV", key: "v", ctrlKey: true });
      ta.dispatch("paste", paste("pasted"));
      await input.writeClipboard?.("copied");
      expect(await input.readClipboard?.()).toBe("copied");
    });

    test("a page the browser refuses, or that has no clipboard, rejects", async () => {
      await expect(setup(refuses).input.writeClipboard?.("x")).rejects.toThrow("denied");
      await expect(setup().input.readClipboard?.()).rejects.toThrow("secure context");
    });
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
