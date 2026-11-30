import {
  createApp,
  createHostInputQueue,
  createInspectionClient,
  type Host,
  InspectionPlugin,
  serveInspection,
} from "@icicle-engine/core";
import { RenderViews } from "@icicle-engine/render";
import { UiRuntime } from "@icicle-engine/ui";
import { expect, test } from "vitest";
import uiUpscaleGame from "../examples/ui-upscale/src/game.ts";

test("examples/ui-upscale renders native 2D HUD + 3D world UI over wgsl-fsr, rejects unavailable XeSS via HUD banner, and handles 3D panel clicks", async () => {
  const width = 640;
  const height = 360;
  const images = new Map<string, Uint8Array>();
  const hostInput = createHostInputQueue();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    input: hostInput,
    async writeImage(path, image) {
      images.set(path, new Uint8Array(image.data));
    },
  };

  const app = createApp({
    plugins: [InspectionPlugin, uiUpscaleGame],
    host,
    configure: { "icicle.render": { width, height } },
  });
  await app.start();
  await app.assets.settled();

  const client = createInspectionClient(serveInspection(app));
  app.step(1 / 60);
  await client.call("render.ready", {});
  for (let i = 0; i < 4; i++) app.step(1 / 60);

  const views = app.world.resource(RenderViews);
  const ui = app.world.resource(UiRuntime);
  const hudTree = ui?.windowSurface("main")?.tree;
  const worldTree = ui?.imageSurface(0)?.tree;
  expect(hudTree).toBeDefined();
  expect(worldTree).toBeDefined();

  const clickAt = (x: number, y: number) => {
    hostInput.push(
      {
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x,
        y,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x,
        y,
        button: 0,
        buttons: 1,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x,
        y,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
    );
  };

  // Default state: wgsl-fsr quality active, 3D renderSize downscaled while 2D HUD stays at 640x360.
  const main3d = views?.views.find(
    (v) => v.window === "main" && v.path.id === "icicle.forwardPlus",
  );
  expect(main3d?.upscaling?.backend).toBe("wgsl-fsr");
  expect(main3d?.renderSize?.[0]).toBeLessThan(width);

  const entryOf = (tree: NonNullable<typeof hudTree>, id: string) =>
    tree.paintList.find((e) => e.key === id);

  // Click the in-engine 2D HUD "XeSS" button: must NOT fall back, and must show the HUD error banner.
  if (!hudTree || !worldTree) return;
  hudTree.layout();
  const xessEntry = entryOf(hudTree, "btn-backend-xess");
  expect(xessEntry).toBeDefined();
  if (xessEntry) clickAt(xessEntry.x + xessEntry.width / 2, xessEntry.y + xessEntry.height / 2);
  app.step(1 / 60);

  // Active backend must still be wgsl-fsr (strict no-fallback), and the error banner must be visible.
  const afterXess = views?.views.find(
    (v) => v.window === "main" && v.path.id === "icicle.forwardPlus",
  );
  expect(afterXess?.upscaling?.backend).toBe("wgsl-fsr");
  hudTree.layout();
  const errEntry = entryOf(hudTree, "hud-error");
  expect(errEntry).toBeDefined();
  expect(errEntry?.node.visible).toBe(true);
  expect(errEntry?.node.text?.content).toContain("xess");

  // Click the 2D HUD "FSR1" button: switches cleanly and clears the error banner.
  const fsr1Entry = entryOf(hudTree, "btn-backend-wgsl-fsr1");
  expect(fsr1Entry).toBeDefined();
  if (fsr1Entry) clickAt(fsr1Entry.x + fsr1Entry.width / 2, fsr1Entry.y + fsr1Entry.height / 2);
  app.step(1 / 60);
  const afterFsr1 = views?.views.find(
    (v) => v.window === "main" && v.path.id === "icicle.forwardPlus",
  );
  expect(afterFsr1?.upscaling?.backend).toBe("wgsl-fsr1");
  hudTree.layout();
  expect(entryOf(hudTree, "hud-error")).toBeUndefined();

  // Click the center of the 3D world-space panel (just below the HUD topbar): increments click counter!
  clickAt(width / 2, height * 0.62);
  app.step(1 / 60);
  worldTree.layout();
  expect(entryOf(worldTree, "world-counter")?.node.text?.content).toBe("3D PANEL CLICKS: 1");

  const shot = await client.call("render.screenshot", { path: "ui-upscale.png" });
  expect(shot.likelyBlank).toBe(false);
  expect(shot.failedPipelines).toBeUndefined();

  await app.dispose();
});
