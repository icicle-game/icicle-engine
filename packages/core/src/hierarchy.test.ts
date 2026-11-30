import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { ComponentKind, defineComponent, type Entity, f32 } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { added, removed } from "./message.ts";
import { definePlugin } from "./plugin.ts";
import { query, write } from "./query.ts";
import { Update } from "./schedule.ts";
import { commands, defineSystem, hierarchy, readMessages, type System, world } from "./system.ts";
import { Transform, TransformPlugin } from "./transform.ts";

const Health = defineComponent("game.Health", { hp: f32 }, { track: true });

function worldWith(...systems: System[]) {
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Health).addSystems(Update, systems);
    },
  });
  return createApp({ plugins: [game] });
}

test("the Hierarchy lists each parent's children in the order they were attached", () => {
  const { world } = worldWith();
  const { children } = world;
  const p = world.spawn();
  const q = world.spawn();
  const [a, b, c] = [1, 2, 3].map(() => world.spawn([ChildOf, { parent: p }])) as Entity[];
  expect(children(p)).toEqual([a, b, c]);
  world.insert(a as Entity, ChildOf, { parent: q });
  expect(children(p)).toEqual([b, c]);
  expect(children(q)).toEqual([a]);
  world.remove(b as Entity, ChildOf);
  world.despawn(c as Entity);
  expect(children(p)).toEqual([]);
  expect(children(b as Entity)).toEqual([]);
});

test("nextSibling follows children and roots through every move, and none is after the last", () => {
  const { world } = worldWith();
  const p = world.spawn();
  const q = world.spawn();
  const [a, b, c] = [1, 2, 3].map(() => world.spawn([ChildOf, { parent: p }])) as [
    Entity,
    Entity,
    Entity,
  ];
  const chain = (first: Entity): Entity[] => {
    const next = world.nextSibling(first);
    return next === undefined ? [first] : [first, ...chain(next)];
  };
  expect([chain(a), chain(p)]).toEqual([
    [a, b, c],
    [p, q],
  ]);
  world.reorder(a);
  world.insert(q, ChildOf, { parent: p });
  world.remove(b, ChildOf);
  expect([chain(c), chain(p)]).toEqual([
    [c, a, q],
    [p, b],
  ]);
  world.despawn(a);
  // The index is used again, under another generation.
  const d = world.spawn([ChildOf, { parent: p }]);
  expect(chain(c)).toEqual([c, q, d]);
  expect(() => world.nextSibling(a)).toThrow(`Entity ${a} is not alive.`);
});

test("an Entity that is not alive has no children, even when its index is a parent again", async () => {
  const app = createApp({ plugins: [TransformPlugin] });
  await app.start();
  const { world } = app;
  const gone = world.spawn();
  world.despawn(gone);
  let parent = world.spawn();
  // Freed indices come back first in, first out.
  while (parent % 2 ** 32 !== gone) parent = world.spawn();
  world.spawn([ChildOf, { parent }]);
  const seen: unknown[] = [];
  expect(world.hasChildren(parent)).toBe(true);
  for (const e of [gone, parent + 2 ** 32, parent + 0.5, -parent, Number.NaN, 2 ** 31, 2 ** 53]) {
    expect(world.hasChildren(e)).toBe(false);
    world.forEachChild(e, (child) => {
      seen.push(child);
    });
  }
  expect(seen).toEqual([]);
});

test("hasChildren and forEachChild report parenthood and visit children in sibling order without copying", async () => {
  const visited: Entity[] = [];
  const flags: boolean[] = [];
  let root!: Entity;
  let leaf!: Entity;
  let gone!: Entity;
  const app = worldWith(
    defineSystem({
      id: "game.inspect",
      params: { h: hierarchy() },
      run({ h }) {
        flags.push(h.hasChildren(root), h.hasChildren(leaf), h.hasChildren(gone));
        h.forEachChild(root, (child) => void visited.push(child));
      },
    }),
  );
  await app.start();
  const { world } = app;
  root = world.spawn();
  const a = world.spawn([ChildOf, { parent: root }]);
  const b = world.spawn([ChildOf, { parent: root }]);
  leaf = world.spawn();
  gone = world.spawn();
  world.despawn(gone);

  app.step(0);

  expect(flags).toEqual([true, false, false]);
  expect(visited).toEqual([a, b]);
  expect(world.hasChildren(root)).toBe(true);
  expect(world.hasChildren(leaf)).toBe(false);
  expect(world.hasChildren(gone)).toBe(false);
  const direct: Entity[] = [];
  world.forEachChild(root, (child) => void direct.push(child));
  expect(direct).toEqual([a, b]);
});

test("roots keep the order they were spawned in, and reorder moves an Entity among its siblings", () => {
  const { world } = worldWith();
  const [a, b, c] = [0, 1, 2].map(() => world.spawn()) as [Entity, Entity, Entity];
  expect(world.roots()).toEqual([a, b, c]);
  world.reorder(c, a);
  expect(world.roots()).toEqual([c, a, b]);
  world.despawn(a);
  expect(world.roots()).toEqual([c, b]);
  world.reorder(c);
  expect(world.roots()).toEqual([b, c]);

  const [x, y, z] = [0, 1, 2].map(() => world.spawn([ChildOf, { parent: b }])) as Entity[];
  world.reorder(z as Entity, x);
  expect(world.children(b)).toEqual([z, x, y]);
  expect(world.roots()).toEqual([b, c]);
  expect(() => world.reorder(x as Entity, c)).toThrow(
    `Entity ${c} is not a sibling of Entity ${x}, so it cannot go before it.`,
  );
  expect(() => world.reorder(c, x)).toThrow(
    `Entity ${x} is not a sibling of Entity ${c}, so it cannot go before it.`,
  );
  expect(() => world.reorder(x as Entity, x)).toThrow();
  expect(world.children(b)).toEqual([z, x, y]);
});

test("ChildOf naming the same parent keeps the place; another parent or none puts it last there", () => {
  const { world } = worldWith();
  const [p, q] = [world.spawn(), world.spawn()];
  const [a, b, c] = [0, 1, 2].map(() => world.spawn([ChildOf, { parent: p }])) as [
    Entity,
    Entity,
    Entity,
  ];
  world.insert(a, ChildOf, { parent: p });
  expect(world.children(p)).toEqual([a, b, c]);
  const d = world.spawn([ChildOf, { parent: q }]);
  world.insert(a, ChildOf, { parent: q });
  expect(world.children(q)).toEqual([d, a]);
  world.remove(b, ChildOf);
  expect(world.children(p)).toEqual([c]);
  expect(world.roots()).toEqual([p, q, b]);
  world.insert(b, ChildOf, { parent: p });
  expect(world.roots()).toEqual([p, q]);
  expect(world.children(p)).toEqual([c, b]);
});

test("despawning a parent despawns its descendants, with their Lifecycle Messages", async () => {
  const seen: Entity[] = [];
  let target: Entity = -1;
  const app = worldWith(
    defineSystem({
      id: "game.despawn",
      params: { cmd: commands() },
      run: ({ cmd }) => {
        cmd.despawn(target);
      },
    }),
    defineSystem({
      id: "game.log",
      params: { removed: readMessages(removed(Health)) },
      run: ({ removed }) => {
        for (const { entity } of removed) seen.push(entity);
      },
    }),
  );
  const { world } = app;
  const root = world.spawn([Health]);
  const child = world.spawn([Health], [ChildOf, { parent: root }]);
  const grandchild = world.spawn([Health], [ChildOf, { parent: child }]);
  const sibling = world.spawn([Health], [ChildOf, { parent: root }]);
  const other = world.spawn([Health]);
  target = root;
  await app.start();
  app.step(0);
  app.step(0);
  expect([root, child, grandchild, sibling].map(world.alive)).toEqual([false, false, false, false]);
  expect(world.alive(other)).toBe(true);
  expect(seen).toEqual([root, child, sibling, grandchild]);
  expect(world.children(root)).toEqual([]);
});

test("attaching to a parent that is gone despawns the child; attaching to a descendant throws", () => {
  const { world } = worldWith();
  const gone = world.spawn();
  world.despawn(gone);
  expect(world.alive(world.spawn([ChildOf, { parent: gone }]))).toBe(false);
  const root = world.spawn();
  const child = world.spawn([ChildOf, { parent: root }]);
  expect(() => world.insert(root, ChildOf, { parent: child })).toThrow(
    `Entity ${root} cannot be a child of ${child}, which is itself or its descendant.`,
  );
  expect(() => world.insert(root, ChildOf, { parent: root })).toThrow();
  expect(world.children(child)).toEqual([]);
});

test("attaching, reparenting, despawning a middle child and despawning a subtree keep children in attach order and write Lifecycle Messages breadth first", async () => {
  const seen: string[] = [];
  const app = worldWith(
    defineSystem({
      id: "game.log",
      params: { added: readMessages(added(Health)), removed: readMessages(removed(Health)) },
      run: ({ added, removed }) => {
        for (const { entity } of added) seen.push(`+${entity}`);
        for (const { entity } of removed) seen.push(`-${entity}`);
      },
    }),
  );
  const { world } = app;
  const { children } = world;
  const p = world.spawn([Health]);
  const q = world.spawn([Health]);
  const [a, b, c, d] = [0, 1, 2, 3].map(() => world.spawn([Health], [ChildOf, { parent: p }])) as [
    Entity,
    Entity,
    Entity,
    Entity,
  ];
  const [a1, a2] = [0, 1].map(() => world.spawn([Health], [ChildOf, { parent: a }])) as [
    Entity,
    Entity,
  ];
  world.insert(b, ChildOf, { parent: q });
  world.despawn(c);
  expect(children(p)).toEqual([a, d]);
  expect(children(q)).toEqual([b]);
  world.insert(b, ChildOf, { parent: p });
  const e = world.spawn([Health], [ChildOf, { parent: p }]);
  world.insert(d, ChildOf, { parent: a });
  expect(children(p)).toEqual([a, b, e]);
  expect(children(a)).toEqual([a1, a2, d]);
  world.despawn(p);
  expect([p, a, b, e, a1, a2, d].some(world.alive)).toBe(false);
  // Freed indices come back without the links of the Entities that held them.
  const [r, s, t] = [0, 1, 2].map(() => world.spawn([Health])) as [Entity, Entity, Entity];
  expect([children(r), children(s), children(t)]).toEqual([[], [], []]);
  world.insert(s, ChildOf, { parent: r });
  world.insert(t, ChildOf, { parent: r });
  expect(children(r)).toEqual([s, t]);
  expect(children(q)).toEqual([]);
  await app.start();
  app.step(0);
  expect(seen).toEqual([
    ...[p, q, a, b, c, d, a1, a2, e, r, s, t].map((x) => `+${x}`),
    ...[c, p, a, b, e, a1, a2, d].map((x) => `-${x}`),
  ]);
});

test("a System reading the Hierarchy is not Pinned, reads icicle.Hierarchy, and conflicts with an Exclusive System but not with a Transform writer", async () => {
  const found: Entity[][] = [];
  let parent: Entity = -1;
  const app = createApp({
    plugins: [
      TransformPlugin,
      definePlugin({
        name: "game",
        build(app) {
          app.addSystems(Update, [
            defineSystem({
              id: "game.walk",
              params: { h: hierarchy() },
              run: ({ h }) => {
                found.push([...h.children(parent)]);
              },
            }),
            defineSystem({
              id: "game.move",
              params: { q: query([write(Transform)]) },
              run: () => {},
            }),
            defineSystem({ id: "game.edit", params: { w: world() }, run: () => {} }),
          ]);
        },
      }),
    ],
  });
  parent = app.world.spawn();
  const children = [0, 1].map(() => app.world.spawn([ChildOf, { parent }]));
  await app.start();
  app.step(0);
  expect(found).toEqual([children]);
  const update = app.scheduleReport().schedules.find((s) => s.id === Update);
  expect(update?.systems.find((s) => s.id === "game.walk")).toMatchObject({
    read: ["icicle.Hierarchy"],
    write: [],
    pinned: false,
  });
  expect(update?.conflicts).toEqual([
    ["game.walk", "game.edit"],
    ["game.move", "game.edit"],
  ]);
});
