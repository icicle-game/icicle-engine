import {
  ChildOf,
  createApp,
  createInspectionClient,
  type Entity,
  InspectionPlugin,
  jsonSchema,
  layoutOf,
  query,
  read,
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
import { RenderHidden, Visibility } from "./visibility.ts";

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

test("a Sprite of one zero side keeps it, and one showing an image takes that image's Handle", async () => {
  const { app, world, pool } = await started();
  pool.textureSize = () => [3, 2];
  pool.textureHandle = (texture) => texture + 100;
  pool.imageHandle = (image) => image + 200;
  pool.materialSlot = (material) => material + 300;
  const line = world.spawn([Sprite, { texture: 5, size: [0, 4] }]);
  const image = world.spawn([Sprite, { source: "image", image: 2, texture: 5, size: [1, 1] }]);
  app.step(0);
  expect(record(pool, line)).toMatchObject({ size: [0, 4], texture: 105, material: 300 });
  expect(record(pool, image)).toMatchObject({ size: [1, 1], texture: 202, material: 300 });
});

test("the Sprite Pool's records, order and segments, and the SortKeys that count as changed, stay as they are while Sprites come, go, change, hide and move under parents", async () => {
  const { app, world, pool } = await started();
  pool.textureSize = (texture) => [texture * 0.5, 1];
  pool.textureHandle = (texture) => texture + 7;
  pool.imageHandle = (image) => image + 1000;
  pool.materialSlot = (material) => material * 2;
  pool.drawBucket = (material) => material >> 2;
  world.insertResource(SortingLayers, [
    { name: "ground", axis: [0, -1, 0.25] },
    { name: "ui", axis: [0, 0, 1] },
  ]);
  let seed = 7;
  const next = (n: number) => {
    seed = (Math.imul(seed, 1103515245) + 12345) & 0x7fffffff;
    return seed % n;
  };
  const place = (): [number, number, number] => [next(9) - 4, next(9) - 4, next(9) / 8];
  const look = (): Partial<Sprite> => ({
    source: next(5) === 0 ? "image" : "texture",
    texture: next(4),
    image: next(3),
    rect: [next(3) / 4, 0, 1, (1 + next(3)) / 2],
    color: [1, next(5) / 3, 1, 1],
    size: next(3) === 0 ? [0, 0] : [next(3), 1 + next(3)],
    anchor: [next(3) / 2, 0.5],
    flags: next(4),
    material: next(5),
  });
  const spawn = () =>
    world.spawn(
      [Sprite, look()],
      [Transform, { translation: place(), scale: [1, 1 + next(2), 1] }],
      [Sorting, { layer: next(2), order: next(3) - 1 }],
    );
  const parents = [0, 1, 2].map(() => world.spawn([Transform, { translation: place() }]));
  // More than a Chunk's 256 rows.
  const live: Entity[] = Array.from({ length: 600 }, spawn);
  const pick = () => live[next(live.length)] as Entity;
  const changed = world.query(query([read(SortKey)], { changed: [SortKey] }));
  const seen: string[] = [];
  for (let frame = 0; frame < 12; frame++) {
    for (let i = 0; frame > 0 && i < 4; i++) {
      live.push(spawn());
      world.insert(pick(), Sprite, look());
      const parent = parents[next(3)] as Entity;
      world.insert(pick(), ChildOf, { parent });
      world.remove(pick(), ChildOf);
      world.insert(pick(), Visibility, { mode: next(2) === 0 ? "hidden" : "inherited" });
      world.despawn(live.splice(next(live.length), 1)[0] as Entity);
      if (frame % 3 === 0) world.insert(pick(), Transform, { translation: place() });
    }
    if (frame % 4 === 3) {
      world.insert(parents[0] as Entity, Transform, { translation: place() });
      world.insert(parents[1] as Entity, Visibility, { mode: next(2) ? "hidden" : "inherited" });
    }
    if (frame === 8) {
      const hiding = world.resource(RenderHidden) as RenderHidden;
      world.insertResource(RenderHidden, { ...hiding, entities: new Set([pick(), pick()]) });
    }
    app.step(1 / 60);
    let keys = 0;
    changed.forEach(() => {
      keys++;
    });
    const { slots, segments } = pool.sorted;
    const owners = live.map((e) => pool.slotOf(e) ?? -1);
    const all = [pool.records.join(), slots.join(), JSON.stringify(segments), owners.join()];
    const bytes = new TextEncoder().encode(all.join(";"));
    const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes));
    seen.push(
      `${[...digest.subarray(0, 8)].map((v) => v.toString(16).padStart(2, "0")).join("")} ${slots.length} ${keys}`,
    );
  }
  expect(seen).toEqual([
    "af98a06bcf1df4cf 600 600",
    "03aea3a802838a6b 598 596",
    "a47b821076f3b130 596 593",
    "a9c5ef963a0fa5b7 594 589",
    "415bc559a16fd1e1 592 525",
    "d5103f5ac270b36b 590 531",
    "77ff9be6073d5484 588 532",
    "ebd1c938eaaa65c9 586 539",
    "a65bc2d03c17eb7b 582 538",
    "c77c96d3659ea00a 581 541",
    "b92bd1af579d80ca 579 545",
    "2ec6ac3bd83f7c4e 579 296",
  ]);
});

test("only the SortKeys of a Chunk with a Sprite whose key changes count as changed", async () => {
  const { app, world } = await started();
  const sprites = Array.from({ length: 600 }, () => world.spawn([Sprite]));
  const changed = world.query(query([read(SortKey)], { changed: [SortKey] }));
  const rows = () => {
    app.step(0);
    let n = 0;
    changed.forEach(() => {
      n++;
    });
    return n;
  };
  expect([rows(), rows()]).toEqual([600, 0]);
  world.insert(sprites[300] as Entity, Transform, { translation: [5, 0, 0] });
  expect(rows()).toBe(0);
  world.insert(sprites[300] as Entity, Transform, { translation: [0, 0, 5] });
  expect(rows()).toBe(256);
});
