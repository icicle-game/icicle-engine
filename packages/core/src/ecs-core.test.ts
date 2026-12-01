import { afterEach, beforeEach, describe, expect, test } from "vitest";
import { type App, createApp } from "./app.ts";
import { type Commands, createWordCommands } from "./commands.ts";
import {
  type AnyComponent,
  array,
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
  vec3f,
  vec4f,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { pageMemory } from "./kernels.ts";
import { added, type Message, removed } from "./message.ts";
import { definePlugin } from "./plugin.ts";
import { query, read, write } from "./query.ts";
import { SceneId } from "./scene-id.ts";
import { Update } from "./schedule.ts";
import { commands, defineSystem, world } from "./system.ts";
import type { World, WorldData } from "./world.ts";

const A = defineComponent("core.A", { x: f32 });
const B = defineComponent("core.B", { y: u32 });
const V = defineComponent("core.V", { v: vec3f });
const Kind = defineComponent("core.Kind", { kind: enumOf("a", "b") });
const Link = defineComponent("core.Link", { to: entity });
// Stores cents, so that reading what was written need not give it back.
const cents = createField<number>({
  align: 4,
  size: 4,
  json: { type: "number" },
  write: (words, at, value) => {
    words.i32[at] = Math.trunc(value * 100);
  },
  read: (words, at) => (words.i32[at] as number) / 100,
});
const Price = defineComponent("core.Price", { of: cents }, { track: true });
const Text = defineComponent("core.Text", { s: fixedString(16) }, { track: true });
const Held = defineObjectComponent<number>("core.Held");
// A writer that needs the alignment its field declares.
const wide = createField<number>({
  align: 8,
  size: 8,
  json: { type: "number" },
  write: (words, at, value) => {
    new Float64Array(words.u32.buffer, words.u32.byteOffset + at * 4, 1)[0] = value;
  },
  read: (words, at) =>
    new Float64Array(words.u32.buffer, words.u32.byteOffset + at * 4, 1)[0] as number,
});
const Wide = defineComponent("core.Wide", { n: u32, d: wide });

describe("the core", () => {
  let app: App;
  let act: (cmd: Commands, w?: World) => void = () => {};
  let alone: (w: World) => void = () => {};
  const game = definePlugin({
    name: "core",
    register: [
      A,
      B,
      V,
      Kind,
      Link,
      Price,
      Text,
      Held as AnyComponent as never,
      Wide,
      defineSystem({
        id: "core.alone",
        on: Update,
        params: { w: world() },
        run: ({ w }) => alone(w),
      }),
      defineSystem({
        id: "core.act",
        on: Update,
        params: { cmd: commands() },
        pinned: true,
        run: ({ cmd }) => act(cmd),
      }),
    ],
  });
  beforeEach(async () => {
    act = alone = () => {};
    app = createApp({ plugins: [game], executor: "single" });
    await app.start();
  });
  afterEach(async () => {
    await app.dispose();
  });
  const step = (fn: typeof act) => {
    act = fn;
    app.step(0);
    act = () => {};
  };
  const rows = <C extends typeof A | typeof B>(c: C): number[] => {
    const found: number[] = [];
    app.world.query(query([read(c as typeof A)])).forEach((v) => {
      found.push((v as { x?: number; y?: number }).x ?? (v as unknown as { y: number }).y);
    });
    return found;
  };

  test("despawning an Entity with many children, then others, gives every index once again", () => {
    const { world } = app;
    const parent = world.spawn();
    for (let i = 0; i < 63; i++) world.spawn([ChildOf, { parent }]);
    const leaves = [1, 2, 3, 4, 5].map(() => world.spawn());
    step((cmd) => {
      cmd.despawn(parent);
      for (const leaf of leaves) cmd.despawn(leaf);
    });
    const made = Array.from({ length: 80 }, () => world.spawn());
    expect(new Set(made).size).toBe(80);
    expect(world.roots()).toEqual(made);
  });

  test("a Chunk that is dropped while a Query goes over its Archetype is not visited", () => {
    const { world } = app;
    const es: Entity[] = [];
    for (let i = 0; i < 700; i++) es.push(world.spawn([A, { x: i }]));
    let visits = 0;
    alone = (w) => {
      w.query(query([write(A)])).forEach((a) => {
        a.x = -1;
        if (visits++ > 0) return;
        for (let i = 699; i >= 256; i--) w.despawn(es[i] as Entity);
        for (let i = 0; i < 600; i++) w.spawn([B, { y: i + 1 }]);
      });
    };
    app.step(0);
    expect(visits).toBe(256);
    expect(rows(B)).toEqual(Array.from({ length: 600 }, (_, i) => i + 1));
  });

  test("Commands hold a value as it was when recorded", () => {
    const scratch: [number, number, number] = [0, 0, 0];
    step((cmd) => {
      for (let i = 0; i < 3; i++) {
        scratch[0] = i;
        cmd.spawn([V, { v: scratch }], ...((i === 1 ? [[Held, 1]] : []) as unknown as []));
      }
    });
    const xs: number[] = [];
    app.world.query(query([read(V)])).forEach(({ v }) => {
      xs.push(v[0]);
    });
    expect(xs.sort()).toEqual([0, 1, 2]);
  });

  test("a value that a field cannot hold throws in the System, which may go on without that Command", () => {
    let caught: unknown;
    step((cmd) => {
      cmd.spawn([A, { x: 1 }]);
      try {
        cmd.spawn([A, { x: 2 }], [Kind, { kind: "c" as never }]);
      } catch (e) {
        caught = e;
      }
      cmd.spawn([A, { x: 3 }]);
    });
    expect(String(caught)).toContain('"c" is not one of a, b');
    expect(rows(A)).toEqual([1, 3]);
  });

  test.each([
    ["despawn", (cmd: Commands, e: Entity) => cmd.despawn(e)],
    ["remove", (cmd: Commands, e: Entity) => cmd.remove(e, A)],
    ["insert", (cmd: Commands, e: Entity) => cmd.insert(e, A, { x: 1 })],
    ["an entity field", (cmd: Commands, e: Entity) => cmd.spawn([Link, { to: e }])],
  ])("%s of what is no Entity throws", (_what, record) => {
    for (const e of [NaN, -0.5, -7, -(2 ** 32) - 3, undefined as unknown as Entity]) {
      if (e === undefined && _what === "an entity field") continue;
      expect(() => step((cmd) => record(cmd, e))).toThrow(
        `Entity ${e} is not a temporary Entity spawned by these Commands.`,
      );
    }
  });

  test("temporary Entities stand for their Entity as targets and in fields, next to Object Components too", () => {
    step((cmd) => {
      const a = cmd.spawn([A, { x: 1 }]);
      const b = cmd.spawn([B, { y: 2 }], [Link, { to: a }]);
      cmd.spawn([Link, { to: b }], [Held, 3]);
      cmd.insert(a, Link, { to: b });
      cmd.insert(b, ChildOf, { parent: a });
    });
    const links: number[][] = [];
    app.world.query(query([read(Link)])).forEach(({ to }, e) => {
      links.push([e, to]);
    });
    const { world } = app;
    const a = world.roots().find((e) => world.get(e, A)) as Entity;
    const [b] = world.children(a);
    expect(world.get(b as Entity, B)).toEqual({ y: 2 });
    expect(new Map(links as [number, number][]).get(a as number)).toBe(b);
    expect(new Map(links as [number, number][]).get(b as number)).toBe(a);
    expect(links.filter(([, to]) => to === b).length).toBe(2);
  });

  test("the methods of Commands work on their own", () => {
    const { world } = app;
    const es = [world.spawn(), world.spawn()];
    step(({ spawn, despawn }) => {
      spawn([A, { x: 4 }]);
      es.forEach(despawn);
    });
    expect(rows(A)).toEqual([4]);
    expect(es.map((e) => world.alive(e))).toEqual([false, false]);
  });

  test("tracked Components hold the words their fields wrote, observed or not", () => {
    const { world } = app;
    for (const observed of [false, true]) {
      (world as WorldData).observe = observed ? () => {} : undefined;
      step((cmd) => {
        cmd.spawn([Price, { of: 0.295 }], [Text, { s: "﻿ab" }]);
        cmd.insert(cmd.spawn([A, { x: 0 }]), Price, { of: 0.295 });
      });
    }
    (world as WorldData).observe = undefined;
    const words = (c: typeof Price | typeof Text, n: number) =>
      world.archetypes.flatMap((a) =>
        a.chunks.flatMap((chunk) => {
          const column = chunk.column(c as never);
          return column ? [...column.u32.subarray(0, chunk.length * n)] : [];
        }),
      );
    expect(words(Price, 1)).toEqual([29, 29, 29, 29]);
    expect(new Set(words(Text, 4).slice(0, 4))).toEqual(new Set(words(Text, 4).slice(4, 8)));
  });

  test("a writer gets the alignment its field declares", () => {
    step((cmd) => {
      cmd.spawn();
      for (let i = 0; i < 3; i++) cmd.spawn([B, { y: i }], [Wide, { n: i, d: i + 0.5 }]);
    });
    const ds: number[] = [];
    app.world.query(query([read(Wide)])).forEach(({ d }) => {
      ds.push(d);
    });
    expect(ds).toEqual([0.5, 1.5, 2.5]);
  });

  test("null is a value without fields", () => {
    step((cmd) => {
      cmd.spawn([A, null as never]);
    });
    expect(rows(A)).toEqual([0]);
  });

  test("Commands that a value's getter records come before the Command with that value", () => {
    const { world } = app;
    const doomed = world.spawn([B, { y: 9 }]);
    const held = world.spawn();
    step((cmd) => {
      const first = cmd.spawn([B, { y: 1 }]);
      cmd.spawn([
        A,
        {
          get x() {
            const inner = cmd.spawn([
              A,
              {
                get x() {
                  cmd.spawn([B, { y: 2 }]);
                  return 1;
                },
              },
            ]);
            cmd.insert(inner, Link, { to: inner });
            cmd.despawn(doomed);
            cmd.remove(first, B);
            return 2;
          },
        },
      ]);
      cmd.insert(held, A, {
        get x() {
          cmd.spawn([B, { y: 4 }]);
          return 3;
        },
      });
      cmd.spawn([B, { y: 5 }]);
    });
    expect(world.alive(doomed)).toBe(false);
    expect(rows(A).sort()).toEqual([1, 2, 3]);
    expect(rows(B).sort()).toEqual([2, 4, 5]);
    const links: number[] = [];
    world.query(query([read(Link), read(A)])).forEach(({ to }, a, e) => {
      links.push(to - (e as number), a.x);
    });
    expect(links).toEqual([0, 1]);
  });

  test("a getter may record a value of the Component that it is in", () => {
    const e = app.world.spawn();
    step((cmd) => {
      cmd.spawn([
        Wide,
        {
          n: 1,
          get d() {
            cmd.insert(e, Wide, { n: 7, d: 8 });
            return 2;
          },
        },
      ]);
    });
    const found: number[][] = [];
    app.world.query(query([read(Wide)])).forEach(({ n, d }) => {
      found.push([n, d]);
    });
    expect(found.sort()).toEqual([
      [1, 2],
      [7, 8],
    ]);
  });

  test("a getter's Commands stay when its Command's value then throws, and it runs once", () => {
    let ran = 0;
    step((cmd) => {
      expect(() =>
        cmd.spawn([
          Kind,
          {
            get kind(): "a" {
              cmd.spawn([B, { y: 1 }]);
              return "bad" as "a";
            },
          },
        ]),
      ).toThrow("bad");
      cmd.spawn([B, { y: 2 }]);
      const a = {
        get x() {
          return ++ran;
        },
      };
      cmd.spawn([A, a], [Held, 3]);
    });
    expect(rows(B)).toEqual([1, 2]);
    expect(ran).toBe(1);
    expect(rows(A)).toEqual([1]);
  });

  test("a Cursor as a value gives its row's fields", () => {
    app.world.spawn([A, { x: 7 }]);
    step((cmd) => {
      app.world.query(query([read(A)])).forEach((a) => {
        cmd.spawn([A, a]);
      });
    });
    expect(rows(A)).toEqual([7, 7]);
  });
});

test("where memory is short, making more throws and leaves the World as it was", async () => {
  const memory = pageMemory();
  const { createWorld } = await import("./world.ts");
  const { createRegistryBuilder } = await import("./registry.ts");
  const { ComponentKind } = await import("./component.ts");
  const { H, HEADER } = await import("./kernels.ts");
  const builder = createRegistryBuilder();
  for (const c of [A, B]) builder.add("core", ComponentKind, c);
  const w = createWorld(builder.build(), { memory }) as WorldData;
  const first = w.spawn([A, { x: 1 }]);
  // No Chunk more.
  new Uint32Array(memory.buffer, HEADER, H.words)[H.chunkLimit] = 1;
  const cmd = createWordCommands(w);
  cmd.spawn([B, { y: 1 }]);
  expect(() => cmd.replay()).toThrow("full");
  expect(() => w.spawn([B, { y: 1 }])).toThrow("full");
  expect(w.alive(first + 1)).toBe(false);
  expect(w.roots()).toEqual([first]);
  const next = w.spawn([A, { x: 2 }]);
  expect(w.roots()).toEqual([first, next]);
});

/** A World in shared memory of at most so many pages of 64 KiB, and its Header. */
async function small(components: readonly AnyComponent[], maximum = 1024) {
  const { createWorld } = await import("./world.ts");
  const { createRegistryBuilder } = await import("./registry.ts");
  const { ComponentKind } = await import("./component.ts");
  const { H, HEADER } = await import("./kernels.ts");
  const builder = createRegistryBuilder();
  for (const c of components) builder.add(c.id.split(".")[0] as string, ComponentKind, c);
  const memory = new WebAssembly.Memory({ initial: 256, maximum, shared: true });
  const w = createWorld(builder.build(), { memory, pageBytes: 65536 });
  return { w: w as WorldData, header: () => new Uint32Array(memory.buffer, HEADER, H.words), H };
}

test("a parent that there is no room to give or take leaves the Entity among its siblings", async () => {
  const { w, header, H } = await small([ChildOf, A]);
  const roots = [1, 2, 3].map((x) => w.spawn([A, { x }]));
  const [parent, e] = roots as [Entity, Entity, Entity];
  header()[H.chunkLimit] = 1;
  expect(() => w.insert(e, ChildOf, { parent })).toThrow("full");
  expect(w.roots()).toEqual(roots);
  header()[H.chunkLimit] = 2;
  const kids = [1, 2, 3].map((x) => w.spawn([A, { x }], [ChildOf, { parent }]));
  for (let i = 3; i < 256; i++) w.spawn([A, { x: i }]);
  expect(() => w.remove(kids[1] as Entity, ChildOf)).toThrow("full");
  expect(w.children(parent)).toEqual(kids);
  w.despawn(kids[1] as Entity);
  expect(w.children(parent)).toEqual([kids[0], kids[2]]);
});

test("an Archetype that there is no room for is not there the next time", async () => {
  const tags = Array.from({ length: 60 }, (_, i) => defineTag(`core.S${i}`));
  const { w, header, H } = await small([A, ...tags], 256);
  const tag = tags[0] as (typeof tags)[number];
  // Leaves room for Chunks in the block it opens.
  w.spawn([A, { x: 1 }]);
  const heap = header()[H.heap] as number;
  header()[H.heap] = 2 ** 24 - 64;
  for (let k = 0; k < 3; k++) {
    expect(() => w.spawn([A, { x: 2 }], [tag])).toThrow();
    expect(w.archetypes.length).toBe(1);
  }
  header()[H.heap] = heap;
  const e = w.spawn([A, { x: 3 }], [tag]);
  expect(w.get(e, A)).toEqual({ x: 3 });
});

test("a subtree whose indices there is no room to keep is not despawned in part", async () => {
  const { w, header, H } = await small([ChildOf, A], 256);
  const parent = w.spawn();
  const kids = Array.from({ length: 100 }, () => w.spawn([ChildOf, { parent }]));
  const heap = header()[H.heap] as number;
  header()[H.heap] = 2 ** 24 - 64;
  expect(() => w.despawn(parent)).toThrow();
  expect(w.alive(parent)).toBe(true);
  expect(w.children(parent)).toEqual(kids);
  expect(w.roots()).toEqual([parent]);
  header()[H.heap] = heap;
  w.despawn(parent);
  expect(w.roots()).toEqual([]);
  expect(kids.some((k) => w.alive(k))).toBe(false);
});

test("at the limit a spare Chunk of another Archetype is used while there is room for a new one", async () => {
  const { w, header, H } = await small([A, B]);
  w.despawn(w.spawn([A, { x: 1 }]));
  header()[H.chunkLimit] = 1;
  expect(w.get(w.spawn([B, { y: 2 }]), B)).toEqual({ y: 2 });
});

/** Every Entity with a row, and those that the Hierarchy knows. */
const known = (w: WorldData) => {
  const rows = w.archetypes.flatMap((a) =>
    a.chunks.flatMap((c) => [...c.entities.subarray(0, c.length)] as Entity[]),
  );
  const linked: Entity[] = [...w.roots()];
  for (let i = 0; i < linked.length; i++) linked.push(...w.children(linked[i] as Entity));
  const sort = (es: Entity[]) => es.sort((a, b) => a - b);
  return { rows: sort(rows), linked: sort(linked) };
};

test("where there is no room for a Lifecycle Message nothing is changed", async () => {
  const { w, header, H } = await small([ChildOf, A, Price], 256);
  for (let i = 0; i < 600; i++) w.spawn([Price, { of: i }]);
  const untracked = Array.from({ length: 600 }, () => w.spawn([A, { x: 1 }]));
  const [parent] = w.roots() as [Entity];
  const heap = header()[H.heap] as number;
  header()[H.heap] = 2 ** 24 - 64;
  const until = (fn: (i: number) => void) => {
    for (let i = 0; ; i++) {
      try {
        fn(i);
      } catch (error) {
        expect(String(error)).toContain("full");
        break;
      }
      const { rows, linked } = known(w);
      expect(linked).toEqual(rows);
      if (i > 5000) throw new Error("It never ran out.");
    }
    const { rows, linked } = known(w);
    expect(linked).toEqual(rows);
    return rows.length;
  };
  const rows = until(() => w.spawn([Price, { of: 1 }]));
  expect(until(() => w.spawn([Price, { of: 1 }]))).toBe(rows);
  const spawnByCommand = () => {
    const cmd = createWordCommands(w);
    cmd.spawn([Price, { of: 1 }]);
    cmd.replay();
  };
  expect(until(spawnByCommand)).toBe(rows);
  until((i) => w.insert(untracked[i] as Entity, ChildOf, { parent }));
  until((i) => w.remove(w.roots()[i] as Entity, Price));
  until(() => w.despawn(w.roots().find((e) => e !== parent && w.get(e, Price)) as Entity));
  until((i) => w.insert(untracked[i] as Entity, Price, { of: 1 }));
  header()[H.heap] = heap;
  w.despawn(parent);
  const { rows: left, linked } = known(w);
  expect(linked).toEqual(left);
}, 20_000);

test("a Chunk of more bytes than there can be is refused each time", async () => {
  const Huge = defineComponent("core.Huge", { v: array(vec4f, 2 ** 20) });
  const { w } = await small([A, Huge]);
  const other = w.spawn([A, { x: 1 }]);
  for (let k = 0; k < 2; k++) {
    expect(() => w.spawn([Huge])).toThrow("would take over 2 GiB");
    expect(() => w.insert(other, Huge)).toThrow("would take over 2 GiB");
  }
  expect(w.archetypes.length).toBe(1);
  expect(w.get(other, A)).toEqual({ x: 1 });
});

test("a value its Component cannot hold leaves the World as it was", async () => {
  const { w } = await small([ChildOf, A, Kind, SceneId]);
  const first = w.spawn([A, { x: 1 }]);
  const bad = { kind: "c" as "a" };
  expect(() => w.spawn([SceneId, "id"], [A, { x: 2 }], [Kind, bad])).toThrow("not one of");
  expect(() => w.insert(first, Kind, bad)).toThrow("not one of");
  expect(w.get(first, Kind)).toBeUndefined();
  expect([...w.sceneIds.keys()]).toEqual([]);
  expect(known(w)).toEqual({ rows: [first], linked: [first] });
  const next = w.spawn([Kind, { kind: "b" }], [ChildOf, { parent: first }]);
  expect(w.children(first)).toEqual([next]);
});

test("ChildOf without a value names the Entity 0", async () => {
  const { w } = await small([ChildOf, A]);
  const zero = w.spawn();
  const [a, b] = [w.spawn(), w.spawn()];
  w.insert(a, ChildOf);
  const cmd = createWordCommands(w);
  cmd.insert(b, ChildOf);
  cmd.replay();
  expect(w.children(zero)).toEqual([a, b]);
  expect(w.roots()).toEqual([zero]);
});

test("no Entity has a free index, whatever generation its number has", async () => {
  const { w } = await small([ChildOf, A]);
  const e = w.spawn([A, { x: 1 }]);
  w.despawn(e);
  const next = (e + 2 ** 32) as Entity;
  expect(w.alive(next)).toBe(false);
  expect(() => w.get(next, A)).toThrow("not alive");
  const cmd = createWordCommands(w);
  cmd.despawn(next);
  cmd.insert(next, A, { x: 2 });
  cmd.replay();
  expect(w.roots()).toEqual([]);
  expect(w.alive(w.spawn())).toBe(true);
});

test("a number past every temporary Entity is not the one of the Slice before", async () => {
  const { w } = await small([A]);
  const cmd = createWordCommands(w);
  cmd.spawn([A, { x: 1 }]);
  cmd.spawn([A, { x: 2 }]);
  cmd.mark();
  cmd.despawn(-(2 ** 32 - 1) as Entity);
  expect(() => cmd.replay()).toThrow("not a temporary Entity");
  expect(w.roots().length).toBe(2);
});

test("an observer that despawns during a despawn leaves every index to be given once", async () => {
  const { w } = await small([ChildOf, A]);
  const parent = w.spawn();
  for (let i = 0; i < 62; i++) w.spawn([ChildOf, { parent }]);
  const others = [1, 2, 3].map(() => w.spawn());
  w.observe = (kind, e) => {
    if (kind !== "despawn" || others.length === 0 || e === parent) return;
    w.despawn(others.pop() as Entity);
  };
  w.despawn(parent);
  w.observe = undefined;
  const made = Array.from({ length: 80 }, () => w.spawn());
  expect(new Set(made).size).toBe(80);
  expect(w.roots()).toEqual(made);
});

test("a spawn without a value after one with it is of zeros", async () => {
  const { w } = await small([A]);
  const cmd = createWordCommands(w);
  for (const x of [1, undefined, 2, undefined]) cmd.spawn(x ? [A, { x }] : [A]);
  cmd.replay();
  expect(w.roots().map((e) => w.get(e, A)?.x)).toEqual([1, 0, 2, 0]);
});

test("spawns of more Components than C++ lists, and of few of an Archetype of many, have every value", async () => {
  const many = Array.from({ length: 40 }, (_, i) => defineComponent(`core.M${i}`, { n: u32 }));
  const All = defineComponent("core.All", { n: u32 }, { requires: many });
  const { w } = await small([...many, All]);
  const cmd = createWordCommands(w) as unknown as {
    spawn(...inits: unknown[]): Entity;
    replay(): void;
  };
  cmd.spawn([many[0], { n: 9 }]);
  cmd.replay();
  w.despawn(w.roots()[0] as Entity);
  for (let k = 0; k < 2; k++) {
    cmd.spawn(...many.map((c, i) => [c, { n: i + 1 }]));
    cmd.spawn([All, { n: 100 }], [many[7], { n: 7 }], [many[7], { n: 8 }]);
  }
  cmd.replay();
  const [a, b, c, d] = w.roots().map((e) => many.map((m) => w.get(e, m)?.n));
  expect(a).toEqual(many.map((_, i) => i + 1));
  expect(c).toEqual(a);
  expect(b).toEqual(many.map((_, i) => (i === 7 ? 8 : 0)));
  expect(d).toEqual(b);
});

test("an index whose generations are used up is given no more", async () => {
  const { w } = await small([A]);
  const e = w.spawn([A, { x: 1 }]);
  const { memory } = w.kernels;
  const words = new Uint32Array(memory.buffer);
  const { H, HEADER } = await import("./kernels.ts");
  const table = words[HEADER / 4 + H.locations] as number;
  const last = 2 ** 21 - 1;
  words[(words[table / 4] as number) / 4] = last;
  const old = (e + last * 2 ** 32) as Entity;
  expect(w.alive(old)).toBe(true);
  const cmd = createWordCommands(w);
  cmd.despawn(old);
  cmd.replay();
  expect(w.alive(old)).toBe(false);
  expect(w.spawn()).toBe(1);
});

test("Commands of more words than C++ gets at once, one of them alone, are all replayed", async () => {
  const Long = defineComponent("core.Long", { v: array(vec4f, 75_000 as number) });
  const { w } = await small([A, Long], 65536);
  const cmd = createWordCommands(w);
  for (let i = 0; i < 100_000; i++) cmd.spawn([A, { x: i }]);
  cmd.spawn([Long, { v: Array.from({ length: 75_000 }, (_, i) => [i, 0, 0, i]) as never }]);
  for (let i = 0; i < 1000; i++) cmd.spawn([A, { x: i }]);
  cmd.replay();
  const roots = w.roots();
  expect(roots.length).toBe(101_001);
  expect(w.get(roots[99_999] as Entity, A)?.x).toBe(99_999);
  const long = w.get(roots[100_000] as Entity, Long) as unknown as { v: number[][] };
  expect(long.v[74_999]).toEqual([74_999, 0, 0, 74_999]);
  expect(w.get(roots[101_000] as Entity, A)?.x).toBe(999);
}, 20_000);

test("Object Components among others, and observers that come and go, replay in order", async () => {
  const { w } = await small([A, B, Held]);
  const seen: string[] = [];
  const cmd = createWordCommands(w);
  for (let i = 0; i < 100; i++) {
    cmd.spawn([A, { x: i }]);
    const e = cmd.spawn([A, { x: -i }], [Held, i], [B, { y: i }]);
    if (i % 3 === 0) cmd.insert(e, Held, i * 2);
    if (i % 5 === 0) cmd.remove(e, Held);
    if (i === 50) w.observe = (kind) => void seen.push(kind);
  }
  cmd.replay();
  w.observe = undefined;
  const roots = w.roots();
  expect(roots.map((e) => w.get(e, A)?.x)).toEqual(
    Array.from({ length: 200 }, (_, i) => (i % 2 ? -((i - 1) / 2) : i / 2)),
  );
  expect(roots.filter((_, i) => i % 2).map((e) => w.get(e, Held))).toEqual(
    Array.from({ length: 100 }, (_, i) => (i % 5 ? (i % 3 ? i : i * 2) : undefined)),
  );
  expect(roots.filter((_, i) => i % 2).map((e) => w.get(e, B)?.y)).toEqual(
    Array.from({ length: 100 }, (_, i) => i),
  );
  expect(seen.length).toBeGreaterThan(200);
});

test("inserting what requires a tracked Component says that this was added", async () => {
  const Needs = defineComponent("core.Needs", { n: u32 }, { requires: [Price] });
  const { w } = await small([A, Price, Needs]);
  const es = [1, 2].map((x) => w.spawn([A, { x }]));
  const cmd = createWordCommands(w);
  for (const e of es) cmd.insert(e, Needs, { n: 1 });
  cmd.replay();
  const log = added(Price);
  const { live, read: values } = w.messages;
  expect([...values(log, ...live(log))].map((m) => (m as { entity: number }).entity)).toEqual(es);
});

/** What Commands leave of tracked Components and of the Hierarchy, replayed as usual and while observed. */
async function bothWays(
  record: (cmd: Commands, es: readonly Entity[], w: WorldData) => void,
  more: readonly AnyComponent[] = [],
) {
  const found = [];
  for (const observed of [false, true]) {
    const Mark = defineTag("core.Mark");
    const { w } = await small([Mark, ChildOf, A, Held, Price, Text, ...more]);
    const parent = w.spawn([A, { x: 1 }]);
    const gone = w.spawn();
    const kids = [1, 2, 3, 4].map((of) => w.spawn([ChildOf, { parent }], [Price, { of }]));
    const es = [parent, gone, ...kids];
    w.despawn(gone);
    if (observed) w.observe = () => {};
    const cmd = createWordCommands(w);
    record(cmd, es, w);
    cmd.replay();
    const said = [added(Price), removed(Price), added(Text), removed(Text)].map((m) =>
      [...w.messages.read(m, ...w.messages.live(m))].map((v) => (v as { entity: Entity }).entity),
    );
    const { rows, linked } = known(w);
    expect(linked).toEqual(rows);
    const all = rows.map((e) => [
      e,
      w.children(e),
      w.get(e, A),
      w.get(e, Price),
      w.get(e, ChildOf),
    ]);
    found.push({ said, roots: w.roots(), all });
  }
  expect(found[0]).toEqual(found[1]);
  return found[0] as (typeof found)[number];
}

test("Commands say in order what was added and removed, whoever replays each", async () => {
  const { said } = await bothWays((cmd, es) => {
    for (let i = 0; i < 600; i++) {
      const e = cmd.spawn([Price, { of: i }], [A, { x: i }]);
      if (i % 2) cmd.despawn(e);
      if (i % 5 === 0) cmd.spawn([Price, { of: i }], [Held, i]);
      if (i % 7 === 0) cmd.insert(e, Text, { s: "t" });
      if (i % 11 === 0) cmd.insert(e, A, { x: -i });
      if (i % 13 === 0) cmd.remove(e, Price);
      if (i % 17 === 0) cmd.insert(e, Held, i);
    }
    cmd.despawn(es[3] as Entity);
  });
  expect(said[0]?.length).toBe(4 + 600 + 120);
  expect(said[1]?.length).toBe(300 + 24 + 1);
});

test("Commands put a child last among its siblings, take it from any place, and drop one without a parent", async () => {
  const { all, roots } = await bothWays((cmd, [parent, gone, a, b, c, d]) => {
    cmd.despawn(a as Entity);
    cmd.despawn(c as Entity);
    cmd.despawn(d as Entity);
    const made = [1, 2, 3].map((x) =>
      cmd.spawn([A, { x }], [ChildOf, { parent: parent as Entity }]),
    );
    cmd.despawn(made[1] as Entity);
    cmd.spawn([ChildOf, { parent: gone as Entity }], [Price, { of: 8 }]);
    cmd.spawn([ChildOf, { parent: 999_999 as Entity }], [Price, { of: 8 }]);
    cmd.spawn([ChildOf], [A, { x: 4 }]);
    const under = cmd.spawn([ChildOf, { parent: made[0] as Entity }], [A, { x: 5 }]);
    cmd.spawn([ChildOf, { parent: b as Entity }], [A, { x: 6 }]);
    cmd.despawn(under);
    cmd.spawn([ChildOf, { parent: parent as Entity }], [ChildOf, { parent: b as Entity }]);
    cmd.spawn([ChildOf, { parent: b as Entity }], [ChildOf]);
  });
  const children = new Map(all.map(([e, of]) => [e, of as Entity[]]));
  expect(roots).toEqual([0]);
  expect(children.get(0)?.length).toBe(5);
  expect(children.get(children.get(0)?.[0] as Entity)?.length).toBe(2);
});

test("room for Lifecycle Messages is made again once it is used, and for those of new Archetypes", async () => {
  const { w } = await small([A, Price, Text]);
  const { makeRoom } = w.messages;
  const made: Message[] = [];
  Object.assign(w.messages, {
    makeRoom: (m: Message, n: number) => {
      made.push(m);
      makeRoom(m, n);
    },
  });
  const cmd = createWordCommands(w);
  for (let i = 0; i < 600; i++) {
    cmd.spawn([Price, { of: i }]);
    cmd.replay();
  }
  expect(made.filter((m) => m === added(Price)).length).toBe(3);
  cmd.spawn([Text, { s: "t" }]);
  cmd.replay();
  expect(made).toContain(added(Text));
});

test("more Entities gain and lose a tracked Component at once than C++ tells of at a time", async () => {
  const { w } = await small([A, Price]);
  const es = Array.from({ length: 2000 }, (_, x) => w.spawn([A, { x }]));
  const cmd = createWordCommands(w);
  for (const e of es) cmd.insert(e, Price, { of: 1 });
  for (const e of es) cmd.remove(e, Price);
  cmd.replay();
  for (const m of [added(Price), removed(Price)])
    expect(
      [...w.messages.read(m, ...w.messages.live(m))].map((v) => (v as { entity: Entity }).entity),
    ).toEqual(es);
});

test("more tracked Entities come and go at once than C++ tells of at a time", async () => {
  const { said, roots } = await bothWays((cmd, es) => {
    const made = Array.from({ length: 3000 }, (_, i) => cmd.spawn([Price, { of: i }]));
    for (const e of made) cmd.despawn(e);
    cmd.despawn(es[2] as Entity);
  });
  expect([said[0]?.length, said[1]?.length]).toEqual([3004, 3001]);
  expect(roots).toEqual([0]);
});

test("Commands whose Lifecycle Messages there is no room for change nothing", async () => {
  const { w } = await small([A, Price]);
  const e = w.spawn([Price, { of: 1 }]);
  Object.assign(w.messages, {
    makeRoom: () => {
      throw new Error("full");
    },
  });
  for (const despawns of [false, true]) {
    const cmd = createWordCommands(w);
    if (despawns) cmd.despawn(e);
    else cmd.spawn([Price, { of: 2 }]);
    expect(() => cmd.replay()).toThrow("full");
    expect(w.roots()).toEqual([e]);
  }
});

test.each([true, false])(
  "ChildOf's last value is what counts, next to Tags, Entity 0 alive: %s",
  async (alive) => {
    const tags = [1, 2, 3].map((i) => defineTag(`core.Aa${i}`));
    const { w } = await small([...tags, ChildOf, A]);
    const [zero, gone, parent] = [w.spawn(), w.spawn(), w.spawn()] as const;
    if (!alive) w.despawn(zero);
    w.despawn(gone);
    const some = tags.map((t) => [t, {}]);
    const cmd = createWordCommands(w) as unknown as {
      spawn(...inits: unknown[]): Entity;
      replay(): void;
    };
    const lists = [
      [...some, [ChildOf, { parent }]],
      [[ChildOf, { parent }], ...some],
      [...some, [ChildOf, { parent: gone }]],
      [[ChildOf, { parent: gone }], ...some],
      [[ChildOf, { parent }], [ChildOf]],
      [
        [ChildOf, { parent: gone }],
        [ChildOf, { parent }],
      ],
      [
        [ChildOf, { parent }],
        [ChildOf, { parent: gone }],
      ],
    ];
    // One by one, as those after one that C++ leaves are left too.
    for (const list of [...lists, ...lists]) {
      cmd.spawn(...list, [A, { x: 1 }]);
      cmd.replay();
    }
    expect(w.children(parent).length).toBe(6);
    expect(w.roots()).toEqual(alive ? [zero, parent] : [parent]);
    expect(alive ? w.children(zero).length : 0).toBe(alive ? 2 : 0);
    const { rows, linked } = known(w);
    expect(linked).toEqual(rows);
    expect(rows.length).toBe(alive ? 10 : 7);
  },
);

test.each([true, false])(
  "an Entity spawned under what would be itself is despawned like one whose parent is gone, by Commands: %s",
  async (recorded) => {
    for (const list of [[ChildOf], [ChildOf, { parent: 0 as Entity }]] as const) {
      const { w } = await small([ChildOf, A]);
      const cmd = createWordCommands(w);
      (recorded ? cmd : w).spawn(list as never);
      cmd.replay();
      expect(known(w).rows).toEqual([]);
      const e = w.spawn();
      expect(w.roots()).toEqual([e]);
      w.despawn(e);
    }
  },
);

test("what would be despawned at once changes nothing where that has no room", async () => {
  const { w } = await small([ChildOf, A, Price]);
  const parent = w.spawn();
  const e = w.spawn([Price, { of: 1 }]);
  w.despawn(parent);
  const { makeRoom } = w.messages;
  Object.assign(w.messages, {
    makeRoom: (m: Message, n: number) => {
      if (m === removed(Price)) throw new Error("full");
      makeRoom(m, n);
    },
  });
  expect(() => w.spawn([Price, { of: 1 }], [ChildOf, { parent }])).toThrow("full");
  expect(known(w)).toEqual({ rows: [e], linked: [e] });
  expect(() => w.insert(e, ChildOf, { parent })).toThrow("full");
  expect(known(w)).toEqual({ rows: [e], linked: [e] });
  expect(w.get(e, ChildOf)).toBeUndefined();
});

test("a bad value throws as it is where there is no room for free indices", async () => {
  const { w, header, H } = await small([A], 256);
  const e = w.spawn([A, { x: 1 }]);
  header()[H.heap] = 2 ** 24 - 64;
  const bad = {
    get x(): number {
      throw new Error("bad");
    },
  };
  expect(() => w.spawn([A, bad])).toThrow("bad");
  expect(w.roots()).toEqual([e]);
});

test("Commands that say nothing need no room for Lifecycle Messages", async () => {
  const { w } = await small([A, Price]);
  const e = w.spawn([A, { x: 1 }]);
  w.spawn([Price, { of: 1 }]);
  w.despawn(w.spawn());
  Object.assign(w.messages, {
    makeRoom: () => {
      throw new Error("full");
    },
  });
  const cmd = createWordCommands(w);
  cmd.insert(e, A, { x: 2 });
  cmd.replay();
  expect(w.get(e, A)?.x).toBe(2);
  cmd.despawn(e);
  cmd.replay();
  expect(w.alive(e)).toBe(false);
});

test("Commands that an observer replays amid others leave these their temporary Entities", async () => {
  const { w } = await small([A]);
  for (const keeps of [true, false]) {
    for (const root of w.roots()) w.despawn(root);
    const cmd = createWordCommands(w);
    const made = [1, 2, 3].map((x) => cmd.spawn([A, { x }]));
    made.forEach((e, i) => {
      cmd.insert(e, A, { x: 10 + i });
    });
    const inner = createWordCommands(w);
    w.observe = () => {
      w.observe = undefined;
      for (const x of [50, 51, 52, 53]) inner.spawn([A, { x }]);
      inner.replay();
      if (keeps) w.observe = () => {};
    };
    cmd.replay();
    w.observe = undefined;
    const xs = w.roots().map((e) => w.get(e, A)?.x as number);
    expect(xs.sort()).toEqual([10, 11, 12, 50, 51, 52, 53]);
  }
});

test("removing ChildOf that names no Entity any more leaves the roots as they are", async () => {
  const { w } = await small([ChildOf, A]);
  const [parent, other] = [w.spawn(), w.spawn()] as const;
  const e = w.spawn([ChildOf, { parent }]);
  const third = w.spawn();
  for (const a of w.archetypes) for (const c of a.chunks) c.column(ChildOf)?.u32.fill(4000);
  w.remove(e, ChildOf);
  expect(w.roots()).toEqual([parent, other, third, e]);
});

test("Commands say what inserts and removes of tracked Components do, required ones too", async () => {
  const Needs = defineComponent("core.Needs", { n: u32 }, { requires: [Price] });
  const Under = defineComponent("core.Under", { n: u32 }, { requires: [ChildOf] });
  const { said, all } = await bothWays(
    (cmd, es) => {
      const [parent, , a, b] = es as [Entity, Entity, Entity, Entity];
      for (let i = 0; i < 400; i++) {
        const e = cmd.spawn([A, { x: i }]);
        cmd.insert(e, Price, { of: i });
        cmd.insert(e, Price, { of: -i });
        if (i % 2) cmd.remove(e, Price);
        if (i % 3 === 0) cmd.insert(e, Needs, { n: i });
        if (i % 5 === 0) cmd.insert(e, Text, { s: "t" });
        if (i % 100 === 0) cmd.insert(e, Under, { n: i });
      }
      cmd.remove(a, Price);
      cmd.remove(b, ChildOf);
      cmd.insert(b, ChildOf, { parent });
    },
    [Needs, Under],
  );
  expect(said.map((es) => es.length)).toEqual([4 + 400 + 67, 201, 80, 0]);
  expect(all.length).toBe(405);
});

test("more Archetypes than a World has room for throw each time", async () => {
  const memory = pageMemory();
  const { createWorld } = await import("./world.ts");
  const { createRegistryBuilder } = await import("./registry.ts");
  const { ComponentKind } = await import("./component.ts");
  const { ARCHETYPES } = await import("./kernels.ts");
  const tags = Array.from({ length: 17 }, (_, i) => defineTag(`core.T${i}`));
  const builder = createRegistryBuilder();
  for (const c of tags) builder.add("core", ComponentKind, c);
  const w = createWorld(builder.build(), { memory, chunkRows: 1, pageBytes: 65536 });
  const of = (n: number) => tags.filter((_, i) => n & (1 << i)).map((t) => [t] as const);
  for (let n = 0; n < ARCHETYPES; n++) w.despawn(w.spawn(...(of(n) as never[])));
  for (let k = 0; k < 2; k++) {
    expect(() => w.spawn(...(of(ARCHETYPES) as never[]))).toThrow("at most");
  }
  expect(w.archetypes.length).toBe(ARCHETYPES);
});
