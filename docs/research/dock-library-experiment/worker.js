// Draws a solid rgb(frame % 256, 200, 50) every animation frame into the transferred canvas.
let frame = 0;
let draw;
self.onmessage = async ({ data }) => {
  if (data === "count") return postMessage({ frame });
  const { canvas, mode } = data;
  try {
    if (mode === "webgpu") {
      const adapter = await navigator.gpu.requestAdapter();
      const device = await adapter.requestDevice();
      const ctx = canvas.getContext("webgpu");
      ctx.configure({ device, format: navigator.gpu.getPreferredCanvasFormat(), alphaMode: "opaque" });
      draw = () => {
        const enc = device.createCommandEncoder();
        const pass = enc.beginRenderPass({
          colorAttachments: [{
            view: ctx.getCurrentTexture().createView(),
            loadOp: "clear",
            storeOp: "store",
            clearValue: { r: (frame % 256) / 255, g: 200 / 255, b: 50 / 255, a: 1 },
          }],
        });
        pass.end();
        device.queue.submit([enc.finish()]);
      };
    } else {
      const ctx = canvas.getContext("2d");
      draw = () => {
        ctx.fillStyle = `rgb(${frame % 256},200,50)`;
        ctx.fillRect(0, 0, canvas.width, canvas.height);
      };
    }
    const tick = () => {
      frame++;
      draw();
      requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
    postMessage({ ready: true });
  } catch (e) {
    postMessage({ error: String(e) });
  }
};
