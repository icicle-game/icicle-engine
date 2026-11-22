import { expect, test } from "vitest";
import { browserHost } from "./host.ts";

test("without cross-origin isolation the Host has no shared memory and cannot block", () => {
  const scope = {
    crossOriginIsolated: false,
    navigator: { hardwareConcurrency: 8 },
    Worker: class {},
  };
  expect(browserHost(scope)).toEqual({
    name: "browser",
    sharedMemory: false,
    threads: true,
    canBlock: false,
    coreBudget: 8,
    spawnTaskWorker: expect.any(Function),
  });
});

test("a scope that cannot start Workers reports no threads and cannot start Task Pool Workers", () => {
  const scope = { crossOriginIsolated: true, navigator: { hardwareConcurrency: 2 } };
  const host = browserHost(scope);
  expect(host).toMatchObject({ sharedMemory: true, threads: false, canBlock: true });
  expect(host).not.toHaveProperty("spawnTaskWorker");
});

test("the Host hands out the scope's WebGPU entry point and presents to the canvas's webgpu context", () => {
  const gpu = {} as GPU;
  const context = {} as GPUCanvasContext;
  const scope = { crossOriginIsolated: true, navigator: { hardwareConcurrency: 2, gpu } };
  const canvas = { getContext: (id: string) => (id === "webgpu" ? context : null) };
  const host = browserHost(scope, canvas);
  expect(host.gpu).toBe(gpu);
  expect(host.presentationTarget).toBe(context);
  expect(browserHost(scope)).not.toHaveProperty("presentationTarget");
});
