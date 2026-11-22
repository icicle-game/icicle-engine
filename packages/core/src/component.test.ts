import { expect, expectTypeOf, test } from "vitest";
import {
  array,
  ComponentKind,
  type ComponentValue,
  component,
  type Entity,
  entity,
  enumOf,
  f32,
  i32,
  jsonSchema,
  mat2x2f,
  mat3x4f,
  mat4x3f,
  objectComponent,
  tag,
  u32,
  vec2f,
  vec3f,
} from "./component.ts";
import { AppBuildError, createRegistryBuilder } from "./registry.ts";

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

test("a Component's JSON Schema describes each field and carries its version in x-icicle", () => {
  const Path = component(
    "game.Path",
    3,
    {
      speed: f32,
      offset: i32,
      count: u32,
      ids: array(u32, 2),
      dir: vec2f,
      xform: mat2x2f,
      target: entity,
      mode: enumOf("idle", "run"),
    },
    { derived: true },
  );
  expect(jsonSchema(Path)).toMatchInlineSnapshot(`
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "additionalProperties": false,
      "properties": {
        "count": {
          "maximum": 4294967295,
          "minimum": 0,
          "type": "integer",
        },
        "dir": {
          "items": {
            "type": "number",
          },
          "maxItems": 2,
          "minItems": 2,
          "type": "array",
        },
        "ids": {
          "items": {
            "maximum": 4294967295,
            "minimum": 0,
            "type": "integer",
          },
          "maxItems": 2,
          "minItems": 2,
          "type": "array",
        },
        "mode": {
          "enum": [
            "idle",
            "run",
          ],
        },
        "offset": {
          "maximum": 2147483647,
          "minimum": -2147483648,
          "type": "integer",
        },
        "speed": {
          "type": "number",
        },
        "target": {
          "maximum": 9007199254740991,
          "minimum": 0,
          "type": "integer",
        },
        "xform": {
          "items": {
            "type": "number",
          },
          "maxItems": 4,
          "minItems": 4,
          "type": "array",
        },
      },
      "title": "game.Path",
      "type": "object",
      "x-icicle": {
        "derived": true,
        "object": false,
        "tag": false,
        "version": 3,
      },
    }
  `);
});

test("a Tag has no column and its JSON Schema is the empty object", () => {
  const Player = tag("game.Player");
  expect(Player.layout.size).toBe(0);
  expect(jsonSchema(Player)).toMatchObject({
    properties: {},
    additionalProperties: false,
    "x-icicle": { version: 1, tag: true, object: false, derived: false },
  });
});

test("an Object Component carries optional typed hooks that save its value as JSON and load it back", () => {
  const Brain = objectComponent<Map<string, number>>("game.Brain", 2, {
    serialize: {
      save: (brain) => Object.fromEntries(brain),
      load: (json) => new Map(Object.entries(json as Record<string, number>)),
    },
  });
  const saved = Brain.serialize?.save(new Map([["fear", 3]]));
  expect(saved).toEqual({ fear: 3 });
  expectTypeOf(Brain.serialize?.load(saved ?? null)).toEqualTypeOf<
    Map<string, number> | undefined
  >();
  expect(objectComponent("game.Opaque", 1).serialize).toBeUndefined();
  expect(jsonSchema(Brain)).toEqual({
    $schema: "https://json-schema.org/draft/2020-12/schema",
    title: "game.Brain",
    "x-icicle": { version: 2, tag: false, object: true, derived: false },
  });
});

test("Components register through the Registry; a reused name or a missing version fails the build", () => {
  const builder = createRegistryBuilder();
  const Velocity = component("game.Velocity", 1, { x: f32 });
  builder.add("game", ComponentKind, Velocity);
  builder.add("game", ComponentKind, tag("game.Velocity"));
  builder.add("game", ComponentKind, objectComponent("game.Brain", undefined as unknown as number));
  builder.add("game", ComponentKind, component("game.Half", 1.5, {}));
  expect(() => builder.build()).toThrow(
    expect.objectContaining({
      constructor: AppBuildError,
      issues: [
        expect.objectContaining({
          code: "registry/duplicate-id",
          kind: "icicle.component",
          id: "game.Velocity",
        }),
        expect.objectContaining({
          code: "registry/invalid-entry",
          id: "game.Brain",
          message:
            'icicle.component "game.Brain" (Plugin "game") is invalid: its version must be a positive integer, not undefined.',
        }),
        expect.objectContaining({ code: "registry/invalid-entry", id: "game.Half" }),
      ],
    }),
  );

  const valid = createRegistryBuilder();
  valid.add("game", ComponentKind, Velocity);
  expect(
    valid
      .build()
      .entries(ComponentKind)
      .map((e) => e.value),
  ).toEqual([Velocity]);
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

test("a Component declares its Required Components, Lifecycle tracking and Migrations; all default to none", () => {
  const Max = component("game.Max", 1, { max: f32 });
  const Health = component(
    "game.Health",
    2,
    { hp: f32 },
    { requires: [Max], track: true, migrate: { 1: (v1: { life: number }) => ({ hp: v1.life }) } },
  );
  expect([Health.requires, Health.track, Health.migrate[1]?.({ life: 3 } as never)]).toEqual([
    [Max],
    true,
    { hp: 3 },
  ]);
  for (const c of [Max, tag("game.Player"), objectComponent("game.Brain", 1)]) {
    expect([c.requires, c.track, c.migrate]).toEqual([[], false, {}]);
  }
});
