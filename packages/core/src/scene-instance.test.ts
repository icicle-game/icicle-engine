import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { AssetSourceKind, memoryAssetSource } from "./asset.ts";
import { ComponentKind, component, type Entity, f32 } from "./component.ts";
import { ChildOf, Hierarchy } from "./hierarchy.ts";
import { definePlugin } from "./plugin.ts";
import { loadScene, SceneId, saveScene, worldHash } from "./scene.ts";
import { SceneInstance } from "./scene-instance.ts";
import type { WorldData } from "./world.ts";

const Health = component("game.Health", 1, { hp: f32 });

const crate = JSON.stringify({
  format: "icicle.scene@1",
  components: { "game.Health": 1, "icicle.ChildOf": 1 },
  entities: [
    { id: "Lid", components: { "icicle.ChildOf": { parent: "Crate" } } },
    { id: "Crate", components: { "game.Health": { hp: 5 } } },
  ],
});

async function crateApp() {
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Health);
      app.add(AssetSourceKind, memoryAssetSource("game.files", { "crate.scene.json": crate }));
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  return app;
}

const childrenOf = (app: { world: unknown }, parent: Entity): readonly Entity[] =>
  (app.world as WorldData).resource(Hierarchy)?.children(parent) ?? [];

test("a Scene Instance spawns its Scene under it once the Scene loads, outside the World Hash and saved Scenes", async () => {
  const app = await crateApp();
  const scene = app.assets.load("icicle.scene:crate.scene.json");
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
