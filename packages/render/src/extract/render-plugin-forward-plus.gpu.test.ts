import {
  type App,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  ResourceKind,
  SceneId,
  serveInspection,
  Transform,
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

test("render.pick on a forward+ frame returns the Entity whose Instance Pool slot the prepass wrote", async () => {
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
    host: { sharedMemory: false, threads: false, canBlock: false, coreBudget: 1, gpu },
    configure: { "icicle.render": { width: 8, height: 8 } },
  });
  await app.start();
  const { world } = app;
  world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  const crate = world.spawn([SceneId, "crate"]);
  instances.allocate(world.spawn(), 1);
  const slot = instances.allocate(crate, 1);
  const mesh = geometry.add(square);
  instances.write(slot, {
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
    bounds: mesh.bounds,
    firstCluster: mesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    material: forwardPlus.materials.add(
      readMaterial({ shadingModel: "icicle.pbr@1" }, [pbrShadingModel]),
    ),
    flags: 0,
    deformVertexBase: mesh.vertexBase,
    staticVertexBase: mesh.vertexBase,
    instanceData: 0,
  });
  world.insertResource(MeshExtract, { instances } as MeshExtractTarget);
  app.step(1 / 60);
  await forwardPlus.ready();
  app.step(1 / 60);

  const client = createInspectionClient(serveInspection(app));
  expect(await client.call("render.pick", { x: 4, y: 4 })).toEqual({
    entity: crate,
    sceneId: "crate",
  });
  expect(await client.call("render.pick", { x: 0, y: 0 })).toBeNull();
  await app.dispose();
});
