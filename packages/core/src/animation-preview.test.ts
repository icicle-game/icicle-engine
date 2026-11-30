import { expect, test } from "vitest";
import {
  type AnimationClipData,
  AnimationPlugin,
  encodeAnimationClip,
  targetId,
} from "./animation.ts";
import { type App, type AppMode, createApp } from "./app.ts";
import { AssetSourceKind, memoryAssetSource } from "./asset.ts";
import { InspectionMethodKind, InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { type ExpressionLayer, type PoseLayer, previews, repose } from "./pose-preview-state.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { SpawnedScene } from "./scene-instance.ts";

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
    "puppet.iscene": JSON.stringify(puppet),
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
  const instance = { "icicle.SceneInstance": { scene: "icicle.scene:puppet.iscene" } };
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

type Client = Awaited<ReturnType<typeof puppets>>["client"];

/** The puppet's Hips translation and first two Face Morph weights under one instance. */
async function pose(client: Client, instance: string) {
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

test("a conditional clear only restores the named live Entity of the matching App", async () => {
  const old = await puppets();
  const { app, client } = await puppets();
  const a = await idOf(client, "a");
  const b = await idOf(client, "b");
  expect(await idOf(old.client, "a")).toBe(a);
  await client.call("animation.preview", { entity: a, clip: CLIP, time: 1 });
  await client.call("animation.clear_preview_for", { entity: a, instance: old.app.instance });
  await client.call("animation.clear_preview_for", { entity: b, instance: app.instance });
  await client.call("world.despawn_entity", { entity: b });
  await client.call("animation.clear_preview_for", { entity: b });
  expect((await pose(client, "a")).translation).toEqual([1, 1, 0]);

  await client.call("animation.clear_preview_for", { entity: a, instance: app.instance });
  expect((await pose(client, "a")).translation).toEqual([0, 1, 0]);
});

test("a conditional clear takes the Entity's Scene Id", async () => {
  const { client } = await puppets();
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 1 });
  await client.call("animation.clear_preview_for", { entity: "b" });
  await client.call("animation.clear_preview_for", { entity: "gone" });
  expect((await pose(client, "a")).translation).toEqual([1, 1, 0]);

  await client.call("animation.clear_preview_for", { entity: "a" });
  expect((await pose(client, "a")).translation).toEqual([0, 1, 0]);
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
  await source.write?.("puppet.iscene", new TextEncoder().encode(JSON.stringify(raised)));
  app.assets.reload("icicle.scene:puppet.iscene");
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
        components: { "icicle.SceneInstance": { scene: "icicle.scene:missing.iscene" } },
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
    { entity: "a", clip: "icicle.scene:puppet.iscene", time: 1 },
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

/** A client to `app` whose rpc.notify results land in `inbox`. */
function subscriber(app: App) {
  const inbox: unknown[] = [];
  const client = createInspectionClient(
    serveInspection(app, {
      readOnly: true,
      notify: (message) => void inbox.push(JSON.parse(message).params.result),
    }),
  );
  return { client, inbox };
}

const idOf = async (client: Client, ref: string) =>
  (await client.call("world.get_components", { entity: ref })).entity;

test("a read-only subscriber to animation.preview_state follows another client's samples, clip switch and clear, and nothing else", async () => {
  const nod: AnimationClipData = {
    channels: [{ target: HIPS, path: "translation", times: [0, 1], values: [0, 0, 0, 0, 0, 4] }],
  };
  const NOD = "icicle.animationClip:nod.clip";
  const { app, client } = await puppets("edit", { "nod.clip": encodeAnimationClip(nod) });
  await client.call("asset.load", { ref: NOD });
  await app.assets.settled();
  app.step(0);
  const a = await idOf(client, "a");
  const editor = subscriber(app);

  const { result } = await editor.client.call("rpc.subscribe", {
    method: "animation.preview_state",
    params: { entity: "a" },
  });
  expect(result).toEqual({
    cursor: expect.any(String),
    updates: [{ preview: null, instance: { entity: a, state: "ready" } }],
  });
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 0.5 });
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 0.5 });
  await expect(
    client.call("animation.preview", { entity: "a", clip: CLIP, time: "x" as never }),
  ).rejects.toMatchObject({ kind: "icicle.invalid_params" });
  await expect(
    client.call("animation.preview", {
      entity: "a",
      clip: "icicle.animationClip:no.clip",
      time: 1,
    }),
  ).rejects.toMatchObject({ kind: "icicle.bad_state" });
  await client.call("animation.preview", { entity: "a", clip: NOD, time: 1 });
  app.step(0);
  await client.call("animation.clear_preview", {});
  app.step(0);

  const instance = { entity: a, state: "ready" };
  expect(editor.inbox).toEqual([
    {
      cursor: expect.any(String),
      updates: [{ preview: { entity: a, clip: CLIP, time: 0.5, duration: 2 }, instance }],
    },
    {
      cursor: expect.any(String),
      updates: [{ preview: { entity: a, clip: NOD, time: 1, duration: 1 }, instance }],
    },
    { cursor: (result as { cursor: string }).cursor, updates: [{ preview: null, instance }] },
  ]);
  const read = await editor.client.call("animation.preview_state", {});
  expect(read).toEqual({
    cursor: expect.any(String),
    updates: [{ preview: null, instance: null }],
  });
  expect(await editor.client.call("animation.preview_state", { since: read.cursor })).toEqual({
    cursor: read.cursor,
    updates: [],
  });
});

test("a failed reload of the Scene keeps the preview, and the subtree spawned again ends even a sample that changed nothing", async () => {
  const { app, client, source } = await puppets();
  const a = await idOf(client, "a");
  const reload = async (text: string) => {
    await source.write?.("puppet.iscene", new TextEncoder().encode(text));
    app.assets.reload("icicle.scene:puppet.iscene");
    await app.assets.settled();
    app.step(0);
    return (await client.call("animation.preview_state", { entity: "a" })).updates;
  };
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 0 });
  const instance = { entity: a, state: "ready" };
  const preview = { entity: a, clip: CLIP, time: 0, duration: 2 };

  expect(await reload("{")).toEqual([{ preview, instance }]);
  expect(await reload(JSON.stringify(puppet))).toEqual([{ preview: null, instance }]);
});

test.each([0, 1])(
  "a nested Scene Instance must spawn before sampling and ends a sample at %i s when it respawns",
  async (time) => {
    const outerRef = "icicle.scene:outer.iscene";
    const innerRef = "icicle.scene:inner.iscene";
    const { app, client } = await puppets("edit", {
      "outer.iscene": JSON.stringify({
        format: "icicle.scene@1",
        components: { "icicle.SceneInstance": 1 },
        entities: [{ id: "inner", components: { "icicle.SceneInstance": { scene: innerRef } } }],
      }),
      "inner.iscene": JSON.stringify(puppet),
    });
    const { entity } = await client.call("world.spawn_entity", {
      sceneId: "root",
      components: { "icicle.SceneInstance": { scene: outerRef } },
    });
    const state = async () => (await client.call("animation.preview_state", { entity })).updates[0];
    await app.assets.settled();
    app.step(0);
    expect(await state()).toEqual({ preview: null, instance: { entity, state: "loading" } });
    await expect(
      client.call("animation.preview", { entity, clip: CLIP, time }),
    ).rejects.toMatchObject({
      kind: "icicle.bad_state",
    });

    app.step(0);
    await client.call("animation.preview", { entity, clip: CLIP, time });
    expect((await pose(client, "root/inner")).translation).toEqual([time, 1, 0]);
    expect(await state()).toEqual({
      preview: { entity, clip: CLIP, time, duration: 2 },
      instance: { entity, state: "ready" },
    });

    await client.call("asset.reload", { ref: innerRef });
    await app.assets.settled();
    app.step(0);
    expect(await state()).toEqual({ preview: null, instance: { entity, state: "ready" } });
    expect((await pose(client, "root/inner")).translation).toEqual([0, 1, 0]);

    await client.call("asset.reload", { ref: outerRef });
    await app.assets.settled();
    app.step(0);
    expect(await state()).toEqual({ preview: null, instance: { entity, state: "loading" } });
    app.step(0);
    expect(await state()).toEqual({ preview: null, instance: { entity, state: "ready" } });
  },
);

test("removing the previewed SceneInstance restores its live descendants before saving, once the batch succeeds", async () => {
  const { client } = await puppets();
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 1 });
  const remove = { op: "remove", entity: "a", components: ["icicle.SceneInstance"] } as const;
  await expect(
    client.call("world.apply", {
      ops: [remove, { op: "remove", entity: "missing", components: ["icicle.Transform"] }],
    }),
  ).rejects.toMatchObject({ kind: "icicle.no_entity" });
  expect((await pose(client, "a")).translation).toEqual([1, 1, 0]);

  await client.call("world.apply", { ops: [remove] });
  const { scene } = await client.call("scene.save");
  expect(
    scene?.entities.find((entry) => entry.id === "a/Hips")?.components["icicle.Transform"],
  ).toMatchObject({ translation: [0, 1, 0] });
  expect((await client.call("animation.preview_state", { entity: "a" })).updates).toEqual([
    { preview: null, instance: null },
  ]);
});

test("a Scene Instance is ready only once it spawned its Scene, and unavailable with why when it has none, the Scene failed, or spawning failed", async () => {
  const { app, client } = await puppets("edit", { "broken.iscene": "{}" });
  const scenes = { c: "missing.iscene", d: "broken.iscene", e: "puppet.iscene" };
  await client.call("world.apply", {
    ops: [
      ...Object.entries(scenes).map(([sceneId, path]) => ({
        op: "spawn" as const,
        sceneId,
        components: { "icicle.SceneInstance": { scene: `icicle.scene:${path}` } },
      })),
      { op: "spawn", sceneId: "f", components: { "icicle.SceneInstance": { scene: null } } },
    ],
  });
  const states = async () => {
    const out: Record<string, unknown> = {};
    for (const id of ["c", "d", "e", "f", "a/Hips", "z", 2 ** 40]) {
      const { updates } = await client.call("animation.preview_state", { entity: id });
      const instance = updates[0]?.instance;
      out[id] = instance && { state: instance.state, reason: instance.reason };
    }
    return out;
  };
  await client.call("asset.load", { ref: "icicle.scene:missing.iscene" });
  await client.call("asset.load", { ref: "icicle.scene:broken.iscene" });

  expect(await states()).toMatchObject({ c: { state: "loading" }, d: { state: "loading" } });
  await app.assets.settled();
  expect(await states()).toMatchObject({ d: { state: "loading" }, e: { state: "loading" } });
  app.step(0);
  expect(await states()).toEqual({
    c: { state: "unavailable", reason: expect.stringContaining("missing.iscene") },
    d: { state: "unavailable", reason: expect.stringContaining("broken.iscene") },
    e: { state: "ready" },
    f: { state: "unavailable", reason: expect.any(String) },
    "a/Hips": null,
    z: null,
    [2 ** 40]: null,
  });
});

test("a preview lasts while the instance's next Scene loads and ends when it spawns, and replacing the Scene ends it while the gone instance still reads", async () => {
  const { app, client, source } = await puppets("edit", {
    "other.iscene": JSON.stringify(puppet),
  });
  const [a, b] = [await idOf(client, "a"), await idOf(client, "b")];
  const { promise: gate, resolve: open } = Promise.withResolvers<void>();
  const original = source.read.bind(source);
  source.read = async (path) => {
    if (path === "other.iscene") await gate;
    return original(path);
  };
  const read = async (entity: number) =>
    (await client.call("animation.preview_state", { entity })).updates;
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 1 });
  const preview = { entity: a, clip: CLIP, time: 1, duration: 2 };

  await client.call("world.mutate_components", {
    entity: "a",
    components: { "icicle.SceneInstance": { scene: "icicle.scene:other.iscene" } },
  });
  app.step(0);
  expect(await read(a)).toEqual([{ preview, instance: { entity: a, state: "loading" } }]);
  open();
  await app.assets.settled();
  app.step(0);
  expect(await read(a)).toEqual([{ preview: null, instance: { entity: a, state: "ready" } }]);

  await client.call("animation.preview", { entity: "b", clip: CLIP, time: 1 });
  const { scene } = await client.call("scene.save", {});
  await client.call("scene.load", { scene, mode: "replace" });
  expect(await read(b)).toEqual([{ preview: null, instance: null }]);
});

test("scene.load in replace mode immediately ends and clears an active pose preview before the next Step", async () => {
  const { app, client } = await puppets();
  await client.call("animation.preview", { entity: "a", clip: CLIP, time: 1 });
  expect(previews.has(app.world)).toBe(true);
  const { scene } = await client.call("scene.save", {});
  await client.call("scene.load", { scene, mode: "replace" });
  expect(previews.has(app.world)).toBe(false);
  expect((await client.call("animation.preview_state", {})).updates).toEqual([
    { preview: null, instance: null },
  ]);
});

/** Hips keys translation and rotation at partly the same times; the face keys its Morph weights at others. */
const keyed: AnimationClipData = {
  duration: 3,
  targetPaths: { [HIPS]: "Hips", [FACE]: "Hips/Face" },
  channels: [
    { target: FACE, path: "morphWeights", times: [0.1, 1], values: [0, 0, 0, 1] },
    { target: HIPS, path: "translation", times: [0, 1, 2], values: [0, 1, 0, 1, 1, 0, 2, 1, 0] },
    {
      target: HIPS,
      path: "rotation",
      times: [0, 0.5, 2],
      values: [0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1],
    },
  ],
};

test("animation.clip_keys gives each Animation Target's sorted Property Paths and merged f32 key times, in Target Id order", async () => {
  const { app, client } = await puppets("edit", { "keyed.clip": encodeAnimationClip(keyed) });
  await client.call("asset.load", { ref: "icicle.animationClip:keyed.clip" });
  await app.assets.settled();
  app.step(0);
  await expect(
    client.call("animation.clip_keys", { clip: "icicle.animationClip:./keyed.clip" }),
  ).resolves.toEqual({
    clip: "icicle.animationClip:keyed.clip",
    duration: 3,
    targets: [
      {
        target: HIPS,
        targetPath: "Hips",
        paths: ["rotation", "translation"],
        times: [0, 0.5, 1, 2],
      },
      {
        target: FACE,
        targetPath: "Hips/Face",
        paths: ["morphWeights"],
        times: [0.10000000149011612, 1],
      },
    ],
  });
});

test("animation.clip_channels gives each Channel's interpolation, key times and values in Target Id then Property Path order, and with at each one's value sampled there", async () => {
  const { app, client } = await puppets("edit", { "keyed.clip": encodeAnimationClip(keyed) });
  await client.call("asset.load", { ref: "icicle.animationClip:keyed.clip" });
  await app.assets.settled();
  app.step(0);
  const read = await client.call("animation.clip_channels", {
    clip: "icicle.animationClip:keyed.clip",
    at: 0.5,
  });
  expect(read.clip).toBe("icicle.animationClip:keyed.clip");
  expect(read.duration).toBe(3);
  expect(read.targetPaths).toEqual({ [HIPS]: "Hips", [FACE]: "Hips/Face" });
  const hips = read.channels.filter((c) => c.target === HIPS);
  expect(hips).toEqual([
    {
      target: HIPS,
      path: "rotation",
      interpolation: "linear",
      times: [0, 0.5, 2],
      values: [0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1],
      value: [0, 0, 0, 1],
    },
    {
      target: HIPS,
      path: "translation",
      interpolation: "linear",
      times: [0, 1, 2],
      values: [0, 1, 0, 1, 1, 0, 2, 1, 0],
      value: [0.5, 1, 0],
    },
  ]);
  expect(read.channels.map((c) => c.target)).toEqual([HIPS, HIPS, FACE].sort((a, b) => a - b));
  const face = read.channels.find((c) => c.target === FACE);
  expect(face?.value?.[0]).toBe(0);
  expect(face?.value?.[1]).toBeCloseTo(0.4 / 0.9, 6);
  const unsampled = await client.call("animation.clip_channels", { clip: CLIP });
  expect(unsampled.channels.every((c) => c.value === undefined)).toBe(true);
});

test("a .ianim file is an authored Animation Clip: asset.write keeps it as TOML, it plays and previews, and asset.preview swaps its keys in without writing", async () => {
  const { app, client, source } = await puppets();
  const ref = "icicle.animationClip:moves.ianim";
  const json = {
    duration: 2,
    targetPaths: { [HIPS]: "Hips" },
    channels: [{ target: HIPS, path: "translation", times: [0, 2], values: [0, 0, 0, 4, 0, 0] }],
  };
  await client.call("asset.write", { path: "moves.ianim", json });
  const text = new TextDecoder().decode(await source.read("moves.ianim"));
  expect(text).toMatch(/^duration = 2$/m);
  expect(await client.call("asset.read", { path: "moves.ianim" })).toEqual({ json });
  await client.call("asset.load", { ref });
  await app.assets.settled();
  app.step(0);
  expect((await client.call("animation.clip_channels", { clip: ref })).channels).toEqual([
    {
      target: HIPS,
      path: "translation",
      interpolation: "linear",
      times: [0, 2],
      values: [0, 0, 0, 4, 0, 0],
    },
  ]);
  await client.call("animation.preview", { entity: "a", clip: ref, time: 1 });
  expect((await pose(client, "a")).translation).toEqual([2, 0, 0]);

  const moved = { ...json, channels: [{ ...json.channels[0], times: [0, 1] }] };
  await client.call("asset.preview", { ref, json: moved });
  await app.assets.settled();
  app.step(0);
  expect((await client.call("animation.clip_channels", { clip: ref })).channels[0]?.times).toEqual([
    0, 1,
  ]);
  expect(await client.call("asset.read", { path: "moves.ianim" })).toEqual({ json });
});

test("animation.clip_keys reads in Play Mode and on a read-only connection, and leaves out Target paths a clip does not record", async () => {
  const { app } = await puppets("play");
  const readOnly = createInspectionClient(serveInspection(app, { readOnly: true }));
  expect(await readOnly.call("animation.clip_keys", { clip: CLIP })).toEqual({
    clip: CLIP,
    duration: 2,
    targets: [
      { target: HIPS, paths: ["translation"], times: [0, 2] },
      { target: FACE, paths: ["morphWeights"], times: [0, 2] },
    ],
  });
  await app.dispose();
});

test.each([
  ["a bad reference", "walk", "icicle.invalid_params", undefined],
  ["another Asset Kind", "icicle.scene:puppet.iscene", "icicle.invalid_params", undefined],
  [
    "a loading clip",
    "icicle.animationClip:later.clip",
    "icicle.bad_state",
    "Step the App until it is ready, then call again.",
  ],
  ["a failed clip", "icicle.animationClip:missing.clip", "icicle.bad_state", undefined],
])("animation.clip_keys with %s fails at clip", async (_, clip, kind, hint) => {
  const { client } = await previewed();
  const error = await client.call("animation.clip_keys", { clip }).catch((e) => e);
  expect(error).toMatchObject({ kind, path: "clip" });
  expect(error.hint).toBe(hint);
});

test("rpc.discover lists the pose preview methods of icicle.animation, its state a read, and a Plugin may replace them", async () => {
  const { client } = await puppets();
  const { methods } = await client.call("rpc.discover", {});
  expect(
    methods
      .filter((m) => m.name.startsWith("animation."))
      .map((m) => [m.name, m["x-icicle-effect"], m["x-icicle-plugin"]]),
  ).toEqual([
    ["animation.clear_preview", "write", "icicle.animation"],
    ["animation.clear_preview_for", "write", "icicle.animation"],
    ["animation.clip_channels", "read", "icicle.animation"],
    ["animation.clip_keys", "read", "icicle.animation"],
    ["animation.preview", "write", "icicle.animation"],
    ["animation.preview_state", "read", "icicle.animation"],
  ]);
  expect(methods.find((m) => m.name === "animation.preview_state")?.result.schema).toMatchObject({
    properties: {
      updates: {
        type: "array",
        items: {
          properties: {
            preview: {
              anyOf: [
                {
                  properties: {
                    entity: { type: "integer" },
                    clip: { type: "string" },
                    time: { type: "number" },
                    duration: { type: "number" },
                  },
                },
                { const: null },
              ],
            },
            instance: {
              anyOf: [
                {
                  properties: {
                    entity: { type: "integer" },
                    state: { enum: ["loading", "ready", "unavailable"] },
                    reason: { type: "string" },
                  },
                },
                { const: null },
              ],
            },
          },
        },
      },
    },
  });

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

test("the v1 SpawnedScene migrates as an unverified spawn and stays out of Scene state", async () => {
  const { client } = await puppets();
  const { components } = await client.call("registry.schema");
  expect(components["icicle.SpawnedScene"]).toMatchObject({
    "x-icicle": { version: 2, derived: true },
  });
  expect(SpawnedScene.migrate[1]?.({ scene: 7 } as never)).toEqual({ scene: 7, spawn: 0 });
  const { scene } = await client.call("scene.save");
  expect(scene?.components["icicle.SceneInstance"]).toBe(1);
  expect(scene?.components["icicle.SpawnedScene"]).toBeUndefined();
});

test("repose ends replaced or cleared layers with end hooks while keeping unchanged layers", async () => {
  const { app, client } = await puppets();
  const root = await idOf(client, "a");
  const events: string[] = [];
  const makePose = (label: string): PoseLayer => ({
    clip: CLIP,
    time: 0,
    duration: 2,
    apply: () => void events.push(`apply:${label}`),
    end: (w) => {
      expect(w).toBe(app.world);
      events.push(`end:${label}`);
    },
  });
  const makeExpr = (label: string): ExpressionLayer => ({
    weights: [],
    apply: () => void events.push(`apply:${label}`),
    end: (w) => {
      expect(w).toBe(app.world);
      events.push(`end:${label}`);
    },
  });

  const pose1 = makePose("pose1");
  const pose2 = makePose("pose2");
  const expr1 = makeExpr("expr1");
  const expr2 = makeExpr("expr2");

  repose(app.world, root, pose1, expr1);
  expect(events).toEqual(["apply:pose1", "apply:expr1"]);

  events.length = 0;
  repose(app.world, root, pose2, expr1);
  expect(events).toEqual(["end:pose1", "apply:pose2", "apply:expr1"]);

  events.length = 0;
  repose(app.world, root, pose2, expr2);
  expect(events).toEqual(["end:expr1", "apply:pose2", "apply:expr2"]);

  events.length = 0;
  repose(app.world, root, pose2, undefined);
  expect(events).toEqual(["end:expr2", "apply:pose2"]);

  events.length = 0;
  repose(app.world, root, undefined, undefined);
  expect(events).toEqual(["end:pose2"]);
  expect(previews.has(app.world)).toBe(false);
});
