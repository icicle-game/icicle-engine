import {
  createApp,
  createInspectionClient,
  FramePacing,
  InspectionPlugin,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { camera2d, camera3d } from "./camera.ts";
import { MeshRenderer } from "./mesh-renderer.ts";
import { RenderPlugins } from "./render-plugins.ts";
import { Sorting, Sprite } from "./sprites.ts";

test("without a GPU on the Host, an App of the default render Plugins steps and renders nothing", async () => {
  const app = createApp({ plugins: [InspectionPlugin, RenderPlugins] });
  await app.start();
  const { world } = app;
  world.spawn(...camera3d());
  world.spawn(...camera2d());
  world.spawn([MeshRenderer, {}], [Transform, {}]);
  world.spawn([Sprite, {}], [Transform, {}], [Sorting, {}]);
  app.step(1 / 60);

  const client = createInspectionClient(serveInspection(app));
  await expect(client.call("render.screenshot", {})).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
  await expect(client.call("render.frame_stats")).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
  await expect(client.call("render.gpu_profiles", {})).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
  await expect(client.call("render.set_pass_timing", { enabled: true })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
  const { methods } = await client.call("rpc.discover");
  expect(methods.map((m) => m.name)).toEqual(
    expect.arrayContaining(["render.gpu_profiles", "render.set_pass_timing"]),
  );
  expect(world.resource(FramePacing)).toBeUndefined();
  await app.dispose();
});
