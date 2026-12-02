// Offscreen triangle + readback, async pipeline, error paths. Usage: node t-triangle.mjs [fallback]
import { createRequire } from "node:module";

const require = createRequire(import.meta.url);
const m = require(process.env.ADDON ?? "./build-linux/icicle-webgpu.node");
Object.assign(globalThis, m.globals);
const fallback = process.argv[2] === "fallback";
const gpu = m.create([]);
const adapter = await gpu.requestAdapter({ forceFallbackAdapter: fallback });
const device = await adapter.requestDevice({ requiredFeatures: [...adapter.features] });
console.log(
  "adapter:",
  adapter.info.description,
  adapter.info.device,
  "| device features:",
  [...device.features].length,
);
const uncaptured = [];
device.onuncapturederror = (e) => uncaptured.push(e.error.message.split("\n")[0]);

const W = 64,
  H = 64;
const code = /* wgsl */ `
struct U { color: vec4f }
@group(0) @binding(0) var<uniform> u: U;
@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
  var p = array(vec2f(-1, -1), vec2f(3, -1), vec2f(-1, 3));
  return vec4f(p[i] * 0.5, 0, 1);
}
@fragment fn fs() -> @location(0) vec4f { return u.color; }`;
const module = device.createShaderModule({ code, label: "tri" });
const info = await module.getCompilationInfo();
console.log("compilation messages (valid):", info.messages.length);
const pipeline = await device.createRenderPipelineAsync({
  layout: "auto",
  vertex: { module, entryPoint: "vs" },
  fragment: { module, entryPoint: "fs", targets: [{ format: "rgba8unorm" }] },
  primitive: { topology: "triangle-list" },
});
const ubuf = device.createBuffer({
  size: 16,
  usage: GPUBufferUsage.UNIFORM | GPUBufferUsage.COPY_DST,
});
device.queue.writeBuffer(ubuf, 0, new Float32Array([1, 0.5, 0.25, 1]));
const bg = device.createBindGroup({
  layout: pipeline.getBindGroupLayout(0),
  entries: [{ binding: 0, resource: { buffer: ubuf } }],
});
const tex = device.createTexture({
  size: [W, H],
  format: "rgba8unorm",
  usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
});
const out = device.createBuffer({
  size: W * H * 4,
  usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST,
});
const t0 = performance.now();
const enc = device.createCommandEncoder();
const pass = enc.beginRenderPass({
  colorAttachments: [
    { view: tex.createView(), loadOp: "clear", storeOp: "store", clearValue: [0, 0, 1, 1] },
  ],
});
pass.setPipeline(pipeline);
pass.setBindGroup(0, bg);
pass.draw(3);
pass.end();
enc.copyTextureToBuffer({ texture: tex }, { buffer: out, bytesPerRow: W * 4 }, [W, H]);
device.queue.submit([enc.finish()]);
await out.mapAsync(GPUMapMode.READ);
const px = new Uint8Array(out.getMappedRange());
const at = (x, y) => [...px.subarray((y * W + x) * 4, (y * W + x) * 4 + 4)].join(",");
console.log(
  `readback ${(performance.now() - t0).toFixed(2)} ms; center`,
  at(32, 32),
  "corner",
  at(1, 1),
  "top-right",
  at(62, 1),
);
const ok = at(32, 32) === "255,128,64,255" && at(62, 1) === "0,0,255,255";
out.unmap();

// The paths that abort in stock wgpu-native:
const checks = {};
module.label = "renamed";
checks.setLabel = module.label === "renamed";
checks.emptyPop = await device.popErrorScope().then(
  () => "resolved",
  (e) => `rejected: ${e.name}`,
);
device.createBuffer({ size: 4, usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.STORAGE }); // validation error with no scope
const bad = device.createShaderModule({ code: "fn main( {}\n" });
const binfo = await bad.getCompilationInfo();
checks.compilationInfo = binfo.messages
  .map((m) => `${m.type} ${m.lineNum}:${m.linePos} @${m.offset}`)
  .join(";");
checks.asyncPipelineError = await device
  .createComputePipelineAsync({ layout: "auto", compute: { module: bad, entryPoint: "main" } })
  .then(
    () => "resolved",
    (e) => `rejected: ${e.name} ${e.reason}`,
  );
device.pushErrorScope("validation");
const enc2 = device.createCommandEncoder();
const p2 = enc2.beginRenderPass({
  colorAttachments: [{ view: tex.createView(), loadOp: "load", storeOp: "store" }],
});
p2.draw(3); // no pipeline -> invalid command buffer
p2.end();
const cb = enc2.finish();
device.queue.submit([cb]); // aborts in stock wgpu-native
checks.invalidSubmit = (await device.popErrorScope())?.constructor.name;
await new Promise((r) => setImmediate(r));
checks.uncaptured = uncaptured.length;
console.log(checks);
console.log(ok ? "PIXELS OK" : "PIXELS WRONG");
device.destroy();
