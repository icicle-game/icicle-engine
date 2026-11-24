import { createApp } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { camera2d } from "./camera.ts";
import { RenderViews, RenderViewsPlugin } from "./views.ts";

const texture = (width: number, height: number) => ({ width, height }) as GPUTexture;

test("Extract refreshes the render side's Views from the Cameras each Step", async () => {
  const app = createApp({ plugins: [RenderViewsPlugin] });
  await app.start();
  const views: RenderViews = {
    targets: {
      windows: new Map([["main", texture(200, 100)]]),
      paths: [{ id: "icicle.2d", features: [] }],
    },
    views: [],
  };
  app.world.insertResource(RenderViews, views);
  const camera = app.world.spawn(...camera2d({ viewport: [0.5, 0, 0.5, 1] }));
  app.step(0);
  expect(views.views.map((v) => [v.id, v.viewport])).toEqual([
    [`camera-${camera}`, [100, 0, 100, 100]],
  ]);

  app.world.despawn(camera);
  app.step(0);
  expect(views.views).toEqual([]);
});
