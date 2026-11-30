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
import { type UiNode, UiPlugin, UiRuntime, UiTree, uiHudCamera } from "@icicle-engine/ui";
import { expect, test } from "vitest";

function rgb(image: RgbaImage, x: number, y: number): readonly number[] {
  const i = (y * image.width + x) * 4;
  return [...image.data.subarray(i, i + 3)];
}

test("a scrolled list paints its rows moved and a thumb over its right edge that fades out", async () => {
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
  const shot = async (dt = 1 / 60): Promise<RgbaImage> => {
    app.step(dt);
    await client.call("render.ready", {});
    app.step(1 / 60);
    const { path } = await client.call("render.screenshot", {});
    return images.get(path) as RgbaImage;
  };

  // Ten 20 px rows, red and green in turn, in a 40 x 40 list at (8, 8): 160 px of scrolling.
  const rows: UiNode[] = Array.from({ length: 10 }, (_, i) => ({
    key: i,
    style: { height: 20, background: i % 2 === 0 ? [1, 0, 0, 1] : [0, 1, 0, 1] },
  }));
  const tree = new UiTree(
    {
      style: { width: "100%", height: "100%", background: [0, 0, 0, 1], padding: 8 },
      children: [
        {
          key: "list",
          style: {
            width: 40,
            height: 40,
            flexDirection: "column",
            overflow: "scroll",
            scrollbarColor: [1, 1, 1, 1],
          },
          children: rows,
        },
      ],
    },
    64,
    64,
  );
  (app.world.resource(UiRuntime) as UiRuntime).setWindowUi("main", tree);

  const still = await shot();
  expect(rgb(still, 20, 44)).toEqual([0, 255, 0]); // row 1
  expect(rgb(still, 44, 29)).toEqual([0, 255, 0]); // no bar before anything scrolled

  tree.scrollTo("root/list", 0, 90);
  const scrolled = await shot();
  expect(rgb(scrolled, 20, 12)).toEqual([255, 0, 0]); // row 4
  expect(rgb(scrolled, 20, 28)).toEqual([0, 255, 0]); // row 5
  expect(rgb(scrolled, 20, 44)).toEqual([255, 0, 0]); // row 6
  // Track 36 px from y 10, thumb 20 px placed 90 / 160 of the 16 px travel down: y 19 to 39.
  expect(rgb(scrolled, 44, 29)).toEqual([255, 255, 255]);
  expect(rgb(scrolled, 44, 20)).toEqual([255, 255, 255]);
  expect(rgb(scrolled, 44, 14)).toEqual([255, 0, 0]); // the track shows the rows under it
  expect(rgb(scrolled, 44, 42)).toEqual([255, 0, 0]);
  expect(rgb(scrolled, 40, 29)).toEqual([0, 255, 0]); // left of the 4 px thumb
  expect(rgb(scrolled, 52, 29)).toEqual([0, 0, 0]); // outside the list

  const later = await shot(1.5);
  expect(rgb(later, 44, 29)).toEqual([0, 255, 0]);
  await app.dispose();
});
