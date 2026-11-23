import { expect, test } from "vitest";
import { createNodeGpu } from "./node-gpu.ts";
import { nodeHost } from "./node-host.ts";

test("the software adapter is lavapipe", async () => {
  const adapter = await createNodeGpu({ adapter: "software" }).requestAdapter();
  expect(adapter?.info.description).toMatch(/^llvmpipe/);
});

test("a device from the Node GPU round-trips buffer data using the WebGPU usage globals", async () => {
  const adapter = await createNodeGpu({ adapter: "software" }).requestAdapter();
  if (!adapter) throw new Error("lavapipe adapter unavailable");
  const device = await adapter.requestDevice();
  const data = new Uint32Array([1, 2, 3, 4]);
  const src = device.createBuffer({
    size: data.byteLength,
    usage: GPUBufferUsage.COPY_SRC | GPUBufferUsage.COPY_DST,
  });
  const dst = device.createBuffer({
    size: data.byteLength,
    usage: GPUBufferUsage.MAP_READ | GPUBufferUsage.COPY_DST,
  });
  device.queue.writeBuffer(src, 0, data);
  const encoder = device.createCommandEncoder();
  encoder.copyBufferToBuffer(src, 0, dst, 0, data.byteLength);
  device.queue.submit([encoder.finish()]);
  await dst.mapAsync(GPUMapMode.READ);
  expect([...new Uint32Array(dst.getMappedRange())]).toEqual([1, 2, 3, 4]);
  device.destroy();
});

// Collecting a dropped Dawn instance while another one works crashes or hangs the process.
test("each adapter has one Node GPU per process, which every Node Host shares", () => {
  const gpu = createNodeGpu({ adapter: "software" });
  expect(createNodeGpu({ adapter: "software" }) === gpu).toBe(true);
  expect(nodeHost().gpu === gpu).toBe(true);
});

test("unsafe APIs expose the experimental multi-draw and resource table features, on their own Node GPU", async () => {
  const unsafe = createNodeGpu({ adapter: "software", unsafeApis: true });
  const features = async (gpu: GPU) => {
    const adapter = await gpu.requestAdapter();
    const names = ["multi-draw-indirect", "chromium-experimental-sampling-resource-table"];
    return names.filter((name) => adapter?.features.has(name));
  };

  expect(await features(unsafe)).toEqual([
    "multi-draw-indirect",
    "chromium-experimental-sampling-resource-table",
  ]);
  expect(await features(createNodeGpu({ adapter: "software" }))).toEqual([]);
  expect(createNodeGpu({ adapter: "software", unsafeApis: true }) === unsafe).toBe(true);
  expect(nodeHost({ unsafeApis: true }).gpu === unsafe).toBe(true);
});

test("the Node Host's GPU entry gives the software adapter by default", async () => {
  const adapter = await nodeHost().gpu?.requestAdapter();
  expect(adapter?.info.description).toMatch(/^llvmpipe/);
});
