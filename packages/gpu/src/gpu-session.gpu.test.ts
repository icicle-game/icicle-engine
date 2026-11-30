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

const readable = GPUTextureUsage.COPY_DST | GPUTextureUsage.COPY_SRC;

test.each([
  ["r8unorm", 1],
  ["rg16float", 4],
  ["rgba8unorm-srgb", 4],
  ["bgra8unorm", 4],
  ["r32uint", 4],
  ["rgba16float", 8],
  ["rgba32uint", 16],
] as const)(
  "readTexture reads a region of a %s texture top row first and without row padding, %i bytes a texel",
  async (format, texel) => {
    const session = await createGpuSession(navigator.gpu);
    const texture = session.createTexture({ label: "t", size: [5, 3], format, usage: readable });
    // Every byte of texel (x, y) is 10 y + x.
    const bytes = Uint8Array.from({ length: 15 * texel }, (_, i) => {
      const at = Math.floor(i / texel);
      return 10 * Math.floor(at / 5) + (at % 5);
    });
    session.device.queue.writeTexture({ texture }, bytes, { bytesPerRow: 5 * texel }, [5, 3]);
    const region = await session.readTexture(texture, [2, 1, 3, 2]);
    const texels = [12, 13, 14, 22, 23, 24];
    expect([...region]).toEqual(texels.flatMap((v) => Array(texel).fill(v)));
    expect(new Uint8Array(region.buffer)).toEqual(region);
    expect(await session.readTexture(texture)).toEqual(bytes);
    expect(session.stats().buffers).toBe(0);
    session.device.destroy();
  },
);

test("readTexture refuses a format it knows no texel size of", async () => {
  const session = await createGpuSession(navigator.gpu);
  const texture = session.createTexture({
    label: "depth",
    size: [1, 1],
    format: "depth24plus",
    usage: readable,
  });
  await expect(session.readTexture(texture)).rejects.toThrow(
    'Texture "depth" cannot be read back: no texel size is known for format depth24plus.',
  );
  session.device.destroy();
});

/** A session and a 16-byte buffer of the words 1 to 4. */
async function words(lostError?: () => Error) {
  const session = await createGpuSession(navigator.gpu, lostError && { lostError });
  const buffer = session.createBuffer({
    label: "words",
    size: 16,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
  });
  session.device.queue.writeBuffer(buffer, 0, new Uint32Array([1, 2, 3, 4]));
  return { session, buffer };
}

test("readBuffer reads a range of a buffer, all of it by default", async () => {
  const { session, buffer } = await words();
  expect([...new Uint32Array(await session.readBuffer(buffer))]).toEqual([1, 2, 3, 4]);
  expect([...new Uint32Array(await session.readBuffer(buffer, 4, 8))]).toEqual([2, 3]);
  expect(session.stats()).toMatchObject({ buffers: 1, bufferBytes: 16 });
  session.device.destroy();
});

test("a read the device is lost under fails with the session's lost error and keeps no buffer", async () => {
  const { session, buffer } = await words(() => new Error("gone for now"));
  const texture = session.createTexture({
    label: "t",
    size: [1, 1],
    format: "rgba8unorm",
    usage: readable,
  });
  const during = [session.readBuffer(buffer), session.readTexture(texture)];
  session.device.destroy();
  const reads = await Promise.allSettled([...during, session.readBuffer(buffer)]);
  for (const read of reads) {
    expect(read).toMatchObject({ status: "rejected", reason: { message: "gone for now" } });
  }
  expect(session.stats().buffers).toBe(1);
});

test("a read that fails on a live device fails with its own error and keeps no buffer", async () => {
  const { session, buffer } = await words(() => new Error("gone for now"));
  session.device.pushErrorScope("validation");
  await expect(session.readBuffer(buffer, 0, 3)).rejects.toMatchObject({ name: "OperationError" });
  expect(await session.device.popErrorScope()).not.toBeNull();
  expect(session.stats().buffers).toBe(1);
  session.device.destroy();
});
