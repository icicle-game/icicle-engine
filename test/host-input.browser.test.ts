import { afterEach, expect, test } from "vitest";
import { commands, userEvent } from "vitest/browser";
import { FakeBridgeWorker } from "../packages/host-browser/src/fake-page.fixture.ts";
import {
  attachCanvasInput,
  type InputBridgeCanvas,
} from "../packages/host-browser/src/input-bridge.ts";
import { workerInput } from "../packages/host-browser/src/worker-input.ts";

declare module "vitest/browser" {
  interface BrowserCommands {
    mouseDrag: (
      selector: string,
      from: [number, number],
      to: [number, number],
      steps?: number,
      clicked?: "middle" | "right",
    ) => Promise<void>;
  }
}

let cleanup = () => {};
afterEach(() => {
  cleanup();
  document.body.replaceChildren();
});

/** A canvas of the page, wired to an App Worker's Host Input without the Worker. */
function setup() {
  const canvas = Object.assign(document.createElement("canvas"), { width: 100, height: 100 });
  canvas.tabIndex = 0;
  document.body.append(canvas);
  const worker = new FakeBridgeWorker();
  const input = workerInput(worker.scope);
  const handle = attachCanvasInput(worker, "main", canvas as unknown as InputBridgeCanvas, {
    scheduleFlush: (flush) => flush(),
  });
  cleanup = handle.dispose;
  canvas.focus();
  input.drain();
  const { sent } = worker;
  const heard = () => input.drain().map((e) => ("phase" in e ? `${e.kind} ${e.phase}` : e.kind));
  return { canvas, input, heard, sent, ime: { rect: [10, 10, 20, 20] as const } };
}

test("a drag off the canvas is heard to its release outside", async () => {
  const { heard } = setup();
  await commands.mouseDrag("canvas", [0.5, 0.5], [1.8, 1.8], 2);
  expect(heard().slice(-4)).toEqual(["pointer down", "pointer move", "pointer move", "pointer up"]);
});

test("a right click in the middle of a drag is heard, on a canvas shown at half its size", async () => {
  const { canvas, input, sent } = setup();
  canvas.style.width = canvas.style.height = "50px";
  await commands.mouseDrag("canvas", [0.5, 0.5], [0.8, 0.8], 1, "right");
  const pressed = input.drain().flatMap((e) => (e.kind === "pointer" ? [e] : []));
  expect(pressed.slice(-5).map((e) => [e.phase, e.button, e.buttons])).toEqual([
    ["down", 0, 1],
    ["move", -1, 1],
    ["down", 2, 3],
    ["up", 2, 1],
    ["up", 0, 0],
  ]);
  expect(Math.abs((pressed.at(-1)?.x ?? 0) - 80)).toBeLessThan(3);
  expect(sent.flatMap((m) => (m.kind === "window-shown" ? [m.width] : [])).at(-1)).toBe(50);
});

test("the keyboard goes to the IME's text field and back without the page losing the focus", async () => {
  const { canvas, input, heard, ime } = setup();
  input.setImeState?.("main", ime);
  await userEvent.keyboard("a");
  expect(heard()).toEqual(["key down", "text", "key up"]);
  // A press on the canvas takes the keyboard as its default action.
  await userEvent.click(canvas);
  heard();
  await userEvent.keyboard("b");
  expect(heard()).toEqual(["key down", "text", "key up"]);
  input.setImeState?.("main", null);
  expect(document.activeElement).toBe(canvas);
  await userEvent.keyboard("c");
  expect(heard()).toEqual(["key down", "key up"]);
});

test("Ctrl+V hands the App the system clipboard, typing nothing itself, with and without the IME", async () => {
  const { canvas, input, heard, ime } = setup();
  const source = document.createElement("textarea");
  source.value = "from the page";
  document.body.append(source);
  source.select();
  await userEvent.copy();
  for (const state of [null, ime]) {
    canvas.focus();
    input.setImeState?.("main", state);
    heard();
    await userEvent.paste();
    expect(await input.readClipboard?.()).toBe("from the page");
    expect(heard()).not.toContain("text");
  }
});
