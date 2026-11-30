import type { HostInputEvent } from "@icicle-engine/core";
import type { DesktopNativeAddon, NativeDroppedFiles, NativeWindowState } from "./native-addon.ts";

/** A native addon whose one window, 800 x 600 at scale 2, is driven from the system's side. */
export interface FakeAddon extends DesktopNativeAddon {
  readonly queue: HostInputEvent[];
  readonly dropped: NativeDroppedFiles[];
  /** The native windows the OS asks to close at the next poll, as Alt+F4 does. */
  readonly closing: string[];
  /** What was asked of the native window, in order. */
  readonly calls: string[];
  state: NativeWindowState;
}

export function fakeAddon(overrides: Partial<DesktopNativeAddon> = {}): FakeAddon {
  const calls: string[] = [];
  const done = (call: string) => calls.push(call) > 0;
  const metrics = { width: 800, height: 600, pixelWidth: 1600, pixelHeight: 1200, scaleFactor: 2 };
  const addon: Partial<FakeAddon> & Pick<FakeAddon, "queue" | "dropped" | "closing" | "state"> = {
    queue: [],
    dropped: [],
    closing: [],
    calls,
    state: { maximized: false, minimized: false, fullscreen: false, focused: true },
    probeVulkan: () => ({ available: false, loaderPath: "", error: "", devices: [] }),
    probeUpscalers: () => ({ platform: "linux", preferredNative: null, backends: [] }),
    createWindow: () => ({
      id: "main",
      windowId: 1,
      ...metrics,
      nativeHandle: { kind: "null", displayHandle: "", windowHandle: "", metalLayerHandle: "" },
    }),
    destroyWindow: (id) => done(`destroy ${id}`),
    getWindowMetrics: () => metrics,
    getWindowState: () => addon.state,
    pollEvents: () => ({
      events: addon.queue.splice(0),
      droppedFiles: addon.dropped.splice(0),
      resized: [],
      closeRequested: addon.closing.splice(0),
    }),
    setImeState: () => true,
    setCursor: (_, cursor) => done(`cursor ${cursor}`),
    setPointerLock: () => true,
    setWindowSize: (_, width, height) => done(`size ${width}x${height}`),
    minimizeWindow: () => done("minimize"),
    toggleMaximizeWindow: () => done("toggle-maximize"),
    restoreWindow: () => done("restore"),
    setWindowFullscreen: (_, on) => done(`fullscreen ${on}`),
    startWindowDrag: (_, mode) => done(`drag ${mode}`),
    ...overrides,
  };
  return addon as FakeAddon;
}

export const pointer = (phase: "down" | "move" | "up", x: number, y: number): HostInputEvent => ({
  kind: "pointer",
  window: "main",
  phase,
  pointerId: 1,
  x,
  y,
  button: 0,
  buttons: phase === "down" ? 1 : 0,
  modifiers: 0,
});
