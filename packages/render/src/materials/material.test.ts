import { enumOf, f32, vec4f } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { defineShadingModel, materialJsonSchema, param, texture } from "../index.ts";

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
              "pattern": "^icicle\\.texture:",
              "type": [
                "string",
                "null",
              ],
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
    }
  `);
});
