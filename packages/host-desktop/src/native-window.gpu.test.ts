import {
  createInspectionClient,
  definePlugin,
  defineSystem,
  type Host,
  type HostInputEvent,
  type Optional,
  type PresentationTarget,
} from "@icicle-engine/core";
import { nodeHost } from "@icicle-engine/host-node";
import { describe, expect, test } from "vitest";
import { createDesktopAppHost, runDesktopApp } from "./desktop-driver.ts";
import { loadDesktopNativeAddon } from "./native-addon.ts";
import { createNativeWindow } from "./native-window.ts";

const activeAdapter: "hardware" | "software" =
  process.env.ICICLE_GPU === "hardware" ? "hardware" : "software";

describe("native window on the GPU and multi-frame driver", () => {
  test("a headless GLFW window presents WebGPU frames and has input, the clipboard and window controls", async () => {
    const addon = loadDesktopNativeAddon();
    const window = createNativeWindow(addon, { width: 320, height: 180, headless: true });
    const { target, input } = window;
    try {
      expect(target.canvas.width).toBeGreaterThanOrEqual(320);
      expect(target.canvas.height).toBeGreaterThanOrEqual(180);
      expect(target.scaleFactor).toBeGreaterThan(0);

      const adapter = await nodeHost({ adapter: activeAdapter }).gpu?.requestAdapter();
      const device = (await adapter?.requestDevice()) as GPUDevice;
      target.configure({ device, format: "rgba8unorm" });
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
      expect(window.presentation).toMatchObject({ presentedFrames: 1, uploadedFrames: 0 });
      await window.flush();
      expect(window.presentation).toMatchObject({
        presentedFrames: 1,
        uploadedFrames: 1,
        rendererName: expect.stringContaining("glfw"),
      });

      input.setImeState?.("main", { rect: [8, 8, 120, 24] });
      input.setImeState?.("main", null);
      input.setCursor?.("main", "pointer");
      input.drain();
      await input.writeClipboard?.("icicle");
      expect(await input.readClipboard?.()).toBe("icicle");

      expect(window.state()).toMatchObject({ width: 320, height: 180, minimized: false });
      expect(window.control({ action: "resize", width: 400, height: 200 })).toBe(true);
      expect(window.state()).toMatchObject({ width: 400, height: 200 });
      // Starting a native move or resize cancels the press, so UI never traps capture.
      addon.startWindowDrag("main", "move");
      addon.startWindowDrag("main", "se");
      const cancels = input.drain().filter((e) => e.kind === "pointer" && e.phase === "cancel");
      expect(cancels.length).toBe(2);
      expect(addon.startWindowDrag("main", "bogus" as "move")).toBe(false);
      expect(addon.startWindowDrag("missing-window", "move")).toBe(false);
      for (const action of ["minimize", "maximize", "restore", "close"] as const) {
        expect(window.control({ action })).toBe(true);
      }
      expect(window.closeRequested).toBe(true);

      device.destroy();
    } finally {
      window.dispose();
    }
    expect(addon.destroyWindow("main")).toBe(false);
  });

  test("creates a frameless window", () => {
    const window = createNativeWindow(loadDesktopNativeAddon(), {
      width: 320,
      height: 180,
      decorated: false,
      headless: true,
    });
    try {
      expect(window.state()).toMatchObject({ width: 320, height: 180 });
    } finally {
      window.dispose();
    }
  });

  test("the Apps and the native window are gone when the last frame cannot be shown", async () => {
    const addon = loadDesktopNativeAddon();
    const gone: string[] = [];
    let stepping = false;
    const running = runDesktopApp({
      app: {
        gpu: activeAdapter,
        game: definePlugin({
          name: "game",
          async start({ host, onStep }) {
            const device = await (host.gpuDevice as () => Promise<GPUDevice>)();
            const target = host.presentationTargets?.get("main") as PresentationTarget;
            target.configure({ device, format: "rgba8unorm" });
            onStep(() => {
              target.getCurrentTexture();
              stepping = true;
              target.present?.();
              stepping = false;
            });
          },
          dispose: () => void gone.push("app"),
        }),
      },
      addon: {
        ...addon,
        presentFrame(id, frame) {
          if (!stepping) throw new Error("no display");
          return addon.presentFrame(id, frame);
        },
        destroyWindow: (id) => gone.push(`window ${id}`) > 0 && addon.destroyWindow(id),
      },
      width: 64,
      height: 32,
      headless: true,
      upscaler: "none",
      maxFrames: 1,
    });
    await expect(running).rejects.toThrow("no display");
    expect(gone).toEqual(["app", "window main"]);
  });

  test("steps a multi-frame WebGPU App through runDesktopApp and presents each frame", async () => {
    let device: Optional<GPUDevice>;
    let target: Optional<PresentationTarget>;
    let stepped = 0;
    const gpuDemoPlugin = definePlugin({
      name: "game.desktop_gpu_demo",
      async start({ host }) {
        const adapter = await host.gpu?.requestAdapter();
        device = await adapter?.requestDevice();
        target = host.presentationTargets?.get("main");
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
              target?.present?.();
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
    const addon = loadDesktopNativeAddon();
    const queue: HostInputEvent[] = [];
    const desktop = await createDesktopAppHost({
      app: { game, gpu: activeAdapter },
      editor: () => editor,
      addon: {
        ...addon,
        pollEvents: () => ({ ...addon.pollEvents(), events: queue.splice(0) }),
      },
      width: 320,
      height: 180,
      headless: true,
      upscaler: "none",
    });
    try {
      desktop.frame(0);
      desktop.frame(16);
      expect(desktop.window.presentation.presentedFrames).toBeGreaterThanOrEqual(1);
      expect(editorHost?.windowTextures?.get("main", "main")?.width).toBe(64);
      const agent = createInspectionClient(desktop.appHost.connect("editor"));
      const rect = { x: 10, y: 10, width: 32, height: 16 };
      await agent.call("host.set_input_focus", { appId: "main", window: "main", rect });
      const at = { window: "main", x: 18, y: 14, modifiers: 0 };
      queue.push({ kind: "wheel", dx: 0, dy: 1, ...at });
      desktop.frame(32);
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
