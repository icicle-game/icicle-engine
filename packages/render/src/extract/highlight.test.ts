import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  SceneId,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { highlight } from "./highlight.ts";
import { createRenderViews, RenderViews, RenderViewsPlugin } from "./views.ts";

const texture = (width: number, height: number) => ({ width, height }) as GPUTexture;

/** An App serving render.set_highlight over stand-in targets: Windows `main` and `w2`. */
async function start(withViews = true) {
  const Highlight = definePlugin({
    name: "icicle.highlight",
    requires: [RenderViewsPlugin],
    register: [highlight().method],
  });
  const app = createApp({ plugins: [InspectionPlugin, Highlight] });
  await app.start();
  if (withViews) {
    app.world.insertResource(
      RenderViews,
      createRenderViews({
        windows: new Map([
          ["main", texture(4, 2)],
          ["w2", texture(2, 2)],
        ]),
        paths: [{ id: "icicle.forwardPlus", features: [] }],
      }),
    );
  }
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("render.set_highlight rejects when the App has no RenderViews", async () => {
  const { app, client } = await start(false);
  await expect(client.call("render.set_highlight", { entities: [] })).rejects.toMatchObject({
    kind: "icicle.bad_state",
    message: "The App renders nothing: its Host has no GPU.",
  });
  await app.dispose();
});

test("render.set_highlight takes Entities by number or Scene Id, and rejects one that names no live Entity at its index", async () => {
  const { app, client } = await start();
  const crate = app.world.spawn([SceneId, "crate"]);
  await expect(
    client.call("render.set_highlight", { entities: [crate, "crate"] }),
  ).resolves.toEqual({});
  await expect(
    client.call("render.set_highlight", { entities: [crate, "crat"] }),
  ).rejects.toMatchObject({ kind: "icicle.no_entity", path: "entities[1]", candidates: ["crate"] });
  await expect(
    client.call("render.set_highlight", { entities: [crate + 1] }),
  ).rejects.toMatchObject({ kind: "icicle.no_entity", path: "entities[0]" });
  await app.dispose();
});

test("render.set_highlight takes the Windows to outline on, and rejects a Window the App does not have at its index, or anything but an array of strings", async () => {
  const { app, client } = await start();
  await expect(
    client.call("render.set_highlight", { entities: [], windows: ["w2", "main"] }),
  ).resolves.toEqual({});
  await expect(
    client.call("render.set_highlight", { entities: [], windows: ["main", "w3"] }),
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "windows[1]", candidates: ["w2"] });
  await expect(
    client.call("render.set_highlight", { entities: [], windows: ["w3"] }),
  ).rejects.toMatchObject({ kind: "icicle.unknown_name", path: "windows[0]" });
  for (const windows of ["w2", [2]]) {
    await expect(
      client.call("render.set_highlight", { entities: [], windows } as never),
    ).rejects.toMatchObject({ kind: "icicle.invalid_params" });
  }
  await app.dispose();
});
