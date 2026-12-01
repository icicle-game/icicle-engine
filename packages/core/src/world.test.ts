import type { Optional } from "@icicle-engine/types";
import { expect, expectTypeOf, test } from "vitest";
import {
  type AnyComponent,
  array,
  ComponentKind,
  type ComponentValue,
  defineComponent,
  defineObjectComponent,
  defineTag,
  type Entity,
  entity,
  enumOf,
  f32,
  i32,
  mat2x2f,
  u32,
  vec3f,
} from "./component.ts";
import { AppBuildError, createRegistryBuilder } from "./registry.ts";
import { SceneId } from "./scene-id.ts";
import { type Archetype, type Chunk, type Column, createWorld, type World } from "./world.ts";

function registryOf(...components: AnyComponent[]) {
  const builder = createRegistryBuilder();
  for (const c of components) builder.add("game", ComponentKind, c);
  return builder.build();
}

const Path = defineComponent("game.Path", {
  speed: f32,
  offset: i32,
  ids: array(u32, 2),
  points: array(vec3f, 2),
  xform: mat2x2f,
  target: entity,
  mode: enumOf("idle", "run"),
});

test("a spawned Entity reads back every field it was given", () => {
  const world = createWorld(registryOf(Path));
  const value: ComponentValue<typeof Path> = {
    speed: 1.5,
    offset: -7,
    ids: [3, 4_000_000_000],
    points: [
      [1, 2, 3],
      [4, 5, 6],
    ],
    xform: [1, 0, 0, 1],
    target: 5 * 2 ** 32 + 9,
    mode: "run",
  };
  const e = world.spawn([Path, value]);
  expect(world.get(e, Path)).toEqual(value);
});

const Velocity = defineComponent("game.Velocity", { v: vec3f });
const Player = defineTag("game.Player");
const Brain = defineObjectComponent<{ mood: string }>("game.Brain");

const pathOf = (speed: number, mode: "idle" | "run") => ({
  ...{ speed, offset: 0, ids: [0, 0], xform: [0, 0, 0, 0], target: 0, mode },
  points: [
    [0, 0, 0],
    [0, 0, 0],
  ],
});

test("values stay the same while an Entity moves between Archetypes", () => {
  const world = createWorld(registryOf(Path, Velocity, Player, Brain));
  const brain = { mood: "calm" };
  const a = world.spawn([Path, { speed: 2, mode: "run" }], [Brain, brain]);
  const b = world.spawn([Path, { speed: 3 }], [Brain, { mood: "angry" }]);

  world.insert(a, Velocity, { v: [1, 2, 3] });
  world.insert(a, Player);
  expect(world.get(a, Path)).toEqual(pathOf(2, "run"));
  expect(world.get(a, Brain)).toBe(brain);
  expect(world.get(a, Velocity)).toEqual({ v: [1, 2, 3] });
  expect(world.get(a, Player)).toEqual({});

  world.remove(a, Velocity);
  expect(world.get(a, Velocity)).toBeUndefined();
  expect(world.get(a, Path)).toEqual(pathOf(2, "run"));
  expect(world.get(a, Brain)).toBe(brain);
  expect(world.get(b, Path)).toEqual(pathOf(3, "idle"));
  expect(world.get(b, Brain)).toEqual({ mood: "angry" });

  world.insert(a, Path, { speed: 9 });
  expect(world.get(a, Path)).toEqual(pathOf(9, "idle"));
});

test("a despawned Entity is rejected even after its index is reused, and indices are reused first in, first out", () => {
  const world = createWorld(registryOf(Velocity, Player));
  const [a, b, c] = [world.spawn([Player]), world.spawn([Player]), world.spawn([Player])];
  world.despawn(b);
  world.despawn(a);
  const [d, e, f] = [world.spawn([Player]), world.spawn([Player]), world.spawn([Player])];
  expect([d, e, f]).toEqual([1 + 2 ** 32, 0 + 2 ** 32, 3]);
  expect([a, b, c].map((x) => world.alive(x))).toEqual([false, false, true]);
  expect(world.alive(d)).toBe(true);

  const stale = `Entity ${a} is not alive.`;
  expect(() => world.get(a, Player)).toThrow(stale);
  expect(() => world.insert(a, Player)).toThrow(stale);
  expect(() => world.remove(a, Player)).toThrow(stale);
  expect(() => world.despawn(a)).toThrow(stale);
  for (const bogus of [-1, 0.5, 4, Number.NaN, 2 ** 53]) {
    expect(world.alive(bogus)).toBe(false);
    expect(() => world.get(bogus, Player)).toThrow(`Entity ${bogus} is not alive.`);
  }
});

// 2^21 spawns and despawns: about 3 s of CPU time, many times that on a machine shared with other work.
test("an index whose generation runs out is retired instead of reused", () => {
  const world = createWorld(registryOf(Player));
  let e = world.spawn();
  for (let i = 1; i < 2 ** 21; i++) {
    world.despawn(e);
    e = world.spawn();
  }
  expect(e).toBe((2 ** 21 - 1) * 2 ** 32);
  world.despawn(e);
  expect(world.spawn()).toBe(1);
}, 60_000);

const rowsOf = (world: World) =>
  world.archetypes.map((a) => a.chunks.map((c) => [...c.entities.subarray(0, c.length)]));

test("the last row fills a hole, and a Chunk that empties goes back to its Page for the next Chunk", () => {
  const world = createWorld(registryOf(Velocity), { chunkRows: 4 });
  const [e0, e1, e2, e3, e4] = Array.from({ length: 5 }, () => world.spawn([Velocity])) as [
    Entity,
    Entity,
    Entity,
    Entity,
    Entity,
  ];
  const [archetype] = world.archetypes as [Archetype];
  const freed = archetype.chunks[1]?.entities as Float64Array;
  expect(rowsOf(world)).toEqual([[[e0, e1, e2, e3], [e4]]]);

  world.despawn(e1);
  expect(rowsOf(world)).toEqual([[[e0, e4, e2, e3]]]);

  const e5 = world.spawn([Velocity]);
  expect(rowsOf(world)).toEqual([[[e0, e4, e2, e3], [e5]]]);
  const reused = archetype.chunks[1]?.entities as Float64Array;
  expect([reused.buffer, reused.byteOffset]).toEqual([freed.buffer, freed.byteOffset]);
});

test("a Chunk its Archetype emptied gives way to another Archetype's of the same bytes when the Pages are full, and comes back whole when not", () => {
  const Other = defineComponent("game.Other", { v: vec3f });
  const world = createWorld(registryOf(Velocity, Other), { chunkRows: 4, pageBytes: 128 });
  const buffers = () =>
    new Set(world.archetypes.flatMap((a) => a.chunks).map((c) => c.entities.buffer));
  const full = [world.spawn([Velocity]), world.spawn([Other])];
  const pages = buffers();
  for (const e of full) world.despawn(e);
  const both = world.spawn([Velocity, { v: [1, 2, 3] }]);
  // Another Chunk of Velocity's, more than its own spare one: it takes the one Other emptied.
  const more = Array.from({ length: 4 }, (_, i) => world.spawn([Velocity, { v: [i, i, i] }]));
  // By identity: `toEqual` compares what buffers hold.
  expect([...buffers()].every((b) => pages.has(b))).toBe(true);
  expect([both, ...more].map((e) => world.get(e, Velocity)?.v)).toEqual([
    [1, 2, 3],
    [0, 0, 0],
    [1, 1, 1],
    [2, 2, 2],
    [3, 3, 3],
  ]);
  const other = world.spawn([Other, { v: [7, 8, 9] }]);
  expect(world.get(other, Other)).toEqual({ v: [7, 8, 9] });
  expect(world.get(both, Velocity)?.v).toEqual([1, 2, 3]);
  expect(rowsOf(world)).toEqual([[[both, more[0], more[1], more[2]], [more[3]]], [[other]]]);
});

test("iteration follows Archetype creation, then Chunk allocation, then row", () => {
  const world = createWorld(registryOf(Velocity, Player), { chunkRows: 2 });
  const e0 = world.spawn([Velocity]);
  const e1 = world.spawn([Velocity], [Player]);
  const e2 = world.spawn([Velocity]);
  const e3 = world.spawn([Velocity]);
  const e4 = world.spawn();
  expect(rowsOf(world)).toEqual([[[e0, e2], [e3]], [[e1]], [[e4]]]);

  world.insert(e0, Player);
  world.remove(e1, Player);
  expect(rowsOf(world)).toEqual([[[e3, e2], [e1]], [[e0]], [[e4]]]);
  expect(world.archetypes.map((a) => a.components.map((c) => c.id))).toEqual([
    ["game.Velocity"],
    ["game.Velocity", "game.Player"],
    [],
  ]);
});

test("a Chunk exposes each Component as typed views over its WGSL-laid-out words", () => {
  const world = createWorld(registryOf(Path, Player, Brain));
  const far: Partial<ComponentValue<typeof Path>> = {
    speed: 1,
    points: [
      [0, 0, 0],
      [7, 8, 9],
    ],
    target: 2 ** 32 + 5,
  };
  world.spawn([Path, far], [Player], [Brain, { mood: "calm" }]);
  world.spawn([Path, { speed: 2, mode: "run" }], [Player], [Brain, { mood: "angry" }]);
  const [archetype] = world.archetypes as [Archetype];
  const [chunk] = archetype.chunks as [Chunk];
  const path = chunk.column(Path) as Column;

  expect([archetype.has(Player), archetype.has(Velocity)]).toEqual([true, false]);
  expect(chunk.column(Player)).toBeUndefined();
  expect(path.stride).toBe(20);
  expect(path.at).toEqual({
    speed: 0,
    offset: 1,
    ids: 2,
    points: 4,
    xform: 12,
    target: 16,
    mode: 18,
  });
  expect([0, 1].map((row) => path.f32[row * path.stride + (path.at.speed as number)])).toEqual([
    1, 2,
  ]);
  expect(path.f32.slice(8, 11)).toEqual(new Float32Array([7, 8, 9]));
  expect(path.u32.slice(16, 18)).toEqual(new Uint32Array([5, 1]));
  expect(path.u32[path.stride + (path.at.mode as number)]).toBe(1);
  expect(chunk.objects(Brain)?.slice(0, chunk.length)).toEqual([
    { mood: "calm" },
    { mood: "angry" },
  ]);
});

const Slot = defineComponent("game.Slot", { slot: u32 });
const Global = defineComponent("game.Global", { x: f32 }, { requires: [Slot] });
const Local = defineComponent("game.Local", { x: f32 }, { requires: [Global] });

test("Required Components come along with their defaults in the same move, unless already given", () => {
  const world = createWorld(registryOf(Slot, Global, Local, Player));
  const a = world.spawn([Local, { x: 1 }]);
  expect([world.get(a, Local), world.get(a, Global), world.get(a, Slot)]).toEqual([
    { x: 1 },
    { x: 0 },
    { slot: 0 },
  ]);

  const b = world.spawn([Player], [Global, { x: 5 }]);
  world.insert(b, Slot, { slot: 7 });
  world.insert(b, Local, { x: 2 });
  expect([world.get(b, Local), world.get(b, Global), world.get(b, Slot)]).toEqual([
    { x: 2 },
    { x: 5 },
    { slot: 7 },
  ]);

  const c = world.spawn([Player]);
  world.insert(c, Local);
  expect(world.get(c, Slot)).toEqual({ slot: 0 });
  expect(world.archetypes.map((x) => x.components.map((y) => y.id))).toEqual([
    ["game.Slot", "game.Global", "game.Local"],
    ["game.Slot", "game.Global", "game.Player"],
    ["game.Slot", "game.Global", "game.Local", "game.Player"],
    ["game.Player"],
  ]);
});

test("a Required Component that is not registered fails the build", () => {
  expect(() => createWorld(registryOf(Global))).toThrow(
    expect.objectContaining({
      constructor: AppBuildError,
      issues: [
        expect.objectContaining({
          code: "component/unregistered-required",
          kind: "icicle.component",
          id: "game.Global",
          message: 'Component "game.Global" requires "game.Slot", which is not registered.',
        }),
      ],
    }),
  );
});

test("World methods take and give values typed by the Component Schema", () => {
  const world = createWorld(registryOf(Velocity, Brain, Player));
  const e = world.spawn([Velocity, { v: [1, 2, 3] }], [Brain, { mood: "calm" }], [Player]);
  expectTypeOf(world.get(e, Velocity)).toEqualTypeOf<Optional<{ v: [number, number, number] }>>();
  expectTypeOf(world.get(e, Brain)).toEqualTypeOf<Optional<{ mood: string }>>();
  // @ts-expect-error a field Velocity lacks
  world.spawn([Velocity, { w: 1 }]);
  // @ts-expect-error a value that is not a Brain
  world.insert(e, Brain, 3);
  // @ts-expect-error Velocity's value is a vec3
  world.insert(e, Velocity, { v: [1, 2] });
});

test("an unregistered Component or a bad Chunk or Page size is rejected", () => {
  const world = createWorld(registryOf(Player));
  expect(() => world.spawn([Velocity])).toThrow('Component "game.Velocity" is not registered.');
  for (const chunkRows of [0, 3, 1.5]) {
    expect(() => createWorld(registryOf(Player), { chunkRows })).toThrow(
      `chunkRows must be a power of two, not ${chunkRows}.`,
    );
  }
  expect(() => createWorld(registryOf(Player), { pageBytes: 100 })).toThrow(
    "pageBytes must be a positive multiple of 16, not 100.",
  );
});

test("a Chunk larger than a Page gets a Page of its own", () => {
  const world = createWorld(registryOf(Path), { chunkRows: 4, pageBytes: 64 });
  const e = world.spawn([Path, { speed: 4 }]);
  expect(world.get(e, Path)?.speed).toBe(4);
});

test("a World whose Pages hold no power of two of Entities finds each of them", () => {
  const world = createWorld(registryOf(Path), { chunkRows: 4, pageBytes: 112 });
  const es = Array.from({ length: 40 }, (_, i) => world.spawn([Path, { speed: i }]));
  for (const [i, e] of es.entries()) if (i % 3 === 0) world.despawn(e);
  const later = Array.from({ length: 20 }, (_, i) => world.spawn([Path, { speed: 100 + i }]));
  const alive = es.filter((_, i) => i % 3 !== 0);
  expect(es.map((e) => world.alive(e))).toEqual(es.map((_, i) => i % 3 !== 0));
  expect(alive.map((e) => world.get(e, Path)?.speed)).toEqual(
    es.map((_, i) => i).filter((i) => i % 3 !== 0),
  );
  expect(later.map((e) => world.get(e, Path)?.speed)).toEqual(later.map((_, i) => 100 + i));
});

test("the World finds a Scene Id where a scan of its Archetypes last does, through every structural change", () => {
  const Tag = defineTag("game.Tag");
  const builder = createRegistryBuilder();
  builder.add("icicle", ComponentKind, SceneId);
  builder.add("game", ComponentKind, Tag);
  const world = createWorld(builder.build(), { chunkRows: 2 });
  const scan = () => {
    const ids = new Map<string, Entity>();
    for (const archetype of world.archetypes) {
      for (const chunk of archetype.chunks) {
        chunk.objects(SceneId)?.forEach((id, row) => {
          if (row < chunk.length) ids.set(id as string, chunk.entities[row] as Entity);
        });
      }
    }
    return ids;
  };
  const live: Entity[] = [];
  let seed = 1;
  const random = (n: number) => {
    seed = (seed * 48_271) % 2_147_483_647;
    return seed % n;
  };
  // Few ids for many Entities, so most are held more than once.
  const id = () => `id-${random(6)}`;
  for (let i = 0; i < 2_000; i++) {
    const e = live[random(Math.max(1, live.length))];
    const what = e === undefined || live.length < 4 ? 0 : random(live.length > 16 ? 8 : 7);
    if (what < 2 || e === undefined) live.push(world.spawn([SceneId, id()]));
    else if (what === 2) live.push(world.spawn([Tag]));
    else if (what === 3) world.insert(e, SceneId, id());
    else if (what === 4) world.remove(e, SceneId);
    else if (what === 5) world.insert(e, Tag);
    else if (what === 6) world.remove(e, Tag);
    else for (const gone of live.splice(random(8), 8)) world.despawn(gone);
    const expected = scan();
    expect([...world.sceneIds.keys()].sort()).toEqual([...expected.keys()].sort());
    for (let n = 0; n < 6; n++) {
      expect(world.sceneIds.get(`id-${n}`)).toBe(expected.get(`id-${n}`));
    }
  }
});
