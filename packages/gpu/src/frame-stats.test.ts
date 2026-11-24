import { afterEach, expect, test, vi } from "vitest";
import { createFrameStats } from "./frame-stats.ts";
import type { GpuSession } from "./gpu-session.ts";

afterEach(() => {
  vi.unstubAllGlobals();
});

/** A device whose submitted work and timestamp reads complete when the test says, on a clock it sets. */
function fake({ timestamps = true } = {}) {
  vi.stubGlobal("GPUBufferUsage", { MAP_READ: 1, COPY_SRC: 4, COPY_DST: 8, QUERY_RESOLVE: 0x200 });
  vi.stubGlobal("GPUMapMode", { READ: 1 });
  const clock = { ms: 0 };
  const works: (() => void)[] = [];
  /** Settles the oldest pending timestamp read with a [begin, end] pair in ns, or fails it. */
  const maps: ((pair: [number, number] | Error) => void)[] = [];
  let querySets = 0;
  const passes: GPUComputePassDescriptor[] = [];
  const session = {
    device: {
      features: new Set(timestamps ? ["timestamp-query"] : []),
      createQuerySet: () => ({ querySets: ++querySets }),
      queue: { onSubmittedWorkDone: () => new Promise<void>((done) => works.push(done)) },
    },
    createBuffer() {
      const data = new BigUint64Array(2);
      return {
        mapAsync: () =>
          new Promise<void>((resolve, reject) =>
            maps.push((pair) => {
              if (pair instanceof Error) return reject(pair);
              data.set(pair.map(BigInt));
              resolve();
            }),
          ),
        getMappedRange: () => data.buffer,
        unmap() {},
      };
    },
  } as unknown as GpuSession;
  const encoder = {
    beginComputePass(descriptor: GPUComputePassDescriptor) {
      passes.push(descriptor);
      return { end() {} };
    },
    resolveQuerySet() {},
    copyBufferToBuffer() {},
  } as unknown as GPUCommandEncoder;
  const stats = createFrameStats(session, () => clock.ms);
  const frame = () => {
    stats.begin(encoder);
    stats.end(encoder);
    stats.submitted();
  };
  const settle = async (...pairs: ([number, number] | Error)[]) => {
    for (const pair of pairs) maps.shift()?.(pair);
    await new Promise((r) => setTimeout(r, 0));
  };
  const complete = async () => {
    for (const done of works.splice(0)) done();
    await new Promise((r) => setTimeout(r, 0));
  };
  return { clock, maps, passes, stats, frame, settle, complete, querySets: () => querySets };
}

test("completed frames per second cover the last second, or the time since collection began", async () => {
  const { clock, stats, frame, complete } = fake();
  frame();
  frame();
  frame();
  expect(stats.read()).toMatchObject({ windowMs: 0, completedFps: 0, inFlight: 3 });
  clock.ms = 500;
  await complete();
  expect(stats.read()).toMatchObject({ windowMs: 500, completedFps: 6, inFlight: 0 });
  clock.ms = 1400;
  expect(stats.read()).toMatchObject({ windowMs: 1000, completedFps: 3 });
  clock.ms = 1600;
  expect(stats.read()).toMatchObject({ windowMs: 1000, completedFps: 0 });
});

test("a frame not done after a second stops counting as in flight, and counts as completed once done", async () => {
  const { clock, stats, frame, complete } = fake();
  frame();
  clock.ms = 999;
  frame();
  expect(stats.read().inFlight).toBe(2);
  clock.ms = 1001;
  expect(stats.read().inFlight).toBe(1);
  await complete();
  expect(stats.read()).toMatchObject({ inFlight: 0, completedFps: 2 });
});

test("a frame is timed only while one of three slots is free; the mean keeps 0 and drops negative and over-1 s spans", async () => {
  const { stats, frame, settle, maps, passes } = fake();
  for (let i = 0; i < 4; i++) frame();
  expect(maps.length).toBe(3);
  expect(passes.length).toBe(6);
  await settle([0, 2e6], [5e6, 5e6], [9e6, 1e6]);
  frame();
  frame();
  await settle([0, 2e9], new Error("device lost"));
  frame();
  expect(maps.length).toBe(1);
  await settle([1e6, 2e6]);
  expect(stats.read()).toEqual({
    windowMs: 0,
    completedFps: 0,
    inFlight: 7,
    gpuFrameMs: 1,
    gpuSamples: 3,
  });
});

test("a frame begun but never submitted gives its slot back to the next frame", async () => {
  const { stats, frame, maps } = fake();
  const encoder = { beginComputePass: () => ({ end() {} }) } as unknown as GPUCommandEncoder;
  frame();
  frame();
  stats.begin(encoder);
  frame();
  expect(maps.length).toBe(3);
});

test("without timestamp-query no frame is timed and the GPU time says why; with it, a window of no timed frames says so", async () => {
  const unsupported = fake({ timestamps: false });
  unsupported.frame();
  expect(unsupported.querySets()).toBe(0);
  expect(unsupported.passes).toEqual([]);
  expect(unsupported.maps).toEqual([]);
  expect(unsupported.stats.read()).toEqual({
    windowMs: 0,
    completedFps: 0,
    inFlight: 1,
    gpuSamples: 0,
    gpuUnavailable: "unsupported",
  });

  const { clock, stats, frame, settle } = fake();
  frame();
  await settle([0, 1e6]);
  expect(stats.read()).toMatchObject({ gpuFrameMs: 1, gpuSamples: 1 });
  clock.ms = 1500;
  expect(stats.read()).toMatchObject({ gpuSamples: 0, gpuUnavailable: "no_samples" });
  expect(stats.read().gpuFrameMs).toBeUndefined();
});

test("ready answers whether fewer than two frames are in flight, and each ask counts toward requestedFps", async () => {
  const { clock, stats, frame, complete } = fake();
  expect(stats.read().requestedFps).toBeUndefined();
  expect(stats.ready()).toBe(true);
  frame();
  expect(stats.ready()).toBe(true);
  frame();
  expect(stats.ready()).toBe(false);
  expect(stats.ready()).toBe(false);
  clock.ms = 500;
  expect(stats.read()).toMatchObject({ requestedFps: 8, inFlight: 2 });
  await complete();
  expect(stats.ready()).toBe(true);
  clock.ms = 1600;
  expect(stats.read().requestedFps).toBeUndefined();
});

test("a frame stuck past a second no longer holds ready back", () => {
  const { clock, stats, frame } = fake();
  frame();
  frame();
  expect(stats.ready()).toBe(false);
  clock.ms = 1001;
  expect(stats.ready()).toBe(true);
});
