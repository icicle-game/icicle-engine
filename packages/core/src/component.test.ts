import type { Optional } from "@icicle-engine/types";
import { expect, expectTypeOf, test } from "vitest";
import {
  array,
  ComponentKind,
  type ComponentValue,
  defineComponent,
  defineObjectComponent,
  defineTag,
  type Entity,
  entity,
  enumOf,
  type Field,
  f32,
  fixedString,
  i32,
  jsonSchema,
  mat2x2f,
  mat3x4f,
  mat4x3f,
  type Tuple,
  u32,
  vec2f,
  vec3f,
  vec4f,
} from "./component.ts";
import { AppBuildError, createRegistryBuilder } from "./registry.ts";
import { Transform } from "./transform.ts";

test("a vec3 field starts on a 16-byte boundary and rounds the element up to 16 bytes", () => {
  const Light = defineComponent("game.Light", { intensity: f32, color: vec3f });
  expect(Light.layout).toEqual({ size: 32, align: 16, offsets: { intensity: 0, color: 16 } });
});

test("a matCxR field stores C columns, each padded like a vecR", () => {
  // mat3x4f: 3 × vec4 = 48 bytes; mat4x3f: 4 × vec3 padded to 16 = 64; mat2x2f: 2 × vec2 = 16.
  const M = defineComponent("game.M", { a: mat3x4f, b: mat4x3f, c: mat2x2f, d: f32 });
  expect(M.layout).toEqual({ size: 144, align: 16, offsets: { a: 0, b: 48, c: 112, d: 128 } });
});

test("arrays stride by their padded element; entity is two u32 like a vec2u; enum is one u32", () => {
  const Path = defineComponent("game.Path", {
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

test("a Component's JSON Schema describes each field, marks Entity fields and carries its version in x-icicle", () => {
  const Path = defineComponent(
    "game.Path",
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
    { version: 3, derived: true },
  );
  expect(jsonSchema(Path)).toMatchInlineSnapshot(`
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "additionalProperties": false,
      "properties": {
        "count": {
          "default": 0,
          "maximum": 4294967295,
          "minimum": 0,
          "type": "integer",
        },
        "dir": {
          "default": [
            0,
            0,
          ],
          "items": {
            "type": "number",
          },
          "maxItems": 2,
          "minItems": 2,
          "type": "array",
        },
        "ids": {
          "default": [
            0,
            0,
          ],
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
          "default": "idle",
          "enum": [
            "idle",
            "run",
          ],
        },
        "offset": {
          "default": 0,
          "maximum": 2147483647,
          "minimum": -2147483648,
          "type": "integer",
        },
        "speed": {
          "default": 0,
          "type": "number",
        },
        "target": {
          "default": 0,
          "maximum": 9007199254740991,
          "minimum": 0,
          "type": "integer",
          "x-icicle": {
            "entity": true,
          },
        },
        "xform": {
          "default": [
            0,
            0,
            0,
            0,
          ],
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
        "requires": [],
        "tag": false,
        "version": 3,
      },
    }
  `);
});

test("a field with a default reads all-zero words as that default and keeps every other value", () => {
  const scale = f32.default(1);
  const mask = u32.default(2 ** 32 - 1);
  const size = vec2f.default([0.5, 0.5]);
  const bytes = new ArrayBuffer(16);
  const words = {
    f32: new Float32Array(bytes),
    u32: new Uint32Array(bytes),
    i32: new Int32Array(bytes),
  };
  expect([scale.read(words, 0), mask.read(words, 1), size.read(words, 2)]).toEqual([
    1,
    2 ** 32 - 1,
    [0.5, 0.5],
  ]);
  scale.write(words, 0, 0);
  mask.write(words, 1, 6);
  size.write(words, 2, [0, -2]);
  expect([scale.read(words, 0), mask.read(words, 1), size.read(words, 2)]).toEqual([0, 6, [0, -2]]);
  scale.write(words, 0, 1);
  mask.write(words, 1, 2 ** 32 - 1);
  size.write(words, 2, [0.5, 0.5]);
  expect([...words.u32]).toEqual([0, 0, 0, 0]);
  expect(size.json).toEqual({ ...vec2f.json, default: [0.5, 0.5] });
});

test("readInto decodes numeric, vector, matrix and scalar-array fields directly into a Float32Array", () => {
  const bytes = new ArrayBuffer(128);
  const words = {
    f32: new Float32Array(bytes),
    u32: new Uint32Array(bytes),
    i32: new Int32Array(bytes),
  };
  const out = new Float32Array(20).fill(-99);

  f32.write(words, 0, 1.5);
  i32.write(words, 1, -7);
  u32.write(words, 2, 42);
  vec3f.write(words, 4, [2, -3, 4.25]);
  // mat4x3f has 4 columns of 3 f32 padded to 4 words each (16 words total, 12 values).
  const m = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12] as const;
  mat4x3f.write(words, 8, [...m]);
  const arr = array(f32, 3);
  arr.write(words, 24, [0.25, 0.5, 0.75]);

  f32.readInto?.(words, 0, out, 1);
  i32.readInto?.(words, 1, out, 2);
  u32.readInto?.(words, 2, out, 3);
  vec3f.readInto?.(words, 4, out, 4);
  mat4x3f.readInto?.(words, 8, out, 7);
  expect(out[0]).toBe(-99);
  expect(out[19]).toBe(-99);
  expect([...out.subarray(1, 19)]).toEqual([1.5, -7, 42, 2, -3, 4.25, ...m]);

  const arrOut = new Float32Array(5).fill(-1);
  arr.readInto?.(words, 24, arrOut, 1);
  expect([...arrOut]).toEqual([-1, 0.25, 0.5, 0.75, -1]);

  expect(entity.readInto).toBeUndefined();
  expect(enumOf("a", "b").readInto).toBeUndefined();
  expect(fixedString(8).readInto).toBeUndefined();
});

test("readInto applies field defaults on all-zero words, preserves 0 and -0, and survives modifier chains", () => {
  const rotation = vec4f.default([0, 0, 0, 1]).animatable("rotation");
  const scale = vec3f
    .default([1, 1, 1])
    .bounds({ min: -10 })
    .slider({ min: 0, max: 5 })
    .animatable();
  const scalar = f32.default(2.5);
  const bytes = new ArrayBuffer(32);
  const words = {
    f32: new Float32Array(bytes),
    u32: new Uint32Array(bytes),
    i32: new Int32Array(bytes),
  };
  const out = new Float32Array(10).fill(-5);

  rotation.readInto?.(words, 0, out, 1);
  scale.readInto?.(words, 4, out, 5);
  scalar.readInto?.(words, 7, out, 8);
  expect([...out]).toEqual([-5, 0, 0, 0, 1, 1, 1, 1, 2.5, -5]);

  rotation.write(words, 0, [0, 0, 0, 0]);
  scale.write(words, 4, [0, -0, 1.5]);
  scalar.write(words, 7, 0);
  rotation.readInto?.(words, 0, out, 1);
  scale.readInto?.(words, 4, out, 5);
  scalar.readInto?.(words, 7, out, 8);
  expect([...out.subarray(1, 9)]).toEqual([0, 0, 0, 0, 0, -0, 1.5, 0]);
  expect(Object.is(out[5], 0)).toBe(true);
  expect(Object.is(out[6], -0)).toBe(true);
});

test("bounds and slider mark a scalar's JSON Schema, and each item's of a vector or fixed-length array", () => {
  expect(f32.bounds({ min: 0, max: 1 }).json).toEqual({ type: "number", minimum: 0, maximum: 1 });
  expect(f32.bounds({ min: 0 }).json).toEqual({ type: "number", minimum: 0 });
  expect(f32.slider({ min: 0, max: 1, step: 0.5 }).json).toEqual({
    type: "number",
    "x-icicle": { slider: { min: 0, max: 1, step: 0.5 } },
  });

  const weights = array(f32, 4).bounds({ min: 0, max: 1 }).slider({ min: 0, max: 1 }).animatable();
  expect(weights.json).toEqual({
    type: "array",
    items: { type: "number", minimum: 0, maximum: 1, "x-icicle": { slider: { min: 0, max: 1 } } },
    minItems: 4,
    maxItems: 4,
    "x-icicle": { animatable: true },
  });
  expect(weights.of?.json).toEqual(weights.json.items);

  const extents = vec3f.default([0.5, 0.5, 0.5]).bounds({ min: 0 });
  expect(extents.json).toMatchObject({ default: [0.5, 0.5, 0.5], items: { minimum: 0 } });
  expect(extents.json).not.toHaveProperty("minimum");
  // The hints change no storage: all-zero words still read as the default.
  expect(
    extents.read({ f32: new Float32Array(4), u32: new Uint32Array(4), i32: new Int32Array(4) }, 0),
  ).toEqual([0.5, 0.5, 0.5]);
});

test("unit marks a field's JSON Schema with its unit symbol, kept beside its other Field Hints", () => {
  expect(f32.unit("s").json).toEqual({ type: "number", "x-icicle": { unit: "s" } });
  expect(vec3f.animatable().unit("m").json["x-icicle"]).toEqual({ animatable: true, unit: "m" });
});

test("the Transform's translation is in meters", () => {
  expect(jsonSchema(Transform).properties).toMatchObject({
    translation: { "x-icicle": { unit: "m" } },
  });
});

test("label gives a field the display name an editor shows as the JSON Schema title", () => {
  expect(f32.label("Speed").json).toEqual({ type: "number", title: "Speed" });
  expect(jsonSchema(Transform).properties).toMatchObject({ translation: { title: "Position" } });
});

test("Field Hints nest with default and animatable in any order without losing x-icicle keys", () => {
  const friction = f32.default(0.2).slider({ min: 0, max: 1 }).bounds({ min: 0 }).animatable();
  expect(friction.json).toEqual({
    type: "number",
    default: 0.2,
    minimum: 0,
    "x-icicle": { slider: { min: 0, max: 1 }, animatable: true },
  });
  const tint = vec4f.default([1, 1, 1, 1]).animatable().color({ premultiplied: true });
  expect(tint.json["x-icicle"]).toEqual({
    animatable: true,
    color: { space: "linear", premultiplied: true },
  });
  expect(tint.animate).toBe("value");
});

test("color marks an RGB or RGBA field, linear and straight unless told otherwise; anything else is a RangeError", () => {
  expect(vec3f.color().json["x-icicle"]).toEqual({
    color: { space: "linear", premultiplied: false },
  });
  expect(vec4f.color({ space: "srgb" }).json["x-icicle"]).toEqual({
    color: { space: "srgb", premultiplied: false },
  });
  expect(() => (f32 as unknown as Field<Tuple<number, 3>>).color()).toThrow(RangeError);
  expect(() => (vec2f as unknown as Field<Tuple<number, 3>>).color()).toThrow(RangeError);
  expect(() => (array(u32, 3) as unknown as Field<Tuple<number, 3>>).color()).toThrow(RangeError);
});

test("a fixed-length string holds up to its byte count of UTF-8, zero-padded, and says so in its JSON Schema", () => {
  const Label = defineComponent("game.Label", { flag: u32, text: fixedString(8) });
  expect(Label.layout).toEqual({ size: 12, align: 4, offsets: { flag: 0, text: 4 } });
  expectTypeOf<ComponentValue<typeof Label>["text"]>().toEqualTypeOf<string>();
  const bytes = new ArrayBuffer(8);
  const words = {
    f32: new Float32Array(bytes),
    u32: new Uint32Array(bytes),
    i32: new Int32Array(bytes),
  };
  const { text } = Label.fields;
  expect(text.read(words, 0)).toBe("");
  text.write(words, 0, "héllo");
  expect(text.read(words, 0)).toBe("héllo");
  text.write(words, 0, "12345678");
  expect(text.read(words, 0)).toBe("12345678");
  expect(() => text.write(words, 0, "1234567é")).toThrow(RangeError);
  expect(jsonSchema(Label).properties).toMatchObject({
    text: { type: "string", maxLength: 8, "x-icicle": { maxBytes: 8 }, default: "" },
  });
});

test("a Tag has no column and its JSON Schema is the empty object", () => {
  const Player = defineTag("game.Player");
  expect(Player.layout.size).toBe(0);
  expect(jsonSchema(Player)).toMatchObject({
    properties: {},
    additionalProperties: false,
    "x-icicle": { version: 1, tag: true, object: false, derived: false },
  });
});

test("an Object Component carries optional typed hooks that save its value as JSON and load it back", () => {
  const Brain = defineObjectComponent<Map<string, number>>("game.Brain", {
    version: 2,
    serialize: {
      save: (brain) => Object.fromEntries(brain),
      load: (json) => new Map(Object.entries(json as Record<string, number>)),
    },
  });
  const saved = Brain.serialize?.save(new Map([["fear", 3]]));
  expect(saved).toEqual({ fear: 3 });
  expectTypeOf(Brain.serialize?.load(saved ?? null)).toEqualTypeOf<Optional<Map<string, number>>>();
  expect(defineObjectComponent("game.Opaque").serialize).toBeUndefined();
  expect(jsonSchema(Brain)).toEqual({
    $schema: "https://json-schema.org/draft/2020-12/schema",
    title: "game.Brain",
    "x-icicle": { version: 2, tag: false, object: true, derived: false, requires: [] },
  });
});

test("Components register through the Registry; a reused name or an invalid version fails the build", () => {
  const builder = createRegistryBuilder();
  const Velocity = defineComponent("game.Velocity", { x: f32 });
  builder.add("game", ComponentKind, Velocity);
  builder.add("game", ComponentKind, defineTag("game.Velocity"));
  builder.add("game", ComponentKind, defineObjectComponent("game.Brain", { version: 0 }));
  builder.add("game", ComponentKind, defineComponent("game.Half", {}, { version: 1.5 }));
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
            'icicle.component "game.Brain" (Plugin "game") is invalid: its version must be a positive integer, not 0.',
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
  const Path = defineComponent("game.Path", {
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
  const Max = defineComponent("game.Max", { max: f32 });
  const Health = defineComponent(
    "game.Health",
    { hp: f32 },
    {
      version: 2,
      requires: [Max],
      track: true,
      migrate: { 1: (v1: { life: number }) => ({ hp: v1.life }) },
    },
  );
  expect([Health.requires, Health.track, Health.migrate[1]?.({ life: 3 } as never)]).toEqual([
    [Max],
    true,
    { hp: 3 },
  ]);
  for (const c of [Max, defineTag("game.Player"), defineObjectComponent("game.Brain")]) {
    expect([c.requires, c.track, c.migrate]).toEqual([[], false, {}]);
  }
});
