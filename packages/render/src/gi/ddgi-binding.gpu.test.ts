import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { ddgiBindResources } from "./ddgi-binding.ts";

test("a session's GI dummies outlive another session disposed on the same shared device", async () => {
  const { device } = await createGpuSession(navigator.gpu);
  const first = await createGpuSession(device);
  const second = await createGpuSession(device);
  ddgiBindResources(first);
  const { layout, dummyGroup } = ddgiBindResources(second);
  expect(ddgiBindResources(second).dummyGroup).toBe(dummyGroup);
  first.dispose();

  const pipeline = await device.createComputePipelineAsync({
    layout: device.createPipelineLayout({ bindGroupLayouts: [layout] }),
    compute: {
      module: device.createShaderModule({ code: "@compute @workgroup_size(1) fn main() {}" }),
    },
  });
  device.pushErrorScope("validation");
  const encoder = device.createCommandEncoder();
  const pass = encoder.beginComputePass();
  pass.setPipeline(pipeline);
  pass.setBindGroup(0, dummyGroup);
  pass.dispatchWorkgroups(1);
  pass.end();
  device.queue.submit([encoder.finish()]);
  expect(await device.popErrorScope()).toBeNull();

  second.dispose();
  expect(second.stats()).toEqual({ buffers: 0, bufferBytes: 0, textures: 0 });
  device.destroy();
});
