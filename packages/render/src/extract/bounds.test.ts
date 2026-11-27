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
import { RenderPlugin } from "./render-plugin.ts";
import { Sprite, SpritePlugin, SpritePool } from "./sprites.ts";

/** Mesh handle 7: a box from (0, -1, 0) to (2, 1, 0.5). */
const box: GeometryMesh = {
  vertexBase: 0,
  staticVertexBase: 0,
  vertexCount: 4,
  bounds: [1, 0, 0.25, 1.5],
  aabb: [0, -1, 0, 2, 1, 0.5],
  sections: [{ firstCluster: 0, clusterCount: 1, leafClusterCount: 1 }],
};

test("render.bounds is the world AABB around the resident Meshes of the given Entities", async () => {
  const app = createApp({ plugins: [InspectionPlugin, MeshRendererPlugin, RenderPlugin] });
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

test("render.bounds is the world AABB around the quads of the given Sprites", async () => {
  const app = createApp({ plugins: [InspectionPlugin, SpritePlugin, RenderPlugin] });
  await app.start();
  const { world } = app;
  (world.resource(SpritePool) as SpritePool).textureSize = (texture) =>
    texture === 3 ? [4, 2] : [0, 0];
  // 2 m by 1 m pivoting a quarter along its top edge, scaled by 2, turned 90° about +Z, moved 5 m along +X.
  const turned = world.spawn(
    [Sprite, { size: [2, 1], anchor: [0.25, 1] }],
    [GlobalTransform, { matrix: [0, -2, 0, 5, 2, 0, 0, 0, 0, 0, 2, 0] }],
  );
  // Sized by half of its 4 m by 2 m Texture, centered on (0, 0, -1).
  world.spawn(
    [SceneId, "behind"],
    [Sprite, { texture: 3, rect: [0, 0, 0.5, 0.5] }],
    [GlobalTransform, { matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -1] }],
  );
  const client = createInspectionClient(serveInspection(app));

  expect(await client.call("render.bounds", { entities: [turned] })).toEqual({
    min: [5, -1, 0],
    max: [7, 3, 0],
  });
  expect(await client.call("render.bounds", { entities: [turned, "behind"] })).toEqual({
    min: [-1, -1, -1],
    max: [7, 3, 0],
  });
  await app.dispose();
});
