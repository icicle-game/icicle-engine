import { enumOf, f32, vec4f } from "@icicle-engine/core";
import { expect, test } from "vitest";
import {
  defineShadingModel,
  MaterialError,
  materialJsonSchema,
  param,
  readMaterial,
  texture,
} from "../index.ts";

const library = { name: "acme_hair", edition: "2026_pre", modules: {} };

const hair = defineShadingModel({
  id: "acme.hair",
  version: 2,
  shader: { library, module: "acme_hair" },
  schema: {
    baseColor: param(vec4f, { default: [1, 1, 1, 1], min: 0, doc: "Linear base color." }),
    baseColorTexture: texture,
    shift: param(f32, { min: -1, max: 1 }),
    highlight: enumOf("single", "double"),
  },
  switches: ["anisotropic"],
  functions: ["coverage"],
});

test("a Material's JSON Schema carries each param's type, default, range and doc", () => {
  expect(materialJsonSchema(hair)).toMatchInlineSnapshot(`
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "additionalProperties": false,
      "properties": {
        "params": {
          "additionalProperties": false,
          "properties": {
            "baseColor": {
              "default": [
                1,
                1,
                1,
                1,
              ],
              "description": "Linear base color.",
              "items": {
                "minimum": 0,
                "type": "number",
              },
              "maxItems": 4,
              "minItems": 4,
              "type": "array",
            },
            "baseColorTexture": {
              "default": null,
              "pattern": "^icicle\\.(texture|image):",
              "type": [
                "string",
                "null",
              ],
              "x-icicle": {
                "asset": "icicle.texture",
              },
            },
            "highlight": {
              "default": "single",
              "enum": [
                "single",
                "double",
              ],
            },
            "shift": {
              "default": 0,
              "maximum": 1,
              "minimum": -1,
              "type": "number",
            },
          },
          "type": "object",
        },
        "renderState": {
          "additionalProperties": false,
          "properties": {
            "additive": {
              "default": false,
              "type": "boolean",
            },
            "alphaCutoff": {
              "default": 0.5,
              "maximum": 1,
              "minimum": 0,
              "type": "number",
            },
            "alphaMode": {
              "default": "opaque",
              "enum": [
                "opaque",
                "mask",
              ],
            },
            "doubleSided": {
              "default": false,
              "type": "boolean",
            },
          },
          "type": "object",
        },
        "shadingModel": {
          "const": "acme.hair@2",
        },
        "switches": {
          "additionalProperties": false,
          "properties": {
            "anisotropic": {
              "default": false,
              "type": "boolean",
            },
          },
          "type": "object",
        },
      },
      "required": [
        "shadingModel",
      ],
      "title": "acme.hair@2",
      "type": "object",
      "x-icicle": {
        "migratesFrom": [],
        "version": 2,
      },
    }
  `);
});

const issuesOf = (json: unknown): unknown => {
  try {
    readMaterial(json, [hair]);
  } catch (error) {
    if (error instanceof MaterialError) return error.issues;
    throw error;
  }
  return [];
};

test("reading Material JSON fills in a default for everything it leaves out", () => {
  const material = readMaterial(
    { shadingModel: "acme.hair@2", params: { shift: 0.2 }, switches: { anisotropic: true } },
    [hair],
  );

  expect(material).toEqual({
    shadingModel: "acme.hair",
    params: { baseColor: [1, 1, 1, 1], baseColorTexture: null, shift: 0.2, highlight: "single" },
    renderState: { alphaMode: "opaque", alphaCutoff: 0.5, doubleSided: false, additive: false },
    switches: { anisotropic: true },
  });
});

test("every invalid field of Material JSON is reported with its path", () => {
  const issues = issuesOf({
    shadingModel: "acme.hair@2",
    params: {
      baseColor: [1, 1, "x", 1],
      shift: 2,
      highlight: "triple",
      baseColorTexture: "rocks.png",
      shine: 1,
    },
    renderState: { alphaMode: "blend" },
    switches: { anisotropic: "yes" },
  });

  expect(issues).toEqual([
    { path: "params.baseColor[2]", message: 'must be a number, got "x"' },
    { path: "params.shift", message: "must be at most 1, got 2" },
    { path: "params.highlight", message: 'must be one of "single", "double", got "triple"' },
    {
      path: "params.baseColorTexture",
      message: 'must match ^icicle\\.(texture|image):, got "rocks.png"',
    },
    {
      path: "params.shine",
      message: "is not a field here; expected one of baseColor, baseColorTexture, shift, highlight",
    },
    { path: "renderState.alphaMode", message: 'must be one of "opaque", "mask", got "blend"' },
    { path: "switches.anisotropic", message: 'must be a boolean, got "yes"' },
  ]);
});

test("a param named __proto__ is not one of the Shading Model's", () => {
  const params = JSON.parse('{ "__proto__": 1 }');
  expect(issuesOf({ shadingModel: "acme.hair@2", params })).toMatchObject([
    { path: "params.__proto__", message: expect.stringContaining("is not a field here") },
  ]);
});

test("the error message lists every issue on its own line", () => {
  expect(() =>
    readMaterial({ shadingModel: "acme.hair@2", params: { baseColor: [1], shift: 2 } }, [hair]),
  ).toThrow("params.baseColor: must have 4 items, got 1\nparams.shift: must be at most 1, got 2");
});

test("Material JSON must name a registered Shading Model at a version it can migrate from", () => {
  expect(issuesOf({ shadingModel: "acme.hiar@2" })).toEqual([
    { path: "shadingModel", message: 'no Shading Model "acme.hiar" is registered' },
  ]);
  expect(issuesOf({ shadingModel: "acme.hair@1" })).toEqual([
    { path: "shadingModel", message: "acme.hair has no params migration from version 1" },
  ]);
  expect(issuesOf({ shadingModel: "acme.hair@3" })).toEqual([
    { path: "shadingModel", message: "acme.hair is at version 2, not 3" },
  ]);
  expect(issuesOf({ shadingModel: "acme.hair" })).toEqual([
    { path: "shadingModel", message: 'must be "<id>@<version>", got "acme.hair"' },
  ]);
});

test("Material JSON of an older version loads through each params migration in turn, which the JSON Schema lists", () => {
  const fur = defineShadingModel({
    shader: hair.shader,
    id: "acme.fur",
    version: 3,
    schema: { tint: param(vec4f, { default: [1, 1, 1, 1] }), density: param(f32, { default: 1 }) },
    migrate: {
      1: (v1: { color?: number[] }) => (v1.color ? { tint: v1.color } : {}),
      2: (v2: object) => ({ ...v2, density: 2 }),
    },
  });

  expect(
    readMaterial({ shadingModel: "acme.fur@1", params: { color: [1, 0, 0, 1] } }, [fur]),
  ).toEqual(
    expect.objectContaining({
      shadingModel: "acme.fur",
      params: { tint: [1, 0, 0, 1], density: 2 },
    }),
  );
  expect(readMaterial({ shadingModel: "acme.fur@2" }, [fur]).params).toEqual({
    tint: [1, 1, 1, 1],
    density: 2,
  });
  expect(readMaterial({ shadingModel: "acme.fur@3" }, [fur]).params).toEqual({
    tint: [1, 1, 1, 1],
    density: 1,
  });
  // The migrated params are checked like current ones.
  expect(() => readMaterial({ shadingModel: "acme.fur@1", params: { color: [1] } }, [fur])).toThrow(
    "params.tint: must have 4 items, got 1",
  );
  expect(materialJsonSchema(fur)["x-icicle"]).toEqual({ version: 3, migratesFrom: [1, 2] });
});

test("a Shading Model without coverage cannot be alpha-tested", () => {
  const flat = defineShadingModel({ ...hair, id: "acme.flat", version: 1, functions: [] });

  expect(() =>
    readMaterial({ shadingModel: "acme.flat@1", renderState: { alphaMode: "mask" } }, [flat]),
  ).toThrow('renderState.alphaMode: must be one of "opaque", got "mask"');
});
