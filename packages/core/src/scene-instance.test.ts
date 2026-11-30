import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  AssetSourceKind,
  asset,
  memoryAssetSource,
} from "./asset.ts";
import { array, ComponentKind, defineComponent, type Entity, f32 } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { definePlugin } from "./plugin.ts";
import { loadScene, saveScene, worldHash } from "./scene.ts";
import { SceneId } from "./scene-id.ts";
import { instanceState, readyInstance, SceneInstance } from "./scene-instance.ts";
import { tomlText } from "./toml.ts";
import { Transform, TransformPlugin } from "./transform.ts";
import type { WorldData } from "./world.ts";

const Health = defineComponent("game.Health", { hp: f32 });

const crate = tomlText({
  format: "icicle.scene@1",
  components: { "game.Health": 1, "icicle.ChildOf": 1 },
  entities: [
    { id: "Lid", components: { "icicle.ChildOf": { parent: "Crate" } } },
    { id: "Crate", components: { "game.Health": { hp: 5 } } },
  ],
});

async function crateApp(files = memoryAssetSource("game.files", { "crate.scene.toml": crate })) {
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Health);
      app.add(AssetSourceKind, files);
    },
  });
  const app = createApp({ plugins: [TransformPlugin, game] });
  await app.start();
  return app;
}

/** The crate Scene after an edit: the root renamed and moved, the lid gone, a plank added. */
const editedCrate = tomlText({
  format: "icicle.scene@1",
  components: { "game.Health": 1, "icicle.ChildOf": 1, "icicle.Transform": 1 },
  entities: [
    {
      id: "Box",
      components: {
        "game.Health": { hp: 9 },
        "icicle.Transform": { translation: [1, 2, 3], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
      },
    },
    { id: "Plank", components: { "icicle.ChildOf": { parent: "Box" } } },
  ],
});

/** Each Entity under `e`, depth first, as its Scene Id and Components of interest. */
const subtree = (app: { world: unknown }, e: Entity): unknown[] =>
  childrenOf(app, e).flatMap((child) => [
    {
      id: (app.world as WorldData).get(child, SceneId),
      health: (app.world as WorldData).get(child, Health),
      translation: ((app.world as WorldData).get(child, Transform) as { translation?: unknown })
        ?.translation,
    },
    ...subtree(app, child),
  ]);

async function spawnedCrate() {
  const files = memoryAssetSource("game.files", { "crate.scene.toml": crate });
  const app = await crateApp(files);
  const scene = app.assets.load("icicle.scene:crate.scene.toml");
  const instance = app.world.spawn([SceneId, "left"], [SceneInstance, { scene }]);
  await app.assets.settled();
  app.step(0);
  const edit = async (json: string) =>
    files.write?.("crate.scene.toml", new TextEncoder().encode(json));
  return { app, instance, edit };
}

const childrenOf = (app: { world: unknown }, parent: Entity): readonly Entity[] =>
  (app.world as WorldData).children(parent);

test("a Scene Instance spawns its Scene under it once the Scene loads, outside the World Hash and saved Scenes", async () => {
  const app = await crateApp();
  const scene = app.assets.load("icicle.scene:crate.scene.toml");
  const named = app.world.spawn([SceneId, "left"], [SceneInstance, { scene }]);
  const anonymous = app.world.spawn([SceneInstance, { scene }]);
  app.step(0);
  expect(childrenOf(app, named)).toEqual([]);

  await app.assets.settled();
  app.step(0);
  const [root] = childrenOf(app, named);
  const [lid] = childrenOf(app, root as Entity);
  expect(app.world.get(root as Entity, SceneId)).toBe("left/Crate");
  expect(app.world.get(root as Entity, Health)).toEqual({ hp: 5 });
  expect(app.world.get(lid as Entity, SceneId)).toBe("left/Lid");
  // Without a Scene Id of its own, the instance gives its subtree none, so instances never clash.
  const [other] = childrenOf(app, anonymous);
  expect(app.world.get(other as Entity, Health)).toEqual({ hp: 5 });
  expect(app.world.get(other as Entity, SceneId)).toBeUndefined();
  app.step(0);
  expect(childrenOf(app, named)).toHaveLength(1);

  const hash = worldHash(app.world).hash;
  const saved = saveScene(app.world).scene;
  for (const e of [root, other]) app.world.despawn(e as Entity);
  expect(worldHash(app.world).hash).toBe(hash);
  expect(saveScene(app.world).scene).toEqual(saved);

  const loaded = await crateApp();
  loadScene(loaded.world, JSON.parse(JSON.stringify(saved)));
  await loaded.assets.settled();
  loaded.step(0);
  const left = [...(loaded.world as WorldData).archetypes]
    .flatMap((a) => [...a.chunks])
    .flatMap((c) => [...c.entities.subarray(0, c.length)])
    .find((e) => loaded.world.get(e, SceneId) === "left/Crate");
  expect(left).toBeDefined();
  expect(loaded.world.get(left as Entity, ChildOf)).toBeDefined();
  expect(saveScene(loaded.world).scene.entities).toEqual(saved.entities);
});

test("a Scene Instance's subtree is spawned again from its Scene's new content after a reload", async () => {
  const { app, instance, edit } = await spawnedCrate();
  const before = [...childrenOf(app, instance)];
  expect(subtree(app, instance)).toEqual([
    { id: "left/Crate", health: { hp: 5 }, translation: undefined },
    { id: "left/Lid", health: undefined, translation: undefined },
  ]);

  await edit(editedCrate);
  app.assets.reload("icicle.scene:crate.scene.toml");
  await app.assets.settled();
  app.step(0);
  expect(subtree(app, instance)).toEqual([
    { id: "left/Box", health: { hp: 9 }, translation: [1, 2, 3] },
    { id: "left/Plank", health: undefined, translation: undefined },
  ]);
  for (const e of before) expect(app.world.alive(e)).toBe(false);
});

test("a failed reload of a Scene keeps its Scene Instances' subtrees and logs why", async () => {
  const { app, instance, edit } = await spawnedCrate();
  const before = [...childrenOf(app, instance)];
  const spawned = subtree(app, instance);

  await edit("{ not json");
  app.assets.reload("icicle.scene:crate.scene.toml");
  await app.assets.settled();
  app.step(0);
  expect(childrenOf(app, instance)).toEqual(before);
  expect(subtree(app, instance)).toEqual(spawned);
  const [record] = app.log.read({ level: "error" }).records;
  expect(record?.msg).toMatch(
    /^Asset "icicle\.scene:crate\.scene\.toml" failed to load: line 1, column 1/,
  );
});

test("a Scene holding an instance of itself spawns one level, logs why, and stops growing", async () => {
  const nest = tomlText({
    format: "icicle.scene@1",
    components: { "game.Health": 1, "icicle.SceneInstance": 1 },
    entities: [
      {
        id: "Inner",
        components: {
          "game.Health": { hp: 1 },
          "icicle.SceneInstance": { scene: "icicle.scene:nest.scene.toml" },
        },
      },
    ],
  });
  const app = await crateApp(memoryAssetSource("game.files", { "nest.scene.toml": nest }));
  const scene = app.assets.load("icicle.scene:nest.scene.toml");
  const outer = app.world.spawn([SceneId, "outer"], [SceneInstance, { scene }]);
  await app.assets.settled();
  for (let i = 0; i < 4; i++) app.step(0);

  expect(subtree(app, outer)).toEqual([
    { id: "outer/Inner", health: { hp: 1 }, translation: undefined },
  ]);
  const [inner] = childrenOf(app, outer);
  const records = app.log.read({ level: "error" }).records.map((r) => r.msg);
  expect(records).toEqual([
    `Scene Instance ${inner} cannot spawn icicle.scene:nest.scene.toml: it is inside an instance of the same Scene.`,
  ]);
});

test("the World Hash after a rebuild matches a World that spawned the new content directly", async () => {
  const { app, edit } = await spawnedCrate();
  await edit(editedCrate);
  app.assets.reload("icicle.scene:crate.scene.toml");
  await app.assets.settled();
  app.step(0);

  const direct = await crateApp(
    memoryAssetSource("game.files", { "crate.scene.toml": editedCrate }),
  );
  const scene = direct.assets.load("icicle.scene:crate.scene.toml");
  direct.world.spawn([SceneId, "left"], [SceneInstance, { scene }]);
  await direct.assets.settled();
  // As many Steps as the rebuilt World took, since the frame count is state.
  direct.step(0);
  direct.step(0);
  expect(worldHash(app.world).hash).toBe(worldHash(direct.world).hash);
});

test("a Release keeps the subtree, and loading the Scene again spawns it from the new content", async () => {
  const { app, instance, edit } = await spawnedCrate();
  const spawned = subtree(app, instance);
  app.assets.release("icicle.scene:crate.scene.toml");
  app.step(0);
  app.step(0);
  expect(subtree(app, instance)).toEqual(spawned);

  await edit(editedCrate);
  app.assets.load("icicle.scene:crate.scene.toml");
  await app.assets.settled();
  app.step(0);
  expect(subtree(app, instance)).toEqual([
    { id: "left/Box", health: { hp: 9 }, translation: [1, 2, 3] },
    { id: "left/Plank", health: undefined, translation: undefined },
  ]);
});

test("a Release undone by a load before the next Step keeps the subtree without reading the Scene again", async () => {
  const { app, instance, edit } = await spawnedCrate();
  const spawned = subtree(app, instance);
  await edit(editedCrate);
  app.assets.release("icicle.scene:crate.scene.toml");
  app.assets.load("icicle.scene:crate.scene.toml");
  await app.assets.settled();
  app.step(0);
  app.step(0);
  expect(subtree(app, instance)).toEqual(spawned);
});

test("a Scene loads the Assets its Entities' fields and array items refer to, before any Scene Instance spawns it", async () => {
  const text: AssetKind<string> = { id: "game.text", decode: (b) => new TextDecoder().decode(b) };
  const Label = defineComponent("game.Label", { text: asset("game.text") });
  const Pages = defineComponent("game.Pages", { pages: array(asset("game.text"), 2) });
  const scene = tomlText({
    format: "icicle.scene@1",
    components: { "game.Label": 1, "game.Pages": 1, "game.Unknown": 1 },
    entities: [
      { id: "Sign", components: { "game.Label": { text: "game.text:a.txt" } } },
      {
        id: "Book",
        components: {
          "game.Pages": { pages: ["", "game.text:b.txt"] },
          // Spawning reports what is wrong with these; loading the Scene leaves them alone.
          "game.Label": { text: "game.other:c.txt" },
          "game.Unknown": { text: "game.text:d.txt" },
        },
      },
    ],
  });
  const files = { "sign.scene.toml": scene, "a.txt": "A", "b.txt": "B" };
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Label).add(ComponentKind, Pages).add(AssetKindKind, text);
      app.add(AssetSourceKind, memoryAssetSource("game.files", files));
    },
  });
  const app = createApp({ plugins: [TransformPlugin, game] });
  await app.start();
  const handle = app.assets.load("icicle.scene:sign.scene.toml");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.dependsOn(handle).map((h) => app.assets.info(h))).toMatchObject([
    { ref: "game.text:a.txt", state: "ready" },
    { ref: "game.text:b.txt", state: "ready" },
  ]);
});

test("instanceState and readyInstance report readiness across own and nested Scene Instances", async () => {
  const outer = tomlText({
    format: "icicle.scene@1",
    components: { "icicle.SceneInstance": 1 },
    entities: [
      {
        id: "Inner",
        components: { "icicle.SceneInstance": { scene: "icicle.scene:crate.scene.toml" } },
      },
    ],
  });
  const app = await crateApp(
    memoryAssetSource("game.files", { "crate.scene.toml": crate, "outer.scene.toml": outer }),
  );
  const plain = app.world.spawn();
  const empty = app.world.spawn([SceneInstance, { scene: 0 }]);
  const nested = app.world.spawn([
    SceneInstance,
    { scene: app.assets.load("icicle.scene:outer.scene.toml") },
  ]);

  expect(instanceState(app.world, plain)).toBeNull();
  expect(() => readyInstance(app.world, plain)).toThrow(/not a Scene Instance/);
  expect(instanceState(app.world, empty)).toEqual({
    entity: empty,
    state: "unavailable",
    reason: expect.stringContaining("has no Scene"),
  });
  expect(() => readyInstance(app.world, empty)).toThrow(/has no Scene/);

  expect(instanceState(app.world, nested)).toEqual({ entity: nested, state: "loading" });
  expect(() => readyInstance(app.world, nested)).toThrow(/has not spawned its Scene/);

  await app.assets.settled();
  app.step(0);
  // Outer has spawned, but its nested Scene Instance has not yet spawned.
  expect(instanceState(app.world, nested)).toEqual({ entity: nested, state: "loading" });
  expect(() => readyInstance(app.world, nested)).toThrow(/has not spawned its Scene/);

  app.step(0);
  expect(instanceState(app.world, nested)).toEqual({ entity: nested, state: "ready" });
  expect(() => readyInstance(app.world, nested)).not.toThrow();
});
