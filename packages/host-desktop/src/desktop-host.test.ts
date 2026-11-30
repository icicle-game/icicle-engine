import type { HostInputEvent } from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import { createDesktopHost } from "./desktop-host.ts";
import type { DesktopNativeAddon, NativeDroppedFiles, NativePollResult } from "./native-addon.ts";

type FakeAddon = DesktopNativeAddon & {
  queue: HostInputEvent[];
  dropped: NativeDroppedFiles[];
};

function fakeAddon(): FakeAddon {
  const queue: HostInputEvent[] = [];
  const dropped: NativeDroppedFiles[] = [];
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
  } as unknown as FakeAddon;
}

describe("desktop host input", () => {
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
});
