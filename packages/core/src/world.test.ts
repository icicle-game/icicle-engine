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
