import type { Optional } from "@icicle-engine/types";
import { expect, expectTypeOf, test } from "vitest";
import {
  type AnyComponent,
  array,
  ComponentKind,
  defineComponent,
  defineObjectComponent,
  defineTag,
  type Entity,
  entity,
  enumOf,
  f32,
  mat3x3f,
  u32,
  vec3f,
} from "./component.ts";
import { opt, type QueryData, query, type RowLocation, read, write } from "./query.ts";
import { createRegistryBuilder } from "./registry.ts";
import { type Archetype, type Chunk, type Column, createWorld, type WorldData } from "./world.ts";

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

const Mix = defineComponent("game.Mix", {
  scale: vec3f.default([1, 1, 1]).animatable(),
  mode: enumOf("a", "b", "c").default("b"),
  target: entity,
  matrix: mat3x3f.default([1, 2, 3, 4, 5, 6, 7, 8, 9]),
  list: array(f32.default(2), 3),
  twice: array(f32.default(2), 2).default([5, 6]).default([7, 8]),
  count: u32.default(2 ** 32 - 1),
});

test("a row loads a Component's decoded words, defaults and padding included, and stores them back", () => {
  const world = createWorld(registryOf(Mix));
  const plain = world.spawn([Mix]);
  const set = world.spawn([
    Mix,
    { scale: [0, -0, 1.5], mode: "a", target: plain + 5 * 2 ** 32, list: [0, 2, 4], count: 0 },
  ]);
  const q = world.query(query([write(Mix)]));
  const mix = q.row(Mix);
  const loc: RowLocation = { chunk: undefined, row: -1 };

  q.locate(plain, loc);
  expect(mix.load(loc.chunk as Chunk, loc.row)).toBe(true);
  expect([...mix.f32.subarray(mix.at.scale, mix.at.scale + 3)]).toEqual([1, 1, 1]);
  expect(mix.u32[mix.at.mode]).toBe(1);
  const matrix = [...mix.f32.subarray(mix.at.matrix, mix.at.matrix + 11)];
  expect(matrix.filter((_, i) => i % 4 < 3)).toEqual([1, 2, 3, 4, 5, 6, 7, 8, 9]);
  expect([...mix.f32.subarray(mix.at.list, mix.at.list + 3)]).toEqual([2, 2, 2]);
  expect([...mix.f32.subarray(mix.at.twice, mix.at.twice + 2)]).toEqual([7, 8]);
  expect(mix.u32[mix.at.count]).toBe(2 ** 32 - 1);

  q.locate(set, loc);
  mix.load(loc.chunk as Chunk, loc.row);
  expect(Array.from({ length: 3 }, (_, i) => mix.f32[mix.at.scale + i])).toEqual([0, -0, 1.5]);
  expect(mix.u32[mix.at.mode]).toBe(0);
  expect(entity.read(mix, mix.at.target)).toBe(plain + 5 * 2 ** 32);
  expect([...mix.f32.subarray(mix.at.list, mix.at.list + 3)]).toEqual([0, 2, 4]);
  expect(mix.i32[mix.at.count]).toBe(0);

  // The same words stored back leave every value as it was; what was set changes alone.
  const before = world.get(set, Mix);
  mix.store(loc.chunk as Chunk, loc.row);
  expect(world.get(set, Mix)).toEqual(before);
  mix.f32[mix.at.scale + 1] = 3;
  mix.u32[mix.at.mode] = 2;
  mix.store(loc.chunk as Chunk, loc.row);
  expect(world.get(set, Mix)).toEqual({ ...before, scale: [0, 3, 1.5], mode: "c" });
  expect(world.get(plain, Mix)?.scale).toEqual([1, 1, 1]);
});

test("storing a row keeps the bits of a float that is not a number", () => {
  const world = createWorld(registryOf(Health));
  const e = world.spawn([Health]);
  const q = world.query(query([write(Health)]));
  const health = q.row(Health);
  const loc: RowLocation = { chunk: undefined, row: -1 };
  q.locate(e, loc);
  const column = loc.chunk?.column(Health) as Column;
  column.u32[0] = 0x7fa00001;
  health.load(loc.chunk as Chunk, 0);
  column.u32[0] = 0;
  health.store(loc.chunk as Chunk, 0);
  expect(column.u32[0]).toBe(0x7fa00001);
});

test("loading a row marks nothing as changed, and storing one marks its Chunk's column of that Component", () => {
  const world = createWorld(registryOf(Position, Velocity), { chunkRows: 2 });
  for (let i = 0; i < 4; i++) world.spawn([Position, { p: [i, 0, 0] }], [Velocity]);
  const reader = world.query(query([read(Position)]));
  const writer = world.query(query([write(Position), write(Velocity)]));
  const changed = [Position, Velocity].map((c) => world.query(query([], { changed: [c] })));
  const count = () =>
    changed.map((q) => {
      let chunks = 0;
      q.forEachChunk(() => {
        chunks++;
      });
      return chunks;
    });
  world.tick = 1;
  expect(count()).toEqual([2, 2]);

  const row = writer.row(Position);
  world.tick = 2;
  reader.forEachChunk((chunk) => {
    row.load(chunk, 1);
  });
  world.tick = 3;
  expect(count()).toEqual([0, 0]);

  world.tick = 4;
  reader.forEachChunk((chunk) => {
    row.load(chunk, 1);
    if (row.f32[row.at.p] === 3) row.store(chunk, 1);
  });
  // Only the Chunk that was stored to, and only that Component; a later store marks it again.
  world.tick = 5;
  expect(count()).toEqual([1, 0]);
  world.tick = 6;
  expect(count()).toEqual([0, 0]);
  world.tick = 7;
  reader.forEachChunk((chunk) => {
    row.store(chunk, 0);
  });
  expect(count()).toEqual([2, 0]);
});

test("a row follows sliced Chunks, and gives false for a Component their Archetype lacks", () => {
  const world = createWorld(registryOf(Position, Velocity), { chunkRows: 4 });
  for (let i = 0; i < 4; i++) world.spawn([Position, { p: [i, 0, 0] }]);
  world.spawn([Position, { p: [9, 0, 0] }], [Velocity, { x: 7 }]);
  const spec = query([write(Position), opt(Velocity)]);
  const q = world.query(spec) as QueryData<typeof spec.terms>;
  const position = q.row(Position);
  const velocity = q.row(Velocity);
  const moved = world.query(query([], { changed: [Position] }));
  world.tick = 1;
  expect(moved.any()).toBe(true);
  world.tick = 2;
  const seen: unknown[] = [];
  const chunks: Chunk[] = [];
  for (const slice of q.slices(2)) {
    q.only = slice;
    for (const chunk of q.chunks()) {
      chunks.push(chunk);
      for (let i = 0; i < chunk.length; i++) {
        position.load(chunk, i);
        const moves = velocity.load(chunk, i);
        seen.push([position.f32[position.at.p], moves && velocity.f32[velocity.at.x]]);
        (position.f32[position.at.p] as number) += 10;
        position.store(chunk, i);
      }
    }
  }
  q.only = undefined;
  expect(seen).toEqual([
    [0, false],
    [1, false],
    [2, false],
    [3, false],
    [9, 7],
  ]);
  const xs: unknown[] = [];
  world.query(query([read(Position)])).forEach(({ p }) => {
    xs.push(p[0]);
  });
  expect(xs).toEqual([10, 11, 12, 13, 19]);
  // A sliced Chunk is marked too.
  world.tick = 3;
  moved.any();
  world.tick = 4;
  expect(moved.any()).toBe(false);
  position.store(chunks[0] as Chunk, 0);
  expect(moved.any()).toBe(true);
});

test("a Query gives rows of its own terms only, and stores only those it writes", () => {
  const world = createWorld(registryOf(Position, Velocity, Health));
  const e = world.spawn([Position], [Velocity], [Health]);
  const q = world.query(query([read(Position), opt(Velocity)], { with: [Health] }));
  const loc: RowLocation = { chunk: undefined, row: -1 };
  q.locate(e, loc);
  expect(q.row(Position)).toBe(q.row(Position));
  // @ts-expect-error Health only filters the Query.
  expect(() => q.row(Health)).toThrow('The Query has no term of Component "game.Health" to load.');
  expect(() => q.row(Position).store(loc.chunk as Chunk, loc.row)).toThrow(
    'The Query does not write Component "game.Position".',
  );
  expect(() => q.row(Velocity).store(loc.chunk as Chunk, loc.row)).toThrow(
    'The Query does not write Component "game.Velocity".',
  );
});

test("any walks the Chunks once for each World tick, however often it is asked", () => {
  const world = createWorld(registryOf(Position, Velocity), { chunkRows: 2 });
  for (let i = 0; i < 6; i++) world.spawn([Position], [Velocity]);
  const moved = world.query(query([], { changed: [Position] }));
  const positions = world.query(query([write(Position)]));
  const others = world.query(query([write(Velocity)]));
  world.tick = 1;
  expect(moved.any()).toBe(true);
  const archetype = world.archetypes[0] as Archetype;
  const { chunks } = archetype;
  let walks = 0;
  Object.defineProperty(archetype, "chunks", {
    get() {
      walks++;
      return chunks;
    },
  });

  // No Chunk changed: nothing stops the walk early, so it is what costs most to repeat.
  world.tick = 2;
  for (let i = 0; i < 5; i++) expect(moved.any()).toBe(false);
  expect(walks).toBe(1);
  // Writing another Component leaves it as it was.
  others.forEach(() => {});
  walks = 0;
  expect(moved.any()).toBe(false);
  expect(walks).toBe(0);

  world.tick = 3;
  positions.forEach(() => {});
  walks = 0;
  for (let i = 0; i < 5; i++) expect(moved.any()).toBe(true);
  // A true answer stays true whatever else is written in the same tick.
  positions.forEach(() => {});
  walks = 0;
  expect(moved.any()).toBe(true);
  expect(walks).toBe(0);
});

test("any follows spawns, despawns, moves between Archetypes and inserted values within one World tick", () => {
  const world = createWorld(registryOf(Position, Velocity, Health));
  const plain = world.query(query([read(Position)], { without: [Velocity] }));
  const changed = world.query(query([], { without: [Velocity], changed: [Position] }));
  const both = () => [plain.any(), changed.any()];
  world.tick = 1;
  expect(both()).toEqual([false, false]);
  world.tick = 2;
  expect(both()).toEqual([false, false]);
  const e = world.spawn([Position]);
  expect(both()).toEqual([true, true]);
  world.insert(e, Velocity);
  expect(both()).toEqual([false, false]);
  world.remove(e, Velocity);
  expect(both()).toEqual([true, true]);
  world.remove(e, Position);
  expect(both()).toEqual([false, false]);
  world.insert(e, Position);
  expect(both()).toEqual([true, true]);
  world.despawn(e);
  expect(both()).toEqual([false, false]);
  const f = world.spawn([Position], [Health]);
  expect(both()).toEqual([true, true]);

  world.tick = 3;
  expect(both()).toEqual([true, false]);
  // Another Component of the same row changes nothing that `changed` names.
  world.insert(f, Health, { hp: 1 });
  expect(both()).toEqual([true, false]);
  world.insert(f, Position, { p: [1, 2, 3] });
  expect(both()).toEqual([true, true]);
  world.tick = 4;
  expect(both()).toEqual([true, false]);
});

test("any follows writes through every way a Query reaches a Chunk within one World tick", () => {
  const world = createWorld(registryOf(Position, Velocity));
  const e = world.spawn([Position], [Velocity]);
  const loc: RowLocation = { chunk: undefined, row: -1 };
  const writer = world.query(query([write(Position), read(Velocity)]));
  const row = writer.row(Position);
  world.query(query([read(Position)])).locate(e, loc);
  const changed = world.query(query([], { changed: [Position] }));
  changed.any();
  const ways: (() => void)[] = [
    () => writer.forEach(() => {}),
    () => writer.forEachChunk(() => {}),
    () => {
      for (const _ of writer.chunks());
    },
    () => writer.get(e),
    () => writer.has(e),
    () => writer.locate(e, loc),
    () => row.store(loc.chunk as Chunk, loc.row),
    // A Query that asks and writes sees its own writes as well.
    () => {
      const own = world.query(query([write(Position)], { changed: [Velocity] }));
      own.forEach(() => {});
    },
  ];
  for (const [i, way] of ways.entries()) {
    world.tick = i + 1;
    expect(changed.any()).toBe(false);
    row.load(loc.chunk as Chunk, loc.row);
    expect(changed.any()).toBe(false);
    way();
    expect(changed.any()).toBe(true);
  }
});

test("any starts over with each run, and for a run resumed with another previous one", () => {
  const world = createWorld(registryOf(Position));
  world.tick = 5;
  world.spawn([Position]);
  const spec = query([], { changed: [Position] });
  const q = world.query(spec) as QueryData<typeof spec.terms>;
  world.tick = 9;
  q.resume(5);
  expect(q.any()).toBe(false);
  q.resume(4);
  expect(q.any()).toBe(true);
  q.resume(undefined);
  expect(q.any()).toBe(true);
  q.resume(5);
  expect(q.any()).toBe(false);
});

test("any of a Query that takes every Entity sees one without Components", () => {
  const world = createWorld(registryOf(Position));
  const q = world.query(query([]));
  expect(q.any()).toBe(false);
  const e = world.spawn();
  expect(q.any()).toBe(true);
  world.despawn(e);
  expect(q.any()).toBe(false);
});

test("any sees what another thread wrote to the Pages in a later run, even one resumed as the earlier was", () => {
  const registry = registryOf(Position);
  const main = createWorld(registry) as WorldData;
  main.tick = 1;
  main.spawn([Position]);
  const copy = createWorld(registry, {
    memory: main.kernels.memory,
    thread: main.threadMemory(),
  }) as WorldData;
  copy.adopt(main.layout());
  const spec = query([], { changed: [Position] });
  const q = copy.query(spec) as QueryData<typeof spec.terms>;
  copy.tick = 5;
  q.resume(4);
  expect(q.any()).toBe(false);
  main.tick = 6;
  main.query(query([write(Position)])).forEach(() => {});
  copy.tick = 7;
  q.resume(4);
  expect(q.any()).toBe(true);
});

test("any follows the structure of a World it adopts within one World tick", () => {
  const registry = registryOf(Position);
  const main = createWorld(registry) as WorldData;
  const copy = createWorld(registry, {
    memory: main.kernels.memory,
    thread: main.threadMemory(),
  }) as WorldData;
  const q = copy.query(query([read(Position)]));
  copy.adopt(main.layout());
  expect(q.any()).toBe(false);
  const e = main.spawn([Position]);
  copy.adopt(main.layout());
  expect(q.any()).toBe(true);
  main.despawn(e);
  copy.adopt(main.layout());
  expect(q.any()).toBe(false);
});

test("any of a Slice answers for the Slice alone, before and after it answers for the World", () => {
  const world = createWorld(registryOf(Position), { chunkRows: 2 });
  for (let i = 0; i < 3; i++) world.spawn([Position]);
  const spec = query([], { changed: [Position] });
  const q = world.query(spec) as QueryData<typeof spec.terms>;
  world.tick = 1;
  q.any();
  world.tick = 2;
  world.insert(world.archetypes[0]?.chunks[1]?.entities[0] as Entity, Position);
  const [first, second] = q.slices();
  for (let i = 0; i < 2; i++) {
    q.only = first;
    expect(q.any()).toBe(false);
    q.only = second;
    expect(q.any()).toBe(true);
    q.only = undefined;
    expect(q.any()).toBe(true);
  }
});

test("slices splits few Chunks into every range asked for, and many only until there are enough Slices", () => {
  const slicesOf = (chunks: number) => {
    const world = createWorld(registryOf(Position), { chunkRows: 8 });
    for (let i = 0; i < chunks * 8; i++) world.spawn([Position]);
    const spec = query([read(Position)]);
    return (world.query(spec) as QueryData<typeof spec.terms>).slices(8).length;
  };
  expect([1, 64, 100, 300, 600].map(slicesOf)).toEqual([8, 512, 600, 600, 600]);
});

test("slices still splits an Archetype of few Chunks beside one of many, and spreads both over the Slices", () => {
  const world = createWorld(registryOf(Position, Velocity), { chunkRows: 8 });
  for (let i = 0; i < 8; i++) world.spawn([Position]);
  for (let i = 0; i < 600 * 8; i++) world.spawn([Position], [Velocity]);
  const spec = query([read(Position)]);
  const q = world.query(spec) as QueryData<typeof spec.terms>;
  expect(q.slices()).toHaveLength(601);
  const slices = q.slices(8);
  expect(slices).toHaveLength(608);
  const rows = new Map<Chunk, number[]>();
  for (const [, chunk, from, to] of slices) {
    for (let i = from; i < to; i++) rows.set(chunk, [...(rows.get(chunk) ?? []), i]);
  }
  expect(rows.size).toBe(601);
  expect(new Set([...rows.values()].map(String))).toEqual(new Set(["0,1,2,3,4,5,6,7"]));
  // However many Workers take equal shares of the Slices, each gets its part of the few Chunks' rows.
  const few = world.archetypes[0]?.chunks[0];
  for (const workers of [2, 4, 8]) {
    const shares = Array.from({ length: workers }, (_, k) =>
      slices.slice((k * 608) / workers, ((k + 1) * 608) / workers),
    );
    expect(shares.map((s) => s.filter(([, chunk]) => chunk === few).length)).toEqual(
      new Array(workers).fill(8 / workers),
    );
  }
});
