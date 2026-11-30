import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { AssetSourceKind, memoryAssetSource } from "./asset.ts";
import {
  array,
  ComponentKind,
  defineComponent,
  defineObjectComponent,
  entity,
  type JsonObject,
  type JsonValue,
  u32,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { defineMessage, MessageKind } from "./message.ts";
import { definePlugin } from "./plugin.ts";
import { createInspectionClient, type IcicleError, type WorldOp } from "./protocol-client.ts";
import { defineResource, ResourceKind } from "./resource.ts";
import { SceneId } from "./scene-id.ts";
import { Update } from "./schedule.ts";
import { defineSystem, readMessages } from "./system.ts";
import { tomlText } from "./toml.ts";
import { NO_ENTITY } from "./value-codec.ts";

const Health = defineComponent("game.Health", { hp: u32 });
const Links = defineComponent("game.Links", { target: entity, others: array(entity, 2), n: u32 });
/** Saves anything but "poison". */
const Bag = defineObjectComponent<JsonValue>("game.Bag", {
  serialize: {
    save(v) {
      if (v === "poison") throw new Error("cannot save poison");
      return v;
    },
    load: (json) => json,
  },
});
const Aim = defineResource("game.Aim", { target: entity, n: u32 });
const Hit = defineMessage("game.Hit", { target: entity, n: u32 });

/** The World: zero; top > mid > low; loose; box, a Scene Instance that made box/Crate > box/Lid, and box/Strap. */
async function connect() {
  const crate = {
    format: "icicle.scene@1",
    components: { "icicle.ChildOf": 1 },
    entities: [
      { id: "Crate", components: {} },
      { id: "Lid", components: { "icicle.ChildOf": { parent: "Crate" } } },
      { id: "Strap", components: {} },
    ],
  };
  const hits: object[] = [];
  const onHit = defineSystem({
    id: "game.onHit",
    params: { messages: readMessages(Hit) },
    run({ messages }) {
      for (const m of messages) hits.push({ ...m });
    },
  });
  const game = definePlugin({
    name: "game",
    build(app) {
      for (const c of [Health, Links, Bag]) app.add(ComponentKind, c);
      app
        .add(ResourceKind, Aim)
        .add(MessageKind, Hit)
        .addSystems(Update, [onHit])
        .add(
          AssetSourceKind,
          memoryAssetSource("game.files", { "crate.scene.toml": tomlText(crate) }),
        );
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const under = (parent: string) => ({ "icicle.ChildOf": { parent } });
  await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "zero", components: {} },
      { op: "spawn", sceneId: "top", components: {} },
      { op: "spawn", sceneId: "mid", components: under("~1") },
      { op: "spawn", sceneId: "low", components: under("~2") },
      { op: "spawn", sceneId: "loose", components: { "game.Health": { hp: 1 } } },
      {
        op: "spawn",
        sceneId: "box",
        components: { "icicle.SceneInstance": { scene: "icicle.scene:crate.scene.toml" } },
      },
    ],
  });
  await app.assets.settled();
  app.step(0);
  /** The World Hash, the Hierarchy order and every Entity with its Components. */
  const state = async () => {
    const { entities } = await client.call("world.query", {
      with: [],
      select: "all",
      limit: 1000,
    });
    return {
      ...(await client.call("world.hash")),
      ...(await client.call("world.hierarchy", {})),
      entities: entities.map((e) => JSON.stringify(e)).sort(),
    };
  };
  const call = (method: string, params: object): Promise<Record<string, unknown>> =>
    client.call(method as never, params as never);
  const fail = (method: string, params: object) =>
    call(method, params).then(
      () => ({ kind: "none" }),
      (e: IcicleError) => e,
    );
  return { app, client, call, fail, state, hits };
}

const snippet = (id: string, value: object) =>
  tomlText({
    format: "icicle.components@1",
    versions: { [id]: 1 },
    components: { [id]: value as JsonObject },
  });
const sceneOf = (
  entities: readonly { id: string; components: Record<string, object> }[],
  ...components: string[]
) => ({
  format: "icicle.scene@1",
  components: Object.fromEntries(components.map((c) => [c, 1])),
  entities,
});

type Door = (value: object) => [method: string, params: object, path: string];
const childOf = (value: object) => ({ "icicle.ChildOf": value });
/** Each way to write the ChildOf of mid, or of a new Entity, with the path to the value. */
const doors: Record<string, Door> = {
  spawn: (v) => [
    "world.spawn_entity",
    { components: { "game.Health": {}, ...childOf(v) } },
    "components.icicle.ChildOf",
  ],
  insert: (v) => [
    "world.insert_components",
    { entity: "mid", components: childOf(v) },
    "components.icicle.ChildOf",
  ],
  mutate: (v) => [
    "world.mutate_components",
    { entity: "mid", components: childOf(v) },
    "components.icicle.ChildOf",
  ],
  "insert after a mutate": (v) => [
    "world.apply",
    {
      ops: [
        { op: "mutate", entity: "loose", components: { "game.Health": { hp: 2 } } },
        { op: "insert", entity: "mid", components: { "game.Health": {} } },
        { op: "insert", entity: "mid", components: childOf(v) },
      ],
    },
    "ops[2].components.icicle.ChildOf",
  ],
  paste: (v) => [
    "scene.paste_components",
    { entities: ["loose", "mid"], text: snippet("icicle.ChildOf", v) },
    "text.components.icicle.ChildOf",
  ],
  "scene.load additive": (v) => [
    "scene.load",
    {
      scene: sceneOf(
        [
          { id: "other", components: { "game.Links": {} } },
          { id: "new", components: childOf(v) },
        ],
        "game.Links",
        "icicle.ChildOf",
      ),
      mode: "additive",
    },
    "scene.entities[1].components.icicle.ChildOf",
  ],
  "scene.load replace": (v) => [
    "scene.load",
    { scene: sceneOf([{ id: "mid", components: childOf(v) }], "icicle.ChildOf"), mode: "replace" },
    "scene.entities[0].components.icicle.ChildOf",
  ],
};
const all = Object.keys(doors);
const ops = ["spawn", "insert", "mutate", "insert after a mutate"];
const scenes = ["scene.load additive", "scene.load replace"];
const onMid = ["insert", "mutate", "insert after a mutate", "paste"];

const invalid = "icicle.invalid_params";
const noEntity = "icicle.no_entity";
const bad: [what: string, value: object, kind: string, through: readonly string[]][] = [
  ["naming no Entity", {}, invalid, [...scenes, "spawn", "insert", "insert after a mutate"]],
  ["of null", { parent: null }, invalid, all.filter((d) => d !== "paste")],
  ["of a dead Entity", { parent: 999999 }, noEntity, ops],
  ["of the number for no Entity", { parent: NO_ENTITY }, invalid, ops],
  ["of an unknown Scene Id", { parent: "nobody" }, noEntity, ops],
  ["of an unknown Scene Id", { parent: "nobody" }, invalid, scenes],
  ["of a number", { parent: 0 }, invalid, ["paste", ...scenes]],
  ["of a negative number", { parent: -1 }, invalid, all],
  ["of a fraction", { parent: 1.5 }, invalid, all],
  ["of a boolean", { parent: true }, invalid, all],
  ["of an array", { parent: [] }, invalid, all],
  ["of itself", { parent: "mid" }, invalid, [...onMid, "scene.load replace"]],
  ["of its descendant", { parent: "low" }, invalid, onMid],
  ["of a Scene Instance", { parent: "box" }, invalid, ["spawn", ...onMid]],
  ["of an Entity a Scene Instance made", { parent: "box/Lid" }, invalid, ["spawn", ...onMid]],
];

for (const [what, value, kind, through] of bad) {
  test.each(through)(`a ChildOf ${what} fails by %s before the World changes`, async (door) => {
    const { fail, state } = await connect();
    const before = await state();
    const [method, params, path] = (doors[door] as Door)(value);
    expect(await fail(method, params)).toMatchObject({ kind, path: `${path}.parent` });
    expect(await state()).toEqual(before);
  });
}

test.each(["additive", "replace"])(
  "a Scene whose ChildOfs form a cycle, or hang an Entity under a Scene Instance, fails before %s changes the World",
  async (mode) => {
    const { fail, state } = await connect();
    const before = await state();
    const load = (parents: Record<string, string>) =>
      fail("scene.load", {
        mode,
        scene: sceneOf(
          ["r", "x", "y", "z", "i"].map((id) => ({
            id,
            components: {
              ...(parents[id] && childOf({ parent: parents[id] })),
              ...(id === "i" && { "icicle.SceneInstance": {} }),
            },
          })),
          "icicle.ChildOf",
          "icicle.SceneInstance",
        ),
      });
    const at = (i: number) => ({
      kind: invalid,
      path: `scene.entities[${i}].components.icicle.ChildOf.parent`,
    });
    expect(await load({ x: "y", y: "x" })).toMatchObject(at(1));
    expect(await load({ r: "i", x: "y", y: "z", z: "y" })).toMatchObject(at(0));
    // x only leads into the cycle of y and z.
    expect(await load({ x: "y", y: "z", z: "y" })).toMatchObject(at(2));
    expect(await load({ x: "i", y: "x" })).toMatchObject(at(1));
    expect(await load({ x: "r", y: "i" })).toMatchObject(at(2));
    expect(await state()).toEqual(before);
    expect(await load({ z: "y", y: "x", x: "r", i: "z" })).toEqual({ kind: "none" });
  },
);

test("a chain of thousands of Entities loads, each the next one's parent", async () => {
  const { app, call } = await connect();
  const n = 20000;
  const { entities } = await call("scene.load", {
    scene: sceneOf(
      Array.from({ length: n }, (_, i) => ({
        id: `e${i}`,
        components: i === n - 1 ? {} : childOf({ parent: `e${i + 1}` }),
      })),
      "icicle.ChildOf",
    ),
    mode: "replace",
  });
  const loaded = entities as number[];
  expect(app.world.roots()).toEqual([loaded[n - 1]]);
});

test("pasting a ChildOf whose parent this World lacks clears it: the target becomes a root, and the inverse puts it back", async () => {
  const { app, call, client, state } = await connect();
  await call("world.reparent_entity", { entity: "loose", parent: "top", before: "mid" });
  const before = await state();
  const { unresolved, inverse } = await call("scene.paste_components", {
    entities: ["loose", "top"],
    text: snippet("icicle.ChildOf", { parent: "gone" }),
  });
  expect(unresolved).toEqual(["components.icicle.ChildOf.parent"]);
  const { entity: loose, components } = await client.call("world.get_components", {
    entity: "loose",
  });
  expect(components).toEqual({ "game.Health": { hp: 1 }, "icicle.SceneId": "loose" });
  expect(app.world.roots()).toContain(loose);
  await call("world.apply", { ops: inverse as object[] });
  expect(await state()).toEqual(before);

  // A copied ChildOf whose parent had no Scene Id names none.
  const copied = await call("scene.paste_components", {
    entities: ["mid"],
    text: snippet("icicle.ChildOf", {}),
  });
  expect(copied.unresolved).toEqual([]);
  const { entity: mid } = await client.call("world.get_components", { entity: "mid" });
  expect(app.world.alive(mid)).toBe(true);
  expect(app.world.get(mid, ChildOf)).toBeUndefined();
});

test("an Entity a Scene Instance made stays where its Scene put it, though its ChildOf may be written as it is", async () => {
  const { call, client, fail, state } = await connect();
  const before = await state();
  for (const [method, params] of [
    ["world.insert_components", { components: childOf({ parent: "top" }) }],
    ["world.remove_components", { components: ["icicle.ChildOf"] }],
  ] as const) {
    expect(await fail(method, { entity: "box/Lid", ...params })).toMatchObject({
      kind: invalid,
      path: "entity",
    });
  }
  for (const parent of ["top", "gone"]) {
    const text = snippet("icicle.ChildOf", { parent });
    expect(
      await fail("scene.paste_components", { entities: ["low", "box/Lid"], text }),
    ).toMatchObject({ kind: invalid, path: "entities[1]" });
  }
  expect(await state()).toEqual(before);
  // A despawn is no move, and a failed batch takes it back.
  const ops = [
    { op: "despawn", entity: "box/Crate" },
    { op: "despawn", entity: "gone" },
  ];
  expect(await fail("world.apply", { ops })).toMatchObject({ kind: noEntity });
  expect(await client.call("world.hash")).toMatchObject({ hash: before.hash });
  await call("world.insert_components", {
    entity: "box/Lid",
    components: { ...childOf({ parent: "box/Crate" }), "game.Health": { hp: 3 } },
  });
  const { components } = await client.call("world.get_components", { entity: "box/Lid" });
  expect(components).toMatchObject({ "game.Health": { hp: 3 } });
});

test("the despawn of an Entity a Scene Instance made is undone and redone in its old place", async () => {
  const { app, client, call } = await connect();
  await call("world.insert_components", {
    entity: "box/Lid",
    components: { "game.Health": { hp: 3 } },
  });
  /** The Hierarchy by Scene Id, as numbers change. */
  const shape = async () => {
    const { order } = await client.call("world.hierarchy", {});
    const id = (e?: number) => (e === undefined ? "" : app.world.get(e, SceneId));
    return order.map((e) => `${id(app.world.get(e, ChildOf)?.parent)} > ${id(e)}`);
  };
  const before = await shape();
  let { inverse } = await client.call("world.despawn_entity", { entity: "box/Crate" });
  const without = await shape();
  expect(without).toEqual(before.filter((line) => !/Crate|Lid/.test(line)));
  for (let round = 0; round < 2; round++) {
    ({ inverse } = await client.call("world.apply", { ops: inverse }));
    expect(await shape()).toEqual(before);
    const { components } = await client.call("world.get_components", { entity: "box/Lid" });
    expect(components).toMatchObject({ "game.Health": { hp: 3 } });
    ({ inverse } = await client.call("world.apply", { ops: inverse }));
    expect(await shape()).toEqual(without);
  }
});

test("a batch checks each ChildOf against what its earlier ops made of the Hierarchy", async () => {
  const { fail, state } = await connect();
  const before = await state();
  const spawn = (parent?: string) => ({
    op: "spawn",
    components: parent === undefined ? {} : childOf({ parent }),
  });
  const insert = (entity: string, components: object) => ({ op: "insert", entity, components });
  const instance = { "icicle.SceneInstance": { scene: "icicle.scene:crate.scene.toml" } };
  const tree = [spawn(), spawn("~0"), spawn("~1")];
  const last: [object[], string][] = [
    [[insert("~0", instance), spawn("~1")], "is a Scene Instance or was made by one"],
    [[insert("~0", instance), spawn("~0")], "is a Scene Instance or was made by one"],
    [[insert("~0", childOf({ parent: "~2" }))], "is the Entity itself or its descendant"],
    [[insert("~2", childOf({ parent: "~2" }))], "is the Entity itself or its descendant"],
    [
      [insert("~2", childOf({ parent: "top" })), insert("top", childOf({ parent: "~2" }))],
      "is the Entity itself or its descendant",
    ],
  ];
  for (const [ops, message] of last) {
    expect(await fail("world.apply", { ops: [...tree, ...ops] })).toMatchObject({
      kind: invalid,
      message: expect.stringContaining(message),
    });
  }
  expect(await state()).toEqual(before);
});

test("a restore op still needs a live parent, and moves no Entity to another one", async () => {
  const { fail, state } = await connect();
  const before = await state();
  for (const parent of [999_999, null]) {
    const spawn = { op: "spawn", components: childOf({ parent }), restore: true };
    expect(await fail("world.apply", { ops: [spawn] })).toMatchObject({
      path: "ops[0].components.icicle.ChildOf.parent",
    });
  }
  for (const [entity, parent] of [
    ["box/Lid", "box"],
    ["box/Lid", null],
    ["low", "box"],
  ]) {
    const reparent = { op: "reparent", entity, parent, restore: true };
    expect(await fail("world.apply", { ops: [reparent] })).toMatchObject({ kind: invalid });
  }
  expect(await state()).toEqual(before);
});

test("undoing a despawn puts no Entity under a parent that became a Scene Instance since", async () => {
  const { call, fail } = await connect();
  await call("world.insert_components", {
    entity: "low",
    components: { "game.Links": { target: "loose" } },
  });
  const { inverse } = await call("world.despawn_entity", { entity: "low" });
  await call("world.insert_components", {
    entity: "mid",
    components: { "icicle.SceneInstance": {} },
  });
  expect(await fail("world.apply", { ops: inverse as object[] })).toMatchObject({
    kind: invalid,
    path: "ops[0].components.icicle.ChildOf.parent",
  });
});

test("an Entity field left out or null is no Entity, never Entity 0, through every write", async () => {
  const { app, call, client, hits } = await connect();
  expect((await client.call("world.get_components", { entity: "zero" })).entity).toBe(0);
  const none = { target: NO_ENTITY, others: [NO_ENTITY, NO_ENTITY] };
  const spawned = await call("world.spawn_entity", { components: { "game.Links": {} } });
  const e = spawned.entity as number;
  const read = () => app.world.get(e, Links);
  expect(read()).toEqual({ ...none, n: 0 });
  const insert = (value: object) =>
    call("world.insert_components", { entity: e, components: { "game.Links": value } });
  await insert({ target: "zero", others: ["zero", null] });
  expect(read()).toEqual({ target: 0, others: [0, NO_ENTITY], n: 0 });
  await insert({ target: null, n: 2 });
  expect(read()).toEqual({ ...none, n: 2 });
  await insert({ target: 0, others: [0, 0] });
  await call("world.mutate_components", {
    entity: e,
    components: { "game.Links": { target: null, others: { 1: null } } },
  });
  expect(read()).toEqual({ target: NO_ENTITY, others: [0, NO_ENTITY], n: 0 });

  await call("world.insert_resources", { resources: { "game.Aim": { n: 1 } } });
  expect(app.world.resource(Aim)).toEqual({ target: NO_ENTITY, n: 1 });
  await call("world.write_messages", { message: "game.Hit", values: [{ n: 4 }] });
  app.step(0);
  expect(hits).toEqual([{ target: NO_ENTITY, n: 4 }]);
});

test("a null in an array of Entities patched item by item is no Entity", async () => {
  const { call, fail } = await connect();
  const { entity: e } = await call("world.spawn_entity", { components: { "game.Links": {} } });
  const others = { "game.Links": { others: { 2: "zero" } } };
  expect(await fail("world.mutate_components", { entity: e, components: others })).toMatchObject({
    kind: invalid,
    path: "components.game.Links.others[2]",
  });
});

test.each([true, -1.5, -1, 0.5, 2 ** 60, {}, [0]])(
  "an Entity field of %j fails at its path",
  async (target) => {
    const { fail } = await connect();
    expect(
      await fail("world.insert_components", {
        entity: "mid",
        components: { "game.Links": { target } },
      }),
    ).toMatchObject({ kind: invalid, path: "components.game.Links.target" });
    expect(
      await fail("world.apply", {
        ops: [{ op: "set_resource", resource: "game.Aim", value: { target } }],
      }),
    ).toMatchObject({ kind: invalid, path: "ops[0].value.target" });
    expect(
      await fail("world.write_messages", { message: "game.Hit", values: [{ target }] }),
    ).toMatchObject({ kind: invalid, path: "values[0].target" });
  },
);

test("a write whose new value cannot be read back for its inverse leaves no trace", async () => {
  const { call, fail, state } = await connect();
  await call("world.insert_components", { entity: "mid", components: { "game.Bag": "apple" } });
  const before = await state();
  const poison = { "game.Health": { hp: 9 }, "game.Bag": "poison" };
  const writes: WorldOp[] = [
    { op: "insert", entity: "mid", components: poison },
    { op: "insert", entity: "top", components: poison },
    { op: "mutate", entity: "mid", components: { "game.Bag": "poison" } },
    { op: "insert", entity: "mid", components: { ...childOf({ parent: "zero" }), ...poison } },
    { op: "spawn", components: poison },
  ];
  for (const write of writes) {
    const first: WorldOp = {
      op: "mutate",
      entity: "loose",
      components: { "game.Health": { hp: 5 } },
    };
    expect(await fail("world.apply", { ops: [first, write] })).not.toEqual({ kind: "none" });
    expect(await state()).toEqual(before);
  }
});
