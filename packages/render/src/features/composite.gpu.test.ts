import { createGpuSession, createRenderGraph, type RenderFeature } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import type { CameraView } from "../extract/camera.ts";
import { compositeFeature } from "./composite.ts";

/** A View of the whole target or of a part of it, as Extract would list it. */
const view = (
  id: string,
  target: GPUTexture,
  viewport: CameraView["viewport"],
  sceneColor: GPUColor,
): CameraView & { sceneColor: GPUColor } => ({
  id,
  path: { id: "test.path", features: ["test.scene", "icicle.tonemap"] },
  target,
  camera: 0,
  order: 0,
  viewport,
  clearColor: undefined,
  layers: 1,
  projection: [],
  transform: [],
  sceneColor,
});

test("each View tonemaps its scene color and composites it over the target inside its viewport", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const target = device.createTexture({
    size: [4, 2],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  // Linear, premultiplied scene colors: red past 1, then half-transparent green on the right half.
  const views = [
    view("a", target, [0, 0, 4, 2], { r: 2, g: 0, b: 0, a: 1 }),
    view("b", target, [2, 0, 2, 2], { r: 0, g: 0.5, b: 0, a: 0.5 }),
  ];
  const scene: RenderFeature = {
    id: "test.scene",
    publishes: ["icicle.sceneColor"],
    setup(graph, context) {
      const v = views.find((x) => x.id === context.id) as (typeof views)[number];
      const color = graph.createTexture("color", {
        format: "rgba16float",
        size: [v.viewport[2], v.viewport[3]],
        clear: v.sceneColor,
      });
      graph.rasterPass("scene", { color: [color] }, () => {});
      graph.publish("icicle.sceneColor", color);
    },
  };
  const graph = createRenderGraph(session, {
    features: [scene, compositeFeature(session, { views })],
  });
  graph.render(views);
  await session.pipelines.ready();
  device.pushErrorScope("validation");
  graph.render(views);

  const readback = device.createBuffer({
    size: 256 * 2,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const encoder = device.createCommandEncoder();
  encoder.copyTextureToBuffer({ texture: target }, { buffer: readback, bytesPerRow: 256 }, [4, 2]);
  device.queue.submit([encoder.finish()]);
  expect(await device.popErrorScope()).toBeNull();
  await readback.mapAsync(GPUMapMode.READ);
  const bytes = new Uint8Array(readback.getMappedRange());
  const pixels = [0, 1].flatMap((row) => [...bytes.subarray(row * 256, row * 256 + 16)]);
  readback.unmap();
  // Red clamps to 1. Linear 0.5 green encodes to sRGB 188 and covers half of the red under it.
  const left = [255, 0, 0, 255];
  const right = [128, 188, 0, 255];
  const expected = [left, left, right, right, left, left, right, right].flat();
  pixels.forEach((value, i) => {
    expect(Math.abs(value - (expected[i] as number))).toBeLessThanOrEqual(1);
  });
  expect(graph.snapshot().passes.map((p) => [p.id, p.draws])).toEqual([
    ["a/scene", 0],
    ["a/composite", 1],
    ["b/scene", 0],
    ["b/composite", 1],
  ]);
  device.destroy();
});
