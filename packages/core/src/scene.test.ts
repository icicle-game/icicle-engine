import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { NotFoundError } from "./asset.ts";
import {
  type AnyComponent,
  array,
  ComponentKind,
  createField,
  defineComponent,
  defineObjectComponent,
  defineTag,
  type Entity,
  entity,
  enumOf,
  f32,
  fixedString,
  u32,
  vec2f,
  vec3f,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin, type Host, type HostFiles } from "./plugin.ts";
import { createInspectionClient, type JsonObject } from "./protocol-client.ts";
import { query, read } from "./query.ts";
import { defineResource } from "./resource.ts";
import { loadScene, type Scene, saveScene, worldHash } from "./scene.ts";
import { SceneId } from "./scene-id.ts";
import { Rng } from "./time.ts";
import { parseToml, tomlText } from "./toml.ts";
import { Transform, TransformPlugin } from "./transform.ts";
import { SceneError } from "./value-codec.ts";
import type { Column, WorldData } from "./world.ts";

const Health = defineComponent("game.Health", { hp: f32, max: u32 });
const Target = defineComponent("game.Target", { of: entity });

function appWith(...components: AnyComponent[]) {
  const game = definePlugin({
    name: "game",
    build(app) {
      for (const c of components) app.add(ComponentKind, c);
    },
  });
  return createApp({ plugins: [game] });
}

test("the World Hash does not change when Entities are allocated differently", () => {
  const a = appWith(Health, Target).world;
  const p = a.spawn([Health, { hp: 3 }]);
  a.spawn([Target, { of: p }]);

  const b = appWith(Health, Target).world;
  const gone = b.spawn();
  const q = b.spawn([Health, { hp: 3 }]);
  b.spawn([Target, { of: q }]);
  b.despawn(gone);
  expect(q).not.toBe(p);

  expect(worldHash(b).hash).toBe(worldHash(a).hash);
  b.insert(q, Health, { hp: 4 });
  expect(worldHash(b).hash).not.toBe(worldHash(a).hash);
});

test("Entities alike in content hash the same however they were allocated", () => {
  const hashOf = (build: (world: ReturnType<typeof appWith>["world"]) => void) => {
    const { world } = appWith(Health, Target);
    build(world);
    return worldHash(world).hash;
  };
  /**
   * Two alike parents, the first root given a child of `hp[0]` and the second of `hp[1]`; crossed,
   * the parent allocated second is moved to be the first root.
   */
  const families = (hp: [number, number], crossed: boolean) =>
    hashOf((w) => {
      const [p, q] = [w.spawn([Health, { hp: 1 }]), w.spawn([Health, { hp: 1 }])];
      if (crossed) w.reorder(q, p);
      w.spawn([Health, { hp: hp[0] }], [ChildOf, { parent: crossed ? q : p }]);
      w.spawn([Health, { hp: hp[1] }], [ChildOf, { parent: crossed ? p : q }]);
    });
  expect(families([2, 3], true)).toBe(families([2, 3], false));
  expect(families([2, 2], true)).toBe(families([2, 2], false));

  // A ring of alike roots, each referring to the next root, allocated in a rotated order.
  const ring = (rotate: number) =>
    hashOf((w) => {
      const all = [0, 1, 2].map(() => w.spawn([Health, { hp: 1 }]));
      const roots = [...all.slice(rotate), ...all.slice(0, rotate)];
      for (const e of all.slice(0, rotate)) w.reorder(e);
      roots.forEach((e, i) => {
        w.insert(e, Target, { of: roots[(i + 1) % 3] as Entity });
      });
    });
  expect(ring(1)).toBe(ring(0));
  expect(ring(2)).toBe(ring(0));
});

test("unnamed Entities that differ only in which one is a parent or a target hash differently", () => {
  const { world } = appWith(Health, Target);
  const [x, y] = [world.spawn([Health, { hp: 1 }]), world.spawn([Health, { hp: 2 }])];
  const z = world.spawn([Health, { hp: 3 }], [ChildOf, { parent: x }]);
  const t = world.spawn([Target, { of: x }]);
  const start = worldHash(world).hash;

  world.insert(z, ChildOf, { parent: y });
  const moved = worldHash(world).hash;
  expect(moved).not.toBe(start);
  world.insert(z, ChildOf, { parent: x });
  world.insert(t, Target, { of: y });
  expect(worldHash(world).hash).not.toBe(start);
  expect(worldHash(world).hash).not.toBe(moved);

  world.insert(t, Target, { of: x });
  world.insert(x, ChildOf, { parent: y });
  const xUnderY = worldHash(world).hash;
  world.remove(x, ChildOf);
  world.insert(y, ChildOf, { parent: x });
  expect(worldHash(world).hash).not.toBe(xUnderY);

  // Six alike Entities in one ring of references or in two rings of three.
  const rings = (links: number[]) => {
    const { world } = appWith(Health, Target);
    const all = links.map(() => world.spawn([Health, { hp: 1 }]));
    links.forEach((to, i) => {
      world.insert(all[i] as Entity, Target, { of: all[to] as Entity });
    });
    return worldHash(world).hash;
  };
  expect(rings([1, 2, 3, 4, 5, 0])).not.toBe(rings([1, 2, 0, 4, 5, 3]));
});

test("the World Hash covers ChildOf and state Resources but not derived data", () => {
  const Cache = defineComponent("game.Cache", { v: f32 }, { derived: true });
  const Brain = defineObjectComponent<{ mood: string }>("game.Brain");
  const { world } = appWith(Health, Cache, Brain);
  const e = world.spawn([Health, { hp: 1 }]);
  const start = worldHash(world);
  expect(start.uncovered).toEqual(["game.Brain"]);

  world.insert(e, Cache, { v: 9 });
  world.insert(e, Brain, { mood: "calm" });
  expect(worldHash(world).hash).toBe(start.hash);

  const child = world.spawn();
  const unparented = worldHash(world).hash;
  world.insert(child, ChildOf, { parent: e });
  expect(worldHash(world).hash).not.toBe(unparented);

  const parented = worldHash(world).hash;
  world.insertResource(Rng, { state: 7 });
  expect(worldHash(world).hash).not.toBe(parented);
});

const Velocity = defineComponent("game.Velocity", { v: vec3f });
const Mover = defineComponent(
  "game.Mover",
  { mode: enumOf("walk", "fly") },
  { requires: [Velocity] },
);
const Player = defineTag("game.Player");

/** A child allocated before its parent, references both ways, and an Entity without a Scene Id. */
function sampleWorld() {
  const { world } = appWith(Health, Target, Velocity, Mover, Player);
  world.insertResource(Rng, { state: 7 });
  const player = world.spawn([SceneId, "player"], [Player], [Health, { hp: 0.1, max: 0 }]);
  const sword = world.spawn([Target, { of: player }], [Mover, { mode: "fly" }]);
  world.spawn([SceneId, "camera"], [Velocity, { v: [0, 0.5, 2] }], [Target, { of: sword }]);
  world.insert(player, ChildOf, { parent: sword });
  return world;
}

test("a saved Scene lists Entities in Hierarchy pre-order with defaults left out", () => {
  const { scene, uncovered } = saveScene(sampleWorld());
  expect(uncovered).toEqual([]);
  expect(scene).toEqual({
    format: "icicle.scene@1",
    components: {
      "game.Health": 1,
      "game.Mover": 1,
      "game.Player": 1,
      "game.Target": 1,
      "game.Velocity": 1,
      "icicle.ChildOf": 1,
    },
    resourceVersions: { "icicle.FixedTime": 1, "icicle.Rng": 1, "icicle.Time": 1 },
    resources: {
      "icicle.FixedTime": { step: 0.016666668, maxSteps: 4 },
      "icicle.Rng": { state: 7 },
      "icicle.Time": {},
    },
    entities: [
      {
        id: "~0",
        components: { "game.Mover": { mode: "fly" }, "game.Target": { of: "player" } },
      },
      {
        id: "player",
        components: {
          "game.Health": { hp: 0.1 },
          "game.Player": {},
          "icicle.ChildOf": { parent: "~0" },
        },
      },
      {
        id: "camera",
        components: { "game.Target": { of: "~0" }, "game.Velocity": { v: [0, 0.5, 2] } },
      },
    ],
  });
});

test("root and sibling order survive saving and loading into an empty World, with the same World Hash", () => {
  const { world: saved } = appWith(Health);
  const [r, , t] = ["r", "s", "t"].map((id) => saved.spawn([SceneId, id])) as Entity[];
  const [a, , c] = ["a", "b", "c"].map((id) =>
    saved.spawn([SceneId, id], [ChildOf, { parent: r as Entity }]),
  ) as Entity[];
  saved.spawn([SceneId, "a1"], [ChildOf, { parent: a as Entity }]);
  saved.reorder(t as Entity, r);
  saved.reorder(c as Entity, a);
  saved.reorder(a as Entity);
  const ids = (w: typeof saved, es: readonly Entity[]) => es.map((e) => w.get(e, SceneId));
  const { scene } = saveScene(saved);
  expect(scene.entities.map((e) => e.id)).toEqual(["t", "r", "c", "b", "a", "a1", "s"]);

  const { world } = appWith(Health);
  loadScene(world, JSON.parse(JSON.stringify(scene)));
  expect(ids(world, world.roots())).toEqual(["t", "r", "s"]);
  const [, root] = world.roots() as Entity[];
  expect(ids(world, world.children(root as Entity))).toEqual(["c", "b", "a"]);
  expect(worldHash(world).hash).toBe(worldHash(saved).hash);
});

test("two Worlds that differ only in the order of two siblings, or of two roots, hash differently", () => {
  const build = (swapChildren: boolean, swapRoots: boolean) => {
    const { world } = appWith(Health);
    const [p, q] = [world.spawn([Health, { hp: 1 }]), world.spawn([Health, { hp: 2 }])];
    const [a, b] = [3, 4].map((hp) => world.spawn([Health, { hp }], [ChildOf, { parent: p }]));
    if (swapChildren) world.reorder(b as Entity, a);
    if (swapRoots) world.reorder(q, p);
    return worldHash(world).hash;
  };
  const plain = build(false, false);
  expect(build(true, false)).not.toBe(plain);
  expect(build(false, true)).not.toBe(plain);
  expect(build(false, false)).toBe(plain);
});

test("a Scene that writes a child before its parent loads, and saves again in Hierarchy pre-order", () => {
  const { world } = appWith(Health);
  loadScene(world, {
    format: "icicle.scene@1",
    components: { "icicle.ChildOf": 1 },
    entities: [
      { id: "leaf", components: { "icicle.ChildOf": { parent: "mid" } } },
      { id: "mid", components: { "icicle.ChildOf": { parent: "top" } } },
      { id: "top", components: {} },
      { id: "other", components: {} },
    ],
  });
  expect(saveScene(world).scene.entities.map((e) => e.id)).toEqual(["top", "mid", "leaf", "other"]);
});

test("loading a saved Scene into an empty World gives the same World Hash", () => {
  const saved = sampleWorld();
  const text = JSON.stringify(saveScene(saved).scene);
  const { world } = appWith(Health, Target, Velocity, Mover, Player);
  const [sword, player, camera] = loadScene(world, JSON.parse(text));

  expect(worldHash(world).hash).toBe(worldHash(saved).hash);
  expect(world.get(player as Entity, ChildOf)).toEqual({ parent: sword });
  expect(world.get(camera as Entity, SceneId)).toBe("camera");
  expect(world.get(sword as Entity, SceneId)).toBeUndefined();
  expect(world.get(sword as Entity, Velocity)).toEqual({ v: [0, 0, 0] });
  expect(world.resource(Rng)).toEqual({ state: 7 });
});

/** The NaN bits that differ between JIT tiers, math functions and Hosts; the first is the one kept. */
const nans = [0x7fc00000, 0xffc00000, 0x7fe00000, 0xffffffff, 0xfff7ffff];
const Spin = defineComponent("game.Spin", {
  rate: f32,
  axis: vec3f,
  turns: array(f32, 2),
  zoom: f32.default(1),
});
const Wind = defineResource("game.Wind", { force: vec2f, gust: f32.default(0.5) });

/** A World with NaN in every f32 of `Spin` and `Wind`, left in the Pages with the bits `nan`. */
function nanWorld(nan: number) {
  const game = definePlugin({ name: "game", register: [Spin, Wind] });
  const { world } = createApp({ plugins: [game] });
  const e = world.spawn([Spin]);
  const w = world as WorldData;
  const [, chunk] = w.locate(e);
  const column = chunk.column(Spin) as Column;
  const { rate, axis, turns, zoom } = column.at as Record<keyof typeof Spin.fields, number>;
  for (const at of [rate, axis, axis + 1, axis + 2, turns, turns + 1]) column.u32[at] = nan;
  // A field with a default is stored XORed with it.
  column.u32[zoom] = nan ^ 0x3f800000;
  const wind = w.resourceWords(Wind).u32;
  wind.set([nan, nan, nan ^ 0x3f000000]);
  return world;
}

test("NaN counts as one value in the World Hash and in a Scene saved and loaded again, whichever bits a System left in the Pages", () => {
  const hash = worldHash(nanWorld(nans[0] as number)).hash;
  for (const nan of nans) {
    const world = nanWorld(nan);
    expect(worldHash(world).hash).toBe(hash);
    const loaded = createApp({
      plugins: [definePlugin({ name: "game", register: [Spin, Wind] })],
    }).world;
    const text = tomlText(saveScene(world).scene as unknown as JsonObject);
    loadScene(loaded, parseToml(text) as unknown as Scene);
    expect(loaded.query(query([read(Spin)])).any()).toBe(true);
    expect(worldHash(loaded).hash).toBe(hash);
    loadScene(loaded, saveScene(world).scene, "replace");
    expect(worldHash(loaded).hash).toBe(hash);
  }
});

test("a Scene gives one World Hash loaded into an empty World, replacing a used World's Entities, or saved and loaded again", () => {
  const scene = saveScene(sampleWorld()).scene;
  const fresh = appWith(Health, Target, Velocity, Mover, Player).world;
  loadScene(fresh, scene);

  const used = appWith(Health, Target, Velocity, Mover, Player).world;
  const spawned = [0, 1, 2, 3].map((hp) => used.spawn([Health, { hp }]));
  used.despawn(spawned[2] as Entity);
  used.despawn(spawned[0] as Entity);
  loadScene(used, scene, "replace");

  const again = appWith(Health, Target, Velocity, Mover, Player).world;
  loadScene(again, saveScene(used).scene);

  expect(worldHash(used).hash).toBe(worldHash(fresh).hash);
  expect(worldHash(again).hash).toBe(worldHash(fresh).hash);
});

test("a Scene Instance's subtree is left out, while the instance Entity itself is saved", () => {
  const Instance = defineComponent("game.Instance", { variant: u32 }, { sceneInstance: true });
  const { world } = appWith(Health, Instance);
  const hero = world.spawn([SceneId, "hero"], [Instance, { variant: 1 }], [Health, { hp: 2 }]);
  const alone = worldHash(world).hash;
  const scene = saveScene(world).scene;

  const bone = world.spawn([ChildOf, { parent: hero }], [Health, { hp: 9 }]);
  world.spawn([ChildOf, { parent: bone }]);
  expect(worldHash(world).hash).toBe(alone);
  expect(saveScene(world).scene).toEqual(scene);
  expect(scene.entities).toEqual([
    {
      id: "hero",
      components: { "game.Health": { hp: 2 }, "game.Instance": { variant: 1 } },
    },
  ]);

  world.insert(hero, Health, { hp: 3 });
  expect(worldHash(world).hash).not.toBe(alone);
});

test("a Transform saves only what differs from identity and loads back to the same hash", () => {
  const saved = createApp({ plugins: [TransformPlugin] }).world;
  saved.spawn([Transform, { translation: [1, 0, 0] }]);
  saved.spawn([Transform, { rotation: [0.1, 0, 0, 0.995], scale: [0, 1, 1] }]);
  const { scene } = saveScene(saved);
  expect(scene.entities.map((e) => e.components)).toEqual([
    { "icicle.Transform": { translation: [1, 0, 0] } },
    { "icicle.Transform": { rotation: [0.1, 0, 0, 0.995], scale: [0, 1, 1] } },
  ]);

  const { world } = createApp({ plugins: [TransformPlugin] });
  loadScene(world, JSON.parse(JSON.stringify(scene)));
  expect(worldHash(world).hash).toBe(worldHash(saved).hash);
});

test("loading upgrades older Component versions through their migrations", () => {
  const HealthV2 = defineComponent(
    "game.Health",
    { hp: f32, max: u32 },
    { version: 2, migrate: { 1: (old: { hp: number }) => ({ hp: old.hp, max: 100 }) } },
  );
  const { world } = appWith(HealthV2);
  const [e] = loadScene(world, {
    format: "icicle.scene@1",
    components: { "game.Health": 1 },
    entities: [{ id: "a", components: { "game.Health": { hp: 5 } } }],
  });
  expect(world.get(e as Entity, HealthV2)).toEqual({ hp: 5, max: 100 });
});

test("a Scene that does not fit the App fails with where it is wrong, before the World changes", () => {
  const { world } = appWith(Health, Target);
  const before = worldHash(world).hash;
  const load = (scene: object) => () =>
    loadScene(world, { format: "icicle.scene@1", ...scene } as never);
  const at = (path: string) => expect.objectContaining({ name: "SceneError", path });

  expect(load({ components: { "game.Health": 2 }, entities: [] })).toThrow(
    at("components.game.Health"),
  );
  expect(
    load({
      components: { "game.Target": 1 },
      entities: [{ id: "a", components: { "game.Target": { of: "nobody" } } }],
    }),
  ).toThrow(at("entities[0].components.game.Target.of"));
  expect(
    load({
      components: { "game.Health": 1 },
      entities: [
        { id: "a", components: {} },
        { id: "b", components: { "game.Health": { hp: "full" } } },
      ],
    }),
  ).toThrow(at("entities[1].components.game.Health.hp"));
  expect(
    load({
      components: {},
      entities: [
        { id: "a", components: {} },
        { id: "a", components: {} },
      ],
    }),
  ).toThrow(at("entities[1].id"));
  world.spawn([SceneId, "b"]);
  const taken = worldHash(world).hash;
  expect(load({ components: {}, entities: [{ id: "b", components: {} }] })).toThrow(
    at("entities[0].id"),
  );
  expect(worldHash(world).hash).toBe(taken);
  expect(before).not.toBe(taken);
});

test("SceneError carries its reason separately from path and converts to icicle.invalid_params with an optional prefix", () => {
  const err = new SceneError("entities[0].components.game.Mood.mood", "must be one of calm,bold", {
    candidates: ["calm"],
    hint: "Its values are calm, bold.",
  });
  expect(err.path).toBe("entities[0].components.game.Mood.mood");
  expect(err.reason).toBe("must be one of calm,bold");
  expect(err.message).toBe("entities[0].components.game.Mood.mood must be one of calm,bold");
  expect(err.toInvalidParams()).toMatchObject({
    kind: "icicle.invalid_params",
    path: "entities[0].components.game.Mood.mood",
    message: 'Invalid params: "entities[0].components.game.Mood.mood" must be one of calm,bold.',
    candidates: ["calm"],
    hint: "Its values are calm, bold.",
  });
  expect(err.toInvalidParams("scene")).toMatchObject({
    kind: "icicle.invalid_params",
    path: "scene.entities[0].components.game.Mood.mood",
    message:
      'Invalid params: "scene.entities[0].components.game.Mood.mood" must be one of calm,bold.',
    candidates: ["calm"],
    hint: "Its values are calm, bold.",
  });
});

function serve(...components: AnyComponent[]) {
  return serveOn(undefined, ...components);
}

function serveOn(host: Optional<Host>, ...components: AnyComponent[]) {
  const game = definePlugin({
    name: "game",
    build(app) {
      for (const c of components) app.add(ComponentKind, c);
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game], ...(host && { host }) });
  return createInspectionClient(serveInspection(app));
}

test("scene.save then scene.load in replace mode gives back the World Hash, here or in a new App", async () => {
  const client = serve(Health, Target);
  await client.call("world.apply", {
    ops: [
      { op: "spawn", sceneId: "player", components: { "game.Health": { hp: 80 } } },
      { op: "spawn", components: { "game.Target": { of: "player" } } },
    ],
  });
  const saved = await client.call("world.hash");
  const { scene, uncovered } = await client.call("scene.save");
  expect(uncovered).toEqual([]);
  expect(scene?.entities.map((e) => e.id)).toEqual(["player", "~1"]);

  await client.call("world.spawn_entity", { components: { "game.Health": {} } });
  const { entities } = await client.call("scene.load", { scene, mode: "replace" });
  expect(entities).toHaveLength(2);
  expect(await client.call("world.hash")).toEqual(saved);

  const other = serve(Health, Target);
  await other.call("scene.load", { scene, mode: "replace" });
  expect(await other.call("world.hash")).toEqual(saved);
});

test("scene.load fails with the path into the Scene and leaves the World as it was", async () => {
  const client = serve(Health);
  await client.call("world.spawn_entity", { sceneId: "player", components: {} });
  const before = await client.call("world.hash");
  const fail = (params: object) =>
    client.call("scene.load", params as never).catch((e: unknown) => e);
  const scene = { format: "icicle.scene@1", components: { "game.Health": 1 } };

  expect(
    await fail({
      scene: { ...scene, entities: [{ id: "x", components: { "game.Health": { hp: "full" } } }] },
      mode: "replace",
    }),
  ).toMatchObject({
    kind: "icicle.invalid_params",
    path: "scene.entities[0].components.game.Health.hp",
  });
  expect(
    await fail({
      scene: { ...scene, entities: [{ id: "player", components: {} }] },
      mode: "additive",
    }),
  ).toMatchObject({ kind: "icicle.invalid_params", path: "scene.entities[0].id" });
  expect(await client.call("world.hash")).toEqual(before);
});

test("a fixed-length string field saves as its text and loads back to the same World Hash; an overlong one fails at its path", async () => {
  const Label = defineComponent("game.Label", { text: fixedString(8), size: f32 });
  const client = serve(Label);
  await client.call("world.spawn_entity", {
    sceneId: "sign",
    components: { "game.Label": { text: "héllo" } },
  });
  await client.call("world.spawn_entity", { components: { "game.Label": { size: 2 } } });
  const saved = await client.call("world.hash");
  const { scene } = await client.call("scene.save");
  expect(scene?.entities.map((e) => e.components)).toEqual([
    { "game.Label": { text: "héllo" } },
    { "game.Label": { size: 2 } },
  ]);

  const other = serve(Label);
  await other.call("scene.load", { scene, mode: "replace" });
  expect(await other.call("world.hash")).toEqual(saved);

  const load = (text: string | number) =>
    other
      .call("scene.load", {
        scene: {
          format: "icicle.scene@1",
          components: { "game.Label": 1 },
          entities: [{ id: "x", components: { "game.Label": { text } } }],
        },
        mode: "replace",
      })
      .catch((e: unknown) => e);
  const at = {
    kind: "icicle.invalid_params",
    path: "scene.entities[0].components.game.Label.text",
  };
  expect(await load("1234567é")).toMatchObject({
    ...at,
    message: expect.stringMatching(/8 UTF-8 bytes/),
  });
  expect(await load(42)).toMatchObject(at);
  expect(await other.call("world.hash")).toEqual(saved);
});

test("a Scene with a number outside its field's hard range fails to load at that field's path", async () => {
  const Bouncy = defineComponent("game.Bouncy", { restitution: f32.bounds({ min: 0, max: 1 }) });
  const client = serve(Bouncy);
  const before = await client.call("world.hash");
  const load = (restitution: number) =>
    client.call("scene.load", {
      scene: {
        format: "icicle.scene@1",
        components: { "game.Bouncy": 1 },
        entities: [{ id: "ball", components: { "game.Bouncy": { restitution } } }],
      },
      mode: "replace",
    });
  expect(await load(1.5).catch((e: unknown) => e)).toMatchObject({
    kind: "icicle.invalid_params",
    path: "scene.entities[0].components.game.Bouncy.restitution",
    message: expect.stringMatching(/must be a number from 0 to 1/),
  });
  expect(await client.call("world.hash")).toEqual(before);
  await load(1);

  const s = (await client.call("scene.schema")) as {
    properties: { entities: { items: { properties: { components: { properties: object } } } } };
  };
  expect(s.properties.entities.items.properties.components.properties).toMatchObject({
    "game.Bouncy": { properties: { restitution: { type: "number", minimum: 0, maximum: 1 } } },
  });
});

test("scene.schema describes this App's Scene files, with Entities as Scene Ids", async () => {
  const client = serve(Health, Target);
  const s = await client.call("scene.schema");
  expect(s).toMatchObject({
    $schema: "https://json-schema.org/draft/2020-12/schema",
    type: "object",
    required: ["format", "components", "entities"],
    properties: {
      format: { const: "icicle.scene@1" },
      components: {
        properties: { "game.Health": { type: "integer", minimum: 1, maximum: 1 } },
      },
      entities: {
        items: {
          properties: {
            components: {
              properties: {
                "game.Target": {
                  properties: { of: { type: ["string", "null"] } },
                  additionalProperties: false,
                },
                "game.Health": {
                  properties: { hp: { type: "number" }, max: { type: "integer" } },
                },
              },
            },
          },
        },
      },
      resources: { properties: { "icicle.Rng": { properties: { state: { type: "integer" } } } } },
    },
  });
});

test("scene.save and scene.load take a Project path and go through the Host's files", async () => {
  const files = new Map<string, Uint8Array>();
  const hostFiles: HostFiles = {
    read: async (path) =>
      files.get(path) ?? Promise.reject(new NotFoundError(`No file "${path}".`)),
    write: async (path, bytes) => void files.set(path, bytes),
    list: async () => [...files.keys()],
  };
  const host = {
    sharedMemory: false,
    threads: false,
    canBlock: true,
    coreBudget: 1,
    files: hostFiles,
  };
  const client = serveOn(host, Health);
  await client.call("world.spawn_entity", { sceneId: "player", components: { "game.Health": {} } });
  const saved = await client.call("world.hash");
  const path = ".icicle/editor/play.scene";
  expect(await client.call("scene.save", { path })).toEqual({ path, uncovered: [] });
  const text = new TextDecoder().decode(files.get(path));
  expect(parseToml(text)).toMatchObject({ format: "icicle.scene@1" });

  await client.call("world.spawn_entity", { components: {} });
  expect(await client.call("scene.load", { path, mode: "replace" })).toEqual({
    entities: [expect.any(Number)],
  });
  expect(await client.call("world.hash")).toEqual(saved);

  await expect(
    client.call("scene.load", { path: "missing.json", mode: "replace" }),
  ).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    path: "path",
  });
  // Only a Scene file, never the Project's other files.
  const before = [...files.keys()];
  for (const other of ["project.icicle", "package.json", "src/game.ts", "a.scene/b.toml"]) {
    await expect(client.call("scene.save", { path: other })).rejects.toMatchObject({
      kind: "icicle.invalid_params",
      path: "path",
    });
  }
  expect([...files.keys()]).toEqual(before);
  files.set("broken.scene", new TextEncoder().encode("= 1"));
  await expect(
    client.call("scene.load", { path: "broken.scene", mode: "replace" }),
  ).rejects.toMatchObject({
    kind: "icicle.invalid_params",
    path: "path",
  });
  await expect(client.call("scene.load", { mode: "replace" })).rejects.toMatchObject({
    kind: "icicle.invalid_params",
  });
  await expect(serve(Health).call("scene.save", { path })).rejects.toMatchObject({
    kind: "icicle.bad_state",
  });
});

test("a read-only connection saves the World as a Scene but writes no file", async () => {
  const written: string[] = [];
  const files: HostFiles = {
    read: () => Promise.reject(new Error("No file.")),
    write: async (path) => void written.push(path),
    list: async () => [],
  };
  const host = { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1, files };
  const game = definePlugin({ name: "game", register: [Health] });
  const app = createApp({ plugins: [InspectionPlugin, game], host });
  const client = createInspectionClient(serveInspection(app, { readOnly: true }));
  expect(await client.call("scene.save")).toMatchObject({ scene: { entities: [] } });
  await expect(client.call("scene.save", { path: "project.icicle" })).rejects.toMatchObject({
    kind: "icicle.forbidden",
  });
  expect(written).toEqual([]);
});

test("boolean fields load from Scenes, round-trip, and reject non-boolean values", () => {
  const flag = createField<boolean>({
    size: 4,
    align: 4,
    json: { type: "boolean", default: false },
    read: (words, at) => words.u32[at] !== 0,
    write: (words, at, value) => {
      words.u32[at] = value ? 1 : 0;
    },
  }).default(false);
  const Flags = defineResource("game.Flags", { enabled: flag });
  const game = definePlugin({ name: "game", register: [Flags] });

  const a = createApp({ plugins: [game] }).world;
  loadScene(a, {
    format: "icicle.scene@1",
    components: {},
    resourceVersions: { "game.Flags": 1 },
    resources: { "game.Flags": { enabled: true } },
    entities: [],
  });
  expect(a.resource(Flags).enabled).toBe(true);

  const { scene } = saveScene(a);
  const b = createApp({ plugins: [game] }).world;
  loadScene(b, scene);
  expect(b.resource(Flags).enabled).toBe(true);

  expect(() =>
    loadScene(b, {
      format: "icicle.scene@1",
      components: {},
      resourceVersions: { "game.Flags": 1 },
      resources: { "game.Flags": { enabled: 1 } },
      entities: [],
    }),
  ).toThrow(/must be a boolean/);
});
