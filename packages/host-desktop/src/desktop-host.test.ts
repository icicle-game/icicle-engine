import type { HostInputEvent } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import { createDesktopHost } from "./desktop-host.ts";
import type { DesktopNativeAddon, NativeDroppedFiles, NativePollResult } from "./native-addon.ts";

type FakeAddon = DesktopNativeAddon & {
  queue: HostInputEvent[];
  dropped: NativeDroppedFiles[];
  locks: [string, boolean][];
};

function fakeAddon(): FakeAddon {
  const queue: HostInputEvent[] = [];
  const dropped: NativeDroppedFiles[] = [];
  const locks: [string, boolean][] = [];
  const info = {
    id: "native",
    windowId: 1,
    width: 800,
    height: 600,
    pixelWidth: 800,
    pixelHeight: 600,
    scaleFactor: 1,
    nativeHandle: { kind: "null", displayHandle: "", windowHandle: "", metalLayerHandle: "" },
  } as const;
  return {
    queue,
    dropped,
    locks,
    createWindow: () => info,
    destroyWindow: () => true,
    getWindowMetrics: () => info,
    pollEvents: (): NativePollResult => ({
      events: queue.splice(0),
      droppedFiles: dropped.splice(0),
      resized: [],
      closeRequested: [],
      quit: false,
    }),
    setImeState: () => true,
    setCursor: () => true,
    setPointerLock: (window: string, locked: boolean) => {
      locks.push([window, locked]);
      return true;
    },
  } as unknown as FakeAddon;
}

const key = (phase: "down" | "up", code: string): HostInputEvent => ({
  kind: "key",
  window: "native",
  phase,
  code,
  key: code,
  repeat: false,
  modifiers: 0,
});

describe("desktop host input", () => {
  test("losing window focus lifts held keys and cancels the held pointer before the focus event", () => {
    const addon = fakeAddon();
    const handle = createDesktopHost({ id: "native", headless: true, addon, upscaler: "none" });
    const pointer = {
      kind: "pointer",
      window: "native",
      pointerId: 1,
      x: 5,
      y: 6,
      button: 0,
      modifiers: 0,
    } as const;
    addon.queue.push(key("down", "KeyW"), { ...pointer, phase: "down", buttons: 1 });
    expect(handle.host.input?.drain()).toHaveLength(2);

    // GLFW reports focus loss first, then its own key and button releases.
    addon.queue.push({ kind: "focus", window: "native", focused: false }, key("up", "KeyW"), {
      ...pointer,
      phase: "up",
      buttons: 0,
    });
    expect(handle.host.input?.drain()).toEqual([
      { ...key("up", "KeyW"), window: "main" },
      { ...pointer, window: "main", phase: "cancel", buttons: 0 },
      { kind: "focus", window: "main", focused: false },
    ]);
    handle.dispose();
  });

  test("files dropped on a window arrive as a drop event at the pointer's last position", () => {
    const addon = fakeAddon();
    const handle = createDesktopHost({ id: "native", headless: true, addon, upscaler: "none" });
    addon.queue.push({
      kind: "pointer",
      window: "native",
      phase: "move",
      pointerId: 1,
      x: 120,
      y: 48,
      button: -1,
      buttons: 0,
      modifiers: 0,
    });
    addon.dropped.push({ window: "native", paths: ["/home/u/rock.glb", "/home/u/moss.png"] });
    expect(handle.host.input?.drain().at(-1)).toEqual({
      kind: "drop",
      window: "main",
      x: 120,
      y: 48,
      paths: ["/home/u/rock.glb", "/home/u/moss.png"],
    });
    handle.dispose();
  });

  test("pointer lock is forwarded to the native window", () => {
    const addon = fakeAddon();
    const handle = createDesktopHost({ id: "native", headless: true, addon, upscaler: "none" });
    handle.host.input?.setPointerLock?.("main", true);
    handle.host.input?.setPointerLock?.("main", false);
    expect(addon.locks).toEqual([
      ["native", true],
      ["native", false],
    ]);
    handle.dispose();
  });
});
