import { expect, test } from "vitest";
import { ComponentKind, defineComponent, defineTag, type Entity, f32, u32 } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { pageMemory } from "./kernels.ts";
import { added, defineMessage, MessageKind } from "./message.ts";
import { type Query, type QueryData, type QuerySpec, query, read, write } from "./query.ts";
import { createRegistryBuilder } from "./registry.ts";
import { defineResource, ResourceKind } from "./resource.ts";
import { createWorld, type WorldData } from "./world.ts";

const Hp = defineComponent("game.Hp", { hp: u32, max: f32 }, { track: true });
const Speed = defineComponent("game.Speed", { v: f32 });
const Player = defineTag("game.Player");
const Hit = defineMessage("game.Hit", { n: u32 });
const Score = defineResource("game.Score", { points: u32 });

const registry = (() => {
  const builder = createRegistryBuilder();
  builder.add("icicle", ComponentKind, ChildOf);
  for (const c of [Hp, Speed, Player]) builder.add("game", ComponentKind, c);
  builder.add("game", MessageKind, Hit);
  builder.add("game", ResourceKind, Score);
  return builder.build();
})();

const handles = [1, 2, 3];
const entityAt = (index: number, generation: number) => index + generation * 2 ** 32;

/** Everything a System on a Task Pool Worker reads of a World, as text, which compares fast; `main` says which Messages are live. */
function view(world: WorldData, main: WorldData, entities: readonly Entity[]) {
  const text = ({ n, entity }: { n?: number; entity?: number }) => n ?? entity;
  return JSON.stringify({
    chunks: world.archetypes.map(({ components, chunks }) => ({
      components: components.map((c) => c.id),
      chunks: chunks.map((c) => ({
        entities: [...c.entities.subarray(0, c.length)],
        ticks: [...c.ticks],
        columns: [...c.slots.values()].map((slot) => {
          const column = c.columnAt(slot);
          return [...(column?.u32.subarray(0, column.stride * c.length) ?? [])];
        }),
      })),
    })),
    entities: entities.map((e) =>
      world.alive(e) ? [world.get(e, Hp), world.get(e, Speed), world.children(e)] : "gone",
    ),
    messages: [Hit, added(Hp)].map((m) =>
      [...world.messages.read(m, ...main.messages.live(m))].map((v) => text(v as never)).join(),
    ),
    score: world.resource(Score),
    assets: handles.map((h) =>
      ["a", "b"].map((kind) => world.assetData.get(h, kind, (bytes) => bytes.join())),
    ),
  });
}

const specs: QuerySpec[] = [
  query([read(Hp)]),
  query([read(Speed)], { without: [Player] }),
  query([]),
];
/** Two Queries of each, so that one is asked for the same Slices every time. */
const queriesOf = (world: WorldData) => [...specs, ...specs].map((s) => world.query(s));
/** Where each Query's Slices are, as text. */
const sliced = (queries: readonly Query[]) =>
  JSON.stringify(
    queries.map((q, i) =>
      (q as QueryData)
        .slices(i < specs.length ? 1 : 3)
        .map(([a, c, from, to]) => [a.id, c.id, from, to, c.length]),
    ),
  );

/** A World in shared memory, and what keeps Worlds of other threads the same as it. */
function mirrored(tables = false) {
  const memory = tables ? pageMemory() : undefined;
  const options = { chunkRows: 4, pageBytes: 512, memory };
  const main = createWorld(registry, { ...options, shared: true }) as WorldData;
  expect(main.kernels !== undefined).toBe(tables);
  const kept = queriesOf(main);
  const live = new Set<Entity>();
  const gone: Entity[] = [];
  return {
    main,
    live,
    gone,
    /** Checks that Queries bound once still find the Slices that new ones do. */
    checkSlices: () => expect(sliced(kept)).toBe(sliced(queriesOf(main))),
    /** Makes a World of another thread; the function it returns checks that it is the same. */
    copy() {
      const world = createWorld(registry, { ...options, attached: tables }) as WorldData;
      const queries = queriesOf(world);
      const pages: ArrayBufferLike[] = [];
      let structure = -1;
      let words: Float64Array = new Float64Array();
      return () => {
        // As a Task Pool Worker does.
        if (structure === main.structure) expect(main.layout()).toEqual(words);
        else {
          structure = main.structure;
          words = main.layout();
          pages.push(...main.pageBuffers(pages.length));
          world.adopt(words, pages);
        }
        const entities = [...live, ...gone];
        expect(view(world, main, entities)).toBe(view(main, main, entities));
        expect(sliced(queries)).toBe(sliced(queriesOf(main)));
      };
    },
  };
}

test.each([
  ["", false],
  [" of tables in shared memory", true],
] as const)(
  "a World's structure is raised by each change that another thread must learn of, and by no other%s",
  (_, tables) => {
    const { main, live, copy, checkSlices } = mirrored(tables);
    const check = copy();
    const nth = (n: number) => [...live].at(n) as Entity;
    const spawn = (n: number) => {
      for (let i = 0; i < n; i++) live.add(main.spawn([Hp, { hp: i }]));
    };
    const despawn = (e: Entity) => {
      main.despawn(e);
      for (const l of live) if (!main.alive(l)) live.delete(l);
    };
    spawn(1);
    const steps: [what: string, changes: boolean, run: () => void][] = [
      ["spawn in a Chunk there is", true, () => spawn(1)],
      ["spawn that opens Chunks, Pages and blocks of the location table", true, () => spawn(40)],
      ["spawn in a new Archetype", true, () => live.add(main.spawn([Speed, { v: 2 }]))],
      ["despawn the last row", true, () => despawn(nth(-2))],
      ["despawn another row", true, () => despawn(nth(0))],
      ["spawn an index again", true, () => spawn(1)],
      ["insert a new Component", true, () => main.insert(nth(3), Speed, { v: 1 })],
      ["insert a Tag", true, () => main.insert(nth(4), Player)],
      ["remove a Component", true, () => main.remove(nth(3), Speed)],
      ["despawn a Chunk's rows", true, () => [...live].slice(8, 16).forEach(despawn)],
      ["add a child", true, () => live.add(main.spawn([ChildOf, { parent: nth(0) }]))],
      ["add another", true, () => live.add(main.spawn([ChildOf, { parent: nth(0) }]))],
      ["write a Message in a new Segment", true, () => main.messages.write(Hit, { n: 1 })],
      ["end a Step that gives no Segment back", false, () => main.messages.endStep()],
      ["write a Message in a Segment there is", false, () => main.messages.write(Hit, { n: 2 })],
      [
        "write more Messages than a Segment holds",
        true,
        () => {
          for (let n = 0; n < 5000; n++) main.messages.write(Hit, { n });
        },
      ],
      ["end a Step that gives none back yet", false, () => main.messages.endStep()],
      ["end a Step that gives Segments back", true, () => main.messages.endStep()],
      ["give an Asset its data", true, () => main.assetData.set(1, "a", new Uint8Array([1, 2]))],
      ["give another Kind's", true, () => main.assetData.set(2, "b", new Uint8Array(700).fill(3))],
      ["give an Asset other data", true, () => main.assetData.set(1, "a", new Uint8Array([4]))],
      ["give it another Kind's", true, () => main.assetData.set(1, "b", new Uint8Array([5]))],
      ["drop an Asset's data", true, () => main.assetData.set(2, "b")],
      ["insert the value of a Component", false, () => main.insert(nth(0), Hp, { hp: 9 })],
      ["insert a Resource's value", false, () => main.insertResource(Score, { points: 7 })],
      ["reorder siblings", false, () => main.reorder(nth(-1), nth(-2))],
      ["despawn a subtree", true, () => despawn(nth(0))],
    ];
    check();
    for (const [what, changes, run] of steps) {
      const before = main.structure;
      main.tick++;
      run();
      expect([what, main.structure > before]).toEqual([what, changes]);
      check();
      checkSlices();
    }
  },
);

test.each([
  ["", false],
  [" of tables in shared memory", true],
] as const)(
  "Worlds of other threads follow every change, however seldom or late they take the layout%s",
  (_, tables) => {
    for (let seed = 1; seed <= 20; seed++) {
      let state = seed;
      const random = (n: number) => {
        state = (state * 48_271) % 2_147_483_647;
        return state % n;
      };
      const { main, live, gone, copy, checkSlices } = mirrored(tables);
      const [often, seldom] = [copy(), copy()];
      const pick = () => [...live][random(live.size)] as Entity;
      const change = () => {
        const what = random(12);
        if (live.size === 0 || what < 3) {
          for (let n = random(9); n >= 0 && live.size < 60; n--)
            live.add(main.spawn([Hp, { hp: n }]));
        } else if (what === 3) main.insert(pick(), Speed, { v: random(9) });
        else if (what === 4) main.insert(pick(), Player);
        else if (what === 5) main.remove(pick(), [Hp, Speed, Player][random(3)] as typeof Hp);
        else if (what === 6) {
          const [parent, e] = [pick(), pick()].sort((a, b) => (a % 2 ** 32) - (b % 2 ** 32));
          // Only under a lower index, so never in a circle.
          if (parent !== e) main.insert(e as Entity, ChildOf, { parent: parent as Entity });
        } else if (what === 7) {
          for (let n = random(1500); n > 0; n--) main.messages.write(Hit, { n });
        } else if (what === 8) main.messages.endStep();
        else if (what === 9) {
          const bytes = new Uint8Array(1 + random(600)).fill(random(256));
          main.assetData.set(1 + random(3), random(2) ? "a" : "b", random(3) ? bytes : undefined);
        } else if (what === 10) main.insertResource(Score, { points: random(99) });
        else {
          for (let n = random(random(6) === 0 ? 60 : 4); n >= 0 && live.size > 0; n--) {
            main.despawn(pick());
            for (const e of live) if (!main.alive(e) && live.delete(e)) gone.push(e);
          }
        }
      };
      for (let i = 0; i < 80; i++) {
        main.tick++;
        for (let k = random(4); k > 0; k--) {
          change();
          checkSlices();
        }
        gone.splice(0, gone.length - 40);
        often();
        if (random(6) === 0) seldom();
      }
      // One that starts late takes it all at once.
      copy()();
    }
  },
);

test("a layout goes into the memory it is given when that has room, and into new shared memory when not", () => {
  const { main } = mirrored();
  main.spawn([Hp]);
  const first = main.layout();
  expect(first.buffer).toBeInstanceOf(SharedArrayBuffer);
  main.spawn([Hp]);
  expect(main.layout(first)).toBe(first);
  expect(first).toEqual(main.layout());
  const before = [...first];
  for (let i = 0; i < 1000; i++) main.spawn([Hp]);
  const grown = main.layout(first);
  expect(grown).not.toBe(first);
  expect([...first]).toEqual(before);
  main.despawn(entityAt(1000, 0));
  expect(main.layout(grown)).toBe(grown);
});

test("after this thread wrote a Chunk that another thread marked as changed at the same tick, `any` is true", () => {
  const { main } = mirrored();
  main.tick = 1;
  main.spawn([Speed]);
  const other = createWorld(registry, { chunkRows: 4, pageBytes: 512 }) as WorldData;
  other.adopt(main.layout(), main.pageBuffers(0));
  const seen = other.query(query([], { changed: [Speed] })) as unknown as QueryData;
  const written = other.query(query([write(Speed)])) as unknown as QueryData;
  main.tick = other.tick = 5;
  seen.resume(3);
  written.resume(3);
  expect(seen.any()).toBe(false);
  main.query(query([write(Speed)])).forEach(() => {});
  written.forEach(() => {});
  expect(seen.any()).toBe(true);
});
