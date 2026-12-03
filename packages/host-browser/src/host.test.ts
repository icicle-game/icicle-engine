import { createHostInputQueue } from "@icicle-engine/core";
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

test("the Host hands out the scope's WebGPU entry point and presents to the targets it is given, by Window id", () => {
  const gpu = {} as GPU;
  const scope = { crossOriginIsolated: true, navigator: { hardwareConcurrency: 2, gpu } };
  const targets = new Map([["main", {} as GPUCanvasContext]]);
  const host = browserHost(scope, targets);
  expect(host.gpu).toBe(gpu);
  expect(host.presentationTargets).toBe(targets);
  expect(browserHost(scope)).not.toHaveProperty("presentationTargets");
});

test("the Host exposes the provided HostInput bridge when supplied", () => {
  const scope = { crossOriginIsolated: true, navigator: { hardwareConcurrency: 2 } };
  const input = createHostInputQueue();
  const host = browserHost(scope, undefined, undefined, undefined, input);
  expect(host.input).toBe(input);
  expect(browserHost(scope)).not.toHaveProperty("input");
});

test("browserHost caps coreBudget on high-core-count machines to stay within browser Worker memory limits", () => {
  const scope = {
    crossOriginIsolated: true,
    navigator: { hardwareConcurrency: 32 },
    Worker: class {},
  };
  expect(browserHost(scope).coreBudget).toBe(10);
});
