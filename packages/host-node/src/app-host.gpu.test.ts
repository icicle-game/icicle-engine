import { expect, test } from "vitest";
import { createSharedGpuDevice, createWindowTextures } from "./app-host.ts";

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
  const target = windowTextures.presentationTargets("game", { width: 8, height: 4 }).get("main");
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
