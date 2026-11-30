import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  AssetSourceKind,
  asset,
  memoryAssetSource,
} from "./asset.ts";
import {
  array,
  ComponentKind,
  defineComponent,
  defineObjectComponent,
  defineTag,
  entity,
  enumOf,
  f32,
  type JsonValue,
  u32,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { SceneId } from "./scene-id.ts";
import { assetsOf, NO_ENTITY } from "./value-codec.ts";
import type { WorldData } from "./world.ts";

const note: AssetKind<{ text: string }> = {
  id: "game.note",
  decode: (bytes) => ({ text: JSON.parse(new TextDecoder().decode(bytes)).text }),
  inline: (data) => ({ ...data }),
};
const Body = defineComponent("game.Body", { mass: f32, count: u32, mode: enumOf("walk", "fly") });
const Links = defineComponent("game.Links", { target: entity, others: array(entity, 3) });
const Note = defineComponent("game.Note", { note: asset("game.note") });
const Armor = defineComponent("game.Armor", { level: u32 }, { requires: [Body] });
const Player = defineTag("game.Player");
const Bag = defineObjectComponent<JsonValue>("game.Bag", {
  serialize: { save: (v) => v, load: (json) => structuredClone(json) },
});
const Cache = defineObjectComponent<number>("game.Cache");
const Speed = defineComponent("game.Speed", { value: f32 }, { derived: true });
/** Version 1 held `hp` only. */
const Health = defineComponent(
  "game.Health",
  { hp: u32, max: u32 },
  { version: 2, migrate: { 1: (old: { hp: number }) => ({ hp: old.hp, max: 100 }) } },
);

async function snippetApp() {
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(AssetSourceKind, memoryAssetSource("game.files", {}))
        .add(AssetKindKind, note as AssetKind);
      for (const c of [Body, Links, Note, Armor, Player, Bag, Cache, Speed, Health])
        app.add(ComponentKind, c);
    },
  });
  const app = createApp({
    plugins: [InspectionPlugin, game],
    host: { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1 },
  });
  await app.start();
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("pasting a copied Component replaces the whole value, so fields the source holds at their default go back to it", async () => {
  const { app, client } = await snippetApp();
  app.world.spawn([SceneId, "a"], [Body, { mass: 2.5, mode: "fly" }]);
  app.world.spawn([SceneId, "b"], [Body, { mass: 1, count: 7 }]);

  const copied = await client.call("scene.copy_components", {
    entity: "a",
    components: ["game.Body"],
  });
  expect(copied).toEqual({ text: expect.any(String), components: ["game.Body"], unresolved: [] });
  await client.call("scene.paste_components", { entities: ["b"], text: copied.text });

  const read = (entity: string) =>
    client.call("world.get_components", { entity, components: ["game.Body"] });
  expect((await read("b")).components).toEqual((await read("a")).components);
  expect((await read("b")).components).toEqual({
    "game.Body": { mass: 2.5, count: 0, mode: "fly" },
  });
});

test("pasting a Component an Entity lacks adds it with the Components it requires", async () => {
  const { app, client } = await snippetApp();
  app.world.spawn([SceneId, "a"], [Armor, { level: 3 }]);
  app.world.spawn([SceneId, "b"]);
  const { text } = await client.call("scene.copy_components", {
    entity: "a",
    components: ["game.Armor"],
  });
  await client.call("scene.paste_components", { entities: ["b"], text });
  const { components } = await client.call("world.get_components", { entity: "b" });
  expect(components).toMatchObject({
    "game.Armor": { level: 3 },
    "game.Body": { mass: 0, count: 0, mode: "walk" },
  });
});

test("pasting into several Entities is one write whose inverse restores them all, and fails whole when one target fails", async () => {
  const { app, client } = await snippetApp();
  const w = app.world;
  const p = w.spawn([SceneId, "p"], [Body, { count: 1 }]);
  w.spawn([SceneId, "a"], [Body, { count: 2 }], [ChildOf, { parent: p }]);
  w.spawn([SceneId, "b"], [ChildOf, { parent: p }]);
  w.spawn([SceneId, "c"], [Armor, { level: 9 }], [Body, { mass: 4 }], [ChildOf, { parent: p }]);
  const before = await client.call("world.hash");

  const { text } = await client.call("scene.copy_components", {
    entity: "c",
    components: ["game.Armor", "game.Body"],
  });
  const { inverse } = await client.call("scene.paste_components", {
    entities: ["p", "a", "b"],
    text,
  });
  for (const entity of ["p", "a", "b"]) {
    const { components } = await client.call("world.get_components", {
      entity,
      components: ["game.Armor", "game.Body"],
    });
    expect(components).toEqual({
      "game.Armor": { level: 9 },
      "game.Body": { mass: 4, count: 0, mode: "walk" },
    });
  }
  await client.call("world.apply", { ops: [...inverse] });
  expect(await client.call("world.hash")).toEqual(before);

  // "p" cannot be its own parent, so the whole paste fails and "a" and "b" keep their values.
  const parented = await client.call("scene.copy_components", {
    entity: "c",
    components: ["game.Body", "icicle.ChildOf"],
  });
  await expect(
    client.call("scene.paste_components", { entities: ["a", "b", "p"], text: parented.text }),
  ).rejects.toThrow();
  expect(await client.call("world.hash")).toEqual(before);
});

test("copying without naming Components leaves out the Scene Id, the parent, derived Components and Object Components without a serializer", async () => {
  const { app, client } = await snippetApp();
  const w = app.world;
  const p = w.spawn([SceneId, "p"]);
  w.spawn(
    [SceneId, "a"],
    [ChildOf, { parent: p }],
    [Body, {}],
    [Player, {}],
    [Bag, { k: 1 }],
    [Cache, 5],
    [Speed, { value: 2 }],
  );
  const all = await client.call("scene.copy_components", { entity: "a" });
  expect(all.components).toEqual(["game.Bag", "game.Body", "game.Player"]);
  const parent = await client.call("scene.copy_components", {
    entity: "a",
    components: ["icicle.ChildOf"],
  });
  expect(parent.components).toEqual(["icicle.ChildOf"]);
  expect(parent.text).toContain('parent = "p"');
});

test("Entity fields go by Scene Id; one with no Scene Id to copy, or none in the World pasted into, is left without a target and listed", async () => {
  const { app, client } = await snippetApp();
  const w = app.world;
  const camera = w.spawn([SceneId, "camera"]);
  const nameless = w.spawn();
  w.spawn([SceneId, "a"], [Links, { target: camera, others: [nameless, camera, NO_ENTITY] }]);
  const copied = await client.call("scene.copy_components", { entity: "a" });
  expect(copied.unresolved).toEqual(["components.game.Links.others[0]"]);
  expect(copied.text).toContain('target = "camera"');

  const other = await snippetApp();
  const here = other.app.world.spawn([SceneId, "b"], [Links, { target: 0, others: [0, 0, 0] }]);
  const pasted = await other.client.call("scene.paste_components", {
    entities: ["b"],
    text: copied.text,
  });
  expect(pasted.unresolved).toEqual([
    "components.game.Links.target",
    "components.game.Links.others[1]",
  ]);
  expect(other.app.world.get(here, Links)).toEqual({
    target: NO_ENTITY,
    others: [NO_ENTITY, NO_ENTITY, NO_ENTITY],
  });

  const back = await client.call("scene.paste_components", { entities: ["a"], text: copied.text });
  expect(back.unresolved).toEqual([]);
});

test("an Entity field a snippet leaves out pastes as no target", async () => {
  const { app, client } = await snippetApp();
  const e = app.world.spawn([SceneId, "a"], [Links, { target: 0, others: [0, 0, 0] }]);
  const text =
    'format = "icicle.components@1"\n[versions]\n"game.Links" = 1\n[components."game.Links"]\n';
  await client.call("scene.paste_components", { entities: ["a"], text });
  expect(app.world.get(e, Links)).toEqual({
    target: NO_ENTITY,
    others: [NO_ENTITY, NO_ENTITY, NO_ENTITY],
  });
});

test("an older version's snippet pastes migrated; a newer version or an unknown Component fails at its versions entry", async () => {
  const { app, client } = await snippetApp();
  app.world.spawn([SceneId, "a"]);
  const old =
    'format = "icicle.components@1"\n[versions]\n"game.Health" = 1\n[components."game.Health"]\nhp = 7\n';
  await client.call("scene.paste_components", { entities: ["a"], text: old });
  const { components } = await client.call("world.get_components", { entity: "a" });
  expect(components["game.Health"]).toEqual({ hp: 7, max: 100 });

  const fail = (text: string) =>
    client.call("scene.paste_components", { entities: ["a"], text }).catch((e: unknown) => e);
  expect(await fail(old.replace('"game.Health" = 1', '"game.Health" = 3'))).toMatchObject({
    kind: "icicle.invalid_params",
    path: "text.versions.game.Health",
  });
  expect(await fail(old.replaceAll("game.Health", "game.Helth"))).toMatchObject({
    kind: "icicle.invalid_params",
    path: "text.versions.game.Helth",
    candidates: expect.arrayContaining(["game.Health"]),
  });
});

test("a snippet that is not TOML fails at text with the line and column, a wrong format at text.format, and a bad value at its field", async () => {
  const { app, client } = await snippetApp();
  app.world.spawn([SceneId, "a"], [Body, { count: 4 }]);
  const fail = (text: string) =>
    client.call("scene.paste_components", { entities: ["a"], text }).catch((e: unknown) => e);
  const syntax = await fail('format = "icicle.components@1"\nformat = 2\n');
  expect(syntax).toMatchObject({ kind: "icicle.invalid_params", path: "text" });
  expect((syntax as Error).message).toContain("line 2, column");
  expect(await fail('format = "icicle.scene@1"\n')).toMatchObject({ path: "text.format" });
  const negative =
    'format = "icicle.components@1"\n[versions]\n"game.Body" = 1\n[components."game.Body"]\ncount = -1\n';
  expect(await fail(negative)).toMatchObject({
    kind: "icicle.invalid_params",
    path: "text.components.game.Body.count",
  });
  // Entity numbers hold for one run only, so a snippet names Entities by Scene Id.
  const numbered =
    'format = "icicle.components@1"\n[versions]\n"game.Links" = 1\n[components."game.Links"]\ntarget = 1\n';
  expect(await fail(numbered)).toMatchObject({
    kind: "icicle.invalid_params",
    path: "text.components.game.Links.target",
  });
  const { components } = await client.call("world.get_components", { entity: "a" });
  expect(components["game.Body"]).toMatchObject({ count: 4 });
});

test("pasting only named Components leaves the snippet's others out, and one the snippet lacks fails at its name", async () => {
  const { app, client } = await snippetApp();
  app.world.spawn([SceneId, "a"], [Armor, { level: 2 }], [Body, { count: 5 }]);
  app.world.spawn([SceneId, "b"]);
  const { text } = await client.call("scene.copy_components", { entity: "a" });
  await client.call("scene.paste_components", {
    entities: ["b"],
    text,
    components: ["game.Body"],
  });
  const { components } = await client.call("world.get_components", { entity: "b" });
  expect(Object.keys(components).sort()).toEqual(["game.Body", "icicle.SceneId"]);
  expect(
    await client
      .call("scene.paste_components", { entities: ["b"], text, components: ["game.Player"] })
      .catch((e: unknown) => e),
  ).toMatchObject({ kind: "icicle.invalid_params", path: "components[0]" });
  expect(
    await client
      .call("scene.paste_components", { entities: ["b"], text, components: ["game.Bdy"] })
      .catch((e: unknown) => e),
  ).toMatchObject({
    kind: "icicle.unknown_name",
    path: "components[0]",
    candidates: expect.arrayContaining(["game.Body"]),
  });
});

test("copying fails for a dead Entity, an unregistered Component, and one the Entity lacks", async () => {
  const { app, client } = await snippetApp();
  app.world.spawn([SceneId, "a"], [Body, {}]);
  const fail = (params: { entity: string; components?: string[] }) =>
    client.call("scene.copy_components", params).catch((e: unknown) => e);
  expect(await fail({ entity: "nobody" })).toMatchObject({ kind: "icicle.no_entity" });
  expect(await fail({ entity: "a", components: ["game.Body", "game.Bdy"] })).toMatchObject({
    kind: "icicle.unknown_name",
    path: "components[1]",
    candidates: expect.arrayContaining(["game.Body"]),
  });
  expect(await fail({ entity: "a", components: ["game.Armor"] })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "components[0]",
  });
});

test("a snippet is the canonical Scene text of its Components, an all-default one as an empty table", async () => {
  const { app, client } = await snippetApp();
  const w = app.world;
  const camera = w.spawn([SceneId, "camera"]);
  const inside = app.assets.create("game.note:#inside", { text: "inside" });
  w.spawn(
    [SceneId, "a"],
    [Body, { mass: 0.1, mode: "fly" }],
    [Player, {}],
    [Links, { target: camera, others: [NO_ENTITY, camera, NO_ENTITY] }],
    [Note, { note: inside }],
    [Armor, {}],
  );
  const { text } = await client.call("scene.copy_components", { entity: "a" });
  expect(text).toBe(`format = "icicle.components@1"

[versions]
"game.Armor" = 1
"game.Body" = 1
"game.Links" = 1
"game.Note" = 1
"game.Player" = 1

[components."game.Armor"]

[components."game.Body"]
mass = 0.1
mode = "fly"

[components."game.Links"]
target = "camera"
others = ["", "camera", ""]

[components."game.Note".note]
text = "inside"

[components."game.Player"]
`);

  const b = w.spawn([SceneId, "b"]);
  await client.call("scene.paste_components", { entities: ["b"], text });
  expect(assetsOf(w as WorldData).inline(w.get(b, Note)?.note ?? 0)).toEqual({ text: "inside" });
});

test("an invalid Component Snippet with an inline Asset on an earlier Component does not write to the AssetStore", async () => {
  const { app, client } = await snippetApp();
  app.world.spawn([SceneId, "a"]);
  const text = `format = "icicle.components@1"

[versions]
"game.Note" = 1
"game.Player" = 1

[components."game.Note".note]
text = "must-not-load"

[components."game.Player"]
unknown = 1
`;
  await expect(
    client.call("scene.paste_components", { entities: ["a"], text }),
  ).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "text.components.game.Player.unknown",
  });
  expect(assetsOf(app.world as WorldData).entries()).toEqual([]);
});

test("pasting an inline Asset and an Object Component into several Entities commits the Asset once and gives each Entity its own object", async () => {
  const { app, client } = await snippetApp();
  const w = app.world;
  const note = app.assets.create("game.note:#shared", { text: "shared" });
  w.spawn([SceneId, "src"], [Note, { note }], [Bag, { items: [1, 2] }]);
  const { text } = await client.call("scene.copy_components", { entity: "src" });

  const other = await snippetApp();
  const b = other.app.world.spawn([SceneId, "b"]);
  const c = other.app.world.spawn([SceneId, "c"]);
  await other.client.call("scene.paste_components", { entities: ["b", "c"], text });

  const noteB = other.app.world.get(b, Note)?.note ?? 0;
  const noteC = other.app.world.get(c, Note)?.note ?? 0;
  expect(noteB).toBeGreaterThan(0);
  expect(noteC).toBe(noteB);
  expect(assetsOf(other.app.world as WorldData).entries()).toHaveLength(1);
  const bagB = other.app.world.get(b, Bag) as { items: number[] };
  const bagC = other.app.world.get(c, Bag) as { items: number[] };
  expect(bagB).toEqual({ items: [1, 2] });
  expect(bagC).toEqual({ items: [1, 2] });
  expect(bagB).not.toBe(bagC);
});
