import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type JsonValue,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { fieldEditor, fieldPatch } from "./field-editor.ts";

// Field schemas as registry.schema returns them.
test("numbers, integers, booleans, enums and strings each get their own editor", () => {
  expect(fieldEditor({ type: "number", default: 0 })).toEqual({ kind: "number", integer: false });
  expect(fieldEditor({ type: "integer", minimum: 0, maximum: 4294967295, default: 0 })).toEqual({
    kind: "number",
    integer: true,
  });
  expect(fieldEditor({ type: "boolean", default: false })).toEqual({ kind: "boolean" });
  expect(fieldEditor({ enum: ["window", "image"], default: "window" })).toEqual({
    kind: "enum",
    options: ["window", "image"],
  });
  const fixedString = { type: "string", maxLength: 64, "x-icicle": { maxBytes: 64 }, default: "" };
  expect(fieldEditor(fixedString)).toEqual({ kind: "string", nullable: false, maxBytes: 64 });
});

test("an Asset field edits a reference to an Asset of the kind its pattern names", () => {
  const texture = { type: ["string", "null"], pattern: "^icicle\\.texture:", default: null };
  expect(fieldEditor(texture)).toEqual({ kind: "asset", assetKind: "icicle.texture" });
});

test("a nullable string without an Asset pattern stays a string", () => {
  expect(fieldEditor({ type: ["string", "null"], default: null })).toEqual({
    kind: "string",
    nullable: true,
  });
});

test("an Entity field is picked by Scene Id, not edited as an integer", () => {
  const entity = {
    type: "integer",
    minimum: 0,
    maximum: Number.MAX_SAFE_INTEGER,
    "x-icicle": { entity: true },
  };
  expect(fieldEditor({ ...entity, default: 0 })).toEqual({ kind: "entity" });
  expect(fieldEditor({ type: "array", items: entity, minItems: 2, maxItems: 2 })).toEqual({
    kind: "array",
    length: 2,
    items: { kind: "entity" },
  });
});

test("a fixed-length array edits each item with the item's editor", () => {
  const vec3f = { type: "array", items: { type: "number" }, minItems: 3, maxItems: 3 };
  expect(fieldEditor(vec3f)).toEqual({
    kind: "array",
    length: 3,
    items: { kind: "number", integer: false },
  });
  expect(fieldEditor({ type: "array", items: vec3f, minItems: 2, maxItems: 2 })).toMatchObject({
    kind: "array",
    length: 2,
    items: { kind: "array", length: 3 },
  });
});

test("a schema without a known shape falls back to read-only JSON", () => {
  expect(fieldEditor({ type: "object" })).toEqual({ kind: "json" });
  expect(fieldEditor({})).toEqual({ kind: "json" });
});

test("edits of different items of one shown array both take effect, though each starts from it", async () => {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { entity } = await client.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
  });
  const shown = [0, 0, 0];
  const write = (translation: JsonValue) =>
    client.call("world.mutate_components", {
      entity,
      components: { "icicle.Transform": { translation: fieldPatch(shown, translation) } },
    });

  await write([3, 0, 0]);
  await write([0, 4, 0]);

  expect(await client.call("world.get_components", { entity })).toMatchObject({
    components: { "icicle.Transform": { translation: [3, 4, 0] } },
  });
});

test("a field patch names only the items that changed, down nested arrays; anything else is written whole", () => {
  expect(
    fieldPatch(
      [
        [1, 2],
        [3, 4],
      ],
      [
        [1, 2],
        [3, 5],
      ],
    ),
  ).toEqual({ 1: { 1: 5 } });
  expect(fieldPatch(1, 2)).toBe(2);
  expect(fieldPatch(null, [1, 2])).toEqual([1, 2]);
});
