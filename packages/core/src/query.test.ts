import type { Optional } from "@icicle-engine/types";
import { expect, expectTypeOf, test } from "vitest";
import {
  type AnyComponent,
  ComponentKind,
  defineComponent,
  defineObjectComponent,
  defineTag,
  type Entity,
  f32,
  vec3f,
} from "./component.ts";
import { opt, type QueryData, query, type RowLocation, read, write } from "./query.ts";
import { createRegistryBuilder } from "./registry.ts";
import { createWorld } from "./world.ts";

function registryOf(...components: AnyComponent[]) {
  const builder = createRegistryBuilder();
  for (const c of components) builder.add("game", ComponentKind, c);
  return builder.build();
}

const Position = defineComponent("game.Position", { p: vec3f });
const Velocity = defineComponent("game.Velocity", { x: f32 });
const Health = defineComponent("game.Health", { hp: f32 });

test("forEach visits each Entity that has every read and write Component, and writes stick", () => {
  const world = createWorld(registryOf(Position, Velocity, Health));
  const a = world.spawn([Position, { p: [1, 2, 3] }], [Velocity, { x: 2 }]);
  world.spawn([Position], [Health]);
  const b = world.spawn([Velocity, { x: 5 }], [Health], [Position, { p: [0, 0, 1] }]);

  const seen: unknown[] = [];
  world.query(query([write(Position), read(Velocity)])).forEach((pos, vel, e) => {
    seen.push([e, pos.p, vel.x]);
    pos.p = [pos.p[0] + vel.x, pos.p[1], pos.p[2]];
  });

  expect(seen).toEqual([
    [a, [1, 2, 3], 2],
    [b, [0, 0, 1], 5],
  ]);
  expect(world.get(a, Position)).toEqual({ p: [3, 2, 3] });
  expect(world.get(b, Position)).toEqual({ p: [5, 0, 1] });
});

test("has and any check Query membership and non-emptiness with changed filters", () => {
  const world = createWorld(registryOf(Position, Velocity));
  const moved = world.query(query([], { changed: [Position] }));
  expect(moved.any()).toBe(false);

  world.tick = 1;
  const a = world.spawn([Position]);
  const b = world.spawn([Velocity]);
  expect(moved.any()).toBe(true);
  expect(moved.has(a)).toBe(true);
  expect(moved.has(b)).toBe(false);

  world.tick = 2;
  expect(moved.any()).toBe(false);
  expect(moved.has(a)).toBe(false);

  world.tick = 3;
  world.insert(a, Position, { p: [1, 0, 0] });
  expect(moved.any()).toBe(true);
  expect(moved.has(a)).toBe(true);
  world.despawn(a);
  expect(moved.has(a)).toBe(false);
});

const Player = defineTag("game.Player");
const Frozen = defineTag("game.Frozen");

test("with needs the Component without reading it, and without excludes Entities that have it", () => {
  const world = createWorld(registryOf(Velocity, Player, Frozen));
  world.spawn([Velocity]);
  const player = world.spawn([Velocity], [Player]);
  world.spawn([Velocity], [Player], [Frozen]);
  world.spawn([Player]);

  const seen: unknown[] = [];
  world.query(query([read(Velocity)], { with: [Player], without: [Frozen] })).forEach((_, e) => {
    seen.push(e);
  });
  expect(seen).toEqual([player]);
});

const Brain = defineObjectComponent<{ mood: string }>("game.Brain");

test("opt reads the Component when the Entity has it and gives undefined when not, without narrowing the match", () => {
  const world = createWorld(registryOf(Velocity, Health, Brain));
  const brain = { mood: "calm" };
  const a = world.spawn([Velocity, { x: 1 }]);
  const b = world.spawn([Velocity, { x: 2 }], [Health, { hp: 9 }], [Brain, brain]);

  const seen: unknown[] = [];
  world.query(query([read(Velocity), opt(Health), opt(Brain)])).forEach((vel, health, mind, e) => {
    seen.push([e, vel.x, health?.hp, mind]);
  });
  expect(seen).toEqual([
    [a, 1, undefined, undefined],
    [b, 2, 9, brain],
  ]);
});

test("chunks gives the same rows as forEach, as raw columns", () => {
  const world = createWorld(registryOf(Position, Velocity, Player, Frozen), { chunkRows: 4 });
  for (let i = 0; i < 10; i++) {
    const e = world.spawn([Position, { p: [i, 0, 0] }], [Velocity, { x: i * 10 }]);
    if (i % 3 === 0) world.insert(e, Player);
    if (i === 4) world.insert(e, Frozen);
  }
  const q = world.query(query([write(Position), read(Velocity)], { without: [Frozen] }));

  const byRow: unknown[] = [];
  q.forEach((pos, vel, e) => {
    byRow.push([e, pos.p[0], vel.x]);
  });
  const byColumn: unknown[] = [];
  for (const chunk of q.chunks()) {
    const pos = chunk.column(Position);
    const vel = chunk.column(Velocity);
    if (!pos || !vel) throw new Error("matched Chunk lacks a column");
    for (let i = 0; i < chunk.length; i++) {
      byColumn.push([
        chunk.entities[i],
        pos.f32[i * pos.stride + (pos.at.p as number)],
        vel.f32[i * vel.stride + (vel.at.x as number)],
      ]);
    }
  }
  expect(byRow).toHaveLength(9);
  expect(byColumn).toEqual(byRow);
});

test("get reaches one matched Entity's values, and gives undefined for an Entity it does not match", () => {
  const world = createWorld(registryOf(Velocity, Health, Frozen));
  const a = world.spawn([Health, { hp: 10 }], [Velocity, { x: 1 }]);
  const b = world.spawn([Health, { hp: 20 }]);
  const frozen = world.spawn([Health], [Frozen]);
  const dead = world.spawn([Health]);
  world.despawn(dead);
  const q = world.query(query([write(Health), opt(Velocity)], { without: [Frozen] }));

  const [ha, va] = q.get(a) ?? [];
  const [hb, vb] = q.get(b) ?? [];
  expect([ha?.hp, va?.x, hb?.hp, vb]).toEqual([10, 1, 20, undefined]);
  if (ha) ha.hp -= 4;
  expect(world.get(a, Health)).toEqual({ hp: 6 });
  expect(q.get(frozen)).toBeUndefined();
  expect(q.get(dead)).toBeUndefined();
});

test("changed matches whole Chunks whose column was reached with write access since the Query's previous run", () => {
  const world = createWorld(registryOf(Velocity, Health), { chunkRows: 4 });
  const es = Array.from({ length: 8 }, (_, i) => world.spawn([Velocity, { x: i }], [Health]));
  const [first, second] = [es.slice(0, 4), es.slice(4)];
  const changed = world.query(query([read(Velocity)], { changed: [Velocity] }));
  const writer = world.query(query([write(Velocity)]));
  const reader = world.query(query([read(Velocity), write(Health)]));
  const run = (tick: number): Entity[] => {
    world.tick = tick;
    const seen: Entity[] = [];
    changed.forEach((_, e) => {
      seen.push(e);
    });
    return seen;
  };

  expect(run(1)).toEqual(es);
  expect(run(2)).toEqual([]);

  world.tick = 3;
  writer.get(es[5] as Entity);
  reader.forEach(() => {});
  expect(run(4)).toEqual(second);
  // Within one run the Query sees the same Chunks however often it iterates.
  expect(changed.get(es[6] as Entity)).toBeDefined();
  expect(changed.get(es[0] as Entity)).toBeUndefined();
  expect(run(4)).toEqual(second);
  expect(run(5)).toEqual([]);

  world.tick = 6;
  for (const _ of writer.chunks()) break;
  expect(run(7)).toEqual(first);

  world.tick = 8;
  world.insert(es[7] as Entity, Velocity, { x: 0 });
  const late = world.spawn([Velocity]);
  expect(run(9)).toEqual([...second, late]);
});

test("row values are typed by the terms: write is mutable, read is readonly, opt may be undefined", () => {
  const world = createWorld(registryOf(Position, Velocity, Health, Brain));
  const q = world.query(query([write(Position), read(Velocity), opt(Health), read(Brain)]));
  q.forEach((pos, vel, health, mind, e) => {
    expectTypeOf(pos).toEqualTypeOf<{ p: [number, number, number] }>();
    expectTypeOf(vel).toEqualTypeOf<{ readonly x: number }>();
    expectTypeOf(health).toEqualTypeOf<Optional<{ readonly hp: number }>>();
    expectTypeOf(mind).toEqualTypeOf<{ readonly mood: string }>();
    expectTypeOf(e).toEqualTypeOf<Entity>();
  });
  expectTypeOf(q.get).returns.toEqualTypeOf<
    Optional<
      readonly [
        { p: [number, number, number] },
        { readonly x: number },
        Optional<{ readonly hp: number }>,
        { readonly mood: string },
      ]
    >
  >();

  const e = world.spawn([Velocity, { x: 1 }], [Position], [Brain, { mood: "calm" }]);
  const vel = q.get(e)?.[1] as { x: number };
  expect(() => {
    vel.x = 2;
  }).toThrow(TypeError);
});

test("forEachChunk visits matched Chunks and Slice ranges, honoring changed filters and write ticks", () => {
  const world = createWorld(registryOf(Position, Velocity, Frozen), { chunkRows: 4 });
  const es = Array.from({ length: 6 }, (_, i) =>
    world.spawn([Position, { p: [i, 0, 0] }], [Velocity, { x: i * 2 }]),
  );
  world.spawn([Position], [Velocity], [Frozen]);

  const writerSpec = query([write(Position), read(Velocity)], { without: [Frozen] });
  const writer = world.query(writerSpec) as QueryData<typeof writerSpec.terms>;
  const changed = world.query(query([read(Position)], { changed: [Position] }));

  world.tick = 1;
  const seen: [Entity, number, number][] = [];
  writer.forEachChunk((chunk, from, to) => {
    const pos = chunk.column(Position);
    const vel = chunk.column(Velocity);
    if (!pos || !vel) throw new Error("matched Chunk lacks a column");
    for (let row = from; row < to; row++) {
      seen.push([
        chunk.entities[row] as Entity,
        pos.f32[row * pos.stride + (pos.at.p as number)] as number,
        vel.f32[row * vel.stride + (vel.at.x as number)] as number,
      ]);
    }
  });
  expect(seen).toEqual(es.map((e, i) => [e, i, i * 2]));

  // Consume initial changed state on tick 2, then visit only the first half of chunk 0 via a Slice.
  world.tick = 2;
  changed.forEachChunk(() => {});
  world.tick = 3;
  const slices = writer.slices(2);
  expect(slices.length).toBeGreaterThanOrEqual(3);
  writer.only = slices[0];
  const sliceRows: Entity[] = [];
  writer.forEachChunk((chunk, from, to) => {
    for (let row = from; row < to; row++) sliceRows.push(chunk.entities[row] as Entity);
  });
  writer.only = undefined;
  expect(sliceRows).toEqual(es.slice(0, 2));

  // Only the first Chunk (containing es[0..3]) was stamped on tick 3.
  world.tick = 4;
  const changedRows: Entity[] = [];
  changed.forEachChunk((chunk, from, to) => {
    for (let row = from; row < to; row++) changedRows.push(chunk.entities[row] as Entity);
  });
  expect(changedRows).toEqual(es.slice(0, 4));
});

test("locate fills a RowLocation for matched Entities, respects Slices and changed, and stamps write ticks", () => {
  const world = createWorld(registryOf(Position, Velocity, Frozen), { chunkRows: 4 });
  const es = Array.from({ length: 6 }, (_, i) =>
    world.spawn([Position, { p: [i, 0, 0] }], [Velocity, { x: i * 10 }]),
  );
  const frozen = world.spawn([Position], [Velocity], [Frozen]);
  const dead = world.spawn([Position], [Velocity]);
  world.despawn(dead);

  const writerSpec = query([write(Position), read(Velocity)], { without: [Frozen] });
  const writer = world.query(writerSpec) as QueryData<typeof writerSpec.terms>;
  const changed = world.query(query([read(Position)], { changed: [Position] }));

  // Prime changed on tick 1.
  world.tick = 1;
  changed.forEachChunk(() => {});

  const loc: RowLocation = { chunk: undefined, row: -1 };
  world.tick = 2;
  // Locate es[4] in the second Chunk; only the second Chunk's Position tick should be stamped.
  expect(writer.locate(es[4] as Entity, loc)).toBe(true);
  expect(loc.chunk).toBeDefined();
  expect(loc.row).toBe(0);
  const velCol = loc.chunk?.column(Velocity);
  expect(velCol?.f32[loc.row * velCol.stride + (velCol.at.x as number)]).toBe(40);

  // Unmatched or dead Entities return false and leave `loc` untouched.
  const prevChunk = loc.chunk;
  expect(writer.locate(frozen, loc)).toBe(false);
  expect(writer.locate(dead, loc)).toBe(false);
  expect(loc.chunk).toBe(prevChunk);
  expect(loc.row).toBe(0);

  // Verify write tick stamping and changed filtering through locate.
  world.tick = 3;
  const changedLoc: RowLocation = { chunk: undefined, row: -1 };
  expect(changed.locate(es[0] as Entity, changedLoc)).toBe(false);
  expect(changedLoc.chunk).toBeUndefined();
  expect(changed.locate(es[5] as Entity, changedLoc)).toBe(true);
  expect(changedLoc.row).toBe(1);

  // Slice boundary: only Entities inside [from, to) of the active Slice match locate.
  const slices = writer.slices(2);
  writer.only = slices[0]; // rows [0, 2) of chunk 0
  expect(writer.locate(es[1] as Entity, loc)).toBe(true);
  expect(loc.row).toBe(1);
  expect(writer.locate(es[2] as Entity, loc)).toBe(false);
  expect(loc.row).toBe(1);
  writer.only = undefined;
});
