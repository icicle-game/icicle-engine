// The test stands in for the Host: it builds an App and serves it to the Editor's client.
import {
  type Changes,
  ComponentKind,
  component,
  createApp,
  createInspectionClient,
  definePlugin,
  enumOf,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { entityName, entityTree, runtimeHidden, type TreeEntity, topmost } from "./entity-tree.ts";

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
    components: ["icicle.SceneId"],
  });
  expect(tree.entities().get(lid as number)).toEqual({
    entity: lid,
    parent: crate,
    components: ["icicle.ChildOf"],
  });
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
  expect(tree.entities().get(child.entity)).toEqual({
    entity: child.entity,
    components: ["icicle.GlobalTransform", "icicle.Transform"],
  });
  await settled();
  expect(tree.entities().get(parent.entity)).toEqual({
    entity: parent.entity,
    sceneId: "parent",
    components: ["icicle.SceneId"],
  });

  await agent.call("world.insert_components", {
    entity: child.entity,
    components: { "icicle.ChildOf": { parent: "parent" } },
  });
  await settled();
  // Reading the new parent back keeps the Component names the Change Feed gave.
  expect(tree.entities().get(child.entity)).toEqual({
    entity: child.entity,
    parent: parent.entity,
    components: ["icicle.ChildOf", "icicle.GlobalTransform", "icicle.Transform"],
  });

  await agent.call("world.remove_components", {
    entity: child.entity,
    components: ["icicle.GlobalTransform", "icicle.Transform"],
  });
  await settled();
  expect(tree.entities().get(child.entity)?.components).toEqual(["icicle.ChildOf"]);

  await agent.call("world.despawn_entity", { entity: "parent" });
  await settled();
  expect([...tree.entities().keys()]).toEqual([]);
});

/** Stands in for the render Plugin that owns Visibility. */
const Visibility = definePlugin({
  name: "icicle.visibility",
  build(app) {
    app.add(
      ComponentKind,
      component("icicle.Visibility", 1, { mode: enumOf("inherited", "hidden") }),
    );
  },
});

test("an Entity whose Visibility, or an ancestor's, is hidden is hidden at run time, as the Change Feed follows", async () => {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin, Visibility] });
  await app.start();
  const agent = createInspectionClient(serveInspection(app));
  const updates: Promise<void>[] = [];
  const editor = createInspectionClient(
    serveInspection(app, {
      notify: (message) => {
        updates.push(tree.apply(JSON.parse(message).params.result as Changes));
      },
    }),
  );
  const tree = entityTree(editor, { visibility: true });
  await editor.call("rpc.subscribe", { method: "world.changes" });
  await agent.call("world.apply", {
    ops: [
      { op: "spawn", components: { "icicle.Visibility": { mode: "hidden" } }, sceneId: "shed" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "shed" } }, sceneId: "rake" },
      { op: "spawn", components: {}, sceneId: "well" },
    ],
  });
  await tree.load();
  const hidden = () =>
    [...tree.entities().values()].map((e) => [e.sceneId, runtimeHidden(e, tree.entities())]);
  expect(hidden()).toEqual([
    ["shed", true],
    ["rake", true],
    ["well", false],
  ]);

  await agent.call("world.mutate_components", {
    entity: "shed",
    components: { "icicle.Visibility": { mode: "inherited" } },
  });
  await agent.call("world.insert_components", {
    entity: "well",
    components: { "icicle.Visibility": { mode: "hidden" } },
  });
  await Promise.all(updates.splice(0));
  expect(hidden()).toEqual([
    ["shed", false],
    ["rake", false],
    ["well", true],
  ]);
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
      { kind: "spawn", entity: a, components: ["icicle.SceneId"], sceneId: "a" },
      { kind: "spawn", entity: b, components: ["icicle.SceneId"], sceneId: "b" },
    ],
    changed: [],
  });

  expect([...tree.entities().values()]).toEqual([
    { entity: a, sceneId: "a", components: ["icicle.SceneId"] },
    { entity: b, sceneId: "b", components: ["icicle.SceneId"] },
  ]);
});

test("an Entity moved among its siblings keeps its Components in the tree", async () => {
  const { app, agent } = await start();
  const { results } = await agent.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "p" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "~0" } }, sceneId: "c" },
    ],
  });
  const c = results[1]?.entity as number;
  const tree = entityTree(createInspectionClient(serveInspection(app)));
  await tree.load();
  const before = tree.entities().get(c);

  await tree.apply({
    cursor: "",
    structural: [{ kind: "reorder", entity: c, components: ["icicle.ChildOf"] }],
    changed: [],
  });

  expect(before?.components).toContain("icicle.ChildOf");
  expect(tree.entities().get(c)).toEqual(before);
});

test("the tree holds the Hierarchy order, read again as the Change Feed moves, spawns or reparents Entities", async () => {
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
  const { results } = await agent.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "p" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "~0" } }, sceneId: "a" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "~0" } }, sceneId: "b" },
      { op: "spawn", components: {}, sceneId: "q" },
    ],
  });
  const [p, a, b, q] = results.map((r) => r?.entity as number);
  await tree.load();
  await Promise.all(updates.splice(0));
  const inOrder = () => [...tree.order()].sort((x, y) => x[1] - y[1]).map(([e]) => e);
  expect(inOrder()).toEqual([p, a, b, q]);

  await agent.call("world.reparent_entity", { entity: "b", parent: "p", before: "a" });
  await Promise.all(updates.splice(0));
  expect(inOrder()).toEqual([p, b, a, q]);

  await agent.call("world.reparent_entity", { entity: "q", parent: null, before: "p" });
  await Promise.all(updates.splice(0));
  expect(inOrder()).toEqual([q, p, b, a]);

  await agent.call("world.insert_components", {
    entity: "q",
    components: { "icicle.ChildOf": { parent: "a" } },
  });
  await Promise.all(updates.splice(0));
  expect(inOrder()).toEqual([p, b, a, q]);

  const { entity: r } = await agent.call("world.spawn_entity", { components: {} });
  await Promise.all(updates.splice(0));
  expect(inOrder()).toEqual([p, b, a, q, r]);
});

test("of a parent and its child both selected, the topmost is the parent alone, in Selection order", () => {
  const at = (entity: number, parent?: number): TreeEntity => ({
    entity,
    components: [],
    ...(parent !== undefined && { parent }),
  });
  const entities = new Map([
    [1, at(1)],
    [2, at(2, 1)],
    [3, at(3)],
    [4, at(4, 2)],
  ]);
  expect(topmost([at(2, 1), at(3), at(1), at(4, 2)], entities).map((e) => e.entity)).toEqual([
    3, 1,
  ]);
});
