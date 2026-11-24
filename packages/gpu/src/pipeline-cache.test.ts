import { expect, test } from "vitest";
import { createPipelineCache } from "./pipeline-cache.ts";

test("a pipeline requested after the GPU connection is gone fails, and leaves no unhandled rejection", async () => {
  // A device whose connection to the GPU process is gone: every promise it hands out rejects.
  const dropped = () => Promise.reject(new Error("Instance dropped"));
  const device = {
    pushErrorScope() {},
    popErrorScope: dropped,
    createShaderModule: () => ({ getCompilationInfo: dropped }),
    createComputePipelineAsync: dropped,
  } as unknown as GPUDevice;
  const cache = createPipelineCache(device);
  const entry = cache.compute("k", {
    shader: () => ({
      code: "@compute @workgroup_size(1) fn main() {}",
      locate: () => ({ module: "m", line: 1, column: 1 }),
    }),
    descriptor: { layout: "auto" },
  });
  await cache.ready();
  // Vitest fails the run on a rejection nothing handled; it reports one once the microtasks drain.
  await new Promise((resolve) => setTimeout(resolve, 10));

  expect(entry.status).toBe("failed");
});
