import {
  createApp,
  createInspectionClient,
  type Host,
  InspectionPlugin,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import type { RgbaImage } from "@icicle-engine/host-node";
import { RenderPlugins } from "@icicle-engine/render";
import {
  type UiColor,
  type UiNode,
  UiPlugin,
  UiRuntime,
  UiTree,
  uiHudCamera,
} from "@icicle-engine/ui";
import { expect, test } from "vitest";

const RED: UiColor = [1, 0, 0, 1];
const BLUE: UiColor = [0, 0, 1, 1];
const GREEN: UiColor = [0, 1, 0, 1];
const YELLOW: UiColor = [1, 1, 0, 1];
const MAGENTA: UiColor = [1, 0, 1, 1];

const rect = (
  key: string,
  left: number,
  top: number,
  size: number,
  color: UiColor,
  extra: Partial<UiNode> = {},
): UiNode => ({
  key,
  style: { position: "absolute", left, top, width: size, height: size, background: color },
  ...extra,
});

function rgb(image: RgbaImage, x: number, y: number): readonly number[] {
  const i = (y * image.width + x) * 4;
  return [...image.data.subarray(i, i + 3)];
}

test("UI Layers paint over the base tree in fixed order, and Portals in one layer by open order", async () => {
  const images = new Map<string, RgbaImage>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    async writeImage(path, image) {
      images.set(path, { ...image, data: new Uint8Array(image.data) });
    },
  };
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, UiPlugin],
    host,
    configure: { "icicle.render": { width: 64, height: 64 } },
  });
  await app.start();
  app.world.spawn(...uiHudCamera(), [Transform, {}]);
  const client = createInspectionClient(serveInspection(app));
  const shot = async (): Promise<RgbaImage> => {
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);
    const { path } = await client.call("render.screenshot", {});
    return images.get(path) as RgbaImage;
  };

  let laterOpen = false;
  const tree = new UiTree(
    (): UiNode => ({
      key: "root",
      style: { width: "100%", height: "100%", background: [0, 0, 0, 1] },
      children: [
        // The toast and the later overlay come first in the tree but must paint on top.
        rect("toast", 20, 20, 8, GREEN, { portal: { layer: "toast" } }),
        ...(laterOpen ? [rect("later", 44, 44, 8, MAGENTA, { portal: { layer: "overlay" } })] : []),
        {
          // A clipping island owns the overlay; the overlay still paints outside it.
          key: "island",
          style: {
            position: "absolute",
            left: 0,
            top: 0,
            width: 32,
            height: 32,
            overflow: "clip",
            background: RED,
          },
          children: [rect("menu", 16, 16, 24, BLUE, { portal: { layer: "overlay" } })],
        },
        rect("first", 40, 40, 16, YELLOW, { portal: { layer: "overlay" } }),
        // Base content after the island in the tree, under every Portal.
        rect("panel", 34, 10, 20, RED),
      ],
    }),
    64,
    64,
  );
  (app.world.resource(UiRuntime) as UiRuntime).setWindowUi("main", tree);

  const before = await shot();
  expect(rgb(before, 4, 4)).toEqual([255, 0, 0]); // island
  expect(rgb(before, 24, 24)).toEqual([0, 255, 0]); // toast over the overlay
  expect(rgb(before, 18, 18)).toEqual([0, 0, 255]); // overlay over the island
  expect(rgb(before, 36, 36)).toEqual([0, 0, 255]); // outside the island's clip
  expect(rgb(before, 36, 20)).toEqual([0, 0, 255]); // over base content later in the tree
  expect(rgb(before, 48, 48)).toEqual([255, 255, 0]);

  laterOpen = true;
  tree.invalidate();
  const after = await shot();
  // Opened after "first", so it paints above it although it comes earlier in the tree.
  expect(rgb(after, 48, 48)).toEqual([255, 0, 255]);
  expect(rgb(after, 42, 42)).toEqual([255, 255, 0]);
  await app.dispose();
});
