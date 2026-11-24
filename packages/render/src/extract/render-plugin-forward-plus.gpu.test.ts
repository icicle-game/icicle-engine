import {
  type App,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  type Entity,
  f32,
  InspectionPlugin,
  memoryAssetSource,
  SceneId,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { defineShadingModel, ShadingModelKind } from "../materials/shading-model.ts";
import { type BakedMesh, encodeBakedMesh } from "../pools/baked-mesh.ts";
import { sphere } from "../test/forward-plus-scene.ts";
import { camera3d } from "./camera.ts";
import { ForwardPlus, ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import { MeshRenderer } from "./mesh-renderer.ts";
import { ToonPlugin } from "./toon-plugin.ts";

/** A 2 m square in the XY plane facing +Z, one Cluster of two triangles, in a glowing PBR Material. */
const square: BakedMesh = {
  bounds: new Float32Array([-1, -1, 0, 1, 1, 0]),
  sections: [{ material: "icicle.material:grey.material.json", firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 4, 2]),
  clusterBounds: new Float32Array(8),
  clusterVertices: new Uint32Array([0, 1, 2, 3]),
  clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
  positions: new Float32Array([-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0]),
  normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
  attributes: new Uint32Array(12),
};

/** A third-party Shading Model whose `surface` returns the wrong type, so it never compiles. */
const broken = defineShadingModel({
  id: "acme.broken",
  version: 1,
  shader: {
    library: {
      name: "acme",
      edition: "2026_pre",
      modules: {
        "./broken.wesl": `
import acme_broken_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { color: vec3f }
fn surface(p: Params, i: SurfaceInput) -> Surface { return vec3f(p.level); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return s.color; }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(lit, 1.0); }
`,
      },
    },
    module: "acme::broken",
  },
  schema: { level: f32 },
});

/**
 * A `size`-pixel square App of forward+ with MeshRenderers of the square: `crate` at the origin and
 * `barrel` 10 m along +X. It also reads a Material of the broken Shading Model.
 */
async function start(size = 8) {
  const Scene = definePlugin({
    name: "acme",
    requires: [ForwardPlusPlugin],
    build(app) {
      const files = {
        "square.mesh": encodeBakedMesh(square),
        "grey.material.json": JSON.stringify({
          shadingModel: "icicle.pbr@1",
          params: { emissiveFactor: [1, 1, 1] },
        }),
        "broken.material.json": JSON.stringify({ shadingModel: "acme.broken@1" }),
      };
      app
        .add(AssetSourceKind, memoryAssetSource("acme.files", files))
        .add(ShadingModelKind, broken);
    },
  });
  const app: App = createApp({
    plugins: [InspectionPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async () => {},
    },
    configure: { "icicle.render": { width: size, height: size } },
  });
  await app.start();
  const { world } = app;
  const mesh = app.assets.load("icicle.mesh:square.mesh");
  const place = (name: string, x: number): Entity =>
    world.spawn([MeshRenderer, { mesh }], [Transform, { translation: [x, 0, 0] }], [SceneId, name]);
  const crate = place("crate", 0);
  const barrel = place("barrel", 10);
  const client = createInspectionClient(serveInspection(app));
  /** Steps once the Assets load; the App then stays paused. */
  const render = async () => {
    await app.assets.settled();
    app.step(1 / 60);
  };
  return { app, mesh, crate, barrel, render, client };
}

test("render.pick on a forward+ frame returns the Entity whose Instance Pool slot the prepass wrote", async () => {
  const { app, crate, render, client } = await start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();

  expect(await client.call("render.pick", { x: 4, y: 4 })).toMatchObject({
    entity: crate,
    sceneId: "crate",
  });
  expect(await client.call("render.pick", { x: 0, y: 0 })).toBeNull();
  await app.dispose();
});

/** Each square laid flat at y = 0 facing up, 1 m across, seen from 2 m up and 5 m back on +Z. */
async function flat() {
  const scene = await start(9);
  const { world } = scene.app;
  const down = Math.atan2(2, 5);
  const level: [number, number, number, number] = [-Math.SQRT1_2, 0, 0, Math.SQRT1_2];
  for (const [e, x] of [
    [scene.crate, 0],
    [scene.barrel, 10],
  ] as const) {
    world.insert(e, Transform, { translation: [x, 0, 0], rotation: level, scale: [0.5, 0.5, 0.5] });
  }
  const looking = (
    x: number,
  ): { translation: [number, number, number]; rotation: [number, number, number, number] } => ({
    translation: [x, 2, 5],
    rotation: [-Math.sin(down / 2), 0, 0, Math.cos(down / 2)],
  });
  return { ...scene, looking };
}

test("render.pick on a forward+ frame also returns the world-space point of the surface hit", async () => {
  const { app, crate, render, client, looking } = await flat();
  app.world.spawn(...camera3d(), [Transform, looking(0)]);
  await render();

  const hit = await client.call("render.pick", { x: 4, y: 4 });
  expect(hit).toMatchObject({ entity: crate, sceneId: "crate" });
  expect(Math.hypot(...(hit?.point ?? [1, 1, 1]))).toBeLessThan(0.05);
  expect(await client.call("render.pick", { x: 0, y: 0 })).toBeNull();
  await app.dispose();
});

test("render.pick with window or view takes the point from that View", async () => {
  const { app, barrel, render, client, looking } = await flat();
  app.world.spawn(...camera3d(), [Transform, looking(0)]);
  await client.call("render.add_window", { window: "side" });
  await client.call("render.set_view_override", {
    window: "side",
    override: {
      transform: looking(10),
      projection: { kind: "perspective", fovY: Math.PI / 4, near: 0.1, far: 100 },
    },
  });
  await render();
  const { views } = await client.call("render.view_info", {});
  const side = views.find((v) => v.window === "side");

  for (const params of [{ window: "side" }, { view: side?.id }]) {
    const hit = await client.call("render.pick", { x: 4, y: 4, ...params });
    expect(hit).toMatchObject({ entity: barrel, sceneId: "barrel" });
    const [x = 0, y = 0, z = 0] = hit?.point ?? [];
    expect(Math.hypot(x - 10, y, z)).toBeLessThan(0.05);
  }
  await app.dispose();
});

test("after render.set_view_override, screenshot and pick see the overridden View while the World Hash holds", async () => {
  const { app, barrel, render, client } = await start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();
  const hash = worldHash(app.world).hash;
  const before = await client.call("render.screenshot", {});

  await client.call("render.set_view_override", {
    override: {
      transform: { translation: [10, 0, 6], rotation: [0, 0, 0, 1] },
      projection: { kind: "perspective", fovY: Math.PI / 4, near: 0.1, far: 100 },
    },
  });

  // From twice as far, the barrel fills less of the frame than the crate did.
  const after = await client.call("render.screenshot", {});
  expect([before.likelyBlank, after.likelyBlank]).toEqual([false, false]);
  expect(after.pixelHash).not.toBe(before.pixelHash);
  expect(await client.call("render.pick", { x: 4, y: 4 })).toMatchObject({
    entity: barrel,
    sceneId: "barrel",
  });
  expect(worldHash(app.world).hash).toBe(hash);
  await app.dispose();
});

test("with no Camera, render.set_view_override renders a View of the default 3D Render Path", async () => {
  const { app, crate, render, client } = await start();
  await client.call("render.set_view_override", {
    override: {
      transform: { translation: [0, 0, 3], rotation: [0, 0, 0, 1] },
      projection: { kind: "perspective", near: 0.1, far: 100 },
    },
  });
  await render();

  expect((await client.call("render.view_info", {})).views).toMatchObject([
    { camera: null, target: "window", path: "icicle.forwardPlus", viewport: [0, 0, 8, 8] },
  ]);
  expect(await client.call("render.pick", { x: 4, y: 4 })).toMatchObject({
    entity: crate,
    sceneId: "crate",
  });
  await app.dispose();
});

test("render.graph_snapshot counts each Draw Bucket's draws and says why a Shading Model's pipeline failed", async () => {
  const { app, mesh, render, client } = await start();
  const material = app.assets.load("icicle.material:broken.material.json");
  app.world.spawn([MeshRenderer, { mesh, material }], [Transform, { translation: [0.5, 0, -1] }]);
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();
  // The Graph Snapshot counts the Step's own draws, so that Step runs once its pipelines are ready.
  await client.call("render.ready");
  app.step(1 / 60);

  const { passes, pipelines } = await client.call("render.graph_snapshot");
  const buckets = (feature: string) => passes.find((p) => p.feature === feature)?.drawBuckets;
  expect(buckets("icicle.prepass")).toEqual({ "icicle.prepass/icicle.positionOnly/opaque": 1 });
  // A failed opaque Draw Bucket still draws, in the error color.
  expect(buckets("icicle.opaque")).toEqual({
    "icicle.opaque/icicle.pbr/opaque": 1,
    "icicle.opaque/acme.broken/opaque": 1,
  });
  const [key, state] =
    Object.entries(pipelines).find(([k]) => k.startsWith("icicle.opaque/acme.broken/")) ?? [];
  expect(key).toMatch(/^icicle\.opaque\/acme\.broken\/opaque\/T\d$/);
  expect(state).toEqual({
    status: "failed",
    diagnostics: [expect.objectContaining({ module: "acme::broken", line: 5 })],
  });
  expect(pipelines[key?.replace("acme.broken", "icicle.pbr") ?? ""]).toEqual({ status: "ready" });
  await app.dispose();
});

test("render.screenshot of a paused frame whose pipeline fails still returns, naming the pipeline and why it failed", async () => {
  const { app, mesh, render, client } = await start();
  const material = app.assets.load("icicle.material:broken.material.json");
  app.world.spawn([MeshRenderer, { mesh, material }], [Transform, { translation: [0.5, 0, -1] }]);
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();

  const { failedPipelines, likelyBlank } = await client.call("render.screenshot", {});
  expect(likelyBlank).toBe(false);
  const entries = Object.entries(failedPipelines ?? {});
  expect(entries).toEqual([
    [
      expect.stringMatching(/^icicle\.opaque\/acme\.broken\/opaque\/T\d$/),
      [expect.objectContaining({ module: "acme::broken", line: 5 })],
    ],
  ]);
  await app.dispose();
});

test("render.screenshot names no failed pipeline when none failed", async () => {
  const { app, render, client } = await start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();

  expect(await client.call("render.screenshot", {})).not.toHaveProperty("failedPipelines");
  await app.dispose();
});

test("forward+ time, what icicle::frame::time returns, is icicle.Time's elapsed at each Step's frame", async () => {
  const { app } = await start();
  app.step(0.25);
  app.step(0.5);
  expect(app.world.resource(ForwardPlus)?.time).toBe(0.75);
  await app.dispose();
});

test("render.pick on an outline pixel returns the outlined Entity", async () => {
  const Scene = definePlugin({
    name: "acme",
    requires: [ForwardPlusPlugin, ToonPlugin],
    build(app) {
      const files = {
        "ball.mesh": encodeBakedMesh({
          ...sphere,
          sections: [
            { material: "icicle.material:inked.material.json", firstCluster: 0, clusterCount: 1 },
          ],
        }),
        "inked.material.json": JSON.stringify({
          shadingModel: "icicle.toon@1",
          params: { outlineWidthMode: "screenCoordinates", outlineWidthFactor: 0.1 },
        }),
      };
      app.add(AssetSourceKind, memoryAssetSource("acme.files", files));
    },
  });
  const app = createApp({
    plugins: [InspectionPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
    },
    configure: { "icicle.render": { width: 32, height: 32 } },
  });
  await app.start();
  // A sphere 13 pixels across with an outline 3 pixels wide around it.
  const ball = app.world.spawn(
    [MeshRenderer, { mesh: app.assets.load("icicle.mesh:ball.mesh") }],
    [Transform, { scale: [0.5, 0.5, 0.5] }],
    [SceneId, "ball"],
  );
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  const client = createInspectionClient(serveInspection(app));
  await app.assets.settled();
  app.step(1 / 60);

  expect(await client.call("render.pick", { x: 24, y: 16 })).toMatchObject({
    entity: ball,
    sceneId: "ball",
  });
  expect(await client.call("render.pick", { x: 28, y: 16 })).toBeNull();
  await app.dispose();
});
