import { fileURLToPath } from "node:url";
import {
  createApp,
  createInspectionClient,
  type Host,
  InspectionPlugin,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import type { RgbaImage } from "@icicle-engine/host-node";
import { Renderer, RenderPlugins } from "@icicle-engine/render";
import { type UiNode, UiPlugin, UiRuntime, UiTree, uiHudCamera } from "@icicle-engine/ui";

export const golden = (name: string): string =>
  fileURLToPath(new URL(`golden/${name}.png`, import.meta.url));

/** Renders `root` as the window HUD of a `width` x `height` device-pixel window at UI scale `s`. */
export async function shoot(
  root: (device: GPUDevice) => UiNode,
  width: number,
  height: number,
  s: number,
): Promise<RgbaImage> {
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
    configure: { "icicle.render": { width, height } },
  });
  await app.start();
  app.world.spawn(...uiHudCamera(), [Transform, {}]);
  const { device } = (app.world.resource(Renderer) as Renderer).session;
  (app.world.resource(UiRuntime) as UiRuntime).setWindowUi(
    "main",
    new UiTree(root(device), width / s, height / s, s),
  );
  const client = createInspectionClient(serveInspection(app));
  app.step(1 / 60);
  await client.call("render.ready", {});
  app.step(1 / 60);
  const { path } = await client.call("render.screenshot", {});
  await app.dispose();
  return images.get(path) as RgbaImage;
}
