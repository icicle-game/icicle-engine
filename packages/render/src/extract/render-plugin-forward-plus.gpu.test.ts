import {
  type App,
  createApp,
  createInspectionClient,
  definePlugin,
  type Entity,
  InspectionPlugin,
  ResourceKind,
  SceneId,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { compositeFeature } from "../features/composite.ts";
import { createForwardPlus } from "../forward-plus/forward-plus.ts";
import { pbrShadingModel } from "../forward-plus/shading-models.ts";
import { readMaterial } from "../materials/material.ts";
import { GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { camera3d } from "./camera.ts";
import { MeshExtract, type MeshExtractTarget } from "./mesh-renderer.ts";
import { RenderFeatureKind, RenderPathKind, RenderPlugin } from "./render-plugin.ts";
import { RenderViews } from "./views.ts";

/** A 2 m square in the XY plane facing +Z, one Cluster of two triangles. */
const square: MeshData = {
  bounds: new Float32Array([-1, -1, 0, 1, 1, 0]),
  sections: [{ firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 4, 2]),
  clusterBounds: new Float32Array(8),
  clusterVertices: new Uint32Array([0, 1, 2, 3]),
  clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
  positions: new Float32Array([-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0]),
  normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
  attributes: new Uint32Array(12),
};

/**
 * An 8x8 forward+ App with a PBR square named `crate` at the origin and one named `barrel` 10 m
 * along +X, both placed straight into the Instance Pool.
 */
async function start() {
  const session = await createGpuSession(navigator.gpu);
  const adapter = (await navigator.gpu.requestAdapter()) as GPUAdapter;
  // The forward+ features are built on `session`, so the App's GPU Session must share its device.
  const gpu = {
    requestAdapter: async () => ({
      features: adapter.features,
      requestDevice: async () => session.device,
    }),
  } as unknown as GPU;
  const geometry = new GeometryPool(session);
  const instances = new InstancePool();
  let app: App | undefined;
  const views = {
    get views() {
      return app?.world.resource(RenderViews)?.views ?? [];
    },
  };
  const forwardPlus = createForwardPlus({
    session,
    models: [pbrShadingModel],
    geometry,
    instances,
    textures: new TextureTable(),
    pages: new TexturePages(session, {
      renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
      bindGroup: 1,
    }),
    views,
  });
  const Scene = definePlugin({
    name: "icicle.test_forward_plus",
    requires: [RenderPlugin],
    build(app) {
      for (const feature of [...forwardPlus.features, compositeFeature(session, views)]) {
        app.add(RenderFeatureKind, feature);
      }
      app.add(RenderPathKind, forwardPlus.path).add(ResourceKind, MeshExtract);
    },
  });
  app = createApp({
    plugins: [InspectionPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu,
      writeImage: async () => {},
    },
    configure: { "icicle.render": { width: 8, height: 8 } },
  });
  await app.start();
  const { world } = app;
  instances.allocate(world.spawn(), 1);
  const mesh = geometry.add(square);
  const material = forwardPlus.materials.add(
    readMaterial({ shadingModel: "icicle.pbr@1", params: { emissiveFactor: [1, 1, 1] } }, [
      pbrShadingModel,
    ]),
  );
  const place = (name: string, x: number): Entity => {
    const entity = world.spawn([SceneId, name]);
    instances.write(instances.allocate(entity, 1), {
      world: [1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0],
      bounds: mesh.bounds,
      firstCluster: mesh.sections[0]?.firstCluster ?? 0,
      clusterCount: 1,
      material,
      flags: 0,
      deformVertexBase: mesh.vertexBase,
      staticVertexBase: mesh.vertexBase,
      instanceData: 0,
    });
    return entity;
  };
  const crate = place("crate", 0);
  const barrel = place("barrel", 10);
  world.insertResource(MeshExtract, { instances } as MeshExtractTarget);
  /** Steps twice, so the second frame draws with the pipelines the first one requested. */
  const render = async () => {
    app.step(1 / 60);
    await forwardPlus.ready();
    app.step(1 / 60);
  };
  return { app, crate, barrel, render, client: createInspectionClient(serveInspection(app)) };
}

test("render.pick on a forward+ frame returns the Entity whose Instance Pool slot the prepass wrote", async () => {
  const { app, crate, render, client } = await start();
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  await render();

  expect(await client.call("render.pick", { x: 4, y: 4 })).toEqual({
    entity: crate,
    sceneId: "crate",
  });
  expect(await client.call("render.pick", { x: 0, y: 0 })).toBeNull();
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
  expect(await client.call("render.pick", { x: 4, y: 4 })).toEqual({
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
  expect(await client.call("render.pick", { x: 4, y: 4 })).toEqual({
    entity: crate,
    sceneId: "crate",
  });
  await app.dispose();
});
