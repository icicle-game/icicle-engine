import {
  createApp,
  createInspectionClient,
  defineObjectResource,
  definePlugin,
  FramePacing,
  InspectionPlugin,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import type { GpuSession, RenderFeature } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { camera2d, camera3d } from "./camera.ts";
import { MeshRenderer } from "./mesh-renderer.ts";
import {
  defineRenderFeature,
  defineRenderFeaturesFrom,
  type RenderFeatureFactory,
  RenderFeatureKind,
} from "./render-plugin.ts";
import { RenderPlugins } from "./render-plugins.ts";
import { SceneLighting } from "./scene-lighting.ts";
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

test("Scene Lighting needs no GPU, defaults to a white sun, and stays out of the World Hash", async () => {
  const app = createApp({ plugins: [RenderPlugins] });
  await app.start();
  const { world } = app;
  expect(world.resource(SceneLighting)).toEqual({
    sunDirection: [0.4, 1, 0.3],
    sunColor: [3, 3, 3],
    sky: [0.3, 0.35, 0.4],
    ground: [0.1, 0.08, 0.06],
  });

  const before = worldHash(world);
  const dusk = {
    sunDirection: [1, 0.2, 0],
    sunColor: [2, 1, 0.5],
    sky: [0.1, 0.1, 0.3],
    ground: [0, 0, 0],
  } as const;
  world.insertResource(SceneLighting, dusk);
  expect(world.resource(SceneLighting)).toBe(dusk);
  expect(worldHash(world)).toEqual(before);
  expect(before.uncovered).not.toContain("icicle.SceneLighting");
  await app.dispose();
});

test("defineRenderFeature self-registers features with optional anchors via Plugin.register", () => {
  const first = defineRenderFeature({ id: "acme.first", setup() {} });
  const second = defineRenderFeature({ id: "acme.second", setup() {} }, { after: [first] });
  const third = defineRenderFeature(
    { id: "acme.third", create: () => ({ id: "acme.third", setup() {} }) },
    { before: [first] },
  );
  const plugin = definePlugin({ name: "acme", register: [first, second, third] });
  const app = createApp({ plugins: [plugin] });

  const entries = app.registry.entries(RenderFeatureKind);
  expect(entries.map((e) => ({ id: e.id, before: e.before, after: e.after }))).toEqual([
    { id: "acme.first", before: [], after: [] },
    { id: "acme.second", before: [], after: ["acme.first"] },
    { id: "acme.third", before: ["acme.first"], after: [] },
  ]);
});

test("defineRenderFeaturesFrom resolves each named feature from an Object Resource's features list", () => {
  const a: RenderFeature = { id: "acme.a", setup() {} };
  const b: RenderFeature = { id: "acme.b", setup() {} };
  const Holder = defineObjectResource<{ readonly features: readonly RenderFeature[] }>(
    "acme.Holder",
    { state: false },
  );
  const plugin = definePlugin({
    name: "acme",
    register: [Holder, defineRenderFeaturesFrom(Holder, ["acme.a", "acme.b"])],
  });
  const app = createApp({ plugins: [plugin] });
  app.world.insertResource(Holder, { features: [b, a] });

  const entries = app.registry.entries(RenderFeatureKind);
  expect(entries.map((e) => e.id)).toEqual(["acme.a", "acme.b"]);
  const ctx = { session: {} as GpuSession, world: app.world };
  expect(entries.map((e) => (e.value as RenderFeatureFactory).create(ctx))).toEqual([a, b]);
});
