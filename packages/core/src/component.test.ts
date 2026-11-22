import { expect, expectTypeOf, test } from "vitest";
import {
  array,
  type ComponentValue,
  component,
  type Entity,
  entity,
  enumOf,
  f32,
  mat2x2f,
  mat3x4f,
  mat4x3f,
  u32,
  vec3f,
} from "./component.ts";

test("a vec3 field starts on a 16-byte boundary and rounds the element up to 16 bytes", () => {
  const Light = component("game.Light", 1, { intensity: f32, color: vec3f });
  expect(Light.layout).toEqual({ size: 32, align: 16, offsets: { intensity: 0, color: 16 } });
});

test("a matCxR field stores C columns, each padded like a vecR", () => {
  // mat3x4f: 3 × vec4 = 48 bytes; mat4x3f: 4 × vec3 padded to 16 = 64; mat2x2f: 2 × vec2 = 16.
  const M = component("game.M", 1, { a: mat3x4f, b: mat4x3f, c: mat2x2f, d: f32 });
  expect(M.layout).toEqual({ size: 144, align: 16, offsets: { a: 0, b: 48, c: 112, d: 128 } });
});

test("arrays stride by their padded element; entity is two u32 like a vec2u; enum is one u32", () => {
  const Path = component("game.Path", 1, {
    ids: array(u32, 3), // 12 bytes
    points: array(vec3f, 2), // vec3 elements stride 16
    target: entity,
    mode: enumOf("idle", "run"),
  });
  expect(Path.layout).toEqual({
    size: 64,
    align: 16,
    offsets: { ids: 0, points: 16, target: 48, mode: 56 },
  });
});

test("the value type of a Component is inferred from its schema", () => {
  const Path = component("game.Path", 1, {
    speed: f32,
    ids: array(u32, 2),
    points: array(vec3f, 2),
    xform: mat2x2f,
    target: entity,
    mode: enumOf("idle", "run"),
  });
  type V3 = [number, number, number];
  expectTypeOf<ComponentValue<typeof Path>>().toEqualTypeOf<{
    speed: number;
    ids: [number, number];
    points: [V3, V3];
    xform: [number, number, number, number];
    target: Entity;
    mode: "idle" | "run";
  }>();
});
