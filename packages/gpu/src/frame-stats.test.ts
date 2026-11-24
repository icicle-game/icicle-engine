import { afterEach, expect, test, vi } from "vitest";
import { createFrameStats, type GpuFrameProfile } from "./frame-stats.ts";
import type { GpuSession } from "./gpu-session.ts";

afterEach(() => {
  vi.unstubAllGlobals();
});

/** A device whose submitted work and timestamp reads complete when the test says, on a clock it sets. */
function fake({ timestamps = true, passTiming = false } = {}) {
  vi.stubGlobal("GPUBufferUsage", { MAP_READ: 1, COPY_SRC: 4, COPY_DST: 8, QUERY_RESOLVE: 0x200 });
  vi.stubGlobal("GPUMapMode", { READ: 1 });
  const clock = { ms: 0 };
  const timing = { on: passTiming };
  const works: (() => void)[] = [];
  /** Settles the oldest pending timestamp read with the slot's timestamps in ns, or fails it. */
  const maps: ((stamps: number[] | Error) => void)[] = [];
  const querySets: { count: number; destroyed: boolean }[] = [];
  const buffers: { size: number; destroyed: boolean }[] = [];
  const resolves: [first: number, count: number][] = [];
  const passes: GPUComputePassDescriptor[] = [];
  const kept: GpuFrameProfile[] = [];
  const session = {
    device: {
      features: new Set(timestamps ? ["timestamp-query"] : []),
      createQuerySet({ count }: GPUQuerySetDescriptor) {
        const set = {
          count,
          destroyed: false,
          destroy() {
            set.destroyed = true;
          },
        };
        querySets.push(set);
        return set;
      },
      queue: { onSubmittedWorkDone: () => new Promise<void>((done) => works.push(done)) },
    },
    createBuffer({ size }: GPUBufferDescriptor) {
      const data = new BigUint64Array(size / 8);
      const buffer = {
        size,
        destroyed: false,
        destroy() {
          buffer.destroyed = true;
        },
        mapAsync: () =>
          new Promise<void>((resolve, reject) =>
            maps.push((stamps) => {
              if (stamps instanceof Error) return reject(stamps);
              data.fill(0n).set(stamps.map(BigInt));
              resolve();
            }),
          ),
        getMappedRange: (offset = 0, bytes = size - offset) =>
          data.buffer.slice(offset, offset + bytes),
        unmap() {},
      };
      buffers.push(buffer);
      return buffer;
    },
  } as unknown as GpuSession;
  const encoder = {
    beginComputePass(descriptor: GPUComputePassDescriptor) {
      passes.push(descriptor);
      return { end() {} };
    },
    resolveQuerySet(_: GPUQuerySet, first: number, count: number) {
      resolves.push([first, count]);
    },
    copyBufferToBuffer() {},
  } as unknown as GPUCommandEncoder;
  const stats = createFrameStats(session, () => clock.ms, {
    passTiming: () => timing.on,
    keep: (profile) => kept.push(profile),
  });
  const frame = (step = 0) => {
    const f = stats.frame(step);
    f.begin(encoder, 0);
    f.end(encoder);
    f.submitted();
  };
  const settle = async (...reads: (number[] | Error)[]) => {
    for (const read of reads) maps.shift()?.(read);
    await new Promise((r) => setTimeout(r, 0));
  };
  const complete = async () => {
    for (const done of works.splice(0)) done();
    await new Promise((r) => setTimeout(r, 0));
  };
  return {
    clock,
    timing,
    maps,
    passes,
    resolves,
    stats,
    encoder,
    frame,
    settle,
    complete,
    kept,
    querySets,
    buffers,
  };
}

const info = (id: string) => ({ id, feature: "test.feature", view: "main" });

test("completed frames per second cover the last second, or the time since collection began", async () => {
  const { clock, stats, frame, complete } = fake();
  frame();
  frame();
  frame();
  expect(stats.read()).toMatchObject({ sampleMs: 0, completedFps: 0, inFlight: 3 });
  clock.ms = 500;
  await complete();
  expect(stats.read()).toMatchObject({ sampleMs: 500, completedFps: 6, inFlight: 0 });
  clock.ms = 1400;
  expect(stats.read()).toMatchObject({ sampleMs: 1000, completedFps: 3 });
  clock.ms = 1600;
  expect(stats.read()).toMatchObject({ sampleMs: 1000, completedFps: 0 });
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
    sampleMs: 0,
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
  stats.frame(2).begin(encoder, 0);
  frame();
  expect(maps.length).toBe(3);
});

test("without timestamp-query no frame is timed and the GPU time says why; with it, a window of no timed frames says so", async () => {
  const unsupported = fake({ timestamps: false });
  unsupported.frame();
  expect(unsupported.querySets).toEqual([]);
  expect(unsupported.passes).toEqual([]);
  expect(unsupported.maps).toEqual([]);
  expect(unsupported.stats.read()).toEqual({
    sampleMs: 0,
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

test("each timed frame is kept once, after its read, with the Step number it rendered; untimed passes while pass timing is off", async () => {
  const { stats, encoder, settle, kept, querySets, resolves } = fake();
  const frame = stats.frame(7);
  frame.begin(encoder, 2);
  expect(frame.pass(info("main/a"))).toBeUndefined();
  frame.end(encoder);
  frame.submitted();
  expect(querySets.map((q) => q.count)).toEqual([2, 2, 2]);
  expect(resolves).toEqual([[0, 2]]);
  expect(kept).toEqual([]);
  await settle([1e6, 4e6]);
  expect(kept).toEqual([{ step: 7, ms: 3 }]);
  await settle();
  expect(kept.length).toBe(1);
});

test("with pass timing on, a slot grows to a power of two that fits its passes and each pass reads back from the frame's start", async () => {
  const { stats, encoder, settle, kept, querySets, buffers, resolves } = fake({ passTiming: true });
  const frame = stats.frame(3);
  frame.begin(encoder, 4);
  expect(querySets.map((q) => [q.count, q.destroyed])).toEqual([
    [2, true],
    [2, false],
    [2, false],
    [16, false],
  ]);
  expect(buffers.filter((b) => b.destroyed).length).toBe(2);
  const grown = querySets[3];
  const passes = ["main/a", "main/b", "main/c", "main/d"].map((id) => frame.pass(info(id)));
  expect(passes).toEqual([
    { querySet: grown, beginningOfPassWriteIndex: 2, endOfPassWriteIndex: 3 },
    { querySet: grown, beginningOfPassWriteIndex: 4, endOfPassWriteIndex: 5 },
    { querySet: grown, beginningOfPassWriteIndex: 6, endOfPassWriteIndex: 7 },
    { querySet: grown, beginningOfPassWriteIndex: 8, endOfPassWriteIndex: 9 },
  ]);
  frame.end(encoder);
  frame.submitted();
  expect(resolves).toEqual([[0, 10]]);
  // Pass b ends before it begins, so it is left out.
  await settle([1e6, 9e6, 2e6, 3e6, 5e6, 4e6, 6e6, 8.5e6, 8.6e6, 8.8e6]);
  expect(kept).toEqual([
    {
      step: 3,
      ms: 8,
      passes: [
        { id: "main/a", feature: "test.feature", view: "main", startMs: 1, ms: 1 },
        { id: "main/c", feature: "test.feature", view: "main", startMs: 5, ms: 2.5 },
        { id: "main/d", feature: "test.feature", view: "main", startMs: 7.6, ms: 0.2 },
      ],
    },
  ]);
});

test("passes past 4096 timestamps are not timed", () => {
  const { stats, encoder, querySets } = fake({ passTiming: true });
  const frame = stats.frame(0);
  frame.begin(encoder, 3000);
  expect(querySets.at(-1)?.count).toBe(4096);
  const writes = Array.from({ length: 3000 }, (_, k) => frame.pass(info(`main/${k}`)));
  expect(writes[2046]).toMatchObject({
    beginningOfPassWriteIndex: 4094,
    endOfPassWriteIndex: 4095,
  });
  expect(writes[2047]).toBeUndefined();
});

test("a frame whose span is negative or over a second is not kept", async () => {
  const { frame, settle, kept } = fake();
  frame(1);
  frame(2);
  frame(3);
  await settle([5e6, 1e6], [0, 2e9], [0, 1e6]);
  expect(kept).toEqual([{ step: 3, ms: 1 }]);
});

test("a frame is quantized when every timestamp it read has its low 16 bits zero", async () => {
  const { frame, settle, kept } = fake();
  frame(1);
  frame(2);
  await settle([0x10000, 0x30000], [0x10000, 0x30001]);
  expect(kept.map((p) => p.quantized)).toEqual([true, undefined]);
});
