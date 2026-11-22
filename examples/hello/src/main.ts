const status = document.querySelector<HTMLParagraphElement>("#status");
const canvas = document.querySelector<HTMLCanvasElement>("#view");

function report(message: string): void {
  if (status) status.textContent = message;
  console.log(message);
}

const adapter = await navigator.gpu?.requestAdapter();
const context = canvas?.getContext("webgpu");
if (!adapter || !context) {
  report("WebGPU is unavailable in this browser.");
} else {
  const device = await adapter.requestDevice();
  context.configure({ device, format: navigator.gpu.getPreferredCanvasFormat() });
  const encoder = device.createCommandEncoder();
  encoder
    .beginRenderPass({
      colorAttachments: [
        {
          view: context.getCurrentTexture().createView(),
          loadOp: "clear",
          storeOp: "store",
          clearValue: { r: 0.55, g: 0.8, b: 0.95, a: 1 },
        },
      ],
    })
    .end();
  device.queue.submit([encoder.finish()]);
  report(
    `Cleared with ${adapter.info.vendor} ${adapter.info.architecture}; isolated: ${crossOriginIsolated}`,
  );
}
