import {
  createInspectionClient,
  definePlugin,
  defineSystem,
  type Host,
  type Optional,
  type PresentationTarget,
} from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import { createDesktopAppHost, runDesktopApp } from "./desktop-driver.ts";
import { createDesktopHost } from "./desktop-host.ts";
import { loadDesktopNativeAddon } from "./native-addon.ts";

const activeAdapter: "hardware" | "software" =
  process.env.ICICLE_GPU === "hardware" ? "hardware" : "software";

describe("desktop host GPU and multi-frame driver", () => {
  test("creates a headless GLFW desktop host with WebGPU PresentationTarget, HostInput, clipboard and native upscaler", async () => {
    const handle = createDesktopHost({
      id: "gpu-host-main",
      title: "Icicle Desktop GPU Test",
      width: 320,
      height: 180,
      headless: true,
      adapter: activeAdapter,
    });
    try {
      expect(handle.host.name).toBe("desktop");
      expect(handle.host.sharedMemory).toBe(true);
      expect(handle.host.threads).toBe(true);
      expect(handle.host.input).toBeDefined();
      expect(handle.host.upscaler).toBeDefined();

      const target = handle.host.presentationTargets?.get("main");
      expect(target).toBeDefined();
      expect(target?.canvas.width).toBeGreaterThanOrEqual(320);
      expect(target?.canvas.height).toBeGreaterThanOrEqual(180);
      expect(target?.scaleFactor).toBeGreaterThan(0);

      const adapter = await handle.host.gpu?.requestAdapter();
      expect(adapter).not.toBeNull();
      const device = await adapter?.requestDevice();
      expect(device).toBeDefined();
      if (!device || !target) return;

      target.configure({
        device,
        format: "rgba8unorm",
        usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
      });
      const tex = target.getCurrentTexture();
      expect(tex.width).toBe(target.canvas.width);
      expect(tex.height).toBe(target.canvas.height);

      const encoder = device.createCommandEncoder();
      const pass = encoder.beginRenderPass({
        colorAttachments: [
          {
            view: tex.createView(),
            loadOp: "clear",
            storeOp: "store",
            clearValue: { r: 0.2, g: 0.4, b: 0.8, a: 1.0 },
          },
        ],
      });
      pass.end();
      device.queue.submit([encoder.finish()]);
      target.present?.();
      expect(handle.window.presentedFrames).toBe(1);

      handle.host.input?.setImeState?.("main", { rect: [8, 8, 120, 24] });
      handle.host.input?.setImeState?.("main", null);
      handle.host.input?.setCursor?.("main", "pointer");
      expect(Array.isArray(handle.host.input?.drain())).toBe(true);
      await handle.host.input?.writeClipboard?.("icicle");
      expect(await handle.host.input?.readClipboard?.()).toBe("icicle");

      // Frameless window controls work cleanly without throwing on headless desktop host.
      expect(handle.host.windowControls).toBeDefined();
      expect(typeof handle.host.windowControls?.isMaximized("main")).toBe("boolean");
      handle.host.windowControls?.startMove("main");
      handle.host.windowControls?.startResize("main", "se");
      // Starting native move/resize emits synthetic pointer cancel events so UI never traps capture.
      const drained = handle.host.input?.drain() ?? [];
      expect(drained.filter((e) => e.kind === "pointer" && e.phase === "cancel").length).toBe(2);
      // Native addon rejects invalid drag modes and unknown window IDs.
      const addon = loadDesktopNativeAddon();
      expect(addon.startWindowDrag?.(handle.window.id, "bogus" as "move")).toBe(false);
      expect(addon.startWindowDrag?.("missing-window", "move")).toBe(false);
      handle.host.windowControls?.minimize("main");
      handle.host.windowControls?.toggleMaximize("main");
      handle.host.windowControls?.close("main");
      expect(handle.window.closeRequested).toBe(true);

      target.unconfigure();
      device.destroy();
    } finally {
      handle.dispose();
    }
    // Disposing the window scrubs its pending closeRequested/events so subsequent tests stay isolated.
    const postDispose = loadDesktopNativeAddon().pollEvents();
    expect(postDispose.closeRequested).not.toContain("gpu-host-main");
  });

  test("creates a frameless (decorated: false) desktop host cleanly", () => {
    const handle = createDesktopHost({
      id: "gpu-host-frameless",
      width: 320,
      height: 180,
      decorated: false,
      headless: true,
      adapter: activeAdapter,
    });
    try {
      expect(handle.window.width).toBeGreaterThan(0);
      expect(handle.window.height).toBeGreaterThan(0);
      expect(handle.host.windowControls).toBeDefined();
    } finally {
      handle.dispose();
    }
  });

  test("steps a multi-frame WebGPU App through runDesktopApp and presents each frame", async () => {
    let device: Optional<GPUDevice>;
    let stepped = 0;
    const gpuDemoPlugin = definePlugin({
      name: "game.desktop_gpu_demo",
      async start({ host }) {
        const adapter = await host.gpu?.requestAdapter();
        device = await adapter?.requestDevice();
        const target = host.presentationTargets?.get("main");
        if (device && target) {
          target.configure({
            device,
            format: "rgba8unorm",
            usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
          });
        }
      },
      build(app) {
        app.addSystems("icicle.update", [
          defineSystem({
            id: "game.render_clear",
            run() {
              stepped++;
            },
          }),
        ]);
      },
      dispose() {
        device?.destroy();
      },
    });

    const result = await runDesktopApp({
      app: { game: gpuDemoPlugin, gpu: activeAdapter },
      title: "Icicle Multi-Frame Test",
      width: 320,
      height: 180,
      headless: true,
      maxFrames: 4,
      fixedDt: 1 / 60,
      presentEachFrame: true,
    });

    expect(result.frames).toBe(4);
    expect(stepped).toBe(4);
    expect(result.presentedFrames).toBeGreaterThanOrEqual(4);
    expect(result.host).toBe("desktop");
  });

  test("the Editor App presents main's Window Texture to the native window on the Shared Device, and pointer input focused on main is scaled to its Window", async () => {
    let editorHost: Optional<Host>;
    let gameHost: Optional<Host>;
    const game = definePlugin({
      name: "game",
      async start({ host, onStep }) {
        gameHost = host;
        const device = await (host.gpuDevice as () => Promise<GPUDevice>)();
        const target = host.presentationTargets?.get("main") as PresentationTarget;
        Object.assign(target.canvas, { width: 64, height: 32 });
        target.configure({ device, format: "rgba8unorm" });
        onStep(() => {
          const encoder = device.createCommandEncoder();
          const view = target.getCurrentTexture().createView();
          const clearValue = { r: 1, g: 0, b: 0, a: 1 };
          encoder
            .beginRenderPass({
              colorAttachments: [{ view, loadOp: "clear", storeOp: "store", clearValue }],
            })
            .end();
          device.queue.submit([encoder.finish()]);
        });
      },
    });
    const editor = definePlugin({
      name: "studio",
      async start({ host, onStep }) {
        editorHost = host;
        const device = await (host.gpuDevice as () => Promise<GPUDevice>)();
        const target = host.presentationTargets?.get("main") as PresentationTarget;
        target.configure({
          device,
          format: "rgba8unorm",
          usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_DST,
        });
        onStep(() => {
          const shown = host.windowTextures?.get("main", "main");
          if (!shown) return;
          const encoder = device.createCommandEncoder();
          encoder.copyTextureToTexture(
            { texture: shown },
            { texture: target.getCurrentTexture() },
            [shown.width, shown.height],
          );
          device.queue.submit([encoder.finish()]);
          target.present?.();
        });
      },
    });
    const desktop = await createDesktopAppHost({
      app: { game, gpu: activeAdapter },
      editor: () => editor,
      id: "gpu-desktop-app-host",
      width: 320,
      height: 180,
      headless: true,
      upscaler: "none",
    });
    try {
      desktop.frame(0);
      desktop.frame(16);
      expect(desktop.desktop.window.presentedFrames).toBeGreaterThanOrEqual(1);
      expect(editorHost?.windowTextures?.get("main", "main")?.width).toBe(64);
      const agent = createInspectionClient(desktop.appHost.connect("editor"));
      const rect = { x: 10, y: 10, width: 32, height: 16 };
      await agent.call("host.set_input_focus", { appId: "main", window: "main", rect });
      desktop.input.route([
        { kind: "wheel", window: "main", x: 18, y: 14, dx: 0, dy: 1, modifiers: 0 },
      ]);
      // 32 x 16 logical pixels show the 64 x 32 Window.
      expect(gameHost?.input?.drain()).toEqual([
        { kind: "focus", window: "main", focused: true },
        { kind: "wheel", window: "main", x: 16, y: 8, dx: 0, dy: 1, modifiers: 0 },
      ]);
    } finally {
      await desktop.close();
    }
  });

  test("reports Intel Arc hardware capabilities via native Vulkan probe when running on hardware GPU", () => {
    if (process.env.ICICLE_GPU !== "hardware") return;
    const addon = loadDesktopNativeAddon();
    const vk = addon.probeVulkan();
    expect(vk.available).toBe(true);
    const intel = vk.devices.find((d) => d.vendorId === 0x8086);
    expect(intel).toBeDefined();
    expect(intel?.apiVersion).toMatch(/^1\.4\./);
    expect(intel?.cooperativeMatrix).toBe(true);
    expect(intel?.cooperativeMatrixConfigs.length).toBeGreaterThanOrEqual(4);
    expect(intel?.dp4a).toBe(true);
    expect(intel?.externalMemoryFd).toBe(true);
  });
});
