// The test stands in for the Host: it builds an App and serves it to the Editor's client.
import {
  type Changes,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { duplicateOps, entityName, entityTree } from "./entity-tree.ts";

async function start() {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const agent = createInspectionClient(serveInspection(app));
  return { app, agent };
}

test("an Entity is named by the last segment of its Scene Id, or else by its number", () => {
  expect(entityName({ entity: 7, sceneId: "level/crate" })).toBe("crate");
  expect(entityName({ entity: 7 })).toBe("#7");
});

test("a fresh Scene Id is the name given and the lowest number no Entity has", async () => {
  const { app, agent } = await start();
  await agent.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "Transform-1" },
      { op: "spawn", components: {}, sceneId: "Transform-3" },
    ],
  });
  const tree = entityTree(createInspectionClient(serveInspection(app)));
  await tree.load();
  expect(tree.freshSceneId("Transform")).toBe("Transform-2");
});

test("a Scene Id handed out is not handed out again before the tree hears of its Entity", async () => {
  const { app } = await start();
  const tree = entityTree(createInspectionClient(serveInspection(app)));
  await tree.load();
  expect([tree.freshSceneId("Transform"), tree.freshSceneId("Transform")]).toEqual([
    "Transform-1",
    "Transform-2",
  ]);
});

test("a fresh Scene Id keeps a name with dots whole", async () => {
  const { app } = await start();
  const tree = entityTree(createInspectionClient(serveInspection(app)));
  await tree.load();
  expect(tree.freshSceneId("Cube.001")).toBe("Cube.001-1");
});

test("loading reads every Entity, page by page, with its Scene Id and parent", async () => {
  const { app, agent } = await start();
  const { results } = await agent.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "level/crate" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "level/crate" } } },
      ...Array.from({ length: 150 }, () => ({ op: "spawn" as const, components: {} })),
    ],
  });
  const [crate, lid] = results.map((r) => r?.entity as number);

  const tree = entityTree(createInspectionClient(serveInspection(app)));
  await tree.load();

  expect(tree.entities().size).toBe(152);
  expect(tree.entities().get(crate as number)).toEqual({
    entity: crate,
    sceneId: "level/crate",
  });
  expect(tree.entities().get(lid as number)).toEqual({ entity: lid, parent: crate });
});

test("the tree follows another client's spawns, reparents and despawns through the Change Feed", async () => {
  const { app, agent } = await start();
  const updates: Promise<void>[] = [];
  const editor = createInspectionClient(
    serveInspection(app, {
      notify: (message) => {
        updates.push(tree.apply(JSON.parse(message).params.result as Changes));
      },
    }),
  );
  const tree = entityTree(editor);
  await editor.call("rpc.subscribe", { method: "world.changes" });
  await tree.load();
  const settled = () => Promise.all(updates.splice(0));

  const parent = await agent.call("world.spawn_entity", { components: {}, sceneId: "parent" });
  const child = await agent.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
  });
  // A spawn is in the tree as soon as its notification is, before the Editor asks about it.
  expect(tree.entities().get(child.entity)).toEqual({ entity: child.entity });
  await settled();
  expect(tree.entities().get(parent.entity)).toEqual({
    entity: parent.entity,
    sceneId: "parent",
  });

  await agent.call("world.insert_components", {
    entity: child.entity,
    components: { "icicle.ChildOf": { parent: "parent" } },
  });
  await settled();
  expect(tree.entities().get(child.entity)).toEqual({
    entity: child.entity,
    parent: parent.entity,
  });

  await agent.call("world.despawn_entity", { entity: "parent" });
  await settled();
  expect([...tree.entities().keys()]).toEqual([]);
});

test("reads of several Entities that land together all show in the tree", async () => {
  const { app, agent } = await start();
  const tree = entityTree(createInspectionClient(serveInspection(app)));
  await tree.load();
  const { results } = await agent.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "a" },
      { op: "spawn", components: {}, sceneId: "b" },
    ],
  });
  const [a, b] = results.map((r) => r?.entity as number) as [number, number];

  await tree.apply({
    cursor: "",
    structural: [
      { kind: "spawn", entity: a, components: [], sceneId: "a" },
      { kind: "spawn", entity: b, components: [], sceneId: "b" },
    ],
    changed: [],
  });

  expect([...tree.entities().values()]).toEqual([
    { entity: a, sceneId: "a" },
    { entity: b, sceneId: "b" },
  ]);
});

const schemas = {
  "icicle.Transform": { "x-icicle": { derived: false } },
  "icicle.GlobalTransform": { "x-icicle": { derived: true } },
  "icicle.ChildOf": { "x-icicle": { derived: false } },
  "icicle.SceneId": { "x-icicle": { derived: false } },
  "icicle.SceneInstance": { "x-icicle": { derived: false } },
};
const t = { translation: [1, 2, 3] };
const g = { matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0] };

test("a duplicate copies the Entity and its subtree in one batch, each child under its parent's copy", () => {
  const ops = duplicateOps(
    [
      {
        entity: 5,
        sceneId: "level/crate-2",
        components: {
          "icicle.Transform": t,
          "icicle.GlobalTransform": g,
          "icicle.ChildOf": { parent: 1 },
          "icicle.SceneId": "level/crate-2",
        },
      },
      { entity: 6, components: { "icicle.Transform": t, "icicle.ChildOf": { parent: 5 } } },
      { entity: 7, sceneId: "bolt", components: { "icicle.ChildOf": { parent: 6 } } },
    ],
    schemas,
    (name) => `${name}-9`,
  );
  expect(ops).toEqual([
    {
      op: "spawn",
      components: { "icicle.Transform": t, "icicle.ChildOf": { parent: 1 } },
      sceneId: "crate-9",
    },
    { op: "spawn", components: { "icicle.Transform": t, "icicle.ChildOf": { parent: "~0" } } },
    { op: "spawn", components: { "icicle.ChildOf": { parent: "~1" } }, sceneId: "bolt-9" },
  ]);
});

test("a duplicate of a Scene Instance leaves out its derived descendants", () => {
  const ops = duplicateOps(
    [
      { entity: 5, components: { "icicle.Transform": t, "icicle.SceneInstance": { scene: 3 } } },
      { entity: 6, components: { "icicle.Transform": t, "icicle.ChildOf": { parent: 5 } } },
      { entity: 7, components: { "icicle.ChildOf": { parent: 6 } } },
    ],
    schemas,
    (name) => name,
  );
  expect(ops).toEqual([
    { op: "spawn", components: { "icicle.Transform": t, "icicle.SceneInstance": { scene: 3 } } },
  ]);
});
