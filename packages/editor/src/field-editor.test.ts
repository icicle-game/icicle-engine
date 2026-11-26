import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type JsonValue,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import {
  blank,
  fieldEditor,
  fieldPatch,
  MIXED,
  mergePatch,
  mergeShown,
  morePatch,
} from "./field-editor.ts";

// Field schemas as registry.schema returns them.
test("numbers, integers, booleans, enums and strings each get their own editor", () => {
  expect(fieldEditor({ type: "number", default: 0 })).toEqual({ kind: "number", integer: false });
  expect(fieldEditor({ type: "integer", minimum: 0, maximum: 4294967295, default: 0 })).toEqual({
    kind: "number",
    integer: true,
    min: 0,
    max: 4294967295,
  });
  expect(fieldEditor({ type: "boolean", default: false })).toEqual({ kind: "boolean" });
  expect(fieldEditor({ enum: ["window", "image"], default: "window" })).toEqual({
    kind: "enum",
    options: ["window", "image"],
  });
  const fixedString = { type: "string", maxLength: 64, "x-icicle": { maxBytes: 64 }, default: "" };
  expect(fieldEditor(fixedString)).toEqual({ kind: "string", nullable: false, maxBytes: 64 });
});

test("a number field carries its hard range and slider", () => {
  const friction = {
    type: "number",
    minimum: 0,
    default: 0.2,
    "x-icicle": { slider: { min: 0, max: 1 } },
  };
  expect(fieldEditor(friction)).toEqual({
    kind: "number",
    integer: false,
    min: 0,
    slider: { min: 0, max: 1 },
  });
  const weights = {
    type: "array",
    items: {
      type: "number",
      minimum: 0,
      maximum: 1,
      "x-icicle": { slider: { min: 0, max: 1, step: 0.1 } },
    },
    minItems: 2,
    maxItems: 2,
    "x-icicle": { animatable: true },
  };
  expect(fieldEditor(weights)).toEqual({
    kind: "array",
    length: 2,
    items: {
      kind: "number",
      integer: false,
      min: 0,
      max: 1,
      slider: { min: 0, max: 1, step: 0.1 },
    },
  });
});

test("a color field is edited as a color, not as numbers; it starts black and opaque", () => {
  const clearColor = {
    type: "array",
    items: { type: "number" },
    minItems: 4,
    maxItems: 4,
    default: [0, 0, 0, 1],
    "x-icicle": { color: { space: "linear", premultiplied: true } },
  };
  expect(fieldEditor(clearColor)).toEqual({
    kind: "color",
    alpha: true,
    space: "linear",
    premultiplied: true,
  });
  const rgb = { ...clearColor, minItems: 3, maxItems: 3 };
  rgb["x-icicle"] = { color: { space: "srgb", premultiplied: false } };
  const editor = fieldEditor(rgb);
  expect(editor).toEqual({ kind: "color", alpha: false, space: "srgb", premultiplied: false });
  expect(blank(editor)).toEqual([0, 0, 0]);
  expect(blank(fieldEditor(clearColor))).toEqual([0, 0, 0, 1]);
});

test("an Asset field edits a reference to an Asset of the kind its pattern names", () => {
  const texture = { type: ["string", "null"], pattern: "^(icicle\\.texture:|$)", default: null };
  expect(fieldEditor(texture)).toEqual({ kind: "asset", assetKind: "icicle.texture" });
});

test("an object whose properties are Asset references is a table of them, as a glTF's Material remaps", () => {
  const materials = {
    type: "object",
    additionalProperties: { type: "string", pattern: "^(icicle\\.material:|$)" },
  };
  expect(fieldEditor(materials)).toEqual({ kind: "assetMap", assetKind: "icicle.material" });
  expect(fieldEditor({ type: "object", additionalProperties: { type: "number" } })).toEqual({
    kind: "json",
  });
});

// Material params, as render.shading_models returns them.
test("a Material's texture param edits an icicle.texture reference, and its color params a color", () => {
  const baseColorTexture = {
    type: ["string", "null"],
    pattern: "^icicle\\.(texture|image):",
    "x-icicle": { asset: "icicle.texture" },
    default: null,
  };
  expect(fieldEditor(baseColorTexture)).toEqual({ kind: "asset", assetKind: "icicle.texture" });
  const baseColorFactor = {
    type: "array",
    items: { type: "number", minimum: 0, maximum: 1 },
    minItems: 4,
    maxItems: 4,
    "x-icicle": { color: { space: "linear", premultiplied: false } },
    default: [1, 1, 1, 1],
    description: "Linear RGBA.",
  };
  expect(fieldEditor(baseColorFactor)).toEqual({
    kind: "color",
    alpha: true,
    space: "linear",
    premultiplied: false,
  });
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

// Import Settings schemas, as asset.importers returns them.
const numbers = (n: number) => ({
  type: "array",
  items: { type: "number" },
  minItems: n,
  maxItems: n,
});
const slice = {
  type: "object",
  properties: { name: { type: "string" }, rect: numbers(4), anchor: numbers(2) },
  required: ["name", "rect"],
  additionalProperties: false,
};

test("an array of any length adds and removes items, each edited with the item's editor", () => {
  expect(fieldEditor({ type: "array", items: { type: "string" } })).toEqual({
    kind: "array",
    items: { kind: "string", nullable: false },
  });
});

test("an object edits each property with its editor, and may leave out those not required", () => {
  expect(fieldEditor(slice)).toEqual({
    kind: "object",
    fields: {
      name: { kind: "string", nullable: false },
      rect: { kind: "array", length: 4, items: { kind: "number", integer: false } },
      anchor: { kind: "array", length: 2, items: { kind: "number", integer: false } },
    },
    optional: ["anchor"],
  });
});

test("a new item or setting starts blank: zeros, the first option, empty, and only required properties", () => {
  expect(blank(fieldEditor(slice))).toEqual({ name: "", rect: [0, 0, 0, 0] });
  expect(blank(fieldEditor({ type: "array", items: slice }))).toEqual([]);
  expect(blank(fieldEditor({ enum: ["srgb", "linear"] }))).toBe("srgb");
  expect(blank(fieldEditor({ type: "boolean" }))).toBe(false);
  expect(blank(fieldEditor({ type: ["string", "null"], pattern: "^(icicle\\.texture:|$)" }))).toBe(
    null,
  );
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
  // An item added or removed changes the length: the array is written whole.
  expect(fieldPatch([1, 2], [1])).toEqual([1]);
});

test("a field patch names only the properties that changed, and null for one left out", () => {
  const shown = [
    { name: "a", rect: [0, 0, 1, 1] },
    { name: "b", rect: [1, 0, 1, 1], anchor: [0, 0] },
  ];
  const next = [
    { name: "a", rect: [0, 0, 2, 1] },
    { name: "b", rect: [1, 0, 1, 1] },
  ];
  expect(fieldPatch(shown, next)).toEqual({ 0: { rect: { 2: 2 } }, 1: { anchor: null } });
});

test("values merged for display stay where every selected Entity agrees and are mixed where they differ", () => {
  expect(mergeShown([2, 2, 2])).toBe(2);
  expect(mergeShown([2, 3])).toBe(MIXED);
  expect(
    mergeShown([
      [1, 2, 3],
      [1, 5, 3],
    ]),
  ).toEqual([1, MIXED, 3]);
  expect(
    mergeShown([
      { name: "a", rect: [0, 0, 1, 1] },
      { name: "b", rect: [0, 0, 2, 1], anchor: [0, 0] },
    ]),
  ).toEqual({ name: MIXED, rect: [0, 0, MIXED, 1], anchor: MIXED });
  // Of different lengths or kinds: nothing in common to show.
  expect(mergeShown([[1], [1, 2]])).toBe(MIXED);
  expect(mergeShown([null, [1]])).toBe(MIXED);
});

test("a field patch leaves out what is still mixed, writing only what was set", () => {
  expect(fieldPatch([1, MIXED, 3], [4, MIXED, 3])).toEqual({ 0: 4 });
  expect(fieldPatch(MIXED, 4)).toBe(4);
  // A mixed item set to null is set, not left as it was.
  expect(fieldPatch([1, MIXED], [1, null])).toEqual({ 1: null });
  expect(fieldPatch([[1, MIXED]], [[1, null]])).toEqual({ 0: { 1: null } });
  expect(fieldPatch({ a: MIXED, b: [MIXED, 1] }, { a: MIXED, b: [2, 1] })).toEqual({ b: { 0: 2 } });
});

test("a merge patch sets, deletes and patches properties, and patches array items by index", () => {
  const settings = { a: 1, b: { c: 2, d: 3 }, marks: ["x", "y"], gone: true };
  expect(mergePatch(settings, { a: 5, b: { d: null }, marks: { 1: "Y" }, gone: null })).toEqual({
    a: 5,
    b: { c: 2 },
    marks: ["x", "Y"],
  });
  expect(settings).toEqual({ a: 1, b: { c: 2, d: 3 }, marks: ["x", "y"], gone: true });
});

test("a patch made more by another does to the settings what the two do one after the other", () => {
  const settings = { a: 1, b: { c: 2 }, marks: ["x", "y", "z"], gone: true };
  const cases: [JsonValue, JsonValue][] = [
    [{ a: 2 }, { b: { c: 3 } }],
    [{ b: { c: null } }, { b: { e: 1 } }],
    [{ marks: { 0: "X" } }, { marks: { 2: "Z" } }],
    [{ marks: ["p"] }, { marks: { 0: "q" } }],
    [{ gone: null }, { a: null }],
    [{ a: 3 }, { a: 4 }],
  ];
  for (const [first, then] of cases) {
    const both = mergePatch(mergePatch(settings, first), then);
    expect(mergePatch(settings, morePatch(first as never, then as never))).toEqual(both);
  }
});
