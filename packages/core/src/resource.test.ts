import { expect, test } from "vitest";
import { f32, u32, vec2f } from "./component.ts";
import { createRegistryBuilder } from "./registry.ts";
import { defineObjectResource, defineResource, ResourceKind } from "./resource.ts";
import { createWorld } from "./world.ts";

const Score = defineResource("game.Score", { value: u32, scale: f32, at: vec2f });
const Brain = defineObjectResource<{ plan: string }>("game.Brain");

function worldWith() {
  const builder = createRegistryBuilder();
  builder.add("game", ResourceKind, Score);
  builder.add("game", ResourceKind, Brain);
  return createWorld(builder.build());
}

test("a registered Resource exists from the start with zeroed fields", () => {
  const world = worldWith();
  expect(world.resource(Score)).toEqual({ value: 0, scale: 0, at: [0, 0] });
});

test("inserting a Resource sets its fields, omitted ones to zero, and reads back a copy", () => {
  const world = worldWith();
  world.insertResource(Score, { value: 3, scale: 0.5, at: [1, 2] });
  world.insertResource(Score, { value: 4 });
  const read = world.resource(Score);
  expect(read).toEqual({ value: 4, scale: 0, at: [0, 0] });
  read.value = 99;
  expect(world.resource(Score).value).toBe(4);
});

test("an Object Resource is undefined until inserted, then is the object itself", () => {
  const world = worldWith();
  expect(world.resource(Brain)).toBeUndefined();
  const brain = { plan: "wander" };
  world.insertResource(Brain, brain);
  expect(world.resource(Brain)).toBe(brain);
});

test("an unregistered Resource is an error", () => {
  const world = worldWith();
  const Other = defineResource("game.Other", { n: u32 });
  expect(() => world.resource(Other)).toThrow('Resource "game.Other" is not registered.');
});

test("Resources are data contracts: they can only be added, with a positive version", () => {
  const builder = createRegistryBuilder();
  builder.add("game", ResourceKind, defineResource("game.Bad", {}, { version: 0 }));
  builder.replace("game", ResourceKind, "game.Bad", defineResource("game.Bad", {}));
  expect(() => builder.build()).toThrow("its version must be a positive integer");
  expect(() => builder.build()).toThrow("cannot replace icicle.resource");
});
