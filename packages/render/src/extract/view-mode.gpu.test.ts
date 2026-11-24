import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { camera3d } from "./camera.ts";
import { RenderPlugins } from "./render-plugins.ts";
import type { ViewMode } from "./view-mode.ts";

async function start() {
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
    },
    configure: { "icicle.render": { width: 8, height: 8 } },
  });
  await app.start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  app.step(1 / 60);
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("render.set_view_mode changes the View's mode and the frame's passes but not the World", async () => {
  const { app, client } = await start();
  /** The next frame's passes by feature, after setting `mode`. */
  const passes = async (mode: ViewMode) => {
    const hash = worldHash(app.world).hash;
    await client.call("render.set_view_mode", { mode });
    expect(worldHash(app.world).hash).toBe(hash);
    app.step(1 / 60);
    const { views } = await client.call("render.view_info", {});
    expect(views.map((v) => v.mode)).toEqual([mode]);
    const snapshot = await client.call("render.graph_snapshot", {});
    return { hash: snapshot.hash, passes: snapshot.passes.map((p) => [p.feature, p.id]) };
  };
  const lit = await passes("lit");
  // Unlit and Lighting Only branch inside the shaders the lit frame already runs.
  expect(await passes("unlit")).toEqual(lit);
  expect(await passes("lighting")).toEqual(lit);
  const normals = await passes("normals");
  const view = lit.passes[0]?.[1]?.split("/")[0];
  expect(normals.passes.filter(([feature]) => feature === "icicle.debug_view")).toEqual([
    ["icicle.debug_view", `${view}/debugViewParams`],
    ["icicle.debug_view", `${view}/debugView`],
  ]);
  expect(normals.hash).not.toBe(lit.hash);
  // Wireframe draws its edges before the Hull Outline, which it leaves out; Lit Wireframe keeps it.
  const ids = async (mode: ViewMode) =>
    (await passes(mode)).passes.map(([, id]) => id?.split("/")[1]);
  const shaded = ["prepass", "opaque", "wireframe", "outline"];
  expect((await ids("litWireframe")).filter((id) => shaded.includes(id ?? ""))).toEqual(shaded);
  expect(await ids("wireframe")).toEqual(
    (await ids("litWireframe")).filter((id) => id !== "outline"),
  );
  expect(await ids("lit")).toEqual((await ids("litWireframe")).filter((id) => id !== "wireframe"));
  await app.dispose();
});
