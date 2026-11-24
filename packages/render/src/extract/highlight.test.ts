import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionMethodKind,
  InspectionPlugin,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { highlight } from "./highlight.ts";
import { RenderViews, RenderViewsPlugin } from "./views.ts";

const texture = (width: number, height: number) => ({ width, height }) as GPUTexture;

/** An App serving render.set_highlight over stand-in targets: Windows `main` and `w2`. */
async function start() {
  const Highlight = definePlugin({
    name: "icicle.highlight",
    requires: [RenderViewsPlugin],
    build: (app) => void app.add(InspectionMethodKind, highlight(() => undefined).method),
  });
  const app = createApp({ plugins: [InspectionPlugin, Highlight] });
  await app.start();
  app.world.insertResource(RenderViews, {
    targets: {
      windows: new Map([
        ["main", texture(4, 2)],
        ["w2", texture(2, 2)],
      ]),
      paths: [{ id: "icicle.forwardPlus", features: [] }],
    },
    views: [],
  });
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("render.set_highlight takes the Windows to outline on, and rejects a Window the App does not have at its index, or anything but an array of strings", async () => {
  const { app, client } = await start();
  await expect(
    client.call("render.set_highlight", { entities: [], windows: ["w2", "main"] }),
  ).resolves.toEqual({});
  await expect(
    client.call("render.set_highlight", { entities: [], windows: ["main", "w3"] }),
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "windows.1", candidates: ["w2"] });
  await expect(
    client.call("render.set_highlight", { entities: [], windows: ["w3"] }),
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "windows.0" });
  for (const windows of ["w2", [2]]) {
    await expect(
      client.call("render.set_highlight", { entities: [], windows } as never),
    ).rejects.toMatchObject({ kind: "icicle.invalid_params" });
  }
  await app.dispose();
});
