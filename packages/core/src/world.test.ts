import { expect, test } from "vitest";
import {
  type AnyComponent,
  array,
  ComponentKind,
  component,
  entity,
  enumOf,
  f32,
  i32,
  mat2x2f,
  objectComponent,
  tag,
  u32,
  vec3f,
} from "./component.ts";
import { createRegistryBuilder } from "./registry.ts";
import { createWorld } from "./world.ts";

function registryOf(...components: AnyComponent[]) {
  const builder = createRegistryBuilder();
  for (const c of components) builder.add("game", ComponentKind, c);
  return builder.build();
}

const Path = component("game.Path", 1, {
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
  const value = {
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
  } as const;
  const e = world.spawn([Path, value]);
  expect(world.get(e, Path)).toEqual(value);
});

const Velocity = component("game.Velocity", 1, { v: vec3f });
const Player = tag("game.Player");
const Brain = objectComponent<{ mood: string }>("game.Brain", 1);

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
