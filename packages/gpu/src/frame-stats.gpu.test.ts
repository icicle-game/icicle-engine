import { expect, test, vi } from "vitest";
import { createFrameStats } from "./frame-stats.ts";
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
  const stats = createFrameStats(session, () => performance.now());

  device.pushErrorScope("validation");
  for (let i = 0; i < 3; i++) graph.render(views, stats);
  expect(await device.popErrorScope()).toBeNull();

  expect(graph.snapshot()).toEqual(untimed);
  await vi.waitFor(() => expect(stats.read()).toMatchObject({ gpuSamples: 3, inFlight: 0 }));
  const read = stats.read();
  expect(read.gpuFrameMs).toBeGreaterThanOrEqual(0);
  expect(read.completedFps).toBeGreaterThan(0);
  device.destroy();
});
