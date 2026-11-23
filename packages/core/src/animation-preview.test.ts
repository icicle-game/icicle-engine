import { expect, test } from "vitest";
import {
  type AnimationClipData,
  AnimationPlugin,
  encodeAnimationClip,
  targetId,
} from "./animation.ts";
import { type AppMode, createApp } from "./app.ts";
import { AssetSourceKind, memoryAssetSource } from "./asset.ts";
import { InspectionMethodKind, InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";

const [HIPS, FACE] = [targetId("Hips"), targetId("Hips/Face")];

/** Hips with a Transform, and under it a Face with Morph weights, both Animation Targets. */
const puppet = {
  format: "icicle.scene@1",
  components: {
    "icicle.Transform": 1,
    "icicle.AnimationTarget": 1,
    "icicle.MorphWeights": 1,
    "icicle.ChildOf": 1,
  },
  entities: [
    {
      id: "Hips",
      components: {
        "icicle.Transform": { translation: [0, 1, 0], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
        "icicle.AnimationTarget": { player: null, id: HIPS },
      },
    },
    {
      id: "Face",
      components: {
        "icicle.ChildOf": { parent: "Hips" },
        "icicle.MorphWeights": { weights: Array.from({ length: 128 }, () => 0) },
        "icicle.AnimationTarget": { player: null, id: FACE },
      },
    },
  ],
};

const CLIP = "icicle.animationClip:walk.clip";

/** Walks the hips 2 m along +X over 2 s while the face's second Morph weight rises to 1. */
const walk: AnimationClipData = {
  channels: [
    { target: HIPS, path: "translation", times: [0, 2], values: [0, 1, 0, 2, 1, 0] },
    { target: FACE, path: "morphWeights", times: [0, 2], values: [0, 0, 0, 1] },
  ],
};

/** An App with Scene Instances "a" and "b" of the puppet, spawned, and a client to it; "a" has an Animation Player. */
async function puppets(mode: AppMode = "edit", files: Record<string, Uint8Array | string> = {}) {
  const source = memoryAssetSource("game.files", {
    "puppet.scene.json": JSON.stringify(puppet),
    "walk.clip": encodeAnimationClip(walk),
    ...files,
  });
  const game = definePlugin({
    name: "game",
    build: (app) => void app.add(AssetSourceKind, source),
  });
  const app = createApp({ plugins: [AnimationPlugin, InspectionPlugin, game], mode });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const instance = { "icicle.SceneInstance": { scene: "icicle.scene:puppet.scene.json" } };
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "a",
        components: {
          ...instance,
          "icicle.AnimationPlayer": {
            clip: [CLIP, null, null, null],
            time: [0.25, 0, 0, 0],
            weight: [1, 0, 0, 0],
          },
        },
      },
      { op: "spawn", sceneId: "b", components: instance },
    ],
  });
  await app.assets.settled();
  app.step(0);
  return { app, client, source };
}

/** The puppet's Hips translation and first two Face Morph weights under one instance. */
async function pose(client: Awaited<ReturnType<typeof puppets>>["client"], instance: string) {
  const hips = await client.call("world.get_components", {
    entity: `${instance}/Hips`,
    components: ["icicle.Transform"],
  });
  const face = await client.call("world.get_components", {
    entity: `${instance}/Face`,
    components: ["icicle.MorphWeights"],
  });
  const transform = hips.components["icicle.Transform"] as { translation: number[] };
  const morph = face.components["icicle.MorphWeights"] as { weights: number[] };
  return { translation: transform.translation, weights: morph.weights.slice(0, 2) };
}

test("animation.preview poses one Scene Instance's subtree at a time in seconds, clamped to the clip, and another instance keeps its pose", async () => {
  const { client } = await puppets();

  expect(await client.call("animation.preview", { entity: "a", clip: CLIP, time: 0.5 })).toEqual({
    time: 0.5,
    duration: 2,
  });
  expect(await pose(client, "a")).toEqual({ translation: [0.5, 1, 0], weights: [0, 0.25] });
  expect(await pose(client, "b")).toEqual({ translation: [0, 1, 0], weights: [0, 0] });

  expect(await client.call("animation.preview", { entity: "a", clip: CLIP, time: 7 })).toEqual({
    time: 2,
    duration: 2,
  });
  expect(await pose(client, "a")).toEqual({ translation: [2, 1, 0], weights: [0, 1] });
  expect(await client.call("animation.preview", { entity: "a", clip: CLIP, time: -1 })).toEqual({
    time: 0,
    duration: 2,
  });
  expect(await pose(client, "a")).toEqual({ translation: [0, 1, 0], weights: [0, 0] });
});

test("animation.clear_preview puts back what the preview wrote, except items written since, and the Player, Time, World Hash and saved Scene never change", async () => {
  const { app, client } = await puppets();
  const unchanged = async () => ({
    hash: await client.call("world.hash", {}),
    scene: await client.call("scene.save", {}),
    resources: await client.call("world.get_resources", {}),
    root: await client.call("world.get_components", { entity: "a" }),
  });
  const before = await unchanged();

  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 1 });
  app.step(0);
  expect(await unchanged()).toEqual(before);
  await client.call("world.mutate_components", {
    entity: "a/Hips",
    components: { "icicle.Transform": { translation: { "0": 5 } } },
  });
  expect(await client.call("animation.clear_preview", {})).toBeNull();
  app.step(0);

  expect(await pose(client, "a")).toEqual({ translation: [5, 1, 0], weights: [0, 0] });
  expect(await unchanged()).toEqual(before);
});

test("previewing another clip or another instance first puts back what the last preview wrote", async () => {
  const nod: AnimationClipData = {
    channels: [{ target: HIPS, path: "translation", times: [0, 1], values: [0, 0, 0, 0, 0, 4] }],
  };
  const { app, client } = await puppets("edit", { "nod.clip": encodeAnimationClip(nod) });
  await client.call("asset.load", { ref: "icicle.animationClip:nod.clip" });
  await app.assets.settled();
  app.step(0);

  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 2 });
  await client.call("animation.preview", {
    entity: "a",
    clip: "icicle.animationClip:nod.clip",
    time: 1,
  });
  expect(await pose(client, "a")).toEqual({ translation: [0, 0, 4], weights: [0, 0] });

  await client.call("animation.preview", { entity: "b", clip: CLIP, time: 2 });
  expect(await pose(client, "a")).toEqual({ translation: [0, 1, 0], weights: [0, 0] });
  expect(await pose(client, "b")).toEqual({ translation: [2, 1, 0], weights: [0, 1] });
});

test("after the Scene reloads under a preview, clearing it leaves the instance's new Entities as spawned", async () => {
  const { app, client, source } = await puppets();
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 2 });
  const hips = puppet.entities[0] as (typeof puppet.entities)[0];
  const raised = {
    ...puppet,
    entities: [
      {
        ...hips,
        components: { ...hips.components, "icicle.Transform": { translation: [0, 3, 0] } },
      },
      ...puppet.entities.slice(1),
    ],
  };
  await source.write?.("puppet.scene.json", new TextEncoder().encode(JSON.stringify(raised)));
  app.assets.reload("icicle.scene:puppet.scene.json");
  await app.assets.settled();
  app.step(0);

  expect(await client.call("animation.clear_preview", {})).toBeNull();
  expect(await pose(client, "a")).toEqual({ translation: [0, 3, 0], weights: [0, 0] });
});

/** Puppets previewed at the end of the walk, with a clip that drives nothing they have and one that fails. */
async function previewed() {
  const stray: AnimationClipData = {
    channels: [{ target: targetId("Tail"), path: "translation", times: [0], values: [0, 0, 1] }],
  };
  const setup = await puppets("edit", { "stray.clip": encodeAnimationClip(stray) });
  const { app, client } = setup;
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "c",
        components: { "icicle.SceneInstance": { scene: "icicle.scene:missing.scene.json" } },
      },
    ],
  });
  for (const ref of ["stray.clip", "missing.clip"]) {
    await client.call("asset.load", { ref: `icicle.animationClip:${ref}` });
  }
  await app.assets.settled();
  app.step(0);
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 2 });
  return setup;
}

const END = { translation: [2, 1, 0], weights: [0, 1] };
const REST = { translation: [0, 1, 0], weights: [0, 0] };

test.each([
  ["a dead Entity", { entity: 2 ** 40, clip: CLIP, time: 1 }, "icicle.no_entity", "entity"],
  ["an unknown Scene Id", { entity: "z", clip: CLIP, time: 1 }, "icicle.no_entity", "entity"],
  [
    "no Scene Instance",
    { entity: "a/Hips", clip: CLIP, time: 1 },
    "icicle.invalid_params",
    "entity",
  ],
  ["an unspawned Scene", { entity: "c", clip: CLIP, time: 1 }, "icicle.bad_state", "entity"],
  ["a bad reference", { entity: "a", clip: "walk", time: 1 }, "icicle.invalid_params", "clip"],
  [
    "another Asset Kind",
    { entity: "a", clip: "icicle.scene:puppet.scene.json", time: 1 },
    "icicle.invalid_params",
    "clip",
  ],
  [
    "a loading clip",
    { entity: "a", clip: "icicle.animationClip:later.clip", time: 1 },
    "icicle.bad_state",
    "clip",
  ],
  [
    "a failed clip",
    { entity: "a", clip: "icicle.animationClip:missing.clip", time: 1 },
    "icicle.bad_state",
    "clip",
  ],
  [
    "a clip that drives nothing in the subtree",
    { entity: "a", clip: "icicle.animationClip:stray.clip", time: 0 },
    "icicle.invalid_params",
    "clip",
  ],
])("animation.preview with %s fails and keeps the last preview", async (_, params, kind, path) => {
  const { client } = await previewed();

  await expect(client.call("animation.preview", params as never)).rejects.toMatchObject({
    kind,
    path,
  });
  expect(await pose(client, "a")).toEqual(END);
  await client.call("animation.clear_preview", {});
  expect(await pose(client, "a")).toEqual(REST);
});

test.each([
  ['"time":1e999', "time"],
  ['"time":"1"', "time"],
  ['"entity":true', "entity"],
  ['"clip":7', "clip"],
])(
  "animation.preview refuses params with %s as Invalid params at their path",
  async (field, path) => {
    const { app } = await previewed();
    const send = serveInspection(app);
    const params = { entity: "a", clip: CLIP, time: 1 };
    const json = JSON.stringify(params).replace(new RegExp(`"${path}":[^,}]+`), field);

    const response = JSON.parse(
      (await send(
        `{"jsonrpc":"2.0","id":1,"method":"animation.preview","params":${json}}`,
      )) as string,
    );
    expect(response.error).toMatchObject({
      code: -32602,
      data: { kind: "icicle.invalid_params", path },
    });
    const client = createInspectionClient(send);
    expect(await pose(client, "a")).toEqual(END);
  },
);

test("Play Mode and read-only connections refuse both pose preview methods", async () => {
  const { app, client } = await puppets("play");
  const calls = [
    ["animation.preview", { entity: "b", clip: CLIP, time: 1 }],
    ["animation.clear_preview", {}],
  ] as const;
  for (const [method, params] of calls) {
    await expect(client.call(method, params as never)).rejects.toMatchObject({
      kind: "icicle.bad_state",
    });
  }
  expect(await pose(client, "b")).toEqual(REST);

  const edit = await puppets();
  const readOnly = createInspectionClient(serveInspection(edit.app, { readOnly: true }));
  for (const [method, params] of calls) {
    await expect(readOnly.call(method, params as never)).rejects.toMatchObject({
      kind: "icicle.forbidden",
    });
  }
  expect(await pose(edit.client, "b")).toEqual(REST);
  await app.dispose();
});

test("rpc.discover lists the pose preview methods as writes of icicle.animation, and a Plugin may replace them", async () => {
  const { client } = await puppets();
  const { methods } = await client.call("rpc.discover", {});
  expect(
    methods
      .filter((m) => m.name.startsWith("animation."))
      .map((m) => [m.name, m["x-icicle-effect"], m["x-icicle-plugin"]]),
  ).toEqual([
    ["animation.clear_preview", "write", "icicle.animation"],
    ["animation.preview", "write", "icicle.animation"],
  ]);

  const original = createApp({ plugins: [AnimationPlugin] })
    .registry.entries(InspectionMethodKind)
    .find((e) => e.id === "animation.preview")?.value;
  const fixed = definePlugin({
    name: "studio",
    requires: [AnimationPlugin],
    build: (app) =>
      void app.replace(InspectionMethodKind, "animation.preview", {
        ...original,
        handle: () => ({ time: 0, duration: 42 }),
      } as never),
  });
  const app = createApp({ plugins: [AnimationPlugin, InspectionPlugin, fixed], mode: "edit" });
  await app.start();
  const studio = createInspectionClient(serveInspection(app));
  expect(await studio.call("animation.preview", { entity: 0, clip: CLIP, time: 1 })).toEqual({
    time: 0,
    duration: 42,
  });
});
