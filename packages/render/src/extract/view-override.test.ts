import {
  createApp,
  createInspectionClient,
  GlobalTransform,
  InspectionPlugin,
  SceneId,
  serveInspection,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import type { GeometryMesh } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { MeshExtract, MeshRenderer, MeshRendererPlugin } from "./mesh-renderer.ts";
import { ViewOverridePlugin } from "./view-override.ts";

/** Mesh handle 7: a box from (0, -1, 0) to (2, 1, 0.5). */
const box: GeometryMesh = {
  vertexBase: 0,
  bounds: [1, 0, 0.25, 1.5],
  aabb: [0, -1, 0, 2, 1, 0.5],
  sections: [{ firstCluster: 0, clusterCount: 1 }],
};

test("render.bounds is the world AABB around the resident Meshes of the given Entities", async () => {
  const app = createApp({ plugins: [InspectionPlugin, MeshRendererPlugin, ViewOverridePlugin] });
  await app.start();
  const { world } = app;
  world.insertResource(MeshExtract, {
    session: undefined as never,
    instances: new InstancePool(),
    resolve: (mesh) => (mesh === 7 ? { mesh: box, materials: [0] } : undefined),
  });
  // Scaled by 2, turned 90° about +Z, moved 5 m along +X.
  const turned = world.spawn(
    [MeshRenderer, { mesh: 7 }],
    [GlobalTransform, { matrix: [0, -2, 0, 5, 2, 0, 0, 0, 0, 0, 2, 0] }],
  );
  world.spawn(
    [SceneId, "behind"],
    [MeshRenderer, { mesh: 7 }],
    [GlobalTransform, { matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -10] }],
  );
  const unloaded = world.spawn(
    [MeshRenderer, { mesh: 8 }],
    [GlobalTransform, { matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0] }],
  );
  const client = createInspectionClient(serveInspection(app));

  expect(await client.call("render.bounds", { entities: [turned] })).toEqual({
    min: [3, 0, 0],
    max: [7, 4, 1],
  });
  expect(await client.call("render.bounds", { entities: [turned, "behind", unloaded] })).toEqual({
    min: [0, -1, -10],
    max: [7, 4, 1],
  });
  expect(await client.call("render.bounds", { entities: [unloaded, world.spawn()] })).toBeNull();
  await app.dispose();
});
