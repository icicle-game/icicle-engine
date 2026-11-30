import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { ComponentKind, defineComponent, enumOf, f32 } from "./component.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { query, write } from "./query.ts";
import { Update } from "./schedule.ts";
import { defineSystem } from "./system.ts";

const Health = defineComponent("game.Health", { hp: f32 });
const Mood = defineComponent("game.Mood", { mood: enumOf("calm", "angry") });
const heal = defineSystem({
  id: "game.heal",
  params: { q: query([write(Health)]) },
  run: ({ q }) =>
    q.forEach((h) => {
      h.hp += 1;
    }),
});

async function connect() {
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Health).add(ComponentKind, Mood).addSystems(Update, [heal]);
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("the Change Feed gives the structural and value changes since a cursor, and nothing twice", async () => {
  const { app, client } = await connect();
  const start = await client.call("world.changes", {});
  expect(start).toMatchObject({ structural: [], changed: [] });

  const a = await client.call("world.spawn_entity", { components: { "game.Health": {} } });
  const b = await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "b", components: { "game.Mood": {} } },
      { op: "insert", entity: "~0", components: { "game.Health": {} } },
    ],
  });
  const e = b.results[0]?.entity;
  const first = await client.call("world.changes", { since: start.cursor });
  expect(first.structural).toEqual([
    { kind: "spawn", entity: a.entity, components: ["game.Health"] },
    { kind: "spawn", entity: e, sceneId: "b", components: ["icicle.SceneId", "game.Mood"] },
    { kind: "insert", entity: e, components: ["game.Health"] },
  ]);
  expect(first.cursor).toBe(b.cursor);
  expect(await client.call("world.changes", { since: first.cursor })).toEqual({
    cursor: first.cursor,
    structural: [],
    changed: [],
  });

  app.step(1 / 60);
  const stepped = await client.call("world.changes", { since: first.cursor });
  expect(stepped.structural).toEqual([]);
  expect(stepped.changed).toEqual([
    { entity: a.entity, components: ["game.Health"] },
    { entity: e, components: ["game.Health"] },
  ]);

  await client.call("world.mutate_components", {
    entity: "b",
    components: { "game.Mood": { mood: "angry" } },
  });
  await client.call("world.despawn_entity", { entity: a.entity });
  const moods = await client.call("world.changes", {
    since: stepped.cursor,
    components: ["game.Mood"],
  });
  expect(moods.structural).toEqual([]);
  expect(moods.changed).toEqual([{ entity: e, components: ["game.Mood"] }]);
  const all = await client.call("world.changes", { since: stepped.cursor });
  expect(all.structural).toEqual([
    { kind: "despawn", entity: a.entity, components: ["game.Health"] },
  ]);
});

test("spawning and despawning an Entity without Components shows in the Change Feed, unless it filters by Component", async () => {
  const { client } = await connect();
  const start = await client.call("world.changes", {});
  const { entity } = await client.call("world.spawn_entity", { components: {} });
  await client.call("world.despawn_entity", { entity });
  const all = await client.call("world.changes", { since: start.cursor });
  expect(all.structural).toEqual([
    { kind: "spawn", entity, components: [] },
    { kind: "despawn", entity, components: [] },
  ]);
  const moods = await client.call("world.changes", {
    since: start.cursor,
    components: ["game.Mood"],
  });
  expect(moods.structural).toEqual([]);
});

test("spawns and despawns in the Change Feed name the Entity's Scene Id, so an Entity spawned again under it pairs with the one gone", async () => {
  const { client } = await connect();
  const start = await client.call("world.changes", {});
  const old = await client.call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  await client.call("world.insert_components", {
    entity: "lamp",
    components: { "game.Health": {} },
  });
  await client.call("world.despawn_entity", { entity: "lamp" });
  const fresh = await client.call("world.spawn_entity", { components: {}, sceneId: "lamp" });
  const { structural } = await client.call("world.changes", { since: start.cursor });
  expect(structural).toEqual([
    { kind: "spawn", entity: old.entity, sceneId: "lamp", components: ["icicle.SceneId"] },
    { kind: "insert", entity: old.entity, components: ["game.Health"] },
    {
      kind: "despawn",
      entity: old.entity,
      sceneId: "lamp",
      components: ["icicle.SceneId", "game.Health"],
    },
    { kind: "spawn", entity: fresh.entity, sceneId: "lamp", components: ["icicle.SceneId"] },
  ]);
});

test("moving an Entity among its siblings shows in the Change Feed as a reorder of ChildOf, unless it stays put", async () => {
  const { app, client } = await connect();
  const [a, b] = [app.world.spawn(), app.world.spawn()];
  const start = await client.call("world.changes", { components: ["icicle.ChildOf"] });
  app.world.reorder(a);
  app.world.reorder(a);
  app.world.reorder(b, a);
  app.world.reorder(a, b);
  const { structural } = await client.call("world.changes", {
    since: start.cursor,
    components: ["icicle.ChildOf"],
  });
  expect(structural).toEqual([
    { kind: "reorder", entity: a, components: ["icicle.ChildOf"] },
    { kind: "reorder", entity: a, components: ["icicle.ChildOf"] },
  ]);
});

test("world.reparent_entity moving an Entity among the same siblings reads back as a reorder, changes the World Hash, and its inverse brings the hash back", async () => {
  const { client } = await connect();
  const names = (await client.call("rpc.discover")).methods.map((m) => m.name);
  expect(names).toContain("world.reparent_entity");
  await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "a", components: { "game.Health": {} } },
      { op: "spawn", sceneId: "b", components: { "game.Health": {} } },
    ],
  });
  const before = await client.call("world.hash");
  const start = await client.call("world.changes", {});

  const moved = await client.call("world.reparent_entity", {
    entity: "b",
    parent: null,
    before: "a",
  });
  const { structural } = await client.call("world.changes", { since: start.cursor });
  expect(structural).toEqual([
    { kind: "reorder", entity: moved.entity, components: ["icicle.ChildOf"] },
  ]);
  expect((await client.call("world.hash")).hash).not.toBe(before.hash);

  await client.call("world.apply", { ops: moved.inverse });
  expect(await client.call("world.hash")).toEqual(before);
});

test("a cursor from elsewhere, or past the end as of the App before a rebuild, fails with icicle.invalid_params", async () => {
  const { client } = await connect();
  for (const since of ["nope", "500.0"]) {
    await expect(client.call("world.changes", { since })).rejects.toMatchObject({
      kind: "icicle.invalid_params",
      path: "since",
      hint: "Call world.changes without since to get a cursor.",
    });
  }
});

test("a cursor older than the changes kept fails, so the reader reads the World again", async () => {
  const { app, client } = await connect();
  const { cursor } = await client.call("world.changes", {});
  for (let i = 0; i < 20_001; i++) app.world.spawn();
  await expect(client.call("world.changes", { since: cursor })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "since",
    hint: "Read the World again, then follow it from a new cursor.",
  });
});
