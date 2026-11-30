import {
  createGpuSession,
  createRenderGraph,
  type RenderFeature,
  rawShader,
} from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { fullscreenPass, fullscreenVertex } from "./fullscreen.ts";

const shader = rawShader(
  "test.tint",
  /* wgsl */ `
override red: f32;
@group(0) @binding(0) var<uniform> tint: vec4f;
@group(0) @binding(1) var source: texture_2d<f32>;
@group(0) @binding(2) var nearest: sampler;

@fragment fn fs(in: Fullscreen) -> @location(0) vec4f {
  return vec4f(red, in.uv, 1.0) * tint * textureSampleLevel(source, nearest, in.uv, 0.0);
}
${fullscreenVertex}`,
);

test("a full-screen pass binds its reads and samplers, and covers its viewport inside its scissor rect", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const target = device.createTexture({
    size: [4, 3],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const sampler = device.createSampler();
  const feature: RenderFeature = {
    id: "test.tint",
    setup(graph, view) {
      const source = graph.createTexture("source", {
        format: "rgba8unorm",
        size: [1, 1],
        clear: [1, 1, 0, 1],
      });
      graph.rasterPass("source", { color: [source] }, () => {});
      fullscreenPass(graph, session, {
        name: "tint",
        key: "test.tint/rgba8unorm",
        shader: () => shader,
        fragment: { targets: [{ format: "rgba8unorm" }], constants: { red: 1 } },
        color: [view.target],
        viewport: [1, 0, 2, 2],
        scissor: [1, 0, 2, 1],
        bindings: {
          0: [graph.uploadBuffer("tint", new Float32Array([1, 1, 1, 1])), "uniform"],
          1: [source, "sampled"],
          2: sampler,
        },
      });
    },
  };
  const graph = createRenderGraph(session, { features: [feature] });
  const path = { id: "test.path", features: ["test.tint"] };
  const view = { id: "main", path, target, clear: [0, 0, 1, 1] };
  graph.render([view]);
  expect(session.pipelines.entries().map(([key]) => key)).toEqual(["test.tint/rgba8unorm"]);
  await session.pipelines.ready();
  device.pushErrorScope("validation");
  graph.render([view]);
  const readback = device.createBuffer({
    size: 256 * 3,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const encoder = device.createCommandEncoder();
  encoder.copyTextureToBuffer({ texture: target }, { buffer: readback, bytesPerRow: 256 }, [4, 3]);
  device.queue.submit([encoder.finish()]);
  expect(await device.popErrorScope()).toBeNull();
  await readback.mapAsync(GPUMapMode.READ);
  const bytes = new Uint8Array(readback.getMappedRange());
  const row = (y: number) =>
    [0, 1, 2, 3].map((x) => [...bytes.subarray(256 * y + 4 * x, 256 * y + 4 * x + 4)]);
  const clear = [0, 0, 255, 255];
  // uv runs over the viewport, so its two pixels across have u 0.25 and 0.75.
  expect(row(0)).toEqual([clear, [255, 64, 0, 255], [255, 191, 0, 255], clear]);
  expect(row(1)).toEqual([clear, clear, clear, clear]);
  expect(row(2)).toEqual([clear, clear, clear, clear]);
  expect(graph.snapshot().passes.find((p) => p.kind === "raster" && p.draws > 0)).toMatchObject({
    id: "main/tint",
    draws: 1,
    accesses: [
      { resource: "main/target", usage: "attachment" },
      { resource: "main/tint", usage: "uniform", access: "read" },
      { resource: "main/source", usage: "sampled", access: "read" },
    ],
  });
  device.destroy();
});
