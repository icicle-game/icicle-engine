import { createApp } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { camera2d, camera3d } from "./camera.ts";
import { createRenderViews, RenderViews, RenderViewsPlugin } from "./views.ts";

const texture = (width: number, height: number) => ({ width, height }) as GPUTexture;

const pose = {
  transform: { translation: [0, 0, 5], rotation: [0, 0, 0, 1] },
  projection: { kind: "perspective" as const, near: 0.1, far: 100 },
};

test("Extract refreshes the render side's Views from the Cameras each Step", async () => {
  const app = createApp({ plugins: [RenderViewsPlugin] });
  await app.start();
  const views = createRenderViews({
    windows: new Map([["main", texture(200, 100)]]),
    paths: [{ id: "icicle.2d", features: [] }],
  });
  app.world.insertResource(RenderViews, views);
  const camera = app.world.spawn(...camera2d({ viewport: [0.5, 0, 0.5, 1] }));
  app.step(0);
  expect(views.views.map((v) => [v.id, v.viewport])).toEqual([
    [`camera-${camera}`, [100, 0, 100, 100]],
  ]);
  expect(views.isOverridden(`camera-${camera}`)).toBe(false);

  app.world.despawn(camera);
  app.step(0);
  expect(views.views).toEqual([]);
  await app.dispose();
});

test("removeWindow clears a Window's override, mode, grid, and views completely without affecting other Windows", async () => {
  const app = createApp({ plugins: [RenderViewsPlugin] });
  await app.start();
  const views = createRenderViews({
    windows: new Map([
      ["main", texture(4, 2)],
      ["b", texture(2, 2)],
    ]),
    paths: [{ id: "icicle.forwardPlus", features: [] }],
  });
  app.world.insertResource(RenderViews, views);
  const main = app.world.spawn(...camera3d());
  app.step(0);

  views.setMode("main", "normals");
  views.setGrid("main", { plane: "xz" });
  views.setMode("b", "depth");
  views.setOverride("b", pose);
  views.setGrid("b", { plane: "xy", cell: 2, subdivisions: 4 });

  expect(views.hasOverride("b")).toBe(true);
  expect(views.isOverridden("view-override:b")).toBe(true);
  expect(views.isOverridden(`camera-${main}`)).toBe(false);
  expect(views.modeOf("view-override:b")).toBe("depth");
  expect(views.modes.get("view-override:b")).toBe("depth");
  expect(views.grids.get("b")).toEqual({ plane: "xy", cell: 2, subdivisions: 4 });

  views.removeWindow("b");

  expect(views.hasOverride("b")).toBe(false);
  expect(views.isOverridden("view-override:b")).toBe(false);
  expect(views.views.map((v) => v.id)).toEqual([`camera-${main}`]);
  expect(views.modes.has("view-override:b")).toBe(false);
  expect(views.modeOf("view-override:b")).toBe("lit");
  expect(views.grids.has("b")).toBe(false);
  expect(views.modeOf(`camera-${main}`)).toBe("normals");
  expect(views.grids.get("main")).toEqual({ plane: "xz", cell: 1, subdivisions: 10 });

  // Setting a new override on the same Window id starts lit (its old mode setting was cleared).
  views.setOverride("b", pose);
  expect(views.modeOf("view-override:b")).toBe("lit");
  expect(views.modes.has("view-override:b")).toBe(false);
  await app.dispose();
});
