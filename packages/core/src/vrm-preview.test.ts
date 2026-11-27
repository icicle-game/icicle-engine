import type { Nullable, Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import { type AnimationClipData, encodeAnimationClip, targetId } from "./animation.ts";
import { type AppMode, createApp } from "./app.ts";
import { AssetSourceKind, memoryAssetSource } from "./asset.ts";
import type { Entity, Tuple } from "./component.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import {
  createInspectionClient,
  type ExpressionState,
  type IcicleError,
} from "./protocol-client.ts";
import { sceneIds } from "./value-codec.ts";
import { Expressions, VrmPlugin } from "./vrm.ts";

const FACE = targetId("Face");

/** happy (index 0) binds Morph 1 and blends blink away; blink (10) binds Morph 2; surprised (4) is binary. */
const faceVrm = JSON.stringify({
  VRMC_vrm: {
    specVersion: "1.0",
    humanoid: { humanBones: { head: { node: 0 } } },
    lookAt: { type: "expression" },
    expressions: {
      preset: {
        happy: {
          morphTargetBinds: [{ node: 0, index: 1, weight: 0.8 }],
          overrideBlink: "blend",
        },
        blink: { morphTargetBinds: [{ node: 0, index: 2, weight: 1 }] },
        surprised: { isBinary: true, morphTargetBinds: [{ node: 0, index: 3, weight: 1 }] },
      },
    },
  },
  nodes: ["Face"],
});

/** A Face with Morph weights 0.3, 0.1, 0.1, 0.1, the VRM's head and its only Animation Target. */
const faceScene = {
  format: "icicle.scene@1",
  components: { "icicle.Transform": 1, "icicle.AnimationTarget": 1, "icicle.MorphWeights": 1 },
  entities: [
    {
      id: "Face",
      components: {
        "icicle.Transform": { translation: [0, 0, 0], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
        "icicle.AnimationTarget": { player: null, id: FACE },
        "icicle.MorphWeights": {
          weights: Array.from({ length: 128 }, (_, i) => (i === 0 ? 0.3 : i < 4 ? 0.1 : 0)),
        },
      },
    },
  ],
};

const CLIP = "icicle.animationClip:talk.clip";

/** Raises the first three Morph weights from 0 to 1 over 2 s. */
const talk: AnimationClipData = {
  channels: [{ target: FACE, path: "morphWeights", times: [0, 2], values: [0, 0, 0, 1, 1, 1] }],
};

const instance = (vrm = "face.vrm") => ({
  "icicle.SceneInstance": { scene: "icicle.scene:face.iscene" },
  "icicle.vrm.Model": { vrm: `icicle.vrm:${vrm}` },
});

/** An App with VRM Scene Instances "a" and "b" spawned and the talk clip loaded, and a client to it. */
async function faces(mode: AppMode = "edit", files: Record<string, string> = {}) {
  const source = memoryAssetSource("game.files", {
    "face.vrm": faceVrm,
    "face.iscene": JSON.stringify(faceScene),
    "talk.clip": encodeAnimationClip(talk),
    ...files,
  });
  const game = definePlugin({
    name: "game",
    build: (app) => void app.add(AssetSourceKind, source),
  });
  const app = createApp({ plugins: [VrmPlugin, InspectionPlugin, game], mode });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "a", components: instance() },
      { op: "spawn", sceneId: "b", components: instance() },
    ],
  });
  await client.call("asset.load", { ref: CLIP });
  await app.assets.settled();
  app.step(0);
  return { app, client, source };
}

type Client = Awaited<ReturnType<typeof faces>>["client"];

/** The first four Morph weights of an instance's Face. */
async function morphs(client: Client, id: string) {
  const { components } = await client.call("world.get_components", {
    entity: `${id}/Face`,
    components: ["icicle.MorphWeights"],
  });
  return (components["icicle.MorphWeights"] as { weights: number[] }).weights.slice(0, 4);
}

/** Expression weights by preset index, as `icicle.vrm.Expressions.weights`. */
const weights = (byIndex: Record<number, number>) =>
  Array.from({ length: 128 }, (_, i) => byIndex[i] ?? 0);

const close = (values: number[]) => values.map((v) => expect.closeTo(v, 6));

test("vrm.preview_expressions sets the bound Morph weights of the subtree to what Play Mode's Expressions give for the same weights, and leaves the others", async () => {
  const { client } = await faces();
  const play = await faces("play");
  await play.client.call("world.mutate_components", {
    entity: "a",
    components: { "icicle.vrm.Expressions": { weights: weights({ 0: 0.6, 10: 1, 4: 0.7 }) } },
  });
  play.app.step(0);

  await client.call("vrm.preview_expressions", {
    entity: "a",
    weights: [
      { name: "happy", weight: 0.6 },
      { name: "blink", weight: 1 },
      { name: "surprised", weight: 0.7 },
    ],
  });

  expect(await morphs(client, "a")).toEqual(close([0.3, 0.48, 0.4, 1]));
  expect(await morphs(client, "a")).toEqual(await morphs(play.client, "a"));
  expect(await morphs(client, "b")).toEqual(close([0.3, 0.1, 0.1, 0.1]));
});

test("the Expression layer goes over the pose layer and outlasts a new sample; ending it gives the clip's values back, and clearing the preview the Scene's", async () => {
  const { client } = await faces();
  const happy = { entity: "a", weights: [{ name: "happy", weight: 1 }] };

  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 1 });
  expect(await morphs(client, "a")).toEqual(close([0.5, 0.5, 0.5, 0.1]));
  await client.call("vrm.preview_expressions", happy);
  expect(await morphs(client, "a")).toEqual(close([0.5, 0.8, 0, 0]));
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 2 });
  expect(await morphs(client, "a")).toEqual(close([1, 0.8, 0, 0]));
  await client.call("vrm.preview_expressions", { entity: "a", weights: [] });
  expect(await morphs(client, "a")).toEqual(close([1, 1, 1, 0.1]));

  await client.call("vrm.preview_expressions", happy);
  await client.call("animation.clear_preview", {});
  expect(await morphs(client, "a")).toEqual(close([0.3, 0.1, 0.1, 0.1]));
});

/** The root's derived ExpressionPreview weights, first five, or undefined without one. */
async function previewComponent(client: Client, id: string) {
  const { components } = await client.call("world.get_components", { entity: id });
  const value = components["icicle.vrm.ExpressionPreview"] as Optional<{ weights: number[] }>;
  return value?.weights.slice(0, 5);
}

test("while the Expression layer lasts, the root holds its input weights in ExpressionPreview, and the World Hash, the saved Scene and Edit Steps never change", async () => {
  const { app, client } = await faces();
  const unchanged = async () => ({
    hash: (await client.call("world.hash", {})).hash,
    scene: await client.call("scene.save", {}),
  });
  const before = await unchanged();

  await client.call("vrm.preview_expressions", {
    entity: "a",
    weights: [
      { name: "happy", weight: 0.25 },
      { name: "surprised", weight: 3 },
    ],
  });
  expect(await previewComponent(client, "a")).toEqual([0.25, 0, 0, 0, 1]);
  expect(await unchanged()).toEqual(before);
  for (let i = 0; i < 5; i++) app.step(1 / 60);
  expect(await unchanged()).toEqual(before);
  expect(await morphs(client, "a")).toEqual(close([0.3, 0.2, 0, 1]));

  await client.call("vrm.preview_expressions", { entity: "a", weights: [] });
  expect(await previewComponent(client, "a")).toBeUndefined();
  expect(await unchanged()).toEqual(before);
});

test.each([
  ["previewing expressions on another instance", "b"],
  ["posing another instance", "pose b"],
  ["reloading the Scene", "reload"],
  ["despawning the instance's Face", "despawn"],
])("%s ends the whole preview of an instance", async (_, how) => {
  const { app, client, source } = await faces();
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 2 });
  await client.call("vrm.preview_expressions", {
    entity: "a",
    weights: [{ name: "blink", weight: 1 }],
  });
  expect(await morphs(client, "a")).toEqual(close([1, 0, 1, 0]));

  if (how === "b") {
    await client.call("vrm.preview_expressions", { entity: "b", weights: [] });
  } else if (how === "pose b") {
    await client.call("animation.preview", { entity: "b", clip: CLIP, time: 0 });
  } else if (how === "reload") {
    await source.write?.("face.iscene", new TextEncoder().encode(JSON.stringify(faceScene)));
    app.assets.reload("icicle.scene:face.iscene");
    await app.assets.settled();
  } else {
    await client.call("world.despawn_entity", { entity: "a/Face" });
  }
  app.step(0);

  expect(await previewComponent(client, "a")).toBeUndefined();
  expect((await client.call("vrm.expression_state", { entity: "a" })).updates[0]?.preview).toBe(
    false,
  );
  if (how !== "despawn") expect(await morphs(client, "a")).toEqual(close([0.3, 0.1, 0.1, 0.1]));
});

const blink = [{ name: "blink", weight: 1 }];

test.each([
  ["a gone Entity", { entity: 2 ** 40, weights: blink }, "icicle.no_entity", "entity"],
  ["no VRM root", { entity: "a/Face", weights: blink }, "icicle.invalid_params", "entity"],
  ["no Scene Instance", { entity: "loose", weights: blink }, "icicle.invalid_params", "entity"],
  ["a failed VRM", { entity: "missing", weights: blink }, "icicle.bad_state", "entity"],
  ["a loading VRM", { entity: "slow", weights: blink }, "icicle.bad_state", "entity"],
  [
    "an unknown name",
    { entity: "b", weights: [{ name: "wink", weight: 1 }] },
    "icicle.invalid_params",
    "weights.0.name",
  ],
  [
    "a name given twice",
    { entity: "b", weights: [...blink, { name: "happy", weight: 0 }, ...blink] },
    "icicle.invalid_params",
    "weights.2.name",
  ],
])("vrm.preview_expressions with %s fails and keeps the preview", async (_, params, kind, path) => {
  const { app, client, source } = await faces();
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "loose",
        components: { "icicle.vrm.Model": instance()["icicle.vrm.Model"] },
      },
      { op: "spawn", sceneId: "missing", components: instance("missing.vrm") },
    ],
  });
  await app.assets.settled();
  source.read = () => new Promise(() => {});
  await client.call("world.spawn_entity", { sceneId: "slow", components: instance("slow.vrm") });
  app.step(0);
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 2 });
  await client.call("vrm.preview_expressions", { entity: "a", weights: blink });

  const error = client.call("vrm.preview_expressions", params);
  await expect(error).rejects.toMatchObject({ kind, path });
  if (path === "entity" && kind === "icicle.bad_state") {
    await expect(error).rejects.toMatchObject({
      hint: params.entity === "slow" ? expect.any(String) : undefined,
    });
  }
  expect(await morphs(client, "a")).toEqual(close([1, 0, 1, 0]));
  expect(await previewComponent(client, "a")).toBeDefined();
});

test("Play Mode and read-only connections refuse vrm.preview_expressions", async () => {
  const { client } = await faces("play");
  await expect(
    client.call("vrm.preview_expressions", { entity: "a", weights: blink }),
  ).rejects.toMatchObject({ kind: "icicle.bad_state" });

  const { app } = await faces();
  const readOnly = createInspectionClient(serveInspection(app, { readOnly: true }));
  await expect(
    readOnly.call("vrm.preview_expressions", { entity: "a", weights: blink }),
  ).rejects.toMatchObject({ kind: "icicle.forbidden" });
  expect(await previewComponent(readOnly, "a")).toBeUndefined();
});

/** The named Expressions' input and effective weights in a vrm.expression_state snapshot. */
const rows = (state: Optional<Nullable<ExpressionState>>, names: string[]) =>
  Object.fromEntries(
    names.map((name) => {
      const row = state?.expressions.find((e) => e.name === name);
      return [name, row && [row.input, row.effective]];
    }),
  );

test("vrm.expression_state reads 0 inputs in Edit Mode without an Expression layer, and the layer's inputs and their evaluated weights with one", async () => {
  const { client } = await faces();
  const a = (await client.call("world.get_components", { entity: "a" })).entity;
  const read = async () => (await client.call("vrm.expression_state", { entity: "a" })).updates[0];
  const names = ["happy", "blink", "surprised"];

  const before = await read();
  expect(before).toMatchObject({ entity: a, vrm: "icicle.vrm:face.vrm", preview: false });
  expect(before?.expressions.map((e) => e.name).slice(0, 4)).toEqual([
    "happy",
    "angry",
    "sad",
    "relaxed",
  ]);
  expect(before?.expressions[0]).toMatchObject({
    isBinary: false,
    overrideMouth: "none",
    overrideBlink: "blend",
  });
  expect(before?.expressions[4]).toMatchObject({ name: "surprised", isBinary: true });
  expect(rows(before, names)).toEqual({ happy: [0, 0], blink: [0, 0], surprised: [0, 0] });

  const result = await client.call("vrm.preview_expressions", {
    entity: "a",
    weights: [
      { name: "happy", weight: 0.6 },
      { name: "blink", weight: 1 },
      { name: "surprised", weight: 0.7 },
    ],
  });
  expect(result).toEqual(await read());
  expect(result.preview).toBe(true);
  expect(rows(result, names)).toEqual({
    happy: close([0.6, 0.6]),
    blink: close([1, 0.4]),
    surprised: close([0.7, 1]),
  });
});

test("in Play Mode vrm.expression_state reads icicle.vrm.Expressions after the Step, with the look weights an expression Look At wrote", async () => {
  const { app, client } = await faces("play");
  const over = { "icicle.vrm.Expressions": { weights: weights({ 0: 2, 10: 1 }) } };
  expect(
    await client
      .call("world.mutate_components", { entity: "a", components: over })
      .catch((e: IcicleError) => e),
  ).toMatchObject({
    kind: "icicle.invalid_params",
    path: "components.icicle.vrm.Expressions.weights[0]",
  });
  // A System may still write a weight above 1, which the Step clamps.
  app.world.insert(sceneIds(app.world).get("a") as Entity, Expressions, {
    weights: weights({ 0: 2, 10: 1 }) as Tuple<number, 128>,
  });
  await client.call("world.insert_components", {
    entity: "a",
    components: { "icicle.vrm.LookAt": { mode: "point", target: null, point: [0, 5, 1] } },
  });
  app.step(1 / 60);

  const state = (await client.call("vrm.expression_state", { entity: "a" })).updates[0];
  expect(state?.preview).toBe(false);
  expect(rows(state, ["happy", "blink"])).toEqual({ happy: [1, 1], blink: [1, 0] });
  const lookUp = rows(state, ["lookUp"]).lookUp as number[];
  expect(lookUp[0]).toBeGreaterThan(0);
  const { components } = await client.call("world.get_components", {
    entity: "a",
    components: ["icicle.vrm.Expressions"],
  });
  const written = (components["icicle.vrm.Expressions"] as { weights: number[] }).weights[13];
  expect(lookUp[0]).toBeCloseTo(written as number, 6);
});

test("a read-only subscriber to vrm.expression_state hears of each change to the Expression layer and nothing else, and a gone Entity reads null", async () => {
  const { app, client } = await faces();
  const inbox: { updates: Nullable<ExpressionState>[] }[] = [];
  const reader = createInspectionClient(
    serveInspection(app, {
      readOnly: true,
      notify: (message) => void inbox.push(JSON.parse(message).params.result),
    }),
  );
  const { result } = await reader.call("rpc.subscribe", {
    method: "vrm.expression_state",
    params: { entity: "a" },
  });
  expect((result as { updates: ExpressionState[] }).updates[0]?.preview).toBe(false);

  await client.call("vrm.preview_expressions", { entity: "a", weights: blink });
  await client.call("vrm.preview_expressions", { entity: "a", weights: blink });
  app.step(0);
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 1 });
  await client.call("animation.clear_preview", {});
  expect(inbox.map(({ updates }) => rows(updates[0], ["blink"]).blink)).toEqual([
    [1, 1],
    [0, 0],
  ]);

  for (const entity of ["a/Face", "z", 2 ** 40]) {
    expect((await reader.call("vrm.expression_state", { entity })).updates).toEqual([null]);
  }
  await client.call("world.despawn_entity", { entity: "a" });
  expect(inbox.at(-1)?.updates).toEqual([null]);
});
