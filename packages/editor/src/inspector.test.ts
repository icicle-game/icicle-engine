// The test stands in for the Host: it builds an App and serves it to the Editor's client.
import {
  AssetSourceKind,
  type Changes,
  ComponentKind,
  component,
  createApp,
  createInspectionClient,
  definePlugin,
  f32,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { inspector } from "./inspector.ts";

test("the inspector shows the selected Entity's Components and follows other clients' writes to them", async () => {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const agent = createInspectionClient(serveInspection(app));
  const updates: Promise<void>[] = [];
  const editor = createInspectionClient(
    serveInspection(app, {
      notify: (message) => {
        updates.push(inspect.apply(JSON.parse(message).params.result as Changes));
      },
    }),
  );
  const inspect = inspector(editor);
  await editor.call("rpc.subscribe", { method: "world.changes" });
  const settled = () => Promise.all(updates.splice(0));

  const { entity } = await agent.call("world.spawn_entity", {
    components: { "icicle.Transform": { translation: [1, 2, 3] } },
    sceneId: "crate",
  });
  await settled();
  await inspect.select(entity);
  expect(inspect.selected.value).toEqual({ entity, sceneId: "crate" });
  expect(inspect.components.value["icicle.Transform"]).toMatchObject({ translation: [1, 2, 3] });

  await agent.call("world.mutate_components", {
    entity: "crate",
    components: { "icicle.Transform": { translation: [4, 5, 6] } },
  });
  await settled();
  expect(inspect.components.value["icicle.Transform"]).toMatchObject({ translation: [4, 5, 6] });

  await agent.call("world.despawn_entity", { entity: "crate" });
  await settled();
  expect(inspect.selected.value).toBeUndefined();
  expect(inspect.components.value).toEqual({});
});

test("selecting an Entity that is gone leaves nothing selected", async () => {
  const app = createApp({ plugins: [InspectionPlugin] });
  await app.start();
  const inspect = inspector(createInspectionClient(serveInspection(app)));
  await inspect.select(42);
  expect(inspect.selected.value).toBeUndefined();
});

test("a change to the Entity selected before does not take the Selection back from one still being read", async () => {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const spawn = async (sceneId: string) =>
    (await client.call("world.spawn_entity", { components: { "icicle.Transform": {} }, sceneId }))
      .entity;
  const [first, second] = [await spawn("first"), await spawn("second")];
  const inspect = inspector(client);
  await inspect.select(first);

  // A Change Feed read touching `first` arrives while `second` is being selected.
  const selecting = inspect.select(second);
  const changes: Changes = {
    cursor: "",
    structural: [],
    changed: [{ entity: first, components: ["icicle.Transform"] }],
  };
  await Promise.all([selecting, inspect.apply(changes)]);

  expect(inspect.selected.value).toEqual({ entity: second, sceneId: "second" });
});

test("the Selection changes only when another Entity is selected, not when the selected one is read again", async () => {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { entity } = await client.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "crate",
  });
  const inspect = inspector(client);
  const selections: unknown[] = [];
  inspect.selected.subscribe((s) => selections.push(s));

  await inspect.select(entity);
  await client.call("world.mutate_components", {
    entity,
    components: { "icicle.Transform": { translation: [1, 0, 0] } },
  });
  await inspect.apply({
    cursor: "",
    structural: [],
    changed: [{ entity, components: ["icicle.Transform"] }],
  });
  await inspect.select("crate");

  expect(inspect.components.value["icicle.Transform"]).toMatchObject({ translation: [1, 0, 0] });
  expect(selections).toEqual([undefined, { entity, sceneId: "crate" }]);
});

test("a Scene Instance's subtree spawned again by a reload keeps the Selection on the Entity of the same Scene Id", async () => {
  const crate = (hp: number) =>
    new TextEncoder().encode(
      JSON.stringify({
        format: "icicle.scene@1",
        components: { "game.Health": 1 },
        entities: [{ id: "Crate", components: { "game.Health": { hp } } }],
      }),
    );
  const files = memoryAssetSource("game.files", { "crate.scene.json": crate(5) });
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, component("game.Health", 1, { hp: f32 }));
      app.add(AssetSourceKind, files);
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const updates: Promise<void>[] = [];
  const client = createInspectionClient(
    serveInspection(app, {
      notify: (message) => {
        updates.push(inspect.apply(JSON.parse(message).params.result as Changes));
      },
    }),
  );
  const inspect = inspector(client);
  await client.call("rpc.subscribe", { method: "world.changes" });
  await client.call("world.spawn_entity", {
    components: { "icicle.SceneInstance": { scene: "icicle.scene:crate.scene.json" } },
    sceneId: "left",
  });
  await app.assets.settled();
  app.step(0);
  await Promise.all(updates.splice(0));
  await inspect.select("left/Crate");
  const before = inspect.selected.value?.entity;

  await files.write?.("crate.scene.json", crate(9));
  await client.call("asset.reload", { ref: "icicle.scene:crate.scene.json" });
  await app.assets.settled();
  app.step(0);
  await Promise.all(updates.splice(0));

  const { entity } = await client.call("world.get_components", { entity: "left/Crate" });
  expect(entity).not.toBe(before);
  expect(inspect.selected.value).toEqual({ entity, sceneId: "left/Crate" });
  expect(inspect.components.value["game.Health"]).toEqual({ hp: 9 });
});
