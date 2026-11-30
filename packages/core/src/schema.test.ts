import { expect, test } from "vitest";
import { type SchemaValue, schema } from "./schema.ts";

const Spawn = schema.object({
  name: schema.string(),
  count: schema.optional(schema.integer()),
  visible: schema.boolean(),
  mode: schema.enum("replace", "additive"),
  format: schema.literal("icicle.run@1"),
  entity: schema.union(schema.integer(), schema.string()),
  tags: schema.array(schema.object({ id: schema.string(), weight: schema.number() })),
});

test("Schemas produce JSON Schema 2020-12", () => {
  expect(Spawn.json).toEqual({
    type: "object",
    properties: {
      name: { type: "string" },
      count: { type: "integer" },
      visible: { type: "boolean" },
      mode: { enum: ["replace", "additive"] },
      format: { const: "icicle.run@1" },
      entity: { anyOf: [{ type: "integer" }, { type: "string" }] },
      tags: {
        type: "array",
        items: {
          type: "object",
          properties: { id: { type: "string" }, weight: { type: "number" } },
          required: ["id", "weight"],
          additionalProperties: false,
        },
      },
    },
    required: ["name", "visible", "mode", "format", "entity", "tags"],
    additionalProperties: false,
  });
});

const valid: SchemaValue<typeof Spawn> = {
  name: "probe",
  visible: true,
  mode: "additive",
  format: "icicle.run@1",
  entity: "probe",
  tags: [{ id: "a", weight: 1 }],
};

test("a value that matches passes the check", () => {
  expect(Spawn.check(valid, "")).toBeUndefined();
  expect(Spawn.check({ ...valid, count: 3, entity: 7 }, "")).toBeUndefined();
});

test.each([
  [{ ...valid, name: 1 }, "name", "must be a string"],
  [{ ...valid, count: 1.5 }, "count", "must be an integer"],
  [{ ...valid, mode: "merge" }, "mode", 'must be one of "replace", "additive"'],
  [{ ...valid, format: "x" }, "format", 'must be "icicle.run@1"'],
  [{ ...valid, entity: true }, "entity", "must match one of: an integer; a string"],
  [{ ...valid, tags: {} }, "tags", "must be an array"],
  [{ ...valid, tags: [{ id: "a", weight: 1 }, { id: "b" }] }, "tags[1].weight", "is required"],
  [{ ...valid, extra: 1 }, "extra", "is not a known property"],
  [{ ...valid, toString: 1 }, "toString", "is not a known property"],
  [JSON.parse('{ "__proto__": {} }'), "__proto__", "is not a known property"],
])("a mismatch names its path: %j", (value, path, message) => {
  expect(Spawn.check(value, "")).toEqual({ path, message });
});

test("a property named like one every object inherits is only there when the value gives it", () => {
  const s = schema.object({
    constructor: schema.string(),
    valueOf: schema.optional(schema.number()),
  });
  expect(s.check({}, "")).toEqual({ path: "constructor", message: "is required" });
  expect(s.check({ constructor: "a" }, "")).toBeUndefined();
});

test("an integer takes a lowest value", () => {
  const limit = schema.integer(1);
  expect(limit.json).toEqual({ type: "integer", minimum: 1 });
  expect(limit.check(1, "limit")).toBeUndefined();
  for (const bad of [0, -1, 1.5, "1"]) {
    expect(limit.check(bad, "limit")).toEqual({
      path: "limit",
      message: "must be an integer >= 1",
    });
  }
});
