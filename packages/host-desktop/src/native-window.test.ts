import { expect, test } from "vitest";
import { fakeAddon, pointer } from "./fake-addon.fixture.ts";
import { createNativeWindow } from "./native-window.ts";

test("files dropped on the window arrive as a drop event at the pointer's last position", () => {
  const addon = fakeAddon();
  const { input } = createNativeWindow(addon);
  addon.queue.push(pointer("move", 120, 48));
  const paths = ["/home/u/rock.glb", "/home/u/moss.png"];
  addon.dropped.push({ window: "main", paths });
  expect(input.drain().at(-1)).toEqual({ kind: "drop", window: "main", x: 120, y: 48, paths });
});

test("the window is controlled in one place, and its state follows the system's", () => {
  const addon = fakeAddon();
  const window = createNativeWindow(addon);
  expect(window.control({ action: "resize", width: 640, height: 480 })).toBe(true);
  expect(() => window.control({ action: "resize", width: 640 })).toThrow(
    expect.objectContaining({ kind: "icicle.invalid_params", path: "height" }),
  );
  expect(() => window.control({ action: "resize", width: 0, height: 480 })).toThrow(
    expect.objectContaining({ kind: "icicle.invalid_params", path: "width" }),
  );
  expect(window.control({ action: "maximize" })).toBe(true);
  addon.state = { ...addon.state, maximized: true };
  expect(window.state()).toEqual({
    width: 800,
    height: 600,
    scaleFactor: 2,
    maximized: true,
    minimized: false,
    fullscreen: false,
    focused: true,
  });
  expect(window.control({ action: "maximize" })).toBe(true);
  expect(window.control({ action: "restore" })).toBe(true);
  expect(window.control({ action: "minimize" })).toBe(true);
  expect(window.control({ action: "fullscreen" })).toBe(true);
  addon.state = { ...addon.state, fullscreen: true };
  expect(window.state().fullscreen).toBe(true);
  expect(window.control({ action: "fullscreen" })).toBe(true);
  expect(window.control({ action: "restore" })).toBe(true);
  expect(addon.calls).toEqual([
    ...["size 640x480", "toggle-maximize", "restore", "minimize"],
    ...["fullscreen true", "fullscreen false"],
  ]);
});

test("the window is dragged only while a pointer button is held on it", () => {
  const addon = fakeAddon();
  const window = createNativeWindow(addon);
  expect(window.control({ action: "start_move" })).toBe(false);
  addon.queue.push(pointer("down", 5, 5));
  window.input.drain();
  expect(window.control({ action: "start_resize", edge: "se" })).toBe(true);
  expect(window.control({ action: "start_move" })).toBe(true);
  expect(() => window.control({ action: "start_resize" })).toThrow(
    expect.objectContaining({ kind: "icicle.invalid_params", path: "edge" }),
  );
  // The system never sends the release of a button held as the window loses the keyboard.
  addon.queue.push({ kind: "focus", window: "main", focused: false });
  window.input.drain();
  expect(window.control({ action: "start_move" })).toBe(false);
  addon.queue.push(pointer("down", 5, 5), pointer("up", 5, 5));
  window.input.drain();
  expect(window.control({ action: "start_resize", edge: "n" })).toBe(false);
  expect(addon.calls).toEqual(["drag se", "drag move"]);
});

test("the OS asking to close the window closes it, or asks onCloseRequest, which leaves it open until it is closed", () => {
  const addon = fakeAddon();
  const plain = createNativeWindow(addon);
  addon.closing.push("main");
  plain.input.drain();
  expect(plain.closeRequested).toBe(true);

  let asked = 0;
  const asking = createNativeWindow(addon, { onCloseRequest: () => void asked++ });
  addon.closing.push("main");
  asking.input.drain();
  expect([asked, asking.closeRequested]).toEqual([1, false]);
  expect(asking.control({ action: "close" })).toBe(true);
  expect(asking.closeRequested).toBe(true);
  addon.closing.push("main");
  asking.input.drain();
  expect(asked).toBe(1);
});

test("a disposed window leaves the input of the next one alone", () => {
  const addon = fakeAddon();
  const gone = createNativeWindow(addon);
  gone.dispose();
  gone.dispose();
  const next = createNativeWindow(addon);
  addon.queue.push(pointer("move", 1, 2));
  expect(gone.input.drain()).toEqual([]);
  gone.input.setCursor?.("main", "text");
  gone.target.present?.();
  expect(addon.calls).toEqual(["destroy main"]);
  expect(next.input.drain()).toEqual([pointer("move", 1, 2)]);
});
