import {
  type App,
  AssetSourceKind,
  type ComponentValue,
  createApp,
  createInspectionClient,
  definePlugin,
  encodeAnimationClip,
  InspectionPlugin,
  Joint,
  MorphWeights,
  memoryAssetSource,
  SceneId,
  Skeleton,
  SkinnedMesh,
  serveInspection,
  Transform,
  targetId,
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

/** A Morph Target that moves the square 100 m along -X. */
const home = {
  morphTargets: [{ name: "home", weight: 0 }],
  morphDeltas: {
    offsets: new Uint32Array([0, 1, 2, 3, 4]),
    targets: new Uint8Array(4),
    positions: new Float32Array(Array.from({ length: 4 }, () => [-100, 0, 0]).flat()),
    normals: new Float32Array(12),
  },
};

/** The square unskinned, with the Morph Target. */
const { joints: _, weights: __, skin: ___, ...unskinned } = square;
const morphed: BakedMesh = { ...unskinned, ...home };

/** The square both skinned and with the Morph Target. */
const both: BakedMesh = { ...square, ...home };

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
        "both.mesh": encodeBakedMesh(both),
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
  return { app, body, client, skeleton };
}

test("an instance whose bind pose is outside the frustum is drawn where its joints pose it", async () => {
  const { app, body, client } = await start();
  await client.call("render.ready", {});
  expect(await client.call("render.pick", { x: 4, y: 4 })).toMatchObject({
    entity: body,
    sceneId: "body",
  });
  await app.dispose();
});

test("an instance its Morph Targets move into the frustum is drawn there", async () => {
  const { app, body, client } = await start(true);
  await client.call("render.ready", {});
  expect(await client.call("render.pick", { x: 4, y: 4 })).toMatchObject({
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

/** Steps a frame and reports what draws at the middle of the main View and how many exclusive regions are resident. */
async function frame(app: App, client: ReturnType<typeof createInspectionClient>) {
  app.step(1 / 60);
  await client.call("render.ready", {});
  const pick = await client.call("render.pick", { x: 4, y: 4 });
  const { geometry } = await client.call("render.residency", {});
  return { pick: pick?.entity ?? null, regions: geometry.regions.count };
}

test.each(["skin", "morph"] as const)(
  "removing and adding back a placed MeshRenderer's %s deformation takes effect in the next GPU frame",
  async (variant) => {
    const { app, body, client, skeleton } = await start(variant === "morph");
    const weights = Array.from({ length: 128 }, (_, i) => (i === 0 ? 1 : 0));
    const add = () =>
      variant === "skin"
        ? app.world.insert(body, SkinnedMesh, { skeleton })
        : app.world.insert(body, MorphWeights, { weights } as ComponentValue<typeof MorphWeights>);
    const deformation = variant === "skin" ? SkinnedMesh : MorphWeights;
    // The other Entity with MorphWeights keeps its own region throughout.
    expect(await frame(app, client)).toEqual({ pick: body, regions: 2 });

    app.world.remove(body, deformation);
    expect(await frame(app, client)).toEqual({ pick: null, regions: 1 });

    add();
    expect(await frame(app, client)).toEqual({ pick: body, regions: 2 });

    app.world.remove(body, deformation);
    expect(await frame(app, client)).toEqual({ pick: null, regions: 1 });

    add();
    expect(await frame(app, client)).toEqual({ pick: body, regions: 2 });
    await app.dispose();
  },
);

test("an instance keeps its exclusive region while any deformation Component is left, across two Views", async () => {
  // Its skinned square is drawn behind wherever this instance's square is not.
  const { app, client, body: behind } = await start();
  app.world.spawn(...camera3d({ target: "image", image: 1 }), [Transform, {}]);
  // A joint where the instance is skins in place, so only the Morph Target moves the square into view.
  const still = app.world.spawn([Skeleton]);
  app.world.spawn([Joint, { skeleton: still, index: 0 }], [Transform, { translation: [0, 0, 1] }]);
  const weights = Array.from({ length: 128 }, (_, i) => (i === 0 ? 1 : 0));
  const morph = () =>
    app.world.insert(body, MorphWeights, { weights } as ComponentValue<typeof MorphWeights>);
  const body = app.world.spawn(
    [MeshRenderer, { mesh: app.assets.load("icicle.mesh:both.mesh") }],
    [Transform, { translation: [0, 0, 1] }],
    [SkinnedMesh, { skeleton: still }],
  );
  morph();
  await app.assets.settled();
  expect(await frame(app, client)).toEqual({ pick: body, regions: 3 });

  app.world.remove(body, SkinnedMesh);
  expect(await frame(app, client)).toEqual({ pick: body, regions: 3 });

  app.world.insert(body, SkinnedMesh, { skeleton: still });
  app.world.remove(body, MorphWeights);
  expect(await frame(app, client)).toEqual({ pick: behind, regions: 3 });

  app.world.remove(body, SkinnedMesh);
  expect(await frame(app, client)).toEqual({ pick: behind, regions: 2 });

  morph();
  expect(await frame(app, client)).toEqual({ pick: body, regions: 3 });

  // Lost and regained within one frame.
  app.world.remove(body, MorphWeights);
  morph();
  expect(await frame(app, client)).toEqual({ pick: body, regions: 3 });
  await app.dispose();
});

/**
 * A Scene shaped as a glTF import is, with its square at x 100, outside the frustum: `skin` skins
 * it to joint "Root", `morph` gives it the Morph Target that moves it to the origin.
 */
const puppetScene = (variant: "skin" | "morph") => {
  const target = (name: string) => ({ player: null, id: targetId(name) });
  const entities =
    variant === "skin"
      ? [
          { id: "Skeleton", components: { "icicle.Skeleton": {} } },
          {
            id: "Root",
            components: {
              "icicle.Joint": { skeleton: "Skeleton", index: 0 },
              "icicle.Transform": {},
              "icicle.AnimationTarget": target("Root"),
            },
          },
          {
            id: "Body",
            components: {
              "icicle.MeshRenderer": { mesh: "icicle.mesh:square.mesh" },
              "icicle.SkinnedMesh": { skeleton: "Skeleton" },
              "icicle.Transform": {},
              "icicle.AnimationTarget": target("Body"),
            },
          },
        ]
      : [
          {
            id: "Body",
            components: {
              "icicle.MeshRenderer": { mesh: "icicle.mesh:morphed.mesh" },
              "icicle.MorphWeights": {},
              "icicle.Transform": {},
              "icicle.AnimationTarget": target("Body"),
            },
          },
        ];
  const used = new Set(entities.flatMap((e) => Object.keys(e.components)));
  return JSON.stringify({
    format: "icicle.scene@1",
    components: Object.fromEntries([...used].map((id) => [id, 1])),
    entities,
  });
};

/** Moves joint "Root" 100 m along -X, and turns Morph Target 0 of "Body" up to 1, over 1 s. */
const pull = encodeAnimationClip({
  channels: [
    {
      target: targetId("Root"),
      path: "translation",
      times: [0, 1],
      values: [0, 0, 0, -100, 0, 0],
    },
    { target: targetId("Body"), path: "morphWeights", times: [0, 1], values: [0, 1] },
  ],
});

test.each(["skin", "morph"] as const)(
  "in Edit Mode, animation.preview of one of two Scene Instances deforms only its %s on the GPU after a Step, and clearing puts it back",
  async (variant) => {
    const Puppets = definePlugin({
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
          "puppet.scene.json": puppetScene(variant),
          "pull.clip": pull,
        };
        app.add(AssetSourceKind, memoryAssetSource("acme.files", files));
      },
    });
    const app: App = createApp({
      plugins: [InspectionPlugin, Puppets],
      mode: "edit",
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
    const client = createInspectionClient(serveInspection(app));
    const instance = { "icicle.SceneInstance": { scene: "icicle.scene:puppet.scene.json" } };
    await client.call("world.apply", {
      ops: [
        // In front of "b", so a pose of both would pick "a".
        {
          op: "spawn",
          sceneId: "a",
          components: { ...instance, "icicle.Transform": { translation: [0, 0, 1] } },
        },
        { op: "spawn", sceneId: "b", components: instance },
      ],
    });
    app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 3] }]);
    await client.call("asset.load", { ref: "icicle.animationClip:pull.clip" });
    await app.assets.settled();
    app.step(0);
    await client.call("render.ready", {});
    const hash = await client.call("world.hash", {});
    expect(await client.call("render.pick", { x: 4, y: 4 })).toBeNull();

    const clip = "icicle.animationClip:pull.clip";
    expect(await client.call("animation.preview", { entity: "b", clip, time: 1 })).toEqual({
      time: 1,
      duration: 1,
    });
    app.step(0);
    await client.call("render.ready", {});
    expect(await client.call("render.pick", { x: 4, y: 4 })).toMatchObject({ sceneId: "b/Body" });
    expect(await client.call("world.hash", {})).toEqual(hash);

    await client.call("animation.clear_preview", {});
    app.step(0);
    await client.call("render.ready", {});
    expect(await client.call("render.pick", { x: 4, y: 4 })).toBeNull();
    await app.dispose();
  },
);
