import { expect, test } from "vitest";

test("the test page is cross-origin isolated, so SharedArrayBuffer is available", () => {
  expect(crossOriginIsolated).toBe(true);
  expect(typeof SharedArrayBuffer).toBe("function");
});

test("a WebGPU canvas is cleared to the requested color", async () => {
  const adapter = await navigator.gpu.requestAdapter();
  if (!adapter) throw new Error("no WebGPU adapter");
  const device = await adapter.requestDevice();
  const canvas = Object.assign(document.createElement("canvas"), { width: 4, height: 4 });
  const context = canvas.getContext("webgpu");
  if (!context) throw new Error("no webgpu canvas context");
  const format = navigator.gpu.getPreferredCanvasFormat();
  context.configure({
    device,
    format,
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const texture = context.getCurrentTexture();
  const readback = device.createBuffer({
    size: 256,
    usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST,
  });
  const encoder = device.createCommandEncoder();
  encoder
    .beginRenderPass({
      colorAttachments: [
        {
          view: texture.createView(),
          loadOp: "clear",
          storeOp: "store",
          clearValue: { r: 1, g: 0, b: 0, a: 1 },
        },
      ],
    })
    .end();
  encoder.copyTextureToBuffer({ texture }, { buffer: readback }, [1, 1]);
  device.queue.submit([encoder.finish()]);
  await readback.mapAsync(GPUMapMode.READ);
  const pixel = [...new Uint8Array(readback.getMappedRange(0, 4))];
  expect(pixel).toEqual(format === "bgra8unorm" ? [0, 0, 255, 255] : [255, 0, 0, 255]);
  device.destroy();
});
