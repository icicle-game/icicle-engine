import type { JsonObject } from "@icicle-engine/core";
import { defaultOf } from "./material-schema.ts";
import type { ShadingModel } from "./shading-model.ts";

/** The engine-defined fixed-function state a Material picks; every Material Pass handles each value. */
export interface RenderState {
  /** `mask` alpha-tests through the Shading Model's `coverage`. */
  readonly alphaMode: "opaque" | "mask";
  /** Stored in the Material's header, so it never splits a Draw Bucket. */
  readonly alphaCutoff: number;
  readonly doubleSided: boolean;
}

const object = (properties: JsonObject): JsonObject => ({
  type: "object",
  properties,
  additionalProperties: false,
});

/** JSON Schema 2020-12 of a Material of this Shading Model, as written in Material and Scene JSON. */
export function materialJsonSchema(model: ShadingModel): JsonObject {
  const params: Record<string, JsonObject> = {};
  for (const [name, field] of Object.entries(model.schema)) {
    params[name] = { ...field.json, default: defaultOf(field) };
  }
  const switches: Record<string, JsonObject> = {};
  for (const name of model.switches) switches[name] = { type: "boolean", default: false };
  const alphaModes = model.functions.includes("coverage") ? ["opaque", "mask"] : ["opaque"];
  const id = `${model.id}@${model.version}`;
  return {
    $schema: "https://json-schema.org/draft/2020-12/schema",
    title: id,
    type: "object",
    properties: {
      shadingModel: { const: id },
      params: object(params),
      renderState: object({
        alphaMode: { enum: alphaModes, default: "opaque" },
        alphaCutoff: { type: "number", minimum: 0, maximum: 1, default: 0.5 },
        doubleSided: { type: "boolean", default: false },
      }),
      switches: object(switches),
    },
    required: ["shadingModel"],
    additionalProperties: false,
  };
}
