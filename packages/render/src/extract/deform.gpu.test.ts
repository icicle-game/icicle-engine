import {
  type App,
  AssetSourceKind,
  type ComponentValue,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  Joint,
  MorphWeights,
  memoryAssetSource,
  SceneId,
  Skeleton,
  SkinnedMesh,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { type BakedMesh, encodeBakedMesh } from "../pools/baked-mesh.ts";
import { camera3d } from "./camera.ts";
import { ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import { MeshRenderer } from "./mesh-renderer.ts";

const identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

/** A 2 m square facing +Z around (100, 0, 0), skinned wholly to one joint, in a glowing Material. */
const square: BakedMesh = {
  bounds: new Float32Array([99, -1, 0, 101, 1, 0]),
  sections: [{ material: "icicle.material:grey.material.json", firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 4, 2]),
  clusterBounds: new Float32Array(8),
  clusterVertices: new Uint32Array([0, 1, 2, 3]),
  clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
  positions: new Float32Array([99, -1, 0, 101, -1, 0, 101, 1, 0, 99, 1, 0]),
  normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
  attributes: new Uint32Array(12),
  joints: new Uint16Array(16),
  weights: new Uint16Array([65535, 0, 0, 0, 65535, 0, 0, 0, 65535, 0, 0, 0, 65535, 0, 0, 0]),
  skin: {
    joints: ["root"],
    skeletonIndices: new Uint32Array([0]),
    inverseBindMatrices: new Float32Array(identity),
  },
};

/** The square unskinned, with a Morph Target that moves it 100 m along -X. */
const { joints: _, weights: __, skin: ___, ...unskinned } = square;
const morphed: BakedMesh = {
  ...unskinned,
  morphTargets: [{ name: "home", weight: 0 }],
  morphDeltas: {
    offsets: new Uint32Array([0, 1, 2, 3, 4]),
    targets: new Uint8Array(4),
    positions: new Float32Array(Array.from({ length: 4 }, () => [-100, 0, 0]).flat()),
    normals: new Float32Array(12),
  },
};

/**
 * An 8×8 App of forward+ with the square posed at the origin, in front of a Camera 3 m back on +Z:
 * skinned to a joint 100 m along -X, or with `morph` by its Morph Target at weight 1.
 */
async function start(morph = false) {
  const Scene = definePlugin({
    name: "acme",
    requires: [ForwardPlusPlugin],
    build(app) {
      const files = {
        "square.mesh": encodeBakedMesh(square),
        "morphed.mesh": encodeBakedMesh(morphed),
        "grey.material.json": JSON.stringify({
          shadingModel: "icicle.pbr@1",
          params: { emissiveFactor: [1, 1, 1] },
        }),
      };
      app.add(AssetSourceKind, memoryAssetSource("acme.files", files));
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
    configure: { "icicle.render": { width: 8, height: 8 } },
  });
  await app.start();
  const { world } = app;
  const skeleton = world.spawn([Skeleton]);
  world.spawn([Joint, { skeleton, index: 0 }], [Transform, { translation: [-100, 0, 0] }]);
  // Another Entity's weights come first in the Morph weight table.
  world.spawn(
    [MorphWeights, {}],
    [Transform, {}],
    [MeshRenderer, { mesh: app.assets.load("icicle.mesh:morphed.mesh") }],
  );
  const weights = Array.from({ length: 128 }, (_, i) => (i === 0 ? 1 : 0));
  const body = morph
    ? world.spawn(
        [MeshRenderer, { mesh: app.assets.load("icicle.mesh:morphed.mesh") }],
        [Transform, {}],
        [MorphWeights, { weights } as ComponentValue<typeof MorphWeights>],
        [SceneId, "body"],
      )
    : world.spawn(
        [MeshRenderer, { mesh: app.assets.load("icicle.mesh:square.mesh") }],
        [Transform, {}],
        [SkinnedMesh, { skeleton }],
        [SceneId, "body"],
      );
  world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
  const client = createInspectionClient(serveInspection(app));
  await app.assets.settled();
  app.step(1 / 60);
  return { app, body, client };
}

test("an instance whose bind pose is outside the frustum is drawn where its joints pose it", async () => {
  const { app, body, client } = await start();
  await client.call("render.ready", {});
  expect(await client.call("render.pick", { x: 4, y: 4 })).toEqual({
    entity: body,
    sceneId: "body",
  });
  await app.dispose();
});

test("an instance its Morph Targets move into the frustum is drawn there", async () => {
  const { app, body, client } = await start(true);
  await client.call("render.ready", {});
  expect(await client.call("render.pick", { x: 4, y: 4 })).toEqual({
    entity: body,
    sceneId: "body",
  });
  await app.dispose();
});

test("with two Views icicle.deform runs once a frame, and render.residency reports the exclusive region", async () => {
  const { app, client } = await start();
  app.world.spawn(...camera3d({ target: "image", image: 1 }), [Transform, {}]);
  await client.call("render.ready", {});
  app.step(1 / 60);

  const snapshot = await client.call("render.graph_snapshot", {});
  expect(snapshot.views.filter((v) => v.path === "icicle.forwardPlus")).toHaveLength(2);
  expect(snapshot.frameFeatures.filter((f) => f === "icicle.deform")).toEqual(["icicle.deform"]);
  expect(
    snapshot.passes
      .filter((p) => p.feature.startsWith("icicle.deform"))
      .map((p) => [p.id, p.culled, p.dispatches]),
  ).toEqual([
    ["frame/deform", null, 1],
    ["frame/bounds", null, 1],
  ]);
  // Both squares' 4 vertices, each with its position, normal and tangent, and Outline Normal.
  const { geometry } = await client.call("render.residency", {});
  expect(geometry.regions).toEqual({ count: 2, vertices: 8, bytes: 8 * 11 * 4 });
  await app.dispose();
});
