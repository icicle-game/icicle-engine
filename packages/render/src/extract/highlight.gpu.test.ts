import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  SceneId,
  serveInspection,
  Transform,
  tomlText,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { type BakedMesh, encodeBakedMesh } from "../pools/baked-mesh.ts";
import { camera3d } from "./camera.ts";
import { ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import { MeshRenderer } from "./mesh-renderer.ts";

/** A 2 m square in the XY plane facing +Z, one Cluster of two triangles. */
const square: BakedMesh = {
  bounds: new Float32Array([-1, -1, 0, 1, 1, 0]),
  sections: [{ material: "icicle.material:grey.material.toml", firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 4, 2]),
  clusterBounds: new Float32Array(8),
  clusterVertices: new Uint32Array([0, 1, 2, 3]),
  clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
  positions: new Float32Array([-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0]),
  normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
  attributes: new Uint32Array(12),
};

const size = 32;
const red = [255, 0, 0, 255];
const green = [0, 255, 0, 255];

/**
 * A forward+ App with two 1 m squares in a glowing grey Material, `crate` on the left half of the
 * window and `barrel` on the right, and a client of it whose screenshots stay in memory.
 */
async function start() {
  const shots = new Map<string, Uint8Array>();
  const Scene = definePlugin({
    name: "acme",
    requires: [ForwardPlusPlugin],
    register: [
      memoryAssetSource("acme.files", {
        "square.mesh": encodeBakedMesh(square),
        "grey.material.toml": tomlText({
          shadingModel: "icicle.pbr@1",
          params: { emissiveFactor: [0.5, 0.5, 0.5] },
        }),
      }),
    ],
  });
  const app = createApp({
    plugins: [InspectionPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async (path, image) => void shots.set(path, image.data),
    },
    configure: { "icicle.render": { width: size, height: size } },
  });
  await app.start();
  const mesh = app.assets.load("icicle.mesh:square.mesh");
  const place = (name: string, x: number) =>
    app.world.spawn(
      [MeshRenderer, { mesh }],
      [Transform, { translation: [x, 0, 0], scale: [0.5, 0.5, 0.5] }],
      [SceneId, name],
    );
  place("crate", -1.3);
  place("barrel", 1.3);
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 6] }]);
  await app.assets.settled();
  app.step(1 / 60);
  const client = createInspectionClient(serveInspection(app));
  /** How many pixels of each half of the window are exactly `color`. */
  const count = async (color: number[]) => {
    const { path } = await client.call("render.screenshot", {});
    const data = shots.get(path) as Uint8Array;
    let [left, right] = [0, 0];
    for (let i = 0; i < size * size; i++) {
      if (!color.every((c, k) => data[4 * i + k] === c)) continue;
      if ((i % size) * 2 < size) left++;
      else right++;
    }
    return [left, right];
  };
  return { app, client, count };
}

test("each Highlight layer outlines its own Entities; one in two layers takes the color of the higher order", async () => {
  const { app, client, count } = await start();
  await client.call("render.set_highlight", {
    layer: "hover",
    order: 0,
    entities: ["crate", "barrel"],
    color: [0, 1, 0, 1],
  });
  await client.call("render.set_highlight", {
    layer: "selection",
    order: 1,
    entities: ["crate"],
    color: [1, 0, 0, 1],
  });
  const [redLeft, redRight] = await count(red);
  const [greenLeft, greenRight] = await count(green);
  expect(redLeft).toBeGreaterThan(8);
  expect(greenRight).toBeGreaterThan(8);
  expect([redRight, greenLeft]).toEqual([0, 0]);

  await client.call("render.set_highlight", { layer: "selection", entities: [] });
  expect((await count(red))[0]).toBe(0);
  expect((await count(green))[0]).toBe(greenRight);
  await app.dispose();
});

test("a higher order wins whichever layer was set last", async () => {
  const { app, client, count } = await start();
  await client.call("render.set_highlight", {
    layer: "active",
    order: 2,
    entities: ["crate"],
    color: [1, 0, 0, 1],
  });
  await client.call("render.set_highlight", {
    layer: "hover",
    entities: ["crate"],
    color: [0, 1, 0, 1],
  });
  expect((await count(red))[0]).toBeGreaterThan(8);
  expect((await count(green))[0]).toBe(0);
  await app.dispose();
});
