import type { Optional } from "@icicle-engine/core";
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

test("a surface-backed window wraps GPUCanvasContext: configures mailbox/opaque, reconfigures on resize, skips minimized frames, and unconfigures before destroy", () => {
  const resized: {
    window: string;
    width: number;
    height: number;
    pixelWidth: number;
    pixelHeight: number;
    scaleFactor: number;
  }[] = [];
  const base = fakeAddon();
  const addon = fakeAddon({
    createWindow: () => ({
      id: "main",
      windowId: 1,
      width: 800,
      height: 600,
      pixelWidth: 1600,
      pixelHeight: 1200,
      scaleFactor: 2,
      nativeHandle: {
        kind: "x11",
        displayHandle: "0x1",
        windowHandle: "0x2",
        metalLayerHandle: "",
      },
    }),
    pollEvents: () => ({
      events: base.queue.splice(0),
      droppedFiles: base.dropped.splice(0),
      resized: resized.splice(0),
      closeRequested: base.closing.splice(0),
    }),
  });
  const log: string[] = [];
  const fakeTexture = { width: 1600, height: 1200, format: "bgra8unorm" } as unknown as GPUTexture;
  const surface = {
    canvas: {} as HTMLCanvasElement,
    configure(cfg: {
      width: number;
      height: number;
      format: string;
      alphaMode?: Optional<string>;
      presentMode?: Optional<string>;
    }) {
      log.push(
        `configure ${cfg.width}x${cfg.height} ${cfg.format} ${cfg.alphaMode ?? ""} ${cfg.presentMode ?? ""}`,
      );
      (fakeTexture as { width: number }).width = cfg.width;
      (fakeTexture as { height: number }).height = cfg.height;
    },
    unconfigure() {
      log.push("unconfigure");
    },
    destroy() {
      log.push("destroySurface");
    },
    getCurrentTexture() {
      log.push("getCurrentTexture");
      return fakeTexture;
    },
    present() {
      log.push("present");
    },
  };
  const origDestroy = addon.destroyWindow;
  addon.destroyWindow = (id) => {
    log.push(`destroyWindow ${id}`);
    return origDestroy(id);
  };

  const window = createNativeWindow(addon, {
    createSurface: (h) => {
      log.push(`createSurface ${h.kind}`);
      return surface as unknown as Parameters<typeof createNativeWindow>[1] extends infer O
        ? O extends { createSurface?: (h: never) => infer R }
          ? R
          : never
        : never;
    },
  });
  const device = { queue: { onSubmittedWorkDone: async () => {} } } as unknown as GPUDevice;
  window.target.configure({ device, format: "bgra8unorm" });
  expect(window.target.getCurrentTexture()).toBe(fakeTexture);
  window.target.present?.();
  expect(window.presentation).toEqual({ presentedFrames: 1, mode: "surface" });

  // Resize triggers reconfigure on the next frame.
  resized.push({
    window: "main",
    width: 400,
    height: 300,
    pixelWidth: 800,
    pixelHeight: 600,
    scaleFactor: 2,
  });
  window.input.drain();
  expect([window.target.canvas.width, window.target.canvas.height]).toEqual([800, 600]);
  window.target.getCurrentTexture();
  window.target.present?.();
  expect(window.presentation.presentedFrames).toBe(2);

  // Minimized (0x0) skips present; restore reconfigures on next frame.
  resized.push({
    window: "main",
    width: 400,
    height: 300,
    pixelWidth: 0,
    pixelHeight: 0,
    scaleFactor: 2,
  });
  window.input.drain();
  expect([window.target.canvas.width, window.target.canvas.height]).toEqual([0, 0]);
  window.target.present?.();
  expect(window.presentation.presentedFrames).toBe(2);

  // Restore to the exact same 800x600 size it had before minimizing: must still reconfigure.
  resized.push({
    window: "main",
    width: 400,
    height: 300,
    pixelWidth: 800,
    pixelHeight: 600,
    scaleFactor: 2,
  });
  window.input.drain();
  window.target.getCurrentTexture();
  window.target.present?.();
  expect(window.presentation.presentedFrames).toBe(3);

  window.dispose();
  expect(log).toEqual([
    "createSurface x11",
    "configure 1600x1200 bgra8unorm opaque mailbox",
    "getCurrentTexture",
    "present",
    "configure 800x600 bgra8unorm opaque mailbox",
    "getCurrentTexture",
    "present",
    "unconfigure",
    "configure 800x600 bgra8unorm opaque mailbox",
    "getCurrentTexture",
    "present",
    "unconfigure",
    "destroySurface",
    "destroyWindow main",
  ]);
});

test("createNativeWindow cleans up GLFW window on createSurface error, disposes replaced surface, and retries live resize", () => {
  const log: string[] = [];
  let metrics = { width: 400, height: 300, pixelWidth: 800, pixelHeight: 600, scaleFactor: 2 };
  const addon = fakeAddon({
    createWindow: () => ({
      id: "main",
      windowId: 1,
      ...metrics,
      nativeHandle: {
        kind: "x11",
        displayHandle: "0x1",
        windowHandle: "0x2",
        metalLayerHandle: "",
      },
    }),
    getWindowMetrics: () => ({ ...metrics }),
  });
  const origDestroy = addon.destroyWindow;
  addon.destroyWindow = (id) => {
    log.push(`destroyWindow ${id}`);
    return origDestroy(id);
  };

  expect(() =>
    createNativeWindow(addon, {
      createSurface: () => {
        throw new Error("surface failed");
      },
    }),
  ).toThrow("surface failed");
  expect(log).toEqual(["destroyWindow main"]);
  log.length = 0;

  let failOnce = true;
  const fakeTexture = { width: 800, height: 600, format: "bgra8unorm" } as unknown as GPUTexture;
  const makeSurface = (tag: string) =>
    ({
      canvas: {} as HTMLCanvasElement,
      configure(cfg: { width: number; height: number }) {
        log.push(`${tag}:configure ${cfg.width}x${cfg.height}`);
        (fakeTexture as { width: number }).width = cfg.width;
        (fakeTexture as { height: number }).height = cfg.height;
      },
      unconfigure() {
        log.push(`${tag}:unconfigure`);
      },
      destroy() {
        log.push(`${tag}:destroy`);
      },
      getCurrentTexture() {
        if (failOnce) {
          failOnce = false;
          metrics = { width: 500, height: 400, pixelWidth: 1000, pixelHeight: 800, scaleFactor: 2 };
          throw new Error("outdated");
        }
        return fakeTexture;
      },
      present() {},
    }) as unknown as Parameters<typeof createNativeWindow>[1] extends infer O
      ? O extends { createSurface?: Optional<(h: never) => infer R> }
        ? R
        : never
      : never;

  const first = createNativeWindow(addon, { createSurface: () => makeSurface("s1") });
  const device = { queue: { onSubmittedWorkDone: async () => {} } } as unknown as GPUDevice;
  first.target.configure({ device, format: "bgra8unorm" });
  expect(first.target.getCurrentTexture()).toBe(fakeTexture);
  expect([first.target.canvas.width, first.target.canvas.height]).toEqual([1000, 800]);
  // Surface canvas ignores external overwrites (GLFW owns OS window pixel size).
  first.target.canvas.width = 123;
  expect(first.target.canvas.width).toBe(1000);

  // Creating a replacement window disposes the first surface before destroying the old window.
  const second = createNativeWindow(addon, { createSurface: () => makeSurface("s2") });
  second.dispose();
  expect(log).toEqual([
    "s1:configure 800x600",
    "s1:configure 1000x800",
    "s1:unconfigure",
    "s1:destroy",
    "destroyWindow main",
    "s2:destroy",
    "destroyWindow main",
  ]);
});

test("pollGpu returns false until configured with a pollable device, then forwards and stops after dispose", () => {
  const window = createNativeWindow(fakeAddon());
  expect(window.pollGpu()).toBe(false);
  let calls = 0;
  let result = true;
  const device = {
    poll: () => {
      calls++;
      return result;
    },
    queue: { onSubmittedWorkDone: async () => {} },
  } as unknown as GPUDevice;
  window.target.configure({ device, format: "bgra8unorm" });
  expect(window.pollGpu()).toBe(true);
  result = false;
  expect(window.pollGpu()).toBe(false);
  expect(calls).toBe(2);
  window.dispose();
  expect(window.pollGpu()).toBe(false);
  expect(calls).toBe(2);
});
