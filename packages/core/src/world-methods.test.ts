import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { AssetKindKind, AssetSourceKind, asset, memoryAssetSource } from "./asset.ts";
import {
  array,
  ComponentKind,
  defineComponent,
  entity,
  enumOf,
  f32,
  fixedString,
  u32,
  vec3f,
} from "./component.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { defineMessage, MessageKind } from "./message.ts";
import { definePlugin } from "./plugin.ts";
import {
  createInspectionClient,
  diffWorlds,
  type IcicleError,
  type JsonValue,
  type WorldDetail,
  type WorldOp,
} from "./protocol-client.ts";
import { defineResource } from "./resource.ts";
import { Update } from "./schedule.ts";
import { defineSystem, readMessages } from "./system.ts";
import { tomlText } from "./toml.ts";
import { TransformPlugin } from "./transform.ts";
import { NO_ENTITY } from "./value-codec.ts";

/** Node's, as this package has no Node types. */
declare const process: { threadCpuUsage(since?: object): { readonly user: number } };

const Health = defineComponent("game.Health", { hp: f32, max: u32 });
const Mood = defineComponent("game.Mood", { mood: enumOf("calm", "angry") });
const Target = defineComponent("game.Target", { of: entity });
const Body = defineComponent("game.Body", { at: vec3f }, { requires: [Health] });
const Label = defineComponent("game.Label", { text: fixedString(8) });
const Seen = defineComponent("game.Seen", { n: u32 }, { derived: true });
const Bouncy = defineComponent("game.Bouncy", {
  restitution: f32.bounds({ min: 0, max: 1 }),
  friction: f32.bounds({ min: 0 }),
  drag: f32.bounds({ max: 2 }),
  weights: array(f32, 2).bounds({ min: 0, max: 1 }),
});

function connect() {
  const game = definePlugin({
    name: "game",
    build(app) {
      for (const c of [Health, Mood, Target, Body, Label, Seen, Bouncy]) app.add(ComponentKind, c);
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("applying the inverse of a spawn brings the World Hash back", async () => {
  const { client } = connect();
  const before = await client.call("world.hash");
  const spawned = await client.call("world.spawn_entity", {
    sceneId: "probe",
    components: { "game.Health": { hp: 3 } },
  });
  expect(spawned).toMatchObject({ entity: expect.any(Number), sceneId: "probe" });
  expect((await client.call("world.hash")).hash).not.toBe(before.hash);

  await client.call("world.apply", { ops: spawned.inverse });
  expect(await client.call("world.hash")).toEqual(before);
});

test("undoing a despawn respawns the whole subtree, children attached to their respawned parents", async () => {
  const { client } = connect();
  await client.call("world.spawn_entity", { components: { "game.Health": { hp: 1 } } });
  const before = await client.call("world.hash");
  const { results } = await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "player", components: { "game.Health": { hp: 2 } } },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "~0" } } },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "~1" }, "game.Mood": {} } },
    ],
  });
  const middle = await client.call("world.hash");

  const despawned = await client.call("world.despawn_entity", { entity: "player" });
  expect(despawned).toMatchObject({ entity: results[0]?.entity, sceneId: "player" });
  expect(despawned.inverse).toEqual([
    { op: "spawn", components: { "game.Health": { hp: 2, max: 0 }, "icicle.SceneId": "player" } },
    { op: "spawn", components: { "icicle.ChildOf": { parent: "~0" } } },
    {
      op: "spawn",
      components: { "game.Mood": { mood: "calm" }, "icicle.ChildOf": { parent: "~1" } },
    },
  ]);
  expect((await client.call("world.hash")).hash).toBe(before.hash);

  await client.call("world.apply", { ops: despawned.inverse });
  expect(await client.call("world.hash")).toEqual(middle);
});

test("undoing the despawn of a root spawned between others brings the World Hash back, though it comes back under another number", async () => {
  const { client } = connect();
  const { results } = await client.call("world.apply", {
    ops: [
      { op: "spawn", components: { "game.Health": { hp: 1 } } },
      { op: "spawn", components: { "game.Health": { hp: 2 }, "game.Target": { of: "~0" } } },
      { op: "spawn", components: { "game.Health": { hp: 3 } } },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "~1" } } },
    ],
  });
  const before = await client.call("world.hash");

  const b = results[1]?.entity as number;
  const { inverse } = await client.call("world.despawn_entity", { entity: b });
  const [respawned] = (await client.call("world.apply", { ops: inverse })).results;
  expect(respawned?.entity).not.toBe(b);
  expect(await client.call("world.hash")).toEqual(before);
});

/** Each Entity of `world.hierarchy`'s order by its Scene Id, or `-` without one. */
async function hierarchy(client: ReturnType<typeof connect>["client"]): Promise<string[]> {
  const { order } = await client.call("world.hierarchy", {});
  const infos = order.map((entity) =>
    client.call("world.get_components", { entity, components: [] }),
  );
  return (await Promise.all(infos)).map((info) => info.sceneId ?? "-");
}

/** p (a, b), q (c, d): two roots with two children each. */
const twoFamilies: WorldOp[] = [
  { op: "spawn", sceneId: "p", components: {} },
  { op: "spawn", sceneId: "a", components: { "icicle.ChildOf": { parent: "~0" } } },
  { op: "spawn", sceneId: "b", components: { "icicle.ChildOf": { parent: "~0" } } },
  { op: "spawn", sceneId: "q", components: {} },
  { op: "spawn", sceneId: "c", components: { "icicle.ChildOf": { parent: "~3" } } },
  { op: "spawn", sceneId: "d", components: { "icicle.ChildOf": { parent: "~3" } } },
];

test("reparent puts an Entity under a parent just before a sibling, and its inverse puts it back in its old place", async () => {
  const { client } = connect();
  await client.call("world.apply", { ops: twoFamilies });
  const before = await client.call("world.hash");
  expect(await hierarchy(client)).toEqual(["p", "a", "b", "q", "c", "d"]);

  const { results, inverse } = await client.call("world.apply", {
    ops: [{ op: "reparent", entity: "c", parent: "p", before: "b" }],
  });
  expect(results[0]).toMatchObject({ sceneId: "c" });
  expect(await hierarchy(client)).toEqual(["p", "a", "c", "b", "q", "d"]);

  await client.call("world.apply", { ops: inverse });
  expect(await hierarchy(client)).toEqual(["p", "a", "b", "q", "c", "d"]);
  expect(await client.call("world.hash")).toEqual(before);
});

test("reparent under the Entity itself or its descendant, or before an Entity not on the new sibling list, fails and the batch leaves no trace", async () => {
  const { client } = connect();
  await client.call("world.apply", { ops: twoFamilies });
  const before = await client.call("world.hash");
  const fail = (op: WorldOp) =>
    client
      .call("world.apply", { ops: [op, { op: "spawn", components: {} }] })
      .catch((e: IcicleError) => e);

  for (const parent of ["p", "a"]) {
    expect(await fail({ op: "reparent", entity: "p", parent })).toMatchObject({
      kind: "icicle.invalid_params",
      path: "ops[0].parent",
      message: expect.stringContaining("is the Entity itself or its descendant"),
    });
  }
  expect(await fail({ op: "reparent", entity: "c", parent: "p", before: "d" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ops[0].before",
    message: expect.stringContaining("is not a child of"),
  });
  expect(await fail({ op: "reparent", entity: "c", parent: null, before: "a" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ops[0].before",
    message: expect.stringContaining("is not a root"),
  });
  expect(await fail({ op: "reparent", entity: "c", parent: "q", before: "c" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ops[0].before",
  });
  expect(await fail({ op: "reparent", entity: "x", parent: null })).toMatchObject({
    kind: "icicle.no_entity",
    path: "ops[0].entity",
  });
  const late = await client
    .call("world.apply", {
      ops: [
        { op: "reparent", entity: "c", parent: "p", before: "a" },
        { op: "reparent", entity: "d", parent: "d" },
      ],
    })
    .catch((e: IcicleError) => e);
  expect(late).toMatchObject({ kind: "icicle.invalid_params", path: "ops[1].parent" });
  expect(await client.call("world.hash")).toEqual(before);
  expect(await hierarchy(client)).toEqual(["p", "a", "b", "q", "c", "d"]);
});

/** An App with Transforms: roots A at (5, 0, 0) and B turned 90° about Y at (0, 0, 3), c under A. */
async function placed() {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const half = Math.SQRT1_2;
  await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "A", components: { "icicle.Transform": { translation: [5, 0, 0] } } },
      {
        op: "spawn",
        sceneId: "B",
        components: {
          "icicle.Transform": { rotation: [0, half, 0, half], translation: [0, 0, 3] },
        },
      },
      {
        op: "spawn",
        sceneId: "c",
        components: {
          "icicle.ChildOf": { parent: "A" },
          "icicle.Transform": {
            translation: [1, 2, 0],
            rotation: [0, 0, half, half],
            scale: [1, 2, 3],
          },
        },
      },
    ],
  });
  app.step(0);
  const get = async (component: string) =>
    (await client.call("world.get_components", { entity: "c", components: [component] }))
      .components[component] as Record<string, number[]>;
  return { app, client, get };
}

const expectNear = (actual: Optional<number[]>, expected: readonly number[]) => {
  expect(actual).toHaveLength(expected.length);
  actual?.forEach((v, i) => {
    expect(Math.abs(v - (expected[i] as number))).toBeLessThan(1e-5);
  });
};

test("reparent with keepWorldTransform keeps the world placement, and its inverse restores the Transform exactly", async () => {
  const { app, client, get } = await placed();
  const was = await get("icicle.Transform");
  const world = (await get("icicle.GlobalTransform")).matrix as number[];

  const { inverse } = await client.call("world.reparent_entity", {
    entity: "c",
    parent: "B",
    keepWorldTransform: true,
  });
  expect(await get("icicle.Transform")).not.toEqual(was);
  app.step(0);
  expectNear((await get("icicle.GlobalTransform")).matrix, world);

  await client.call("world.apply", { ops: inverse });
  expect(await get("icicle.Transform")).toEqual(was);
  expect(await hierarchy(client)).toEqual(["A", "c", "B"]);
});

test("keepWorldTransform follows a parent moved earlier in the same batch, not the GlobalTransform of the last Step", async () => {
  const { client, get } = await placed();
  await client.call("world.apply", {
    ops: [
      { op: "mutate", entity: "c", components: { "icicle.Transform": { translation: [1, 0, 0] } } },
      { op: "reparent", entity: "A", parent: "B" },
      { op: "reparent", entity: "c", parent: null, keepWorldTransform: true },
    ],
  });
  // B turns A's (6, 0, 0) to (0, 0, -6), then moves it to (0, 0, -3).
  const t = await get("icicle.Transform");
  expectNear(t.translation, [0, 0, -3]);
  expectNear(t.scale, [1, 2, 3]);
});

test("keepWorldTransform under a parent with a zero scale leaves the Transform as it was", async () => {
  const { client, get } = await placed();
  await client.call("world.apply", {
    ops: [{ op: "mutate", entity: "B", components: { "icicle.Transform": { scale: [0, 1, 1] } } }],
  });
  const was = await get("icicle.Transform");
  const { inverse } = await client.call("world.reparent_entity", {
    entity: "c",
    parent: "B",
    keepWorldTransform: true,
  });
  expect(await get("icicle.Transform")).toEqual(was);
  expect(inverse).toHaveLength(1);
});

test("undoing despawns of neighbouring siblings, or of a root, puts each back in its old place, round trip after round trip", async () => {
  const { client } = connect();
  await client.call("world.apply", {
    ops: [
      ...twoFamilies,
      { op: "spawn", sceneId: "e", components: { "icicle.ChildOf": { parent: "p" } } },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "a" } } },
    ],
  });
  const before = await client.call("world.hash");
  const order = ["p", "a", "-", "b", "e", "q", "c", "d"];

  for (const ops of [
    [
      { op: "despawn", entity: "a" },
      { op: "despawn", entity: "b" },
    ],
    [{ op: "despawn", entity: "p" }],
  ] as WorldOp[][]) {
    let { inverse } = await client.call("world.apply", { ops });
    const done = await client.call("world.hash");
    for (let round = 0; round < 2; round++) {
      ({ inverse } = await client.call("world.apply", { ops: inverse }));
      expect(await hierarchy(client)).toEqual(order);
      expect(await client.call("world.hash")).toEqual(before);
      ({ inverse } = await client.call("world.apply", { ops: inverse }));
      expect(await client.call("world.hash")).toEqual(done);
    }
    await client.call("world.apply", { ops: inverse });
  }
});

test("the inverse of moving an Entity to another parent by its ChildOf puts it back in its old place", async () => {
  const { client } = connect();
  await client.call("world.apply", { ops: twoFamilies });
  const before = await client.call("world.hash");

  for (const op of [
    { op: "insert", entity: "a", components: { "icicle.ChildOf": { parent: "q" } } },
    { op: "mutate", entity: "a", components: { "icicle.ChildOf": { parent: "c" } } },
    { op: "remove", entity: "a", components: ["icicle.ChildOf"] },
  ] as WorldOp[]) {
    const { inverse } = await client.call("world.apply", { ops: [op] });
    expect(await hierarchy(client)).not.toEqual(["p", "a", "b", "q", "c", "d"]);
    await client.call("world.apply", { ops: inverse });
    expect(await hierarchy(client)).toEqual(["p", "a", "b", "q", "c", "d"]);
    expect(await client.call("world.hash")).toEqual(before);
  }
});

test("inverses of insert, mutate and remove restore old values and drop Required Components that came along", async () => {
  const { client } = connect();
  const { entity } = await client.call("world.spawn_entity", {
    sceneId: "rock",
    components: { "game.Mood": { mood: "angry" } },
  });
  const read = async () => (await client.call("world.get_components", { entity })).components;
  const start = await client.call("world.hash");
  const undo: unknown[] = [];

  const inserted = await client.call("world.insert_components", {
    entity: "rock",
    components: { "game.Body": { at: [1, 2, 3] }, "game.Mood": {} },
  });
  expect(inserted.inverse).toEqual([
    {
      op: "remove",
      entity: "rock",
      components: ["game.Health", "game.Body"],
      restore: true,
      expect: {
        "game.Health": { hp: 0, max: 0 },
        "game.Body": { at: [1, 2, 3] },
        "game.Mood": { mood: "calm" },
      },
    },
    {
      op: "insert",
      entity: "rock",
      components: { "game.Mood": { mood: "angry" } },
      restore: true,
    },
  ]);
  undo.unshift(inserted.inverse);

  const mutated = await client.call("world.mutate_components", {
    entity: "rock",
    components: { "game.Health": { max: 7 }, "game.Body": { at: [0, 0.1, 0] } },
  });
  expect(await read()).toMatchObject({
    "game.Health": { hp: 0, max: 7 },
    "game.Body": { at: [0, 0.1, 0] },
  });
  undo.unshift(mutated.inverse);

  const removed = await client.call("world.remove_components", {
    entity,
    components: ["game.Mood", "game.Target"],
  });
  expect(Object.keys(await read())).not.toContain("game.Mood");
  undo.unshift(removed.inverse);

  for (const ops of undo) await client.call("world.apply", { ops: ops as never });
  expect(await client.call("world.hash")).toEqual(start);
  expect(await read()).toMatchObject({ "game.Mood": { mood: "angry" } });
});

test("undo and redo of a batch round-trip any number of times, Entities with or without Scene Ids", async () => {
  const { client } = connect();
  await client.call("world.spawn_entity", { sceneId: "level", components: {} });
  const empty = await client.call("world.hash");
  let { inverse } = await client.call("world.apply", {
    ops: [
      { op: "spawn", components: { "icicle.ChildOf": { parent: "level" } } },
      { op: "spawn", sceneId: "lid", components: { "icicle.ChildOf": { parent: "~0" } } },
      {
        op: "spawn",
        components: { "icicle.ChildOf": { parent: "~1" }, "game.Target": { of: "~0" } },
      },
      { op: "insert", entity: "~0", components: { "game.Target": { of: "~2" } } },
    ],
  });
  const full = await client.call("world.hash");

  for (let round = 0; round < 3; round++) {
    ({ inverse } = await client.call("world.apply", { ops: inverse }));
    expect(await client.call("world.hash")).toEqual(empty);
    ({ inverse } = await client.call("world.apply", { ops: inverse }));
    expect(await client.call("world.hash")).toEqual(full);
  }
});

test("undoing a despawn whose subtree points at Entities further down it round-trips any number of times", async () => {
  const { client } = connect();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "crate", components: {} },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "~0" } } },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "~1" } } },
      { op: "insert", entity: "~0", components: { "game.Target": { of: "~2" } } },
      { op: "insert", entity: "~1", components: { "game.Target": { of: "~2" } } },
    ],
  });
  const full = await client.call("world.hash");

  let { inverse } = await client.call("world.despawn_entity", { entity: "crate" });
  const empty = await client.call("world.hash");
  for (let round = 0; round < 3; round++) {
    ({ inverse } = await client.call("world.apply", { ops: inverse }));
    expect(await client.call("world.hash")).toEqual(full);
    ({ inverse } = await client.call("world.apply", { ops: inverse }));
    expect(await client.call("world.hash")).toEqual(empty);
  }
});

test.each<[string, WorldOp[]]>([
  ["", [{ op: "despawn", entity: 1 }]],
  [
    " and then of what points at it",
    [
      { op: "despawn", entity: 1 },
      { op: "despawn", entity: 2 },
    ],
  ],
  [
    " and of what points at it before",
    [
      { op: "despawn", entity: 2 },
      { op: "despawn", entity: 1 },
    ],
  ],
  [
    " after pointing others at it",
    [
      { op: "mutate", entity: 3, components: { "game.Squad": { size: 5 } } },
      { op: "insert", entity: 4, components: { "game.Target": { of: 1 } } },
      { op: "set_resource", resource: "game.Focus", value: { on: 1 } },
      { op: "despawn", entity: 1 },
    ],
  ],
  [
    " after another's and pointing others at it",
    [
      { op: "despawn", entity: 0 },
      { op: "insert", entity: 4, components: { "game.Target": { of: 1 } } },
      { op: "set_resource", resource: "game.Focus", value: { on: 4 } },
      { op: "set_resource", resource: "game.Focus", value: { on: 1 } },
      { op: "despawn", entity: 1 },
    ],
  ],
  [
    " before pointing others elsewhere",
    [
      { op: "despawn", entity: 1 },
      { op: "mutate", entity: 2, components: { "game.Target": { of: 4 } } },
      { op: "remove", entity: 3, components: ["game.Squad"] },
      { op: "set_resource", resource: "game.Focus", value: { on: null } },
    ],
  ],
])(
  "undoing the despawn of an Entity%s points at it again everything that did, round trip after round trip",
  async (_, ops) => {
    const Squad = defineComponent("game.Squad", { of: array(entity, 2), size: u32 });
    const Focus = defineResource("game.Focus", { on: entity, zoom: f32 });
    const game = definePlugin({ name: "game", register: [Target, Squad, Focus] });
    const app = createApp({ plugins: [InspectionPlugin, game] });
    const client = createInspectionClient(serveInspection(app));
    const { results } = await client.call("world.apply", {
      ops: [
        { op: "spawn", components: {} },
        { op: "spawn", components: {} },
        { op: "spawn", components: { "game.Target": { of: "~1" } } },
        { op: "spawn", components: { "game.Squad": { of: ["~0", "~1"], size: 2 } } },
        { op: "spawn", components: {} },
        { op: "set_resource", resource: "game.Focus", value: { on: "~1", zoom: 2 } },
      ],
    });
    const numbers = results.map((r) => r?.entity);
    const before = await client.call("world.hash");

    let { inverse } = await client.call("world.apply", {
      ops: JSON.parse(JSON.stringify(ops), (key, v) =>
        (key === "entity" || key === "of" || key === "on") && v !== null ? numbers[v] : v,
      ) as WorldOp[],
    });
    const done = await client.call("world.hash");
    for (let round = 0; round < 3; round++) {
      ({ inverse } = await client.call("world.apply", { ops: inverse }));
      expect(await client.call("world.hash")).toEqual(before);
      ({ inverse } = await client.call("world.apply", { ops: inverse }));
      expect(await client.call("world.hash")).toEqual(done);
    }
  },
);

/** A `holder` without a Scene Id and the Resource Focus, pointing at `c` and the last root `a`. */
async function pointed() {
  const Squad = defineComponent("game.Squad", { of: array(entity, 2), lead: entity, size: u32 });
  const Focus = defineResource("game.Focus", { of: array(entity, 2), on: entity, zoom: f32 });
  const game = definePlugin({ name: "game", register: [Health, Squad, Focus] });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  const client = createInspectionClient(serveInspection(app));
  const apply = async (...ops: WorldOp[]) => (await client.call("world.apply", { ops })).inverse;
  const { results } = await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "a", components: {} },
      { op: "spawn", sceneId: "c", components: {} },
      {
        op: "spawn",
        components: { "game.Squad": { of: ["a", "c"], lead: "a", size: 1 }, "game.Health": {} },
      },
      { op: "set_resource", resource: "game.Focus", value: { of: ["a", "c"], on: "a", zoom: 1 } },
      { op: "reparent", entity: "a", parent: null },
    ],
  });
  const holder = results[2]?.entity as number;
  const numbers = async (...ids: string[]) =>
    Promise.all(
      ids.map(async (e) => (await client.call("world.get_components", { entity: e })).entity),
    );
  return { app, client, apply, holder, numbers, Squad, Focus };
}

/** `ops` as a forced undo sends them. */
const forced = (ops: readonly WorldOp[]) =>
  ops.map((op) => {
    const { expect: _, ...rest } = op as WorldOp & { expect?: unknown };
    return rest as WorldOp;
  });

test.each<[string, (holder: number) => WorldOp[], boolean]>([
  ["despawned", (entity) => [{ op: "despawn", entity }], false],
  ["despawned", (entity) => [{ op: "despawn", entity }], true],
  [
    "without the Component that did",
    (entity) => [{ op: "remove", entity, components: ["game.Squad"] }],
    true,
  ],
])(
  "undoing a despawn brings the Entity back when what pointed at it is %s meanwhile",
  async (_, meanwhile, force) => {
    const { app, client, apply, holder, numbers, Focus } = await pointed();
    let inverse = await apply({ op: "despawn", entity: "a" });
    await apply(...meanwhile(holder));
    const without = await client.call("world.hash");
    inverse = await apply(...(force ? forced(inverse) : inverse));
    const [a] = await numbers("a");
    expect(app.world.resource(Focus).on).toBe(a);
    expect(await client.call("world.hash")).not.toEqual(without);
    for (let round = 0; round < 2; round++) {
      inverse = await apply(...inverse);
      expect(await client.call("world.hash")).toEqual(without);
      inverse = await apply(...inverse);
    }
  },
);

test("a redone despawn goes in when what pointed at the Entity died since the undo", async () => {
  const { app, apply, holder, Focus } = await pointed();
  const undo = await apply({ op: "despawn", entity: "a" });
  let inverse = await apply(...undo);
  app.world.despawn(holder);
  inverse = await apply(...inverse);
  expect(app.world.sceneIds.get("a")).toBeUndefined();
  await apply(...inverse);
  expect(app.world.resource(Focus).on).toBe(app.world.sceneIds.get("a"));
});

test("undoing a despawn points at the Entity again beside another that is gone, which is none then", async () => {
  const { app, apply, holder, numbers, Squad, Focus } = await pointed();
  const w = app.world;
  let inverse = await apply({ op: "despawn", entity: "a" });
  w.despawn(w.sceneIds.get("c") as number);
  for (let round = 0; round < 2; round++) {
    inverse = await apply(...inverse);
    const [a] = (await numbers("a")) as [number];
    expect(w.get(holder, Squad)).toEqual({ of: [a, NO_ENTITY], lead: a, size: 1 });
    expect(w.resource(Focus)).toEqual({ of: [a, NO_ENTITY], on: a, zoom: 1 });
    inverse = await apply(...inverse);
  }
});

test.each<[string, (holder: number) => WorldOp]>([
  [
    "a Component",
    (entity) => ({ op: "mutate", entity, components: { "game.Squad": { of: { 1: entity } } } }),
  ],
  [
    "a Resource",
    (entity) => ({ op: "set_resource", resource: "game.Focus", value: { of: [null, entity] } }),
  ],
])("a restore finds that %s names another instead of one that is gone", async (_, change) => {
  const { app, apply, holder } = await pointed();
  const inverse = await apply({ op: "despawn", entity: "a" });
  app.world.despawn(app.world.sceneIds.get("c") as number);
  await apply(change(holder));
  await expect(apply(...inverse)).rejects.toMatchObject({ kind: "icicle.conflict" });
  await apply(...forced(inverse));
  expect(app.world.sceneIds.get("a")).toBeDefined();
});

test.each<[string, (holder: number) => WorldOp, string]>([
  ["despawn", (entity) => ({ op: "despawn", entity }), "game.Squad"],
  ["insert", (entity) => ({ op: "insert", entity, components: {} }), "game.Squad"],
  ["mutate", (entity) => ({ op: "mutate", entity, components: {} }), "game.Squad"],
  ["remove", (entity) => ({ op: "remove", entity, components: [] }), "game.Squad"],
  ["reparent", (entity) => ({ op: "reparent", entity, parent: null }), "game.Squad"],
  ["set_resource", () => ({ op: "set_resource", resource: "game.Focus", value: {} }), ""],
])("a %s that expects an Entity that is gone fails with icicle.conflict", async (_, op, name) => {
  const { app, client, apply, holder } = await pointed();
  app.world.despawn(app.world.sceneIds.get("c") as number);
  const before = await client.call("world.hash");
  const want = { of: ["a", "c"] };
  const expects = { ...op(holder), expect: name ? { [name]: want } : want } as WorldOp;
  await expect(apply(expects)).rejects.toMatchObject({
    kind: "icicle.conflict",
    path: name ? `ops[0].expect.${name}` : "ops[0].expect",
    details: { expected: want },
  });
  expect(await client.call("world.hash")).toEqual(before);
  await apply(op(holder));
});

test("redoing the despawn of an Entity that names one gone since the undo is a conflict, which can be forced", async () => {
  const { app, apply } = await pointed();
  const w = app.world;
  await apply({ op: "insert", entity: "a", components: { "game.Squad": { lead: "c" } } });
  const redo = await apply(...(await apply({ op: "despawn", entity: "a" })));
  w.despawn(w.sceneIds.get("c") as number);
  await expect(apply(...redo)).rejects.toMatchObject({ kind: "icicle.conflict" });
  await apply(...forced(redo));
  expect(w.sceneIds.get("a")).toBeUndefined();
});

test.each([false, true])(
  "undoing a set_resource takes an Entity that is gone for none and restores the rest, round trip after round trip (forced: %s)",
  async (force) => {
    const { app, apply, numbers, Focus } = await pointed();
    const w = app.world;
    const [a] = (await numbers("a")) as [number];
    let inverse = await apply({ op: "set_resource", resource: "game.Focus", value: { zoom: 5 } });
    w.despawn(w.sceneIds.get("c") as number);
    for (let round = 0; round < 2; round++) {
      inverse = await apply(...(force ? forced(inverse) : inverse));
      expect(w.resource(Focus)).toEqual({ of: [a, NO_ENTITY], on: a, zoom: 1 });
      inverse = await apply(...inverse);
      expect(w.resource(Focus)).toEqual({ of: [NO_ENTITY, NO_ENTITY], on: NO_ENTITY, zoom: 5 });
    }
  },
);

test.each<[string, WorldOp]>([
  ["spawn", { op: "spawn", sceneId: "x", components: {} }],
  ["insert", { op: "insert", entity: "x", components: { "game.Health": { hp: 9 } } }],
  ["insert of a new Component", { op: "insert", entity: "x", components: { "game.Mood": {} } }],
  [
    "insert of both",
    { op: "insert", entity: "x", components: { "game.Health": { hp: 9 }, "game.Mood": {} } },
  ],
  ["mutate", { op: "mutate", entity: "x", components: { "game.Health": { hp: 9 } } }],
  ["remove", { op: "remove", entity: "x", components: ["game.Health"] }],
  ["reparent", { op: "reparent", entity: "x", parent: "p" }],
  [
    "reparent with keepWorldTransform",
    { op: "reparent", entity: "x", parent: "p", keepWorldTransform: true },
  ],
  [
    "insert of a ChildOf",
    { op: "insert", entity: "x", components: { "icicle.ChildOf": { parent: "p" } } },
  ],
])(
  "undoing a batch with a %s whose Entity is gone is a conflict; forced, it undoes the rest of the batch",
  async (what, op) => {
    const game = definePlugin({ name: "game", register: [Health, Mood] });
    const app = createApp({ plugins: [InspectionPlugin, TransformPlugin, game] });
    const client = createInspectionClient(serveInspection(app));
    const apply = async (...ops: WorldOp[]) => (await client.call("world.apply", { ops })).inverse;
    const components = { "game.Health": { hp: 1 } };
    await apply(
      { op: "spawn", sceneId: "p", components: { "icicle.Transform": { translation: [1, 0, 0] } } },
      { op: "spawn", sceneId: "other", components },
    );
    if (what !== "spawn") {
      await apply(
        { op: "spawn", sceneId: "x", components: { ...components, "icicle.Transform": {} } },
        { op: "spawn", sceneId: "last", components: {} },
      );
    }
    const other: WorldOp = {
      op: "mutate",
      entity: "other",
      components: { "game.Health": { hp: 5 } },
    };
    const inverse = await apply(op, other);
    app.world.despawn(app.world.sceneIds.get("x") as number);
    const before = await client.call("world.hash");
    await expect(apply(...inverse)).rejects.toMatchObject({
      kind: "icicle.conflict",
      path: expect.stringMatching(/^ops\[\d\]\.entity$/),
    });
    expect(await client.call("world.hash")).toEqual(before);
    const { results, inverse: redo } = await client.call("world.apply", { ops: forced(inverse) });
    expect(results.slice(1)).toEqual(inverse.slice(1).map(() => null));
    expect(app.world.get(app.world.sceneIds.get("other") as number, Health)?.hp).toBe(1);
    await apply(...redo);
    expect(await client.call("world.hash")).toEqual(before);
  },
);

test("only a restore skips an Entity that is gone, and only world.apply takes one", async () => {
  const { client } = connect();
  const writes = {
    "world.despawn_entity": { op: "despawn", entity: "x" },
    "world.insert_components": { op: "insert", entity: "x", components: {} },
    "world.mutate_components": { op: "mutate", entity: "x", components: {} },
    "world.remove_components": { op: "remove", entity: "x", components: [] },
    "world.reparent_entity": { op: "reparent", entity: "x", parent: null },
    "world.spawn_entity": { op: "spawn", components: {} },
  } as const satisfies Record<string, WorldOp>;
  for (const [method, write] of Object.entries(writes)) {
    const { op, ...params } = write;
    const call = client.call(method as never, { ...params, restore: true } as never);
    await expect(call).rejects.toMatchObject({ kind: "icicle.invalid_params" });
    if (op === "spawn") continue;
    for (const also of [{}, { expect: { "game.Health": {} } }]) {
      const ops = [{ ...write, ...also }];
      await expect(client.call("world.apply", { ops })).rejects.toMatchObject({
        kind: "icicle.no_entity",
        path: "ops[0].entity",
      });
    }
    const { results } = await client.call("world.apply", { ops: [{ ...write, restore: true }] });
    expect(results).toEqual([null]);
  }
});

test("undoing a despawn writes only the fields that pointed at the Entity, of Components and Resources, and so does redoing it", async () => {
  const { app, apply, holder, numbers, Squad, Focus } = await pointed();
  const w = app.world;
  let inverse = await apply({ op: "despawn", entity: "a" });
  for (let n = 2; n < 6; n++) {
    w.insert(holder, Squad, { ...(w.get(holder, Squad) as object), size: n });
    w.insertResource(Focus, { ...w.resource(Focus), zoom: n });
    inverse = await apply(...inverse);
    expect(w.get(holder, Squad)?.size).toBe(n);
    expect(w.resource(Focus).zoom).toBe(n);
    if (n % 2 === 1) continue;
    const [a, c] = await numbers("a", "c");
    expect(w.get(holder, Squad)).toEqual({ of: [a, c], lead: a, size: n });
    expect(w.resource(Focus)).toEqual({ of: [a, c], on: a, zoom: n });
  }
});

test("a restore write still fails with icicle.conflict unless the fields hold what it expects", async () => {
  const { apply, holder, client } = await pointed();
  const inverse = await apply({ op: "despawn", entity: "a" });
  await apply({ op: "mutate", entity: holder, components: { "game.Squad": { lead: "c" } } });
  const before = await client.call("world.hash");
  await expect(apply(...inverse)).rejects.toMatchObject({ kind: "icicle.conflict" });
  expect(await client.call("world.hash")).toEqual(before);
});

test.each<[string, WorldOp, boolean]>([
  ["gone", { op: "despawn", entity: "b" }, false],
  ["gone", { op: "despawn", entity: "b" }, true],
  ["under another parent", { op: "reparent", entity: "b", parent: "q" }, false],
])(
  "undoing the despawn of an Entity whose next sibling is %s puts it last, and it can be redone and undone again",
  async (_, meanwhile, force) => {
    const { client } = connect();
    const apply = async (...ops: WorldOp[]) => (await client.call("world.apply", { ops })).inverse;
    await apply(...twoFamilies, {
      op: "spawn",
      sceneId: "e",
      components: { "icicle.ChildOf": { parent: "~0" } },
    });
    let inverse = await apply({ op: "despawn", entity: "a" });
    await apply(meanwhile);
    const without = await hierarchy(client);
    for (let round = 0; round < 2; round++) {
      inverse = await apply(...(force ? forced(inverse) : inverse));
      const order = await hierarchy(client);
      expect(order.slice(0, 3)).toEqual(["p", "e", "a"]);
      expect(order.filter((e) => e !== "a")).toEqual(without);
      inverse = await apply(...inverse);
      expect(await hierarchy(client)).toEqual(without);
    }
  },
);

test.each<[string, WorldOp]>([
  [
    "an insert of",
    { op: "insert", entity: "a", components: { "icicle.ChildOf": { parent: "q" } } },
  ],
  ["a reparent by", { op: "reparent", entity: "a", parent: "q" }],
])("undoing %s a ChildOf puts the Entity last once its next sibling is gone", async (_, move) => {
  const { client } = connect();
  const apply = async (...ops: WorldOp[]) => (await client.call("world.apply", { ops })).inverse;
  await apply(...twoFamilies, {
    op: "spawn",
    sceneId: "e",
    components: { "icicle.ChildOf": { parent: "~0" } },
  });
  const inverse = await apply(move);
  await apply({ op: "despawn", entity: "b" });
  await apply(...inverse);
  expect(await hierarchy(client)).toEqual(["p", "e", "a", "q", "c", "d"]);
});

test("only a restore puts an Entity last when the sibling to go before is gone", async () => {
  const { client } = connect();
  await client.call("world.apply", { ops: twoFamilies });
  const op = { op: "reparent", entity: "a", parent: "p", before: "gone" } as const;
  await expect(client.call("world.apply", { ops: [op] })).rejects.toMatchObject({
    kind: "icicle.no_entity",
    path: "ops[0].before",
  });
  await client.call("world.apply", { ops: [{ ...op, restore: true }] });
  expect(await hierarchy(client)).toEqual(["p", "b", "a", "q", "c", "d"]);
});

test.each([false, true])(
  "undoing the despawn of an Entity that names one gone since leaves it naming none there, and it can be redone and undone again (forced: %s)",
  async (force) => {
    const { app, apply, holder, numbers, Squad } = await pointed();
    const w = app.world;
    await apply(
      // Names itself, its child and another at once.
      {
        op: "insert",
        entity: "a",
        components: { "game.Squad": { of: ["a", "c"], lead: "a", size: 7 } },
      },
      {
        op: "spawn",
        sceneId: "child",
        components: {
          "icicle.ChildOf": { parent: "a" },
          "game.Squad": { of: ["a", "c"], lead: "c", size: 8 },
        },
      },
      { op: "mutate", entity: holder, components: { "game.Squad": { of: [null, null] } } },
    );
    let inverse = await apply({ op: "despawn", entity: "a" });
    w.despawn(w.sceneIds.get("c") as number);
    for (let round = 0; round < 2; round++) {
      inverse = await apply(...(force ? forced(inverse) : inverse));
      const [a, child] = (await numbers("a", "child")) as [number, number];
      expect(w.get(a, Squad)).toEqual({ of: [a, NO_ENTITY], lead: a, size: 7 });
      expect(w.get(child, Squad)).toEqual({ of: [a, NO_ENTITY], lead: NO_ENTITY, size: 8 });
      expect(w.get(holder, Squad)?.lead).toBe(a);
      inverse = await apply(...inverse);
      expect(w.sceneIds.get("a")).toBeUndefined();
    }
  },
);

test("a despawn redone after its undo is undone also when what the Entity names dies only then", async () => {
  const { app, apply, numbers, Squad } = await pointed();
  const w = app.world;
  await apply({ op: "insert", entity: "a", components: { "game.Squad": { lead: "c", size: 7 } } });
  let inverse = await apply({ op: "despawn", entity: "a" });
  inverse = await apply(...inverse);
  const [a, c] = (await numbers("a", "c")) as [number, number];
  expect(w.get(a, Squad)?.lead).toBe(c);
  inverse = await apply(...inverse);
  w.despawn(c);
  await apply(...inverse);
  const [again] = (await numbers("a")) as [number];
  expect(w.get(again, Squad)).toMatchObject({ lead: NO_ENTITY, size: 7 });
});

test("only a restore write takes an Entity that is gone for none", async () => {
  const { app, apply, numbers, Squad } = await pointed();
  const components = { "game.Squad": { of: ["c", "gone"], lead: "~9", size: 3 } };
  for (const op of [
    { op: "spawn", sceneId: "d", components },
    { op: "insert", entity: "a", components },
  ] as const) {
    await expect(apply(op)).rejects.toMatchObject({ kind: "icicle.no_entity" });
    await apply({ ...op, restore: true });
  }
  const [a, c, d] = (await numbers("a", "c", "d")) as [number, number, number];
  for (const e of [a, d]) {
    expect(app.world.get(e, Squad)).toEqual({ of: [c, NO_ENTITY], lead: NO_ENTITY, size: 3 });
  }
});

test.each([
  ["by Scene Id", "p"],
  ["by number", undefined],
])(
  "undoing the despawn of an Entity whose parent, named %s, is gone fails and names the parent",
  async (_, sceneId) => {
    const { client } = connect();
    const { results } = await client.call("world.apply", {
      ops: [
        { op: "spawn", components: {}, ...(sceneId !== undefined && { sceneId }) },
        { op: "spawn", sceneId: "a", components: { "icicle.ChildOf": { parent: "~0" } } },
        { op: "spawn", components: { "icicle.ChildOf": { parent: "~0" } } },
      ],
    });
    const { inverse } = await client.call("world.despawn_entity", { entity: "a" });
    await client.call("world.despawn_entity", { entity: results[0]?.entity as number });
    const before = await client.call("world.hash");
    for (const ops of [
      inverse,
      forced(inverse),
      inverse.map((op) => ({ ...op, restore: true }) as WorldOp),
    ]) {
      await expect(client.call("world.apply", { ops })).rejects.toMatchObject({
        kind: "icicle.no_entity",
        path: "ops[0].components.icicle.ChildOf.parent",
      });
    }
    expect(await client.call("world.hash")).toEqual(before);
  },
);

test("a failed batch that despawned an Entity leaves what points at it pointing at it", async () => {
  const { client } = connect();
  const { results } = await client.call("world.apply", {
    ops: [
      { op: "spawn", components: {} },
      { op: "spawn", components: { "game.Target": { of: "~0" } } },
    ],
  });
  const before = await client.call("world.hash");
  const ops = [...results, { entity: 999_999 }].map((r) => ({
    op: "despawn" as const,
    entity: r?.entity as number,
  }));
  await expect(client.call("world.apply", { ops })).rejects.toMatchObject({
    kind: "icicle.no_entity",
  });
  expect(await client.call("world.hash")).toEqual(before);
});

test("an op whose expect does not hold fails with icicle.conflict and the whole batch leaves no trace", async () => {
  const { client } = connect();
  const { entity, inverse } = await client.call("world.spawn_entity", {
    components: { "game.Health": { hp: 3 } },
  });
  await client.call("world.mutate_components", {
    entity,
    components: { "game.Health": { hp: 4 } },
  });
  const before = await client.call("world.hash");

  const error = await client
    .call("world.apply", {
      ops: [
        { op: "spawn", components: { "game.Mood": {} } },
        { op: "insert", entity, components: { "game.Mood": {} } },
        ...inverse,
      ],
    })
    .catch((e: unknown) => e);
  expect(error).toMatchObject({
    code: -32006,
    kind: "icicle.conflict",
    path: "ops[2].expect.game.Health",
    details: { expected: { hp: 3, max: 0 }, actual: { hp: 4, max: 0 } },
  });
  expect(await client.call("world.hash")).toEqual(before);

  const present = { entity, expect: { "game.Health": { hp: 4 }, "game.Mood": null } };
  await client.call("world.despawn_entity", present);
  await expect(client.call("world.hash")).resolves.not.toEqual(before);
});

test("an Entity number that is no longer alive fails with icicle.no_entity and a hint to use Scene Ids", async () => {
  const { client } = connect();
  const { entity } = await client.call("world.spawn_entity", { components: {} });
  await client.call("world.despawn_entity", { entity });
  const error = await client.call("world.despawn_entity", { entity }).catch((e: unknown) => e);
  expect(error).toMatchObject({
    code: -32002,
    kind: "icicle.no_entity",
    path: "entity",
    hint: expect.stringContaining("Scene Id"),
  });
  await client.call("world.spawn_entity", { sceneId: "player", components: {} });
  const named = await client.call("world.despawn_entity", { entity: "playr" }).catch((e) => e);
  expect(named).toMatchObject({ kind: "icicle.no_entity", candidates: ["player"] });
});

test("registry.schema marks Entity fields, and writes take an Entity number or a Scene Id there", async () => {
  const { client } = connect();
  const { components } = await client.call("registry.schema");
  expect(components["game.Target"]).toMatchObject({
    properties: { of: { type: "integer", "x-icicle": { entity: true } } },
  });
  const { entity: player } = await client.call("world.spawn_entity", {
    sceneId: "player",
    components: {},
  });
  const { entity } = await client.call("world.spawn_entity", {
    components: { "game.Target": { of: "player" } },
  });
  const read = () => client.call("world.get_components", { entity, components: ["game.Target"] });
  expect(await read()).toMatchObject({ components: { "game.Target": { of: player } } });
  await client.call("world.mutate_components", {
    entity,
    components: { "game.Target": { of: entity } },
  });
  expect(await read()).toMatchObject({ components: { "game.Target": { of: entity } } });
  const error = await client
    .call("world.mutate_components", { entity, components: { "game.Target": { of: "playr" } } })
    .catch((e: unknown) => e);
  expect(error).toMatchObject({
    kind: "icicle.no_entity",
    path: "components.game.Target.of",
    candidates: ["player"],
  });
});

test("values are checked before the World changes, with the path to the bad field or name", async () => {
  const { client } = connect();
  const before = await client.call("world.hash");
  const fail = (params: object) =>
    client.call("world.apply", params as never).catch((e: IcicleError) => e);

  expect(
    await fail({
      ops: [
        { op: "spawn", components: { "game.Health": { hp: 1 } } },
        { op: "spawn", components: { "game.Health": { hp: 1 }, "game.Mood": { mood: "sad" } } },
      ],
    }),
  ).toMatchObject({ kind: "icicle.invalid_params", path: "ops[1].components.game.Mood.mood" });
  expect(await fail({ ops: [{ op: "spawn", components: { "game.Helth": {} } }] })).toMatchObject({
    kind: "icicle.unknown_name",
    path: "ops[0].components.game.Helth",
    candidates: ["game.Health"],
  });
  expect(
    await fail({ ops: [{ op: "spawn", components: { "game.Target": { of: "x" } } }] }),
  ).toMatchObject({ kind: "icicle.no_entity", path: "ops[0].components.game.Target.of" });
  expect(await fail({ ops: [{ op: "spawn", sceneId: "a b", components: {} }] })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ops[0].sceneId",
  });
  expect(await fail({ ops: [{ op: "grow", entity: 1 }] })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ops[0].op",
  });
  expect(await client.call("world.hash")).toEqual(before);
});

test("a mutate patches an array field item by item with an object keyed by index", async () => {
  const { client } = connect();
  const { entity } = await client.call("world.spawn_entity", {
    components: { "game.Body": { at: [1, 2, 3] } },
  });
  const patch = (at: JsonValue) =>
    client.call("world.mutate_components", { entity, components: { "game.Body": { at } } });

  // Two writes to different items, each made without having read the other.
  await patch({ 0: 5 });
  await patch({ 2: 6 });
  expect(await client.call("world.get_components", { entity })).toMatchObject({
    components: { "game.Body": { at: [5, 2, 6] } },
  });

  for (const key of ["3", "-1", "1.5", "x"]) {
    expect(await patch({ [key]: 0 }).catch((e: IcicleError) => e)).toMatchObject({
      kind: "icicle.invalid_params",
      path: `components.game.Body.at[${key}]`,
    });
  }
});

test("one batch mutating the same item on several Entities leaves their other items, and its inverse restores them all", async () => {
  const { client } = connect();
  const { results } = await client.call("world.apply", {
    ops: [
      [1, 2, 3],
      [1, 5, 3],
      [1, 7, 9],
    ].map((at) => ({ op: "spawn" as const, components: { "game.Body": { at } } })),
  });
  const entities = results.map((r) => (r as { entity: number }).entity);
  const before = await client.call("world.hash");
  const { inverse } = await client.call("world.apply", {
    ops: entities.map((entity) => ({
      op: "mutate" as const,
      entity,
      components: { "game.Body": { at: { 0: 4 } } },
    })),
  });
  const at = async () =>
    Promise.all(
      entities.map(
        async (entity) =>
          (
            (await client.call("world.get_components", { entity })).components["game.Body"] as {
              at: number[];
            }
          ).at,
      ),
    );
  expect(await at()).toEqual([
    [4, 2, 3],
    [4, 5, 3],
    [4, 7, 9],
  ]);
  await client.call("world.apply", { ops: inverse });
  expect(await client.call("world.hash")).toEqual(before);
});

test("a bad field fails with its path, and the field names, values or range that would fit", async () => {
  const { client } = connect();
  const { entity } = await client.call("world.spawn_entity", {
    components: { "game.Health": { hp: 1 }, "game.Mood": {} },
  });
  const fail = (params: object) =>
    client
      .call("world.mutate_components", { entity, ...params } as never)
      .catch((e: IcicleError) => e);

  expect(await fail({ components: { "game.Health": { hpp: 2 } } })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "components.game.Health.hpp",
    candidates: ["hp"],
    hint: "Its fields are hp, max.",
  });
  expect(await fail({ components: { "game.Mood": { mood: "clam" } } })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "components.game.Mood.mood",
    candidates: ["calm"],
    hint: "Its values are calm, angry.",
  });
  expect(await fail({ components: { "game.Health": { max: -1 } } })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "components.game.Health.max",
    hint: "It is an integer from 0 to 4294967295.",
  });
});

test("a number outside its field's hard range fails at its path, through every write", async () => {
  const { client } = connect();
  const { entity } = await client.call("world.spawn_entity", {
    components: { "game.Bouncy": { restitution: 1, friction: 7, drag: -3, weights: [0, 1] } },
  });
  const hash = await client.call("world.hash");
  const fail = (bouncy: JsonValue) =>
    client
      .call("world.mutate_components", { entity, components: { "game.Bouncy": bouncy } })
      .catch((e: IcicleError) => e);

  expect(await fail({ restitution: 1.5 })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "components.game.Bouncy.restitution",
    message: 'Invalid params: "components.game.Bouncy.restitution" must be a number from 0 to 1.',
    hint: "It is a number from 0 to 1.",
  });
  expect(await fail({ friction: -0.5 })).toMatchObject({
    path: "components.game.Bouncy.friction",
    hint: "It is a number of at least 0.",
  });
  expect(await fail({ drag: 2.5 })).toMatchObject({
    path: "components.game.Bouncy.drag",
    hint: "It is a number of at most 2.",
  });
  expect(await fail({ weights: { 1: 2 } })).toMatchObject({
    path: "components.game.Bouncy.weights[1]",
  });
  expect(
    await client
      .call("world.apply", {
        ops: [{ op: "insert", entity, components: { "game.Bouncy": { restitution: -1 } } }],
      })
      .catch((e: IcicleError) => e),
  ).toMatchObject({ path: "ops[0].components.game.Bouncy.restitution" });
  expect(await client.call("world.hash")).toEqual(hash);
});

test("a fixed-length string field reads and writes as its text; one longer than its bytes fails at its path", async () => {
  const { client } = connect();
  const { entity } = await client.call("world.spawn_entity", {
    components: { "game.Label": { text: "sign" } },
  });
  await client.call("world.apply", {
    ops: [{ op: "mutate", entity, components: { "game.Label": { text: "12345678" } } }],
  });
  expect(await client.call("world.get_components", { entity })).toMatchObject({
    components: { "game.Label": { text: "12345678" } },
  });

  const before = await client.call("world.hash");
  const fail = (op: object) =>
    client.call("world.apply", { ops: [op] } as never).catch((e: IcicleError) => e);
  const at = (path: string) => ({ kind: "icicle.invalid_params", path });
  const long = { "game.Label": { text: "123456789" } };
  expect(await fail({ op: "spawn", components: long })).toMatchObject(
    at("ops[0].components.game.Label.text"),
  );
  expect(await fail({ op: "mutate", entity, components: long })).toMatchObject(
    at("ops[0].components.game.Label.text"),
  );
  expect(await client.call("world.hash")).toEqual(before);
});

test("an Entity may be given the Scene Id it already has", async () => {
  const { client } = connect();
  const { entity } = await client.call("world.spawn_entity", { sceneId: "a", components: {} });
  const before = await client.call("world.hash");
  const id = { "icicle.SceneId": "a" };
  expect(await client.call("world.insert_components", { entity, components: id })).toMatchObject({
    sceneId: "a",
    inverse: [],
  });
  await client.call("world.mutate_components", { entity: "a", components: id });
  const { inverse } = await client.call("world.insert_components", {
    entity: "a",
    components: { ...id, "game.Health": { hp: 1 } },
  });
  await client.call("world.apply", { ops: inverse });
  expect(await client.call("world.hash")).toEqual(before);
});

test("a batch eight times as long takes about eight times the work, not its square", {
  timeout: 30_000,
}, async () => {
  /** The CPU time of batches of `n` ops, in microseconds, which other processes hardly change. */
  const work = async (n: number) => {
    const { client } = connect();
    const batch = async (of: (i: number) => WorldOp) => {
      const ops = Array.from({ length: n }, (_, i) => of(i));
      return (await client.call("world.apply", { ops })).inverse;
    };
    const start = process.threadCpuUsage();
    await batch((i) => ({ op: "spawn", sceneId: `e${i}`, components: {} }));
    await batch((i) => ({
      op: "insert",
      entity: `e${i}`,
      components: { "game.Target": { of: `e${Math.min(i + 1, n - 1)}` } },
    }));
    await batch((i) => ({
      op: "insert",
      entity: `e${i}`,
      components: { "icicle.SceneId": `f${i}` },
    }));
    const before = await client.call("world.hash");
    const inverse = await batch((i) => ({ op: "despawn", entity: `f${i}` }));
    await client.call("world.apply", { ops: inverse });
    expect(await client.call("world.hash")).toEqual(before);
    return process.threadCpuUsage(start).user;
  };
  await work(500);
  expect((await work(4_000)) / (await work(500))).toBeLessThan(24);
});

test("writing a Hierarchy eight times as deep takes about eight times the work, not its square", {
  timeout: 30_000,
}, async () => {
  const work = async (n: number) => {
    const { client } = connect();
    const ops = Array.from({ length: n }, (_, i): WorldOp => {
      const components = i === 0 ? {} : { "icicle.ChildOf": { parent: `~${i - 1}` } };
      return { op: "spawn", components };
    });
    const start = process.threadCpuUsage();
    await client.call("world.apply", { ops });
    return process.threadCpuUsage(start).user;
  };
  await work(500);
  expect((await work(4_000)) / (await work(500))).toBeLessThan(24);
});

test("despawning takes no more work in a World where many Entities point at others", async () => {
  const work = async (n: number) => {
    const { client } = connect();
    const of = (i: number): WorldOp => ({
      op: "spawn",
      components: i < 101 ? {} : { "game.Target": { of: "~0" } },
    });
    const ops = Array.from({ length: n }, (_, i) => of(i));
    const { results } = await client.call("world.apply", { ops });
    const despawn = (i: number) =>
      client.call("world.despawn_entity", { entity: results[i]?.entity as number });
    await despawn(100);
    const start = process.threadCpuUsage();
    for (let i = 1; i < 100; i++) await despawn(i);
    return process.threadCpuUsage(start).user;
  };
  await work(200);
  expect((await work(20_000)) / Math.max(await work(200), 1000)).toBeLessThan(10);
});

test("undoing a despawn points at it again what came to point at it since an earlier despawn, however it was written", async () => {
  const { app, apply, holder, Squad } = await pointed();
  const w = app.world;
  const c = () => w.sceneIds.get("c") as number;
  const [late, none] = [w.spawn([Squad], [Health]), w.spawn([Squad], [Health])];
  // One batch writes their Chunk and looks for what points at `a`; the next write has its change tick.
  await apply(
    { op: "mutate", entity: late, components: { "game.Squad": { size: 9 } } },
    { op: "despawn", entity: "a" },
  );
  w.insert(late, Squad, { lead: c() });
  const writes = [
    () => {},
    // Moves its row within its Chunk, and then to another Chunk.
    () => w.despawn(holder),
    () => w.remove(late, Health),
    () => w.insert(none, Squad, { lead: c() }),
  ];
  for (const write of writes) {
    write();
    await apply(...(await apply({ op: "despawn", entity: "c" })));
    expect(w.get(late, Squad)?.lead).toBe(c());
  }
  expect(w.get(none, Squad)?.lead).toBe(c());
});

test("a Scene Id names one Entity: taking one that is in use fails with icicle.conflict", async () => {
  const { client } = connect();
  await client.call("world.spawn_entity", { sceneId: "player", components: {} });
  const error = await client
    .call("world.spawn_entity", { components: { "icicle.SceneId": "player" } })
    .catch((e: unknown) => e);
  expect(error).toMatchObject({ kind: "icicle.conflict", path: "components.icicle.SceneId" });
});

test("Resources read back as JSON and set_resource returns the old value as its inverse", async () => {
  const { client } = connect();
  const before = await client.call("world.get_resources", { resources: ["icicle.Rng"] });
  expect(before).toEqual({ resources: { "icicle.Rng": { state: 0 } } });
  const set = await client.call("world.insert_resources", {
    resources: { "icicle.Rng": { state: 9 } },
  });
  expect(set.inverse).toEqual([
    {
      op: "set_resource",
      resource: "icicle.Rng",
      value: { state: 0 },
      restore: true,
      expect: { state: 9 },
    },
  ]);
  await client.call("world.apply", { ops: set.inverse });
  expect(await client.call("world.get_resources", { resources: ["icicle.Rng"] })).toEqual(before);
  const all = await client.call("world.get_resources", {});
  expect(Object.keys(all.resources)).toContain("icicle.Time");
});

test("world.query pages through matches in World order with the selected Components", async () => {
  const { client } = connect();
  const { results } = await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "a", components: { "game.Health": { hp: 1 } } },
      { op: "spawn", components: { "game.Health": { hp: 2 }, "game.Mood": {} } },
      { op: "spawn", components: { "game.Health": { hp: 3 } } },
      { op: "spawn", components: { "game.Mood": {} } },
    ],
  });
  const [a, b, c] = results.map((r) => r?.entity);
  const page = await client.call("world.query", { with: ["game.Health"], limit: 2 });
  expect(page).toEqual({
    total: 3,
    entities: [
      { entity: a, sceneId: "a", components: { "game.Health": { hp: 1, max: 0 } } },
      { entity: b, components: { "game.Health": { hp: 2, max: 0 } } },
    ],
    next: "2",
  });
  expect(
    await client.call("world.query", { with: ["game.Health"], limit: 2, cursor: page.next }),
  ).toEqual({
    total: 3,
    entities: [{ entity: c, components: { "game.Health": { hp: 3, max: 0 } } }],
  });
  const moody = await client.call("world.query", {
    with: [],
    without: ["game.Health"],
    select: "all",
  });
  expect(moody.entities).toEqual([
    { entity: results[3]?.entity, components: { "game.Mood": { mood: "calm" } } },
  ]);
  const ids = await client.call("world.query", { with: [], select: ["icicle.SceneId"] });
  expect(ids.entities.map((e) => e.components)).toEqual([{ "icicle.SceneId": "a" }, {}, {}, {}]);
});

test("world.query with names gives each match's every Component name, sorted, beside the selected values", async () => {
  const { client } = connect();
  const { results } = await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "a",
        components: { "game.Mood": {}, "game.Health": { hp: 1 }, "game.Seen": { n: 2 } },
      },
      { op: "spawn", components: {} },
    ],
  });
  const [a, bare] = results.map((r) => r?.entity);
  const page = await client.call("world.query", { with: [], select: [], names: true });
  expect(page.entities).toEqual([
    {
      entity: a,
      sceneId: "a",
      components: {},
      names: ["game.Health", "game.Mood", "game.Seen", "icicle.SceneId"],
    },
    { entity: bare, components: {}, names: [] },
  ]);
});

test("messages written between Steps reach Systems in the next Step", async () => {
  const Hit = defineMessage("game.Hit", { damage: u32 });
  const seen: number[] = [];
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(MessageKind, Hit);
      app.addSystems(Update, [
        defineSystem({
          id: "game.read",
          params: { hits: readMessages(Hit) },
          run: ({ hits }) => {
            for (const hit of hits) seen.push(hit.damage);
          },
        }),
      ]);
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.write_messages", {
    message: "game.Hit",
    values: [{ damage: 3 }, {}],
  });
  const bad = await client
    .call("world.write_messages", { message: "game.Hit", values: [{ damage: -1 }] })
    .catch((e: unknown) => e);
  expect(bad).toMatchObject({ kind: "icicle.invalid_params", path: "values[0].damage" });
  app.step(1 / 60);
  expect(seen).toEqual([3, 0]);

  // world.read_messages reads unexpired messages with cursor pagination and tracks dropped messages.
  const firstRead = await client.call("world.read_messages", { message: "game.Hit", limit: 1 });
  expect(firstRead).toEqual({ values: [{ damage: 3 }], cursor: 1, dropped: 0 });
  const restRead = await client.call("world.read_messages", {
    message: "game.Hit",
    since: firstRead.cursor,
  });
  expect(restRead).toEqual({ values: [{ damage: 0 }], cursor: 2, dropped: 0 });

  // After two Steps expire the old messages, reading from cursor 0 reports dropped count.
  app.step(1 / 60);
  app.step(1 / 60);
  const expired = await client.call("world.read_messages", { message: "game.Hit", since: 0 });
  expect(expired).toEqual({ values: [], cursor: 2, dropped: 2 });
});

test("asset fields travel as reference strings, which load the Asset", async () => {
  const Label = defineComponent("game.Label", { text: asset("game.text") });
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Label).add(AssetKindKind, { id: "game.text", decode: () => "" });
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  const client = createInspectionClient(serveInspection(app));
  const { entity } = await client.call("world.spawn_entity", {
    components: { "game.Label": { text: "game.text:./a.txt" } },
  });
  const handle = app.world.get(entity, Label)?.text ?? 0;
  expect(app.assets.info(handle).ref).toBe("game.text:a.txt");
  const { components } = await client.call("world.get_components", { entity });
  expect(components["game.Label"]).toEqual({ text: "game.text:a.txt" });

  const bad = (text: unknown) =>
    client
      .call("world.spawn_entity", { components: { "game.Label": { text } } } as never)
      .catch((e: IcicleError) => e);
  expect(await bad("game.mesh:a.glb")).toMatchObject({
    kind: "icicle.invalid_params",
    path: "components.game.Label.text",
  });
  // Only Scenes hold an anonymous Asset inline.
  expect(await bad({ text: "hi" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "components.game.Label.text",
    message:
      'Invalid params: "components.game.Label.text" must be a "game.text" reference, not {"text":"hi"}.',
  });
  expect(await bad("game.text:../a.txt")).toMatchObject({
    kind: "icicle.invalid_params",
    path: "components.game.Label.text",
  });
});

test("world.duplicate copies the subtree beside it, Entity fields within it pointing into the copy, with fresh Scene Ids", async () => {
  const { client } = connect();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "level", components: {} },
      { op: "spawn", sceneId: "crate-2", components: {} },
      {
        op: "spawn",
        sceneId: "crate-1",
        components: {
          "icicle.ChildOf": { parent: "level" },
          "game.Health": { hp: 2 },
          "game.Seen": { n: 7 },
        },
      },
      {
        op: "spawn",
        sceneId: "lid.001",
        components: { "icicle.ChildOf": { parent: "~2" }, "game.Target": { of: "~2" } },
      },
      {
        op: "spawn",
        components: { "icicle.ChildOf": { parent: "~3" }, "game.Target": { of: "level" } },
      },
      // Points ahead, at an Entity spawned after it.
      { op: "insert", entity: "crate-1", components: { "game.Target": { of: "lid.001" } } },
    ],
  });
  const before = await client.call("world.hash");

  const copy = await client.call("world.duplicate", { entity: "crate-1" });
  expect(copy.sceneId).toBe("crate-3");
  const read = async (entity: string | number) =>
    (await client.call("world.get_components", { entity })).components;
  const level = (await client.call("world.get_components", { entity: "level" })).entity;
  const lid = (await client.call("world.get_components", { entity: "lid.001-1" })).entity;
  expect(await read("crate-3")).toEqual({
    "icicle.ChildOf": { parent: level },
    "game.Health": { hp: 2, max: 0 },
    "game.Target": { of: lid },
    "icicle.SceneId": "crate-3",
  });
  expect(await read("lid.001-1")).toMatchObject({
    "icicle.ChildOf": { parent: copy.entity },
    "game.Target": { of: copy.entity },
  });
  const bolts = await client.call("world.query", {
    with: ["icicle.ChildOf"],
    without: ["icicle.SceneId"],
  });
  expect(bolts.entities.map((e) => e.components["icicle.ChildOf"])).toContainEqual({ parent: lid });

  await client.call("world.apply", { ops: copy.inverse });
  expect(await client.call("world.hash")).toEqual(before);
});

test("world.duplicate puts the copy right after the original's subtree, and undoing it leaves the order as it was", async () => {
  const { client } = connect();
  await client.call("world.apply", {
    ops: [...twoFamilies, { op: "spawn", components: { "icicle.ChildOf": { parent: "a" } } }],
  });
  const before = await client.call("world.hash");

  const { inverse } = await client.call("world.duplicate", { entity: "a" });
  expect(await hierarchy(client)).toEqual(["p", "a", "-", "a-1", "-", "b", "q", "c", "d"]);
  await client.call("world.duplicate", { entity: "q" });
  expect(await hierarchy(client)).toEqual([
    "p",
    "a",
    "-",
    "a-1",
    "-",
    "b",
    "q",
    "c",
    "d",
    "q-1",
    "c-1",
    "d-1",
  ]);

  await client.call("world.despawn_entity", { entity: "q-1" });
  await client.call("world.apply", { ops: inverse });
  expect(await hierarchy(client)).toEqual(["p", "a", "-", "b", "q", "c", "d"]);
  expect(await client.call("world.hash")).toEqual(before);
});

test("undo and redo of world.duplicate round-trip any number of times, copies with or without Scene Ids", async () => {
  const { client } = connect();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "crate", components: {} },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "~0" } } },
      { op: "spawn", sceneId: "lid", components: { "icicle.ChildOf": { parent: "~1" } } },
      {
        op: "spawn",
        components: { "icicle.ChildOf": { parent: "~2" }, "game.Target": { of: "~1" } },
      },
      { op: "insert", entity: "~1", components: { "game.Target": { of: "~3" } } },
    ],
  });
  const before = await client.call("world.hash");

  let { inverse } = await client.call("world.duplicate", { entity: "crate" });
  const copied = await client.call("world.hash");
  for (let round = 0; round < 3; round++) {
    ({ inverse } = await client.call("world.apply", { ops: inverse }));
    expect(await client.call("world.hash")).toEqual(before);
    ({ inverse } = await client.call("world.apply", { ops: inverse }));
    expect(await client.call("world.hash")).toEqual(copied);
  }
});

test("world.duplicate of a Scene Instance copies only the instance, which spawns its own subtree", async () => {
  const scene = {
    format: "icicle.scene@1",
    components: { "game.Health": 1 },
    entities: [{ id: "Crate", components: { "game.Health": { hp: 5 } } }],
  };
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Health);
      app.add(AssetSourceKind, memoryAssetSource("game.files", { "crate.scene": tomlText(scene) }));
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.spawn_entity", {
    sceneId: "box",
    components: { "icicle.SceneInstance": { scene: "icicle.scene:crate.scene" } },
  });
  await app.assets.settled();
  app.step(0);

  const copy = await client.call("world.duplicate", { entity: "box" });
  expect(copy.inverse).toEqual([
    {
      op: "despawn",
      entity: "box-1",
      restore: true,
      expect: {
        "icicle.SceneId": "box-1",
        "icicle.SceneInstance": { scene: "icicle.scene:crate.scene" },
      },
    },
  ]);
  await app.assets.settled();
  app.step(0);
  const crates = await client.call("world.query", { with: ["game.Health"] });
  expect(crates.entities.map((e) => e.sceneId).sort()).toEqual(["box-1/Crate", "box/Crate"]);
});

test("undoing a despawn of a Scene Instance respawns only the instance, which spawns its subtree again", async () => {
  const scene = {
    format: "icicle.scene@1",
    components: { "game.Health": 1 },
    entities: [{ id: "Crate", components: { "game.Health": { hp: 5 } } }],
  };
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Health);
      app.add(AssetSourceKind, memoryAssetSource("game.files", { "crate.scene": tomlText(scene) }));
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.spawn_entity", {
    sceneId: "box",
    components: { "icicle.SceneInstance": { scene: "icicle.scene:crate.scene" } },
  });
  await app.assets.settled();
  app.step(0);
  const crates = async () => (await client.call("world.query", { with: ["game.Health"] })).total;
  expect(await crates()).toBe(1);
  // The instance's subtree is listed too, though a Scene does not cover it.
  expect(await hierarchy(client)).toEqual(["box", "box/Crate"]);

  const { inverse } = await client.call("world.despawn_entity", { entity: "box" });
  expect(inverse).toEqual([
    {
      op: "spawn",
      components: {
        "icicle.SceneId": "box",
        "icicle.SceneInstance": { scene: "icicle.scene:crate.scene" },
      },
    },
  ]);
  await client.call("world.apply", { ops: inverse });
  app.step(0);
  expect(await crates()).toBe(1);
});

test("removing a Component that another Component staying on the Entity requires fails; removing both does not", async () => {
  const { client } = connect();
  await client.call("world.spawn_entity", {
    sceneId: "rock",
    components: { "game.Body": { at: [1, 2, 3] } },
  });
  const before = await client.call("world.hash");
  expect(
    await client
      .call("world.apply", {
        ops: [{ op: "remove", entity: "rock", components: ["game.Mood", "game.Health"] }],
      })
      .catch((e: IcicleError) => e),
  ).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ops[0].components[1]",
    message: expect.stringContaining('"game.Body"'),
  });
  expect(await client.call("world.hash")).toEqual(before);
  await client.call("world.remove_components", {
    entity: "rock",
    components: ["game.Health", "game.Body"],
  });
  expect(
    Object.keys((await client.call("world.get_components", { entity: "rock" })).components),
  ).toEqual(["icicle.SceneId"]);
});

test("reparent of an Entity a Scene Instance made, or under a Scene Instance or what it made, fails: the instance's subtree is the Scene's", async () => {
  const scene = {
    format: "icicle.scene@1",
    components: { "game.Health": 1 },
    entities: [{ id: "Crate", components: { "game.Health": { hp: 5 } } }],
  };
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Health);
      app.add(AssetSourceKind, memoryAssetSource("game.files", { "crate.scene": tomlText(scene) }));
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "box",
        components: { "icicle.SceneInstance": { scene: "icicle.scene:crate.scene" } },
      },
      { op: "spawn", sceneId: "loose", components: {} },
    ],
  });
  await app.assets.settled();
  app.step(0);
  const before = await client.call("world.hash");
  const fail = (op: WorldOp) =>
    client.call("world.apply", { ops: [op] }).catch((e: IcicleError) => e);

  expect(await fail({ op: "reparent", entity: "box/Crate", parent: null })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "ops[0].entity",
  });
  for (const parent of ["box", "box/Crate"]) {
    expect(await fail({ op: "reparent", entity: "loose", parent })).toMatchObject({
      kind: "icicle.invalid_params",
      path: "ops[0].parent",
    });
  }
  expect(await client.call("world.hash")).toEqual(before);
  await client.call("world.apply", { ops: [{ op: "reparent", entity: "box", parent: "loose" }] });
});

test("world.hash with detail lists each Entity by Scene Id or canonical rank, however Entities were allocated", async () => {
  const a = connect();
  await a.client.call("world.apply", {
    ops: [
      { op: "spawn", components: { "game.Health": { hp: 1 } } },
      { op: "spawn", components: { "game.Health": { hp: 2 }, "game.Target": { of: "~0" } } },
      { op: "spawn", sceneId: "player", components: { "game.Health": { hp: 5 } } },
    ],
  });
  const b = connect();
  const junk = await b.client.call("world.spawn_entity", { components: { "game.Mood": {} } });
  await b.client.call("world.apply", {
    ops: [
      { op: "spawn", components: { "game.Health": { hp: 1 } } },
      { op: "spawn", components: { "game.Health": { hp: 2 }, "game.Target": { of: "~0" } } },
      { op: "spawn", sceneId: "player", components: { "game.Health": { hp: 5 } } },
    ],
  });
  await b.client.call("world.despawn_entity", { entity: junk.entity });

  const da = await a.client.call("world.hash", { detail: true });
  const db = await b.client.call("world.hash", { detail: true });
  const withoutNumbers = (d: typeof da) => d.entities?.map(({ entity: _, ...rest }) => rest);
  expect(withoutNumbers(db)).toEqual(withoutNumbers(da));
  const entities = da.entities ?? [];
  const hp = (n: number) =>
    entities.find((e) => (e.components["game.Health"] as { hp: number }).hp === n);
  expect(hp(5)).toMatchObject({ id: "player", components: { "game.Health": { hp: 5, max: 0 } } });
  expect(hp(1)?.id).toMatch(/^~\d+$/);
  expect(hp(2)?.components["game.Target"]).toEqual({ of: hp(1)?.id });
  expect(new Set(entities.map((e) => e.hash)).size).toBe(3);
  expect(da.resources).toHaveProperty(["icicle.Rng"]);
});

test("diffWorlds names each Entity, Component, field and Resource that differs between two World details", async () => {
  const [a, b] = [connect(), connect()];
  for (const [{ client }, hp, state] of [
    [a, 3, 5],
    [b, 4, 7],
  ] as const) {
    await client.call("world.spawn_entity", {
      sceneId: "player",
      components: { "game.Health": { hp, max: 9 } },
    });
    await client.call("world.insert_resources", { resources: { "icicle.Rng": { state } } });
  }
  await b.client.call("world.spawn_entity", { components: { "game.Mood": {} } });

  const detail = (x: typeof a) =>
    x.client.call("world.hash", { detail: true }) as Promise<WorldDetail>;
  const [da, db] = [await detail(a), await detail(b)];
  expect(diffWorlds(da, db)).toEqual([
    { entity: "player", component: "game.Health", field: "hp", a: 3, b: 4 },
    { entity: "~0", b: { "game.Mood": { mood: "calm" } } },
    { resource: "icicle.Rng", field: "state", a: 5, b: 7 },
  ]);
  expect(diffWorlds(da, da)).toEqual([]);
});

test.each(["constructor", "toString", "__proto__", 3])(
  "an op named %j is an unknown op",
  async (op) => {
    const { client } = connect();
    await expect(client.call("world.apply", { ops: [{ op } as never] })).rejects.toMatchObject({
      kind: "icicle.invalid_params",
      code: -32602,
      path: "ops[0].op",
    });
  },
);

test.each(["toString", "constructor", "__proto__"])(
  "a field named %j is not one a Component has",
  async (name) => {
    const { client } = connect();
    const { entity } = await client.call("world.spawn_entity", {
      components: { "game.Health": {} },
    });
    const components = { "game.Health": JSON.parse(`{ "${name}": { "a": 1 } }`) };
    const wrong = {
      kind: "icicle.invalid_params",
      message: `Invalid params: "components.game.Health.${name}" is not a field.`,
    };
    await expect(
      client.call("world.insert_components", { entity, components }),
    ).rejects.toMatchObject(wrong);
    await expect(
      client.call("world.mutate_components", { entity, components }),
    ).rejects.toMatchObject(wrong);
  },
);

test("world.query pages hold at least one Entity, so following next reaches the end", async () => {
  const { client } = connect();
  for (let i = 0; i < 3; i++)
    await client.call("world.spawn_entity", { components: { "game.Health": {} } });
  for (const limit of [0, -1, 1.5]) {
    await expect(
      client.call("world.query", { with: ["game.Health"], limit }),
    ).rejects.toMatchObject({
      kind: "icicle.invalid_params",
      path: "limit",
      message: 'Invalid params: "limit" must be an integer >= 1.',
    });
  }
  const seen: number[] = [];
  let cursor: Optional<string>;
  do {
    const page = await client.call("world.query", { with: ["game.Health"], limit: 2, cursor });
    seen.push(...page.entities.map((e) => e.entity));
    cursor = page.next;
  } while (cursor !== undefined);
  expect(new Set(seen).size).toBe(3);
});
