import { createGpuSession, createRenderGraph, type ViewFeature } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import type { CameraView } from "./camera.ts";
import { pickFeature, renderSettled } from "./capture.ts";

/** Pick IDs under a pick of x 1 to 7, y 0 to 1, as each pixel's `[id, View index, depth]`. */
const row = [
  [7, 1, 0.5],
  [7, 1, 0.5],
  [7, 1, 0.5],
  [9, 2, 0],
  [8, 1, 0.5],
  [9, 2, 0],
  [9, 2, 0],
];

test.each([
  ["rgba32uint", row],
  ["r32uint", row.map(([id]) => [id])],
] as const)(
  "a pick into %s takes each pixel from the topmost View that drew there, whatever size its Pick IDs and depth have",
  async (format, expected) => {
    const session = await createGpuSession(navigator.gpu);
    const { device } = session;
    const view = (id: string, viewport: CameraView["viewport"], ids: readonly number[]) => {
      const texture = session.createTexture({
        label: id,
        size: [ids.length, 1],
        format: "r32uint",
        usage: GPUTextureUsage.COPY_DST | GPUTextureUsage.TEXTURE_BINDING,
      });
      device.queue.writeTexture({ texture }, new Uint32Array(ids), {}, [ids.length, 1]);
      const path = { id: "test", features: [`test.${id}`] };
      const target = session.createTexture({
        label: `${id} target`,
        size: [8, 2],
        format: "rgba8unorm",
        usage: GPUTextureUsage.RENDER_ATTACHMENT,
      });
      return { id, viewport, texture, path, target } as unknown as CameraView & {
        texture: GPUTexture;
      };
    };
    // `deep` renders at a quarter of its viewport with depth, `flat` at its own size over its right half.
    const deep = view("deep", [0, 0, 8, 2], [7, 8]);
    const flat = view("flat", [4, 0, 4, 2], [9, 0, 9, 9]);
    const publish = (v: typeof deep): ViewFeature => ({
      id: `test.${v.id}`,
      publishes: ["icicle.sceneId", ...(v === deep ? ["icicle.sceneDepth"] : [])],
      setup(graph) {
        graph.publish("icicle.sceneId", graph.importTexture("ids", v.texture));
        if (v !== deep) return;
        const depth = graph.createTexture("depth", {
          format: "depth32float",
          size: [4, 1],
          clear: 0.5,
        });
        graph.rasterPass("depth", { depth }, () => {});
        graph.publish("icicle.sceneDepth", depth);
      },
    });
    // `none` writes no Pick IDs.
    const graph = createRenderGraph(session, {
      features: [publish(deep), publish(flat), pickFeature(session)],
    });
    const into = session.createTexture({
      label: "pick",
      size: [7, 2],
      format,
      usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
    });
    const pick = {
      id: "pick",
      path: {
        id: "icicle.pick",
        features: ["icicle.pick"],
        options: { pick: { rect: [1, 0, 7, 2], views: [{ ...deep, id: "none" }, deep, flat] } },
      },
      target: into,
      clear: [0, 0, 0, 0],
    };
    device.pushErrorScope("validation");
    await renderSettled(session, () => graph.render([deep, flat, pick], { advances: false }));
    const { buffer } = await session.readTexture(into);
    expect(await device.popErrorScope()).toBeNull();
    const [words, floats] = [new Uint32Array(buffer), new Float32Array(buffer)];
    const pixels = Array.from({ length: 14 }, (_, i) =>
      format === "r32uint" ? [words[i]] : [words[4 * i], words[4 * i + 1], floats[4 * i + 2]],
    );
    expect(pixels).toEqual([...expected, ...expected]);
    device.destroy();
  },
);
