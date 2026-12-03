import {
  createInspectionClient,
  definePlugin,
  type Host,
  type Optional,
  type PresentationTarget,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { createAppHost, createSharedGpuDevice, createWindowTextures } from "./app-host.ts";

test("the Shared Device is one device until it is lost, then a new one", async () => {
  const gpuDevice = createSharedGpuDevice(navigator.gpu);
  const device = await gpuDevice();
  expect(await gpuDevice()).toBe(device);
  device.destroy();
  await device.lost;
  const next = await gpuDevice();
  expect(next).not.toBe(device);
  next.destroy();
});

test("a Window Texture of a lost device is gone until its App configures the Window on a new one", async () => {
  const gpuDevice = createSharedGpuDevice(navigator.gpu);
  const windowTextures = createWindowTextures();
  const target = windowTextures.presentationTargets("game").get("main");
  Object.assign(target?.canvas ?? {}, { width: 8, height: 4 });
  const device = await gpuDevice();
  target?.configure({ device, format: "rgba8unorm" });
  const texture = target?.getCurrentTexture();
  expect(windowTextures.get("game", "main")).toBe(texture);
  device.destroy();
  await device.lost;
  expect(windowTextures.get("game", "main")).toBeUndefined();

  const next = await gpuDevice();
  target?.configure({ device: next, format: "rgba8unorm" });
  expect(target?.getCurrentTexture()).toBe(windowTextures.get("game", "main"));
  next.destroy();
});

/** The color of an App that fails to start, its Window already configured. */
const failing: GPUColorDict = { r: 0, g: 0, b: 0, a: 0 };

/**
 * Each Step clears the App's Window main on the device its Host lends, as the RenderPlugin presents,
 * to the first of `colors` in the first App, to the second in the next.
 */
const clearing = (colors: GPUColorDict[]) =>
  definePlugin({
    name: "game",
    async start({ host, onStep }) {
      const color = colors.shift() as GPUColorDict;
      const device = await (host.gpuDevice as () => Promise<GPUDevice>)();
      const target = host.presentationTargets?.get("main") as PresentationTarget;
      Object.assign(target.canvas, { width: 2, height: 2 });
      target.configure({ device, format: "rgba8unorm" });
      if (color === failing) throw new Error("no color");
      onStep(() => {
        const encoder = device.createCommandEncoder();
        const view = target.getCurrentTexture().createView();
        encoder
          .beginRenderPass({
            colorAttachments: [{ view, loadOp: "clear", storeOp: "store", clearValue: color }],
          })
          .end();
        device.queue.submit([encoder.finish()]);
      });
    },
  });

/** The first texel of `texture`, read on `device`, or the validation error reading it raised there. */
async function firstTexel(device: GPUDevice, texture: GPUTexture): Promise<number[] | string> {
  const buffer = device.createBuffer({
    size: 256,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  device.pushErrorScope("validation");
  const encoder = device.createCommandEncoder();
  encoder.copyTextureToBuffer({ texture }, { buffer }, [1, 1]);
  device.queue.submit([encoder.finish()]);
  const error = await device.popErrorScope();
  if (error) return error.message;
  await buffer.mapAsync(GPUMapMode.READ);
  const texel = [...new Uint8Array(buffer.getMappedRange(0, 4))];
  buffer.destroy();
  return texel;
}

test("Apps of one App Host render on the Shared Device into Window Textures the Editor App sees, which host.dispose_app frees", async () => {
  let frame: Optional<(now: number) => void>;
  let editorHost: Optional<Host>;
  const host = await createAppHost({
    game: clearing([
      { r: 1, g: 0, b: 0, a: 1 },
      { r: 0, g: 0, b: 1, a: 1 },
    ]),
    editor: () =>
      definePlugin({
        name: "studio",
        start({ host }) {
          editorHost = host;
        },
      }),
    requestFrame: (callback) => {
      frame = callback;
    },
  });
  try {
    await host.create({ appId: "play" });
    frame?.(0);
    const device = await host.gpuDevice();
    const main = host.windowTextures.get("main", "main") as GPUTexture;
    const play = host.windowTextures.get("play", "main") as GPUTexture;
    // Reading a texture of another device would raise a validation error instead.
    expect(await firstTexel(device, main)).toEqual([255, 0, 0, 255]);
    expect(await firstTexel(device, play)).toEqual([0, 0, 255, 255]);
    expect(editorHost?.windowTextures?.get("play", "main")).toBe(play);
    expect(editorHost?.presentationTargets).toBeUndefined();

    const agent = createInspectionClient(host.connect("editor"));
    await agent.call("host.dispose_app", { appId: "play" });
    expect(editorHost?.windowTextures?.get("play", "main")).toBeUndefined();
    expect(await firstTexel(device, play)).toEqual(expect.stringMatching(/destroyed/i));
    expect(await firstTexel(device, main)).toEqual([255, 0, 0, 255]);
  } finally {
    await host.close();
  }
});

test("a rebuilt App draws on the same Shared Device into the same Window Texture, which keeps the earlier build's frame until then", async () => {
  let frame: Optional<(now: number) => void>;
  const colors = [{ r: 1, g: 0, b: 0, a: 1 }];
  const host = await createAppHost({
    game: clearing(colors),
    requestFrame: (callback) => {
      frame = callback;
    },
  });
  try {
    frame?.(0);
    const device = await host.gpuDevice();
    const texture = host.windowTextures.get("main", "main") as GPUTexture;
    colors.push({ r: 0, g: 1, b: 0, a: 1 });
    await host.rebuild("main");
    expect(host.windowTextures.get("main", "main")).toBe(texture);
    expect(await firstTexel(device, texture)).toEqual([255, 0, 0, 255]);
    frame?.(16);
    expect(await host.gpuDevice()).toBe(device);
    expect(host.windowTextures.get("main", "main")).toBe(texture);
    expect(await firstTexel(device, texture)).toEqual([0, 255, 0, 255]);

    colors.push(failing);
    await expect(host.rebuild("main")).rejects.toThrow("no color");
    frame?.(32);
    expect(host.windowTextures.get("main", "main")).toBe(texture);
    expect(await firstTexel(device, texture)).toEqual([0, 255, 0, 255]);
  } finally {
    await host.close();
  }
});

test("an App that takes the appId of one still disposing keeps its own Window Textures", async () => {
  let frame: Optional<(now: number) => void>;
  const disposed = Promise.withResolvers<void>();
  const game = clearing([
    { r: 1, g: 0, b: 0, a: 1 },
    { r: 0, g: 1, b: 0, a: 1 },
  ]);
  const host = await createAppHost({
    game: definePlugin({ name: "slow", requires: [game], dispose: () => disposed.promise }),
    requestFrame: (callback) => {
      frame = callback;
    },
  });
  try {
    frame?.(0);
    const disposing = host.dispose("main");
    await host.create({ appId: "main" });
    disposed.resolve();
    await disposing;
    frame?.(16);
    const texture = host.windowTextures.get("main", "main") as GPUTexture;
    expect(await firstTexel(await host.gpuDevice(), texture)).toEqual([0, 255, 0, 255]);
  } finally {
    await host.close();
  }
});

test("an App Host whose Editor App fails to start runs beforeDeviceDestroy and destroys the Shared Device", async () => {
  let device: Optional<GPUDevice>;
  const order: string[] = [];
  const editor = definePlugin({
    name: "studio",
    async start({ host }) {
      device = await host.gpuDevice?.();
      if (device) {
        const origDestroy = device.destroy.bind(device);
        device.destroy = () => {
          order.push("device.destroy");
          origDestroy();
        };
      }
      throw new Error("no Editor today");
    },
  });
  await expect(
    createAppHost({
      editor: () => editor,
      beforeDeviceDestroy: () => order.push("beforeDeviceDestroy"),
    }),
  ).rejects.toThrow("no Editor today");
  expect(order).toEqual(["beforeDeviceDestroy", "device.destroy"]);
  expect((await device?.lost)?.reason).toBe("destroyed");
});
