// One Worker, one GPUDevice, several OffscreenCanvases transferred from the page.
// Each requestAnimationFrame clears every canvas to (frame % 256, 40 * i, 0): the red channel is the
// frame number, so a page screenshot shows whether all canvases present the same frame.
let contexts = [];
let device;
let frame = 0;
/** Per canvas: frames rendered to it. */
let drawn = [];
/** Canvases skipped (no getCurrentTexture) each frame. */
const skipped = new Set();
let submit = "one";
let cpu = 0;

function tick() {
  frame++;
  const t0 = performance.now();
  const encoders = [];
  let encoder = device.createCommandEncoder();
  contexts.forEach((ctx, i) => {
    if (skipped.has(i)) return;
    const view = ctx.getCurrentTexture().createView();
    const pass = encoder.beginRenderPass({
      colorAttachments: [
        { view, loadOp: "clear", storeOp: "store", clearValue: [(frame % 256) / 255, (40 * i) / 255, 0, 1] },
      ],
    });
    pass.end();
    drawn[i]++;
    if (submit === "each") {
      encoders.push(encoder.finish());
      encoder = device.createCommandEncoder();
    }
  });
  encoders.push(encoder.finish());
  device.queue.submit(encoders);
  cpu += performance.now() - t0;
  requestAnimationFrame(tick);
}

onmessage = async ({ data }) => {
  const reply = (body) => postMessage({ seq: data.seq, ...body });
  if (data.type === "init") {
    submit = data.submit;
    const adapter = await navigator.gpu.requestAdapter();
    device = await adapter.requestDevice();
    contexts = data.canvases.map((c) => c.getContext("webgpu"));
    for (const ctx of contexts) {
      ctx.configure({ device, format: "rgba8unorm", usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC });
    }
    drawn = contexts.map(() => 0);
    requestAnimationFrame(tick);
    const info = adapter.info ?? {};
    reply({ ok: true, adapter: `${info.vendor ?? ""} ${info.architecture ?? ""} ${info.description ?? ""}`.trim() });
  } else if (data.type === "count") {
    reply({ frame, drawn: [...drawn], cpu });
  } else if (data.type === "resize") {
    const c = contexts[data.index].canvas;
    c.width = data.width;
    c.height = data.height;
    reply({ width: c.width, height: c.height });
  } else if (data.type === "skip") {
    if (data.on) skipped.add(data.index);
    else skipped.delete(data.index);
    reply({});
  } else if (data.type === "reset") {
    frame = 0;
    cpu = 0;
    drawn = contexts.map(() => 0);
    reply({});
  }
};
