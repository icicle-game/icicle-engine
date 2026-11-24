// The test stands in for the Host: it builds an App and serves it to the Editor's client.
import {
  AssetSourceKind,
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
import { undoStack } from "./undo-stack.ts";

async function setup() {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const editor = createInspectionClient(serveInspection(app));
  const agent = createInspectionClient(serveInspection(app));
  await agent.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "crate",
  });
  const hash = async () => (await agent.call("world.hash")).hash;
  const x = async () =>
    (
      (await agent.call("world.get_components", { entity: "crate" })).components[
        "icicle.Transform"
      ] as { translation: number[] }
    ).translation[0];
  return { history: undoStack(editor), agent, hash, x };
}

const moveTo = (x: number) =>
  [
    {
      op: "mutate",
      entity: "crate",
      components: { "icicle.Transform": { translation: [x, 0, 0] } },
    },
  ] as const;

test("the writes of one gesture make one Undo Group that one undo takes back and one redo replays", async () => {
  const { history, hash, x } = await setup();
  const before = await hash();
  const drag = {};
  for (let frame = 1; frame <= 30; frame++) await history.apply(moveTo(frame), drag);
  const after = await hash();

  await history.undo();
  expect(await hash()).toBe(before);
  expect(history.undoable()).toBe(false);

  await history.redo();
  expect(await x()).toBe(30);
  expect(await hash()).toBe(after);
});

test("undoing a write another client has since changed asks first; forcing it restores the value anyway", async () => {
  const { history, agent, x } = await setup();
  await history.apply(moveTo(5));
  await agent.call("world.mutate_components", {
    entity: "crate",
    components: { "icicle.Transform": { translation: [7, 0, 0] } },
  });

  await history.undo();
  expect(history.conflict()).toEqual({ entity: "crate", component: "icicle.Transform" });
  expect(await x()).toBe(7);

  await history.resolve("force");
  expect(history.conflict()).toBeUndefined();
  expect(await x()).toBe(0);
  expect(history.redoable()).toBe(true);
});

test("discarding a step that meets a conflict drops it and undoes the one before", async () => {
  const { history, agent, x } = await setup();
  await agent.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
    sceneId: "shelf",
  });
  await history.apply(moveTo(5));
  await history.apply([
    { op: "insert", entity: "crate", components: { "icicle.ChildOf": { parent: "shelf" } } },
  ]);
  await agent.call("world.remove_components", { entity: "crate", components: ["icicle.ChildOf"] });

  await history.undo();
  expect(history.conflict()).toEqual({ entity: "crate", component: "icicle.ChildOf" });

  await history.resolve("discard");
  expect(history.conflict()).toBeUndefined();
  expect(await x()).toBe(0);
  expect(history.undoable()).toBe(false);
});

test("a spawn undone and redone comes back under its Scene Id", async () => {
  const { history, agent } = await setup();
  await history.apply([{ op: "spawn", components: { "icicle.Transform": {} }, sceneId: "lamp" }]);
  await history.undo();
  await expect(agent.call("world.get_components", { entity: "lamp" })).rejects.toThrow();
  await history.redo();
  expect((await agent.call("world.get_components", { entity: "lamp" })).sceneId).toBe("lamp");
});

test("a duplicate with unnamed children undoes, redoes and undoes again", async () => {
  const { history, agent, hash } = await setup();
  await agent.call("world.apply", {
    ops: [
      { op: "spawn", components: { "icicle.ChildOf": { parent: "crate" } } },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "~0" } } },
    ],
  });
  const before = await hash();
  history.record((await agent.call("world.duplicate", { entity: "crate" })).inverse);
  const copied = await hash();

  await history.undo();
  expect(await hash()).toBe(before);
  await history.redo();
  expect(await hash()).toBe(copied);
  await history.undo();
  expect(await hash()).toBe(before);
});

test("after a reload spawns a Scene Instance's subtree again, undo and redo act on the new Entity of the same Scene Id", async () => {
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
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.spawn_entity", {
    components: { "icicle.SceneInstance": { scene: "icicle.scene:crate.scene.json" } },
    sceneId: "left",
  });
  await app.assets.settled();
  app.step(0);
  const read = () => client.call("world.get_components", { entity: "left/Crate" });
  const history = undoStack(client);
  await history.apply([
    { op: "mutate", entity: "left/Crate", components: { "game.Health": { hp: 7 } } },
  ]);
  const before = (await read()).entity;

  // The edit goes into the Scene file, which then takes effect anew.
  await files.write?.("crate.scene.json", crate(7));
  await client.call("asset.reload", { ref: "icicle.scene:crate.scene.json" });
  await app.assets.settled();
  app.step(0);
  expect((await read()).entity).not.toBe(before);

  await history.undo();
  expect((await read()).components["game.Health"]).toEqual({ hp: 5 });
  await history.redo();
  expect((await read()).components["game.Health"]).toEqual({ hp: 7 });
});
