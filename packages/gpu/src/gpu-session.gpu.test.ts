import { expect, test } from "vitest";
import { createGpuSession, type GpuSession } from "./gpu-session.ts";

test("lavapipe and the default Dawn adapter are T1 and keep their other features as Optional Features", async () => {
  const session = await createGpuSession(navigator.gpu);
  expect(session.tier).toBe("T1");
  expect(session.device.features.has("indirect-first-instance")).toBe(true);
  expect(session.device.features.has("timestamp-query")).toBe(true);
  session.device.destroy();
});

test("the session labels the buffers and textures it creates and counts the live ones", async () => {
  const session = await createGpuSession(navigator.gpu);
  const vertices = session.createBuffer({
    label: "vertices",
    size: 256,
    usage: GPUBufferUsage.VERTEX,
  });
  session.createBuffer({ label: "uniforms", size: 64, usage: GPUBufferUsage.UNIFORM });
  const color = session.createTexture({
    label: "scene color",
    size: [4, 4],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT,
  });
  expect([vertices.label, color.label]).toEqual(["vertices", "scene color"]);
  expect(session.stats()).toEqual({ buffers: 2, bufferBytes: 320, textures: 1 });
  vertices.destroy();
  color.destroy();
  expect(session.stats()).toEqual({ buffers: 1, bufferBytes: 64, textures: 0 });
  session.device.destroy();
});

// Instance i fills pixel column i of a 4x1 target with i + 1.
const columnShader = /* wgsl */ `
struct Out {
  @builtin(position) position: vec4f,
  @location(0) @interpolate(flat) value: u32,
}

@vertex fn vs(@builtin(vertex_index) v: u32, @builtin(instance_index) i: u32) -> Out {
  var corners = array(vec2f(0, 0), vec2f(1, 0), vec2f(0, 1), vec2f(0, 1), vec2f(1, 0), vec2f(1, 1));
  let c = corners[v];
  return Out(vec4f(-1.0 + (f32(i) + c.x) * 0.5, c.y * 2.0 - 1.0, 0.0, 1.0), i + 1u);
}

@fragment fn fs(in: Out) -> @location(0) u32 {
  return in.value;
}
`;

const drawCount = 4;
const drawStride = 16;

/** Encodes four indirect draws, draw i with firstInstance i, and reads back the 4x1 target. */
async function drawColumns(
  session: GpuSession,
  encode: (pass: GPURenderPassEncoder, indirect: GPUBuffer) => void,
): Promise<number[]> {
  const { device } = session;
  const module = device.createShaderModule({ code: columnShader });
  const pipeline = device.createRenderPipeline({
    layout: "auto",
    vertex: { module },
    fragment: { module, targets: [{ format: "r32uint" }] },
  });
  const indirect = device.createBuffer({
    size: drawCount * drawStride,
    usage: GPUBufferUsage.INDIRECT | GPUBufferUsage.COPY_DST,
  });
  const args = Array.from({ length: drawCount }, (_, i) => [6, 1, 0, i]).flat();
  device.queue.writeBuffer(indirect, 0, new Uint32Array(args));
  const target = device.createTexture({
    size: [drawCount, 1],
    format: "r32uint",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const readback = device.createBuffer({
    size: drawCount * 4,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const encoder = device.createCommandEncoder();
  const pass = encoder.beginRenderPass({
    colorAttachments: [{ view: target.createView(), loadOp: "clear", storeOp: "store" }],
  });
  pass.setPipeline(pipeline);
  encode(pass, indirect);
  pass.end();
  encoder.copyTextureToBuffer({ texture: target }, { buffer: readback }, [drawCount, 1]);
  device.queue.submit([encoder.finish()]);
  await readback.mapAsync(GPUMapMode.READ);
  return [...new Uint32Array(readback.getMappedRange())];
}

test("on T1 the multi-draw helper draws what one drawIndirect per draw does", async () => {
  const session = await createGpuSession(navigator.gpu, { tier: "T1" });
  const oneByOne = await drawColumns(session, (pass, indirect) => {
    for (let i = 0; i < drawCount; i++) pass.drawIndirect(indirect, i * drawStride);
  });
  const helper = await drawColumns(session, (pass, indirect) =>
    session.multiDrawIndirect(pass, indirect, 0, drawCount),
  );
  expect(helper).toEqual([1, 2, 3, 4]);
  expect(helper).toEqual(oneByOne);
  session.device.destroy();
});

test("a session forced to T0 skips indirect draws with a nonzero firstInstance, like T0 hardware", async () => {
  const session = await createGpuSession(navigator.gpu, { tier: "T0" });
  expect(session.tier).toBe("T0");
  expect(session.device.features.has("indirect-first-instance")).toBe(false);
  const pixels = await drawColumns(session, (pass, indirect) =>
    session.multiDrawIndirect(pass, indirect, 0, drawCount),
  );
  expect(pixels).toEqual([1, 0, 0, 0]);
  session.device.destroy();
});
