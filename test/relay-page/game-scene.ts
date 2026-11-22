import {
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  definePlugin,
  memoryAssetSource,
  type Plugin,
  Transform,
} from "@icicle-engine/core";
import {
  type BakedMesh,
  camera2d,
  camera3d,
  encodeBakedMesh,
  MeshRenderer,
  RenderPlugins,
  Sorting,
  Sprite,
} from "@icicle-engine/render";

/** A 2 m square in the XY plane facing +Z, one Cluster of two triangles, in a red PBR Material. */
const square: BakedMesh = {
  bounds: new Float32Array([-1, -1, 0, 1, 1, 0]),
  sections: [{ material: "icicle.material:red.material.json", firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 4, 2]),
  clusterBounds: new Float32Array(8),
  clusterVertices: new Uint32Array([0, 1, 2, 3]),
  clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
  positions: new Float32Array([-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0]),
  normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
  attributes: new Uint32Array(12),
};

/** The default render Plugins: a forward+ square under a 3D Camera and a green Sprite over it. */
const game: Plugin = definePlugin({
  name: "acme",
  requires: [RenderPlugins],
  build(app) {
    const files = {
      "square.mesh": encodeBakedMesh(square),
      "red.material.json": JSON.stringify({
        shadingModel: "icicle.pbr@1",
        params: { baseColorFactor: [0.8, 0.1, 0.1, 1] },
      }),
    };
    app.add(AssetSourceKind, memoryAssetSource("acme.files", files));
  },
  start({ world }) {
    const mesh = (world.resource(AssetsResource) as AssetStore).load("icicle.mesh:square.mesh");
    world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
    world.spawn([MeshRenderer, { mesh }], [Transform, {}]);
    world.spawn(...camera2d({ order: 1, clear: "none" }));
    world.spawn(
      [Sprite, { color: [0.1, 0.8, 0.2, 1], size: [0.04, 0.04] }],
      [Transform, {}],
      [Sorting, {}],
    );
  },
});
export default game;
