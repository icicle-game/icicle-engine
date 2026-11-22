import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { ComponentKind, component, type Entity, f32 } from "./component.ts";
import { ChildOf, Hierarchy } from "./hierarchy.ts";
import { removed } from "./message.ts";
import { definePlugin } from "./plugin.ts";
import { Update } from "./schedule.ts";
import { commands, readMessages, type System, system } from "./system.ts";

const Health = component("game.Health", 1, { hp: f32 }, { track: true });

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
  const hierarchy = world.resource(Hierarchy);
  const children = (e: Entity) => hierarchy?.children(e);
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

test("despawning a parent despawns its descendants, with their Lifecycle Messages", async () => {
  const seen: Entity[] = [];
  let target: Entity = -1;
  const app = worldWith(
    system("game.despawn", { cmd: commands() }, ({ cmd }) => {
      cmd.despawn(target);
    }),
    system("game.log", { removed: readMessages(removed(Health)) }, ({ removed }) => {
      for (const { entity } of removed) seen.push(entity);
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
  expect(world.resource(Hierarchy)?.children(root)).toEqual([]);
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
  expect(world.resource(Hierarchy)?.children(child)).toEqual([]);
});
