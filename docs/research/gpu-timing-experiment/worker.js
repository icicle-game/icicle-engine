import { probe } from "./probe.js";

self.onmessage = async ({ data }) => {
  try {
    const ctx = data.canvas.getContext("webgpu");
    const r = await probe(navigator.gpu, "worker + OffscreenCanvas", {
      frames: 120,
      canvasCtx: ctx,
      raf: (cb) => requestAnimationFrame(cb),
    });
    self.postMessage(r);
  } catch (e) {
    self.postMessage({ error: String(e && e.stack) });
  }
};
