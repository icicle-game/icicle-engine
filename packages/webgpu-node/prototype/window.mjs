// Presents a triangle straight to a GLFW window (no OpenGL) through a wgpu surface.
// Usage: node window.mjs [fallback] [--frames N] [--size WxH] [--resize WxH@frame] [--mode immediate|fifo|mailbox]
import { createRequire } from "node:module";
import { parseArgs } from "node:util";

const require = createRequire(import.meta.url);
const { values: o, positionals } = parseArgs({
  allowPositionals: true,
  options: {
    frames: { type: "string", default: "120" },
    size: { type: "string", default: "1600x900" },
    resize: { type: "string", default: "1280x720@60" },
    mode: { type: "string", default: "immediate" },
    close: { type: "string", default: "-1" },
    fill: { type: "string", default: "0" },
  },
});
const root = new URL("../../", import.meta.url).pathname;
const m = require(process.env.ADDON ?? `${root}webgpu-node/native/build/icicle-webgpu.node`);
const desk = require(
  process.env.DESKTOP_ADDON ?? `${root}host-desktop/native/build/icicle-desktop.node`,
);
Object.assign(globalThis, m.globals);
const gpu = m.create([]);
const adapter = await gpu.requestAdapter({ forceFallbackAdapter: positionals[0] === "fallback" });
const device = await adapter.requestDevice();
const [W, H] = o.size.split("x").map(Number);
const [rs, rf] = o.resize.split("@");
const [RW, RH] = rs.split("x").map(Number);
const win = desk.createWindow({
  id: "main",
  title: "wgpu-native present",
  width: W,
  height: H,
  noApi: true,
});
const ctx = gpu.createCanvasContext(win.nativeHandle);
let cw = 0,
  ch = 0;
const configure = (w, h) => {
  ctx.configure({
    device,
    format: "bgra8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
    width: w,
    height: h,
    presentMode: o.mode,
  });
  cw = w;
  ch = h;
};
configure(win.pixelWidth, win.pixelHeight);
const module = device.createShaderModule({
  code: `
struct U { t: f32 }
@group(0) @binding(0) var<uniform> u: U;
@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
  var p = array(vec2f(0, 0.8), vec2f(-0.7, -0.6), vec2f(0.7, -0.6));
  let c = cos(u.t); let s = sin(u.t);
  return vec4f(p[i].x * c - p[i].y * s, p[i].x * s + p[i].y * c, 0, 1);
}
@fragment fn fs() -> @location(0) vec4f { return vec4f(1, 0.5, 0.25, 1); }`,
});
const pipeline = await device.createRenderPipelineAsync({
  layout: "auto",
  vertex: { module },
  fragment: { module, targets: [{ format: "bgra8unorm" }] },
});
const ubuf = device.createBuffer({
  size: 16,
  usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
});
const bg = device.createBindGroup({
  layout: pipeline.getBindGroupLayout(0),
  entries: [{ binding: 0, resource: { buffer: ubuf } }],
});
const frames = Number(o.frames),
  resizeAt = Number(rf);
const cpu = [],
  interval = [],
  sizes = [];
let prev = 0,
  pixel = "";
const closeAt = Number(o.close);
const closeLog = [];
for (let f = 0; f < frames; f++) {
  desk.pollEvents();
  if (f === closeAt) desk.destroyWindow("main");
  if (closeAt >= 0 && f >= closeAt) {
    // The window is gone while the surface is still configured.
    try {
      const tex = ctx.getCurrentTexture();
      const enc = device.createCommandEncoder();
      enc
        .beginRenderPass({
          colorAttachments: [{ view: tex.createView(), loadOp: "clear", storeOp: "store" }],
        })
        .end();
      device.queue.submit([enc.finish()]);
      ctx.present();
      closeLog.push("ok");
    } catch (e) {
      closeLog.push(`threw: ${e.message}`);
    }
    continue;
  }
  if (f === resizeAt) desk.setWindowSize("main", RW, RH);
  const mt = desk.getWindowMetrics("main");
  if (mt.pixelWidth > 0 && mt.pixelHeight > 0 && (mt.pixelWidth !== cw || mt.pixelHeight !== ch))
    configure(mt.pixelWidth, mt.pixelHeight);
  const t0 = performance.now();
  if (prev) interval.push(t0 - prev);
  prev = t0;
  device.queue.writeBuffer(ubuf, 0, new Float32Array([f * 0.05]));
  const tex = ctx.getCurrentTexture();
  sizes.push(`${tex.width}x${tex.height}`);
  const enc = device.createCommandEncoder();
  const pass = enc.beginRenderPass({
    colorAttachments: [
      {
        view: tex.createView(),
        loadOp: "clear",
        storeOp: "store",
        clearValue: [0.05, 0.1, 0.2, 1],
      },
    ],
  });
  pass.setPipeline(pipeline);
  pass.setBindGroup(0, bg);
  pass.draw(3);
  pass.end();
  let rb;
  if (f === Math.min(frames, closeAt < 0 ? frames : closeAt) - 1) {
    rb = device.createBuffer({
      size: 256,
      usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST,
    });
    enc.copyTextureToBuffer(
      { texture: tex, origin: [Math.floor(tex.width / 2), Math.floor(tex.height / 2)] },
      { buffer: rb, bytesPerRow: 256 },
      [1, 1],
    );
  }
  device.queue.submit([enc.finish()]);
  ctx.present();
  cpu.push(performance.now() - t0);
  if (rb) {
    await rb.mapAsync(GPUMapMode.READ);
    pixel = [...new Uint8Array(rb.getMappedRange(), 0, 4)].join(",");
  }
  await new Promise((r) => setImmediate(r));
}
const med = (a) => {
  const s = [...a].sort((x, y) => x - y);
  return s[Math.floor(s.length / 2)];
};
const p95 = (a) => {
  const s = [...a].sort((x, y) => x - y);
  return s[Math.floor(s.length * 0.95)];
};
const steady = (a) => a.slice(Math.floor(a.length * 0.3));
const distinct = [...new Set(sizes)];
console.log(
  JSON.stringify({
    adapter: adapter.info.device,
    mode: o.mode,
    size: o.size,
    frames,
    cpuMs: +med(steady(cpu)).toFixed(3),
    cpuP95: +p95(steady(cpu)).toFixed(3),
    frameMs: +med(steady(interval)).toFixed(3),
    frameP95: +p95(steady(interval)).toFixed(3),
    fps: +(1000 / med(steady(interval))).toFixed(0),
    sizes: distinct,
    centerBGRA: pixel,
    afterClose: [...new Set(closeLog)],
  }),
);
ctx.unconfigure();
if (closeAt < 0) desk.destroyWindow("main");
device.destroy();
