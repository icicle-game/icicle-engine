import { expect, test } from "vitest";
import { createPipelineCache, rawShader } from "./pipeline-cache.ts";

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
    shader: () => rawShader("m", "@compute @workgroup_size(1) fn main() {}"),
    descriptor: { layout: "auto" },
  });
  await cache.ready();
  // Vitest fails the run on a rejection nothing handled; it reports one once the microtasks drain.
  await new Promise((resolve) => setTimeout(resolve, 10));

  expect(entry.status).toBe("failed");
});

test("a raw shader locates an offset by its 1-based line and column in the code", () => {
  const { code, locate } = rawShader("acme.grid", "ab\ncd\nef");
  expect(code).toBe("ab\ncd\nef");
  expect([0, 1, 3, 7].map(locate)).toEqual([
    { module: "acme.grid", line: 1, column: 1 },
    { module: "acme.grid", line: 1, column: 2 },
    { module: "acme.grid", line: 2, column: 1 },
    { module: "acme.grid", line: 3, column: 2 },
  ]);
});

test("a compiler error with no source line keeps its message without fabricating a location", async () => {
  const device = {
    pushErrorScope() {},
    popErrorScope: async () => null,
    createShaderModule: () => ({
      getCompilationInfo: async () => ({
        messages: [
          {
            type: "error",
            message: "Uses operations forbidden at this stage",
            lineNum: 0,
            linePos: 0,
            offset: 0,
            length: 0,
          },
        ],
      }),
    }),
    createComputePipelineAsync: async () => {
      throw new Error("should not reach pipeline creation");
    },
  } as unknown as GPUDevice;
  const cache = createPipelineCache(device);
  const entry = cache.compute("k", {
    shader: () => rawShader("acme::solve", "@compute @workgroup_size(1) fn main() {}"),
    descriptor: { layout: "auto" },
  });
  await cache.ready();

  expect(entry.status).toBe("failed");
  expect(entry.diagnostics).toEqual([{ message: "Uses operations forbidden at this stage" }]);
});

test("a compiler error at line 1 offset 0 still locates to line 1 column 1", async () => {
  const device = {
    pushErrorScope() {},
    popErrorScope: async () => null,
    createShaderModule: () => ({
      getCompilationInfo: async () => ({
        messages: [
          {
            type: "error",
            message: "Expected token",
            lineNum: 1,
            linePos: 1,
            offset: 0,
            length: 1,
          },
        ],
      }),
    }),
    createComputePipelineAsync: async () => {
      throw new Error("should not reach pipeline creation");
    },
  } as unknown as GPUDevice;
  const cache = createPipelineCache(device);
  const entry = cache.compute("k", {
    shader: () => rawShader("acme::solve", "bad"),
    descriptor: { layout: "auto" },
  });
  await cache.ready();

  expect(entry.status).toBe("failed");
  expect(entry.diagnostics).toEqual([
    { message: "Expected token", module: "acme::solve", line: 1, column: 1 },
  ]);
});
