import {
  createApp,
  createInspectionClient,
  type Entity,
  InspectionPlugin,
  jsonSchema,
  layoutOf,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { sortKey } from "../sprites/sort-key.ts";
import {
  Sorting,
  SortingLayers,
  SortKey,
  Sprite,
  SpritePlugin,
  SpritePool,
  spriteRecord,
} from "./sprites.ts";
import { Visibility } from "./visibility.ts";

test("a Sprite's tint is a linear RGBA color with straight alpha", () => {
  expect(jsonSchema(Sprite).properties).toMatchObject({
    color: { "x-icicle": { color: { space: "linear", premultiplied: false } } },
  });
});

async function started() {
  const app = createApp({ plugins: [SpritePlugin] });
  await app.start();
  return { app, world: app.world, pool: app.world.resource(SpritePool) as SpritePool };
}

test("each Sprite keeps one Sprite Pool slot while it lives, and a freed slot is reused", async () => {
  const { app, world, pool } = await started();
  const [a, b, c] = [world.spawn([Sprite]), world.spawn([Sprite]), world.spawn([Sprite])];
  app.step(0);
  const slots = [a, b, c].map((e) => pool.slotOf(e));
  expect(new Set(slots)).toEqual(new Set([0, 1, 2]));

  world.despawn(b);
  world.remove(c, Sprite);
  app.step(0);
  app.step(0);
  expect(pool.slotOf(a)).toBe(slots[0]);
  expect([pool.slotOf(b), pool.slotOf(c)]).toEqual([undefined, undefined]);
  expect(pool.sorted.slots).toEqual([slots[0]]);

  const d = world.spawn([Sprite]);
  app.step(0);
  expect([slots[1], slots[2]]).toContain(pool.slotOf(d));
  expect(pool.entityOf(pool.slotOf(d) as number)).toBe(d);
  expect(pool.slotOf(a)).toBe(slots[0]);
});

/** The Entity's Sprite Pool record, decoded field by field. */
function record(pool: SpritePool, e: Entity): Record<string, unknown> {
  const { size, offsets } = layoutOf(spriteRecord);
  const u32 = pool.records.slice();
  const words = { u32, f32: new Float32Array(u32.buffer), i32: new Int32Array(u32.buffer) };
  const at = ((pool.slotOf(e) as number) * size) / 4;
  return Object.fromEntries(
    Object.entries(spriteRecord).map(([name, field]) => [
      name,
      field.read(words, at + (offsets[name] as number) / 4),
    ]),
  );
}

test("a Sprite Pool record holds the GlobalTransform, tint, UV rectangle and the other Sprite fields", async () => {
  const { app, world, pool } = await started();
  const plain = world.spawn([Sprite]);
  const e = world.spawn(
    [Transform, { translation: [1, 2, 3] }],
    [
      Sprite,
      {
        texture: 5,
        rect: [0.25, 0, 0.5, 0.5],
        color: [1, 0, 0, 0.5],
        size: [2, 1],
        flags: 1,
        material: 3,
      },
    ],
  );
  app.step(0);
  expect(record(pool, e)).toEqual({
    transform: [1, 0, 0, 1, 0, 1, 0, 2, 0, 0, 1, 3],
    color: [1, 0, 0, 0.5],
    rect: [0.25, 0, 0.5, 0.5],
    size: [2, 1],
    anchor: [0.5, 0.5],
    texture: 5,
    material: 3,
    flags: 1,
  });
  expect(record(pool, plain)).toMatchObject({
    color: [1, 1, 1, 1],
    rect: [0, 0, 1, 1],
    size: [0, 0],
  });

  world.insert(e, Sprite, { color: [0, 1, 0, 1] });
  world.insert(e, Transform, { translation: [4, 0, 0] });
  app.step(0);
  expect(record(pool, e)).toMatchObject({
    color: [0, 1, 0, 1],
    transform: [1, 0, 0, 4, 0, 1, 0, 0, 0, 0, 1, 0],
  });
});

test("Sprites draw by Sorting Layer, then order, then position on the layer's Sort Axis", async () => {
  const { app, world, pool } = await started();
  const at = (translation: [number, number, number], layer = 0, order = 0) =>
    world.spawn([Sprite], [Transform, { translation }], [Sorting, { layer, order }]);
  const back = at([0, 2, 5]);
  const ui = at([0, 0, 0], 1);
  const front = at([0, -1, 1]);
  const first = at([0, 0, 100], 0, -1);
  const drawn = () => pool.sorted.slots.map((slot) => pool.entityOf(slot));

  app.step(0);
  // The default layer sorts along +z: the larger z draws later, on top.
  expect(world.resource(SortingLayers)).toEqual([{ name: "default", axis: [0, 0, 1] }]);
  expect(world.get(back, SortKey)).toEqual(sortKey(0, 0, 5));
  expect(drawn()).toEqual([first, front, back, ui]);

  // Top-down: the lower on screen draws on top.
  world.insertResource(SortingLayers, [
    { name: "ground", axis: [0, -1, 0] },
    { name: "ui", axis: [0, 0, 1] },
  ]);
  app.step(0);
  expect(world.get(back, SortKey)).toEqual(sortKey(0, 0, -2));
  expect(drawn()).toEqual([first, back, front, ui]);
});

test("a Sprite that stays still leaves the Change Feed quiet", async () => {
  const app = createApp({ plugins: [InspectionPlugin, SpritePlugin] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.spawn_entity", { components: { "icicle.Sprite": {} } });
  app.step(0);
  const { cursor } = await client.call("world.changes", {});
  app.step(0);
  expect(await client.call("world.changes", { since: cursor })).toMatchObject({
    structural: [],
    changed: [],
  });
});

test("a Sprite of zero size takes its Texture's size in meters, scaled by its UV rectangle", async () => {
  const { app, world, pool } = await started();
  pool.textureSize = (texture) => (texture === 5 ? [3, 2] : [0, 0]);
  const e = world.spawn([Sprite, { texture: 5, rect: [0, 0, 0.5, 1] }]);
  const sized = world.spawn([Sprite, { texture: 5, size: [7, 7] }]);
  app.step(0);
  expect(record(pool, e)).toMatchObject({ size: [1.5, 2] });
  expect(record(pool, sized)).toMatchObject({ size: [7, 7] });
});

test("a hidden Sprite leaves the Sprite Pool and the draw order, and the others keep theirs", async () => {
  const { app, world, pool } = await started();
  const at = (z: number) => world.spawn([Sprite], [Transform, { translation: [0, 0, z] }]);
  const [a, b, c] = [at(1), at(2), at(3)];
  const drawn = () => pool.sorted.slots.map((slot) => pool.entityOf(slot));
  app.step(0);
  expect(drawn()).toEqual([a, b, c]);

  world.insert(b, Visibility, { mode: "hidden" });
  app.step(0);
  expect(drawn()).toEqual([a, c]);
  expect(pool.slotOf(b)).toBeUndefined();

  world.insert(b, Visibility, { mode: "inherited" });
  app.step(0);
  expect(drawn()).toEqual([a, b, c]);
});
