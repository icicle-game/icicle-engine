import type {
  HostImeState,
  HostInput,
  HostInputEvent,
  Nullable,
  Optional,
} from "@icicle-engine/core";
import type { DesktopNativeAddon } from "@icicle-engine/host-desktop";
import { describe, expect, test } from "vitest";
import { FakeBridgeWorker, FakeCanvas } from "../packages/host-browser/src/fake-page.fixture.ts";
import { attachCanvasInput, serveClipboard } from "../packages/host-browser/src/input-bridge.ts";
import { workerInput } from "../packages/host-browser/src/worker-input.ts";
import { createInputRouter } from "../packages/host-desktop/src/input-focus.ts";
import { createNativeWindow } from "../packages/host-desktop/src/native-window.ts";

/** What the system shows and holds for the App. */
interface System {
  cursor: string;
  ime: Nullable<HostImeState["rect"]>;
  locked: boolean;
  clipboard: string;
}

/** One adapter, driven from the side of the system it adapts. */
interface Rig {
  readonly input: HostInput;
  readonly system: System;
  key(phase: "down" | "up", code: string): void;
  /** In the pixels of the window, 800 x 600 that the system shows as 400 x 300. */
  pointer(phase: "down" | "move" | "up", x: number, y: number, button?: number): void;
  windowFocus(focused: boolean): void;
}

function desktop(): Rig {
  const queue: HostInputEvent[] = [];
  const system: System = { cursor: "", ime: null, locked: false, clipboard: "" };
  const addon = {
    createWindow: () => ({ pixelWidth: 800, pixelHeight: 600, scaleFactor: 2 }),
    pollEvents: () => ({
      events: queue.splice(0),
      droppedFiles: [],
      resized: [],
      closeRequested: [],
    }),
    setImeState: (_: string, state: Nullable<HostImeState>) => {
      system.ime = state?.rect ?? null;
      return true;
    },
    setCursor: (_: string, cursor: string) => {
      system.cursor = cursor;
      return true;
    },
    setPointerLock: (_: string, locked: boolean) => {
      system.locked = locked;
      return true;
    },
    getClipboardText: () => system.clipboard,
    setClipboardText: (_: string, text: string) => {
      system.clipboard = text;
      return true;
    },
  } as unknown as DesktopNativeAddon;
  const { input } = createNativeWindow(addon);
  const window = "main";
  let buttons = 0;
  return {
    input,
    system,
    key: (phase, code) =>
      queue.push({ kind: "key", window, phase, code, key: code, repeat: false, modifiers: 0 }),
    pointer(phase, x, y, pressed = 0) {
      const bit = [1, 4, 2][pressed] ?? 0;
      if (phase === "down") buttons |= bit;
      if (phase === "up") buttons &= ~bit;
      const button = phase === "move" ? -1 : pressed;
      const at = { pointerId: 1, x, y, button, buttons, modifiers: 0 };
      queue.push({ kind: "pointer", window, phase, ...at });
    },
    windowFocus: (focused) => queue.push({ kind: "focus", window, focused }),
  };
}

/** The input of the App that the Input Router hands a desktop window's input to. */
function routed(): Rig {
  const native = desktop();
  const router = createInputRouter("editor", native.input, () => undefined);
  const input = router.input("editor");
  return {
    ...native,
    input: {
      ...input,
      drain() {
        router.route(native.input.drain());
        return input.drain();
      },
    },
  };
}

function browser(): Rig {
  const worker = new FakeBridgeWorker();
  const canvas = new FakeCanvas();
  canvas.show(400, 300);
  const doc = canvas.ownerDocument;
  const input = workerInput(worker.scope);
  let clipboard = "";
  attachCanvasInput(worker, "main", canvas, { scheduleFlush: (flush) => flush() });
  serveClipboard(worker, {
    readText: async () => clipboard,
    writeText: async (text) => {
      clipboard = text;
    },
  });
  canvas.focus();
  input.drain();
  return {
    input,
    system: {
      get cursor() {
        return canvas.style.cursor ?? "";
      },
      get ime() {
        const textarea = canvas.textareas[0];
        if (!textarea?.focused) return null;
        const px = (side: string) => Number.parseInt(textarea.style[side] ?? "", 10);
        const [left, top] = [px("left") - 100, px("top") - 50];
        return [left * 2, top * 2, px("width") * 2, px("height") * 2] as const;
      },
      get locked() {
        return doc.pointerLockElement === canvas;
      },
      get clipboard() {
        return clipboard;
      },
      set clipboard(text) {
        clipboard = text;
      },
    },
    key: (phase, code) => doc.active?.dispatch(`key${phase}`, { code, key: code, repeat: false }),
    pointer: (phase, x, y, button) => canvas.mouse(phase, x / 2 + 100, y / 2 + 50, button),
    windowFocus(focused) {
      // The element with the keyboard hears of it before the page's window.
      doc.active?.dispatch(focused ? "focus" : "blur", { relatedTarget: null });
      doc.defaultView.dispatch(focused ? "focus" : "blur");
    },
  };
}

const heard = (e: Optional<HostInputEvent>) => {
  if (e?.kind === "key") return `${e.window} ${e.code} ${e.phase}`;
  if (e?.kind === "pointer") return `${e.window} ${e.phase} ${e.x},${e.y}`;
  if (e?.kind === "focus") return `${e.window} ${e.focused ? "focused" : "unfocused"}`;
  return e?.kind;
};

describe.each([
  ["the Desktop Host", desktop],
  ["the Input Router", routed],
  ["the browser Host", browser],
])("Host Input of %s", (_, rig) => {
  test("hands out each event once, in order, as Window main's", () => {
    const { input, key, pointer } = rig();
    key("down", "KeyW");
    pointer("down", 5, 6);
    key("up", "KeyW");
    expect(input.drain().map(heard)).toEqual(["main KeyW down", "main down 5,6", "main KeyW up"]);
    expect(input.drain()).toEqual([]);
  });

  test("a window that loses the system focus lifts what is held, then says so; late releases are dropped", () => {
    const { input, key, pointer, windowFocus } = rig();
    key("down", "KeyW");
    pointer("down", 5, 6);
    input.drain();
    windowFocus(false);
    key("up", "KeyW");
    pointer("up", 5, 6);
    expect(input.drain().map(heard)).toEqual(["main KeyW up", "main cancel 5,6", "main unfocused"]);
    windowFocus(true);
    expect(input.drain().map(heard)).toEqual(["main focused"]);
  });

  test("a drag that leaves the window is heard to its release", () => {
    const { input, pointer } = rig();
    pointer("down", 5, 6);
    pointer("move", 900, 6);
    pointer("up", -40, 700);
    expect(input.drain().map(heard)).toEqual([
      "main down 5,6",
      "main move 900,6",
      "main up -40,700",
    ]);
  });

  test("a button pressed and let go while another is held is heard as a press and a release", () => {
    const { input, pointer } = rig();
    pointer("down", 5, 6);
    pointer("down", 7, 6, 2);
    pointer("move", 9, 6);
    pointer("up", 9, 6, 2);
    pointer("up", 9, 6);
    expect(
      input.drain().map((e) => e.kind === "pointer" && [e.phase, e.x, e.button, e.buttons]),
    ).toEqual([
      ["down", 5, 0, 1],
      ["down", 7, 2, 3],
      ["move", 9, -1, 3],
      ["up", 9, 2, 1],
      ["up", 9, 0, 0],
    ]);
  });

  test("the App's cursor, IME candidate box and pointer lock reach the system", () => {
    const { input, system } = rig();
    input.setCursor?.("main", "crosshair");
    input.setImeState?.("main", { rect: [20, 40, 180, 32] });
    input.setPointerLock?.("main", true);
    expect([system.cursor, system.ime, system.locked]).toEqual([
      "crosshair",
      [20, 40, 180, 32],
      true,
    ]);
    input.setImeState?.("main", null);
    input.setPointerLock?.("main", false);
    expect([system.ime, system.locked]).toEqual([null, false]);
  });

  test("the IME coming and going neither takes the window's focus nor lifts its keys", () => {
    const { input, key, windowFocus } = rig();
    key("down", "ShiftLeft");
    input.setImeState?.("main", { rect: [20, 40, 180, 32] });
    key("down", "KeyA");
    input.setImeState?.("main", null);
    key("up", "KeyA");
    key("up", "ShiftLeft");
    expect(input.drain().map(heard)).toEqual([
      "main ShiftLeft down",
      "main KeyA down",
      "main KeyA up",
      "main ShiftLeft up",
    ]);
    input.setImeState?.("main", { rect: [20, 40, 180, 32] });
    windowFocus(false);
    windowFocus(true);
    expect(input.drain().map(heard)).toEqual(["main unfocused", "main focused"]);
  });

  test("the clipboard is the system's, both ways", async () => {
    const { input, system } = rig();
    system.clipboard = "from another program";
    expect(await input.readClipboard?.()).toBe("from another program");
    await input.writeClipboard?.("from the App");
    expect(system.clipboard).toBe("from the App");
  });
});
