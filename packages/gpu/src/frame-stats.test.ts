import { afterEach, expect, test, vi } from "vitest";
import { createFrameStats, createFrameWindow, type GpuFrameProfile } from "./frame-stats.ts";
import type { GpuSession } from "./gpu-session.ts";
import { createRenderGraph, type RenderFeature, type View } from "./render-graph.ts";

afterEach(() => {
  vi.unstubAllGlobals();
});

test("completed frames per second cover the last second, or the time since collection began", () => {
  let ms = 0;
  const window = createFrameWindow(() => ms);
  const done = [window.submitted(), window.submitted(), window.submitted()];
  expect(window.read()).toMatchObject({ sampleMs: 0, completedFps: 0, inFlight: 3 });
  ms = 500;
  for (const finish of done) finish(true);
  expect(window.read()).toMatchObject({ sampleMs: 500, completedFps: 6, inFlight: 0 });
  ms = 1400;
  expect(window.read()).toMatchObject({ sampleMs: 1000, completedFps: 3 });
  ms = 1600;
  expect(window.read()).toMatchObject({ sampleMs: 1000, completedFps: 0 });
});

test("a frame not done after a second stops counting as in flight, and counts as completed once done", () => {
  let ms = 0;
  const window = createFrameWindow(() => ms);
  const first = window.submitted();
  ms = 999;
  const second = window.submitted();
  expect(window.read().inFlight).toBe(2);
  ms = 1001;
  expect(window.read().inFlight).toBe(1);
  first(true);
  second(true);
  expect(window.read()).toMatchObject({ inFlight: 0, completedFps: 2 });
});

test("gpuFrameMs averages samples in the last second, keeps 0, drops negative and over-1 s spans, and reports why it is absent", () => {
  let ms = 0;
  const unsupported = createFrameWindow(() => ms, false);
  expect(unsupported.read()).toEqual({
    sampleMs: 0,
    completedFps: 0,
    inFlight: 0,
    gpuSamples: 0,
    gpuUnavailable: "unsupported",
  });

  const window = createFrameWindow(() => ms);
  expect(window.recordGpuTime(2)).toBe(true);
  expect(window.recordGpuTime(0)).toBe(true);
  expect(window.recordGpuTime(-1)).toBe(false);
  expect(window.recordGpuTime(2000)).toBe(false);
  expect(window.recordGpuTime(1)).toBe(true);
  expect(window.read()).toMatchObject({ gpuFrameMs: 1, gpuSamples: 3 });
  expect(window.read().gpuUnavailable).toBeUndefined();
  ms = 1500;
  expect(window.read()).toMatchObject({ gpuSamples: 0, gpuUnavailable: "no_samples" });
  expect(window.read().gpuFrameMs).toBeUndefined();
});

test("ready answers whether fewer than two frames are in flight, and each ask counts toward requestedFps", () => {
  let ms = 0;
  const window = createFrameWindow(() => ms);
  expect(window.read().requestedFps).toBeUndefined();
  expect(window.ready()).toBe(true);
  const first = window.submitted();
  expect(window.ready()).toBe(true);
  const second = window.submitted();
  expect(window.ready()).toBe(false);
  expect(window.ready()).toBe(false);
  ms = 500;
  expect(window.read()).toMatchObject({ requestedFps: 8, inFlight: 2 });
  first(true);
  second(false);
  expect(window.ready()).toBe(true);
  expect(window.read()).toMatchObject({ inFlight: 0, completedFps: 2 });
  ms = 1600;
  expect(window.read().requestedFps).toBeUndefined();
});

test("a frame stuck past a second no longer holds ready back", () => {
  let ms = 0;
  const window = createFrameWindow(() => ms);
  window.submitted();
  window.submitted();
  expect(window.ready()).toBe(false);
  ms = 1001;
  expect(window.ready()).toBe(true);
});

test("sliding window trims entries at or before the 1 s cutoff while keeping newer ones", () => {
  let ms = 0;
  const window = createFrameWindow(() => ms);
  window.ready();
  window.submitted()(true);
  window.recordGpuTime(4);
  ms = 250;
  window.ready();
  window.submitted()(true);
  window.recordGpuTime(8);
  ms = 1000;
  expect(window.read()).toMatchObject({
    sampleMs: 1000,
    completedFps: 1,
    requestedFps: 1,
    gpuSamples: 1,
    gpuFrameMs: 8,
  });
});

/** A minimal RenderGraph + FrameStats harness whose GPU timestamp reads settle on demand. */
function timedGraph({
  timestamps = true,
  passTiming = false,
  passCount = 0,
  onPass,
  timestampPeriod,
}: {
  timestamps?: boolean;
  /** Nanoseconds per timestamp tick, as a queue that offers it reports; absent like a browser's. */
  timestampPeriod?: number;
  passTiming?: boolean;
  passCount?: number;
  onPass?: (index: number) => void;
} = {}) {
  vi.stubGlobal("GPUBufferUsage", { MAP_READ: 1, COPY_SRC: 4, COPY_DST: 8, QUERY_RESOLVE: 0x200 });
  vi.stubGlobal("GPUMapMode", { READ: 1 });
  const clock = { ms: 0 };
  const works: (() => void)[] = [];
  const maps: ((stamps: number[] | Error) => void)[] = [];
  const querySets: { count: number; destroyed: boolean }[] = [];
  const buffers: { size: number; destroyed: boolean }[] = [];
  const resolves: [first: number, count: number][] = [];
  const computePasses: GPUComputePassDescriptor[] = [];
  const kept: GpuFrameProfile[] = [];
  const encoder = {
    beginRenderPass: () => ({ end() {} }),
    beginComputePass(descriptor: GPUComputePassDescriptor) {
      computePasses.push(descriptor);
      return { end() {} };
    },
    resolveQuerySet(_: GPUQuerySet, first: number, count: number) {
      resolves.push([first, count]);
    },
    copyBufferToBuffer() {},
    finish: () => ({}),
  };
  const session = {
    tier: "T1",
    generation: 1,
    pipelines: { entries: () => [] },
    device: {
      features: new Set(timestamps ? ["timestamp-query"] : []),
      createCommandEncoder: () => encoder,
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
      queue: {
        submit() {},
        onSubmittedWorkDone: () => new Promise<void>((done) => works.push(done)),
        ...(timestampPeriod === undefined ? {} : { timestampPeriod }),
      },
    },
    createBuffer({ size }: GPUBufferDescriptor) {
      const data = new BigUint64Array(Math.ceil(size / 8));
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
        getMappedRange: (offset = 0, length = size - offset) =>
          data.buffer.slice(offset, offset + length),
        unmap() {},
      };
      buffers.push(buffer);
      return buffer;
    },
  } as unknown as GpuSession;

  const feature: RenderFeature = {
    id: "test.feature",
    setup(graph) {
      if (passCount === 0) return;
      const buf = graph.createBuffer("data", { size: 16 });
      for (let k = 0; k < passCount; k++) {
        graph.computePass(`p${k}`, { writes: [[buf, "storage"]] }, () => onPass?.(k));
      }
      graph.output(buf);
    },
  };
  const target = {
    format: "rgba8unorm",
    width: 4,
    height: 4,
    usage: 0x10,
    createView: () => ({}),
  } as unknown as GPUTexture;
  const views: View[] = [
    { id: "main", path: { id: "test.path", features: ["test.feature"] }, target },
  ];
  const graph = createRenderGraph(session, { features: [feature] });
  const stats = createFrameStats(session, () => clock.ms, {
    passTiming: () => passTiming,
    keep: (profile) => kept.push(profile),
  });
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
    graph,
    views,
    stats,
    maps,
    resolves,
    computePasses,
    querySets,
    buffers,
    kept,
    settle,
    complete,
  };
}

test("at most three in-flight frames are timed at once; readback errors release their slot", async () => {
  const { graph, views, stats, maps, computePasses, settle } = timedGraph();
  for (let step = 0; step < 4; step++) graph.render(views, { stats, step });
  expect(maps.length).toBe(3);
  expect(computePasses.length).toBe(6);
  await settle([0, 2e6], [5e6, 5e6], [9e6, 1e6]);
  graph.render(views, { stats, step: 4 });
  graph.render(views, { stats, step: 5 });
  await settle([0, 2e9], new Error("device lost"));
  graph.render(views, { stats, step: 6 });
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

test("when a pass throws during render, its timestamp slot is released immediately and no frame is counted in flight", () => {
  let fail = false;
  const { graph, views, stats, maps } = timedGraph({
    passCount: 1,
    onPass() {
      if (fail) throw new Error("boom");
    },
  });
  graph.render(views, { stats, step: 0 });
  graph.render(views, { stats, step: 1 });
  fail = true;
  expect(() => graph.render(views, { stats, step: 2 })).toThrow("boom");
  expect(stats.read().inFlight).toBe(2);
  fail = false;
  graph.render(views, { stats, step: 3 });
  expect(maps.length).toBe(3);
  expect(stats.read().inFlight).toBe(3);
});

test("without timestamp-query no frame is timed and read reports unsupported", () => {
  const { graph, views, stats, querySets, computePasses, maps } = timedGraph({ timestamps: false });
  graph.render(views, { stats, step: 0 });
  expect(querySets).toEqual([]);
  expect(computePasses).toEqual([]);
  expect(maps).toEqual([]);
  expect(stats.read()).toEqual({
    sampleMs: 0,
    completedFps: 0,
    inFlight: 1,
    gpuSamples: 0,
    gpuUnavailable: "unsupported",
  });
});

test("omitting step records Frame Stats without keeping a GPU Frame Profile or timing passes", async () => {
  const { graph, views, stats, kept, resolves, settle, complete } = timedGraph({
    passTiming: true,
    passCount: 2,
  });
  graph.render(views, { stats });
  expect(resolves).toEqual([[0, 2]]);
  await settle([1e6, 4e6]);
  await complete();
  expect(kept).toEqual([]);
  expect(stats.read()).toMatchObject({ inFlight: 0, gpuFrameMs: 3, gpuSamples: 1 });
});

test("each timed frame is kept once, after its read, with the Step number it rendered; untimed passes while pass timing is off", async () => {
  const { graph, views, stats, settle, kept, querySets, resolves, computePasses } = timedGraph({
    passCount: 2,
  });
  graph.render(views, { stats, step: 7 });
  expect(querySets.map((q) => q.count)).toEqual([2, 2, 2]);
  expect(
    computePasses.filter((p) => p.label?.startsWith("main/")).map((p) => p.timestampWrites),
  ).toEqual([undefined, undefined]);
  expect(resolves).toEqual([[0, 2]]);
  expect(kept).toEqual([]);
  await settle([1e6, 4e6]);
  expect(kept).toEqual([{ step: 7, ms: 3 }]);
  await settle();
  expect(kept.length).toBe(1);
});

test("with pass timing on, a slot grows to a power of two that fits its passes and each pass reads back from the frame's start", async () => {
  const { graph, views, stats, settle, kept, querySets, buffers, resolves, computePasses } =
    timedGraph({ passTiming: true, passCount: 4 });
  graph.render(views, { stats, step: 3 });
  expect(querySets.map((q) => [q.count, q.destroyed])).toEqual([
    [2, true],
    [2, false],
    [2, false],
    [16, false],
  ]);
  expect(buffers.filter((b) => b.destroyed).length).toBe(2);
  const grown = querySets[3];
  const writes = computePasses
    .filter((p) => p.label?.startsWith("main/"))
    .map((p) => p.timestampWrites);
  expect(writes).toEqual([
    { querySet: grown, beginningOfPassWriteIndex: 2, endOfPassWriteIndex: 3 },
    { querySet: grown, beginningOfPassWriteIndex: 4, endOfPassWriteIndex: 5 },
    { querySet: grown, beginningOfPassWriteIndex: 6, endOfPassWriteIndex: 7 },
    { querySet: grown, beginningOfPassWriteIndex: 8, endOfPassWriteIndex: 9 },
  ]);
  expect(resolves).toEqual([[0, 10]]);
  // Pass p1 ends before it begins, so it is left out.
  await settle([1e6, 9e6, 2e6, 3e6, 5e6, 4e6, 6e6, 8.5e6, 8.6e6, 8.8e6]);
  expect(kept).toEqual([
    {
      step: 3,
      ms: 8,
      passes: [
        { id: "main/p0", feature: "test.feature", view: "main", startMs: 1, ms: 1 },
        { id: "main/p2", feature: "test.feature", view: "main", startMs: 5, ms: 2.5 },
        { id: "main/p3", feature: "test.feature", view: "main", startMs: 7.6, ms: 0.2 },
      ],
    },
  ]);
});

test("passes past 4096 timestamps are not timed", () => {
  const { graph, views, stats, querySets, computePasses } = timedGraph({
    passTiming: true,
    passCount: 2050,
  });
  graph.render(views, { stats, step: 0 });
  expect(querySets.at(-1)?.count).toBe(4096);
  const writes = computePasses
    .filter((p) => p.label?.startsWith("main/"))
    .map((p) => p.timestampWrites);
  expect(writes[2046]).toMatchObject({
    beginningOfPassWriteIndex: 4094,
    endOfPassWriteIndex: 4095,
  });
  expect(writes[2047]).toBeUndefined();
});

test("a frame whose span is negative or over a second is not kept", async () => {
  const { graph, views, stats, settle, kept } = timedGraph();
  graph.render(views, { stats, step: 1 });
  graph.render(views, { stats, step: 2 });
  graph.render(views, { stats, step: 3 });
  await settle([5e6, 1e6], [0, 2e9], [0, 1e6]);
  expect(kept).toEqual([{ step: 3, ms: 1 }]);
});

test("a frame is quantized when every timestamp it read has its low 16 bits zero", async () => {
  const { graph, views, stats, settle, kept } = timedGraph();
  graph.render(views, { stats, step: 1 });
  graph.render(views, { stats, step: 2 });
  await settle([0x10000, 0x30000], [0x10000, 0x30001]);
  expect(kept.map((p) => p.quantized)).toEqual([true, undefined]);
});

test("timestamps are ticks of the queue's timestampPeriod in ns, while quantization reads the raw ticks", async () => {
  const { graph, views, stats, settle, kept } = timedGraph({
    timestampPeriod: 2.5,
    passTiming: true,
    passCount: 1,
  });
  graph.render(views, { stats, step: 1 });
  await settle([0x10000, 0x10000 + 4e5, 0x10000 + 2e5, 0x10000 + 3e5]);
  expect(kept).toEqual([
    {
      step: 1,
      ms: 1,
      passes: [{ id: "main/p0", feature: "test.feature", view: "main", startMs: 0.5, ms: 0.25 }],
    },
  ]);
  expect(stats.read().gpuFrameMs).toBe(1);

  graph.render(views, { stats, step: 2 });
  await settle([0x10000, 0x30000, 0x20000, 0x20000]);
  expect(kept[1]).toMatchObject({ step: 2, ms: 0.32768, quantized: true });
});
