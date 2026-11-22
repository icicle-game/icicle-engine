import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AnyComponent,
  ComponentKind,
  component,
  entity,
  enumOf,
  f32,
  objectComponent,
  tag,
  u32,
  vec3f,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { definePlugin } from "./plugin.ts";
import { SceneId, saveScene, worldHash } from "./scene.ts";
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

const Velocity = component("game.Velocity", 1, { v: vec3f });
const Mover = component("game.Mover", 1, { mode: enumOf("walk", "fly") }, { requires: [Velocity] });
const Player = tag("game.Player");

test("a saved Scene lists Entities in ascending order with defaults left out", () => {
  const { world } = appWith(Health, Target, Velocity, Mover, Player);
  world.insertResource(Rng, { state: 7 });
  const player = world.spawn([SceneId, "player"], [Player], [Health, { hp: 0.1, max: 0 }]);
  const sword = world.spawn([Target, { of: player }], [Mover, { mode: "fly" }]);
  world.spawn([SceneId, "camera"], [Velocity, { v: [0, -0, 2] }], [Target, { of: sword }]);
  world.insert(player, ChildOf, { parent: sword });

  const { scene, uncovered } = saveScene(world);
  expect(uncovered).toEqual([]);
  expect(scene).toEqual({
    format: "icicle.scene@1",
    components: {
      "game.Health": 1,
      "game.Mover": 1,
      "game.Player": 1,
      "game.Target": 1,
      "game.Velocity": 1,
      "icicle.ChildOf": 1,
    },
    resourceVersions: { "icicle.FixedTime": 1, "icicle.Rng": 1, "icicle.Time": 1 },
    resources: {
      "icicle.FixedTime": { step: 0.016666668, maxSteps: 4 },
      "icicle.Rng": { state: 7 },
      "icicle.Time": {},
    },
    entities: [
      {
        id: "player",
        components: {
          "game.Health": { hp: 0.1 },
          "game.Player": {},
          "icicle.ChildOf": { parent: "~1" },
        },
      },
      {
        id: "~1",
        components: { "game.Mover": { mode: "fly" }, "game.Target": { of: "player" } },
      },
      {
        id: "camera",
        components: { "game.Target": { of: "~1" }, "game.Velocity": { v: [0, -0, 2] } },
      },
    ],
  });
});
