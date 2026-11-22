import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AnyComponent,
  ComponentKind,
  component,
  entity,
  f32,
  objectComponent,
  u32,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { definePlugin } from "./plugin.ts";
import { worldHash } from "./scene.ts";
import { Rng } from "./time.ts";

const Health = component("game.Health", 1, { hp: f32, max: u32 });
const Target = component("game.Target", 1, { of: entity });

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

test("the World Hash covers ChildOf and state Resources but not derived data", () => {
  const Cache = component("game.Cache", 1, { v: f32 }, { derived: true });
  const Brain = objectComponent<{ mood: string }>("game.Brain", 1);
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
