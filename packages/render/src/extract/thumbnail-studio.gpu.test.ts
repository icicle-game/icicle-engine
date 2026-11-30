import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  tomlText,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import type { Rgba } from "./preview.ts";

test("the transparent pixels around a white Material's Thumbnail are white, so its edge filters without a dark fringe", async () => {
  const written = new Map<string, Rgba>();
  const Files = definePlugin({
    name: "acme",
    requires: [ForwardPlusPlugin],
    register: [
      memoryAssetSource("acme.files", {
        "white.material.toml": tomlText({
          shadingModel: "icicle.pbr@1",
          params: { baseColorFactor: [1, 1, 1, 1], emissiveFactor: [8, 8, 8] },
        }),
      }),
    ],
  });
  const app = createApp({
    plugins: [InspectionPlugin, Files],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async (path, image) => void written.set(path as string, image),
    },
  });
  await app.start();
  const ref = "icicle.material:white.material.toml";
  app.assets.load(ref);
  await app.assets.settled();
  app.step(1 / 60);
  const client = createInspectionClient(serveInspection(app));
  const { path } = await client.call("render.thumbnail", { ref, size: 64 });
  const { data } = written.get(path as string) as Rgba;

  // A UI that samples it bilinearly mixes an edge pixel with its transparent neighbour, so the
  // neighbour carries the edge's color, not black.
  const alpha = (x: number, y: number) =>
    x < 0 || y < 0 || x >= 64 || y >= 64 ? 0 : data[4 * (64 * y + x) + 3];
  const beside: number[] = [];
  for (let y = 0; y < 64; y++) {
    for (let x = 0; x < 64; x++) {
      if (
        alpha(x, y) !== 0 ||
        ![alpha(x - 1, y), alpha(x + 1, y), alpha(x, y - 1), alpha(x, y + 1)].includes(255)
      )
        continue;
      const at = 4 * (64 * y + x);
      beside.push(Math.min(data[at] as number, data[at + 1] as number, data[at + 2] as number));
    }
  }
  expect(beside.length).toBeGreaterThan(0);
  expect(Math.min(...beside)).toBeGreaterThan(224);
  await app.dispose();
});
