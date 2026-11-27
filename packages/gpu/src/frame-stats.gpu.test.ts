import { expect, test, vi } from "vitest";
import { createFrameStats, type GpuFrameProfile } from "./frame-stats.ts";
import { createGpuSession } from "./gpu-session.ts";
import { createRenderGraph, type RenderFeature } from "./render-graph.ts";

const clearAndCopy: RenderFeature = {
  id: "test.scene",
  setup(graph, view) {
    const color = graph.createTexture("color", { format: "rgba8unorm", clear: [0, 0, 1, 1] });
    graph.rasterPass("clear", { color: [color] }, () => {});
    graph.copyPass(
      "copy",
      { reads: [[color, "copy-src"]], writes: [[view.target, "copy-dst"]] },
      (encoder, resources) =>
        encoder.copyTextureToTexture(
          { texture: resources.texture(color) },
          { texture: resources.texture(view.target) },
          [view.width, view.height],
        ),
    );
  },
};

test("timed frames read back a GPU time and completions, and leave the Graph Snapshot as it is untimed", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const target = device.createTexture({
    size: [4, 4],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_DST,
  });
  const views = [{ id: "main", path: { id: "test.path", features: ["test.scene"] }, target }];
  const graph = createRenderGraph(session, { features: [clearAndCopy] });
  graph.render(views);
  const untimed = graph.snapshot();
  const stats = createFrameStats(session, () => performance.now(), {
    passTiming: () => false,
    keep() {},
  });

  device.pushErrorScope("validation");
  for (let i = 0; i < 3; i++) graph.render(views, { stats, step: i });
  expect(await device.popErrorScope()).toBeNull();

  expect(graph.snapshot()).toEqual(untimed);
  await vi.waitFor(() => expect(stats.read()).toMatchObject({ gpuSamples: 3, inFlight: 0 }));
  const read = stats.read();
  expect(read.gpuFrameMs).toBeGreaterThanOrEqual(0);
  expect(read.completedFps).toBeGreaterThan(0);
  device.destroy();
});

const computeDrawCopy: RenderFeature = {
  id: "test.passes",
  setup(graph, view) {
    const data = graph.createBuffer("data", { size: 16 });
    const color = graph.createTexture("color", { format: "rgba8unorm", clear: [0, 1, 0, 1] });
    const unused = graph.createTexture("unused", { format: "rgba8unorm", clear: [1, 0, 0, 1] });
    graph.computePass("fill", { writes: [[data, "storage"]] }, () => {});
    graph.rasterPass("unread", { color: [unused] }, () => {});
    graph.rasterPass("draw", { color: [color], reads: [[data, "storage"]] }, () => {});
    graph.copyPass(
      "copy",
      { reads: [[color, "copy-src"]], writes: [[view.target, "copy-dst"]] },
      (encoder, resources) =>
        encoder.copyTextureToTexture(
          { texture: resources.texture(color) },
          { texture: resources.texture(view.target) },
          [view.width, view.height],
        ),
    );
  },
};

test("pass timing times every raster and compute pass that runs, in Graph Snapshot order, unrounded, and leaves the Graph Snapshot as it is", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const target = device.createTexture({
    size: [4, 4],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_DST,
  });
  const views = [{ id: "main", path: { id: "test.path", features: ["test.passes"] }, target }];
  const graph = createRenderGraph(session, { features: [computeDrawCopy] });
  graph.render(views);
  const untimed = graph.snapshot();
  const kept: GpuFrameProfile[] = [];
  const stats = createFrameStats(session, () => performance.now(), {
    passTiming: () => true,
    keep: (profile) => kept.push(profile),
  });

  device.pushErrorScope("validation");
  for (let step = 0; step < 3; step++) graph.render(views, { stats, step });
  expect(await device.popErrorScope()).toBeNull();

  expect(graph.snapshot().hash).toBe(untimed.hash);
  await vi.waitFor(() => expect(kept.length).toBe(3));
  const timed = untimed.passes.filter((p) => p.kind !== "copy" && p.culled === null);
  expect(timed.map((p) => p.id)).toEqual(["main/fill", "main/draw"]);
  expect(kept.map((p) => p.step)).toEqual([0, 1, 2]);
  for (const profile of kept) {
    expect(profile.quantized).toBeUndefined();
    expect(profile.passes?.map(({ id, feature, view }) => ({ id, feature, view }))).toEqual(
      timed.map(({ id, feature, view }) => ({ id, feature, view })),
    );
    for (const pass of profile.passes ?? []) {
      expect(pass.ms).toBeGreaterThanOrEqual(0);
      expect(pass.startMs + pass.ms).toBeLessThanOrEqual(profile.ms + 0.01);
    }
  }
  device.destroy();
});

test("a frame with more passes than 4096 timestamps hold times the first ones and stays valid", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const target = device.createTexture({
    size: [4, 4],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_DST,
  });
  // Compute passes: on a software GPU each costs about half of what a raster one does.
  const many: RenderFeature = {
    id: "test.many",
    setup(graph) {
      const data = graph.createBuffer("data", { size: 16 });
      for (let k = 0; k < 2100; k++) {
        graph.computePass(`pass ${k}`, { writes: [[data, "storage"]] }, () => {});
      }
      graph.output(data);
    },
  };
  const views = [{ id: "main", path: { id: "test.path", features: ["test.many"] }, target }];
  const graph = createRenderGraph(session, { features: [many] });
  const kept: GpuFrameProfile[] = [];
  const stats = createFrameStats(session, () => performance.now(), {
    passTiming: () => true,
    keep: (profile) => kept.push(profile),
  });

  device.pushErrorScope("validation");
  // A frame whose span is over a second is not kept, and on a software GPU under load this one
  // takes that long: render it again until one is kept, each once the one before is done, as three
  // frames at most are timed at once.
  await vi.waitFor(
    async () => {
      graph.render(views, { stats, step: 0 });
      await device.queue.onSubmittedWorkDone();
      // Its timestamps are read back right after its work is done.
      await vi.waitFor(() => expect(kept.length).toBeGreaterThan(0), { timeout: 1_000 });
    },
    { timeout: 50_000 },
  );
  expect(await device.popErrorScope()).toBeNull();

  expect(graph.snapshot().passes.filter((p) => p.culled === null).length).toBe(2100);
  expect(kept[0]?.passes?.length).toBe(2047);
  device.destroy();
}, 60_000);
