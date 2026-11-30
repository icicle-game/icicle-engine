import type { JsonObject, JsonValue, Optional } from "@icicle-engine/core";
import { defaultOf } from "./material-schema.ts";
import type { ShadingModel } from "./shading-model.ts";

/** The engine-defined fixed-function state a Material picks; every Material Pass handles each value. */
export interface RenderState {
  /** `mask` alpha-tests through the Shading Model's `coverage`. */
  readonly alphaMode: "opaque" | "mask";
  /** Stored in the Material's header, so it never splits a Draw Bucket. */
  readonly alphaCutoff: number;
  readonly doubleSided: boolean;
  /**
   * Adds the color instead of blending it over what is behind, where a pass blends; stored in the
   * Material's header, so it never splits a Draw Bucket.
   */
  readonly additive: boolean;
  /**
   * Marks pixels drawn with this Material as temporally reactive (automatically set when a Material
   * samples an offscreen `icicle.image:*` target).
   */
  readonly reactive?: Optional<boolean>;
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
        additive: { type: "boolean", default: false },
      }),
      switches: object(switches),
    },
    required: ["shadingModel"],
    additionalProperties: false,
    "x-icicle": {
      version: model.version,
      migratesFrom: Object.keys(model.migrate).map(Number),
    },
  };
}

/** Material data: which Shading Model shades it, with what params, Render State and switch values. */
export interface Material {
  readonly shadingModel: string;
  readonly params: Readonly<Record<string, unknown>>;
  readonly renderState: RenderState;
  readonly switches: Readonly<Record<string, boolean>>;
}

export interface MaterialIssue {
  /** Where the bad value is, e.g. `params.baseColor[2]`. */
  readonly path: string;
  readonly message: string;
}

/** Every problem found in one Material, thrown together so all can be fixed in one pass. */
export class MaterialError extends Error {
  readonly issues: readonly MaterialIssue[];
  constructor(issues: readonly MaterialIssue[]) {
    super(issues.map((i) => `${i.path}: ${i.message}`).join("\n"));
    this.name = "MaterialError";
    this.issues = issues;
  }
}

type JsonRecord = Readonly<Record<string, unknown>>;

const isRecord = (value: unknown): value is JsonRecord =>
  typeof value === "object" && value !== null && !Array.isArray(value);

const typeNames: Record<string, string> = {
  number: "a number",
  integer: "an integer",
  boolean: "a boolean",
  string: "a string",
  null: "null",
  array: "an array",
  object: "an object",
};

function isType(type: unknown, value: unknown): boolean {
  if (type === "integer") return Number.isInteger(value);
  if (type === "number") return Number.isFinite(value);
  if (type === "null") return value === null;
  if (type === "array") return Array.isArray(value);
  if (type === "object") return isRecord(value);
  return typeof value === type;
}

const schemaCache = new WeakMap<ShadingModel, JsonObject>();
const patternCache = new Map<string, RegExp>();

function cachedSchema(model: ShadingModel): JsonObject {
  let cached = schemaCache.get(model);
  if (!cached) {
    cached = materialJsonSchema(model);
    schemaCache.set(model, cached);
  }
  return cached;
}

function cachedPattern(pattern: string): RegExp {
  let re = patternCache.get(pattern);
  if (!re) {
    re = new RegExp(pattern);
    patternCache.set(pattern, re);
  }
  return re;
}

// Covers the JSON Schema keywords that Material JSON Schemas use.
function validate(value: unknown, schema: JsonRecord, path: string, issues: MaterialIssue[]): void {
  const fail = (message: string): void => {
    issues.push({ path, message: `${message}, got ${JSON.stringify(value)}` });
  };
  const types = schema.type === undefined ? [] : [schema.type].flat();
  if (types.length > 0 && !types.some((type) => isType(type, value))) {
    fail(`must be ${types.map((type) => typeNames[String(type)]).join(" or ")}`);
    return;
  }
  if (Array.isArray(schema.enum) && !schema.enum.includes(value)) {
    fail(`must be one of ${schema.enum.map((v) => JSON.stringify(v)).join(", ")}`);
    return;
  }
  if (typeof value === "number") {
    if (typeof schema.minimum === "number" && value < schema.minimum) {
      fail(`must be at least ${schema.minimum}`);
    }
    if (typeof schema.maximum === "number" && value > schema.maximum) {
      fail(`must be at most ${schema.maximum}`);
    }
  }
  if (typeof value === "string" && typeof schema.pattern === "string") {
    if (!cachedPattern(schema.pattern).test(value)) fail(`must match ${schema.pattern}`);
  }
  if (Array.isArray(value)) {
    if (value.length !== schema.minItems) {
      issues.push({ path, message: `must have ${schema.minItems} items, got ${value.length}` });
      return;
    }
    value.forEach((item, i) => {
      validate(item, schema.items as JsonRecord, `${path}[${i}]`, issues);
    });
  }
  if (isRecord(value) && isRecord(schema.properties)) {
    const { properties } = schema;
    for (const [key, item] of Object.entries(value)) {
      const at = path ? `${path}.${key}` : key;
      const property = Object.hasOwn(properties, key) ? properties[key] : undefined;
      if (isRecord(property)) validate(item, property, at, issues);
      else {
        const known = Object.keys(properties).join(", ") || "nothing";
        issues.push({ path: at, message: `is not a field here; expected one of ${known}` });
      }
    }
  }
}

/** Validates Material JSON against its Shading Model's Material Schema and fills in every default. */
export function readMaterial(json: unknown, models: Iterable<ShadingModel>): Material {
  const reject = (path: string, message: string): never => {
    throw new MaterialError([{ path, message }]);
  };
  if (!isRecord(json)) return reject("", `must be an object, got ${JSON.stringify(json)}`);
  const ref = json.shadingModel;
  const [, id, version] =
    (typeof ref === "string" && /^(.+)@(\d+)$/.exec(ref)) ||
    reject("shadingModel", `must be "<id>@<version>", got ${JSON.stringify(ref)}`);
  const model =
    Array.from(models).find((m) => m.id === id) ??
    reject("shadingModel", `no Shading Model "${id}" is registered`);
  if (Number(version) > model.version) {
    reject("shadingModel", `${id} is at version ${model.version}, not ${version}`);
  }
  let params = json.params;
  for (let v = Number(version); v < model.version; v++) {
    const migration =
      model.migrate[v] ?? reject("shadingModel", `${id} has no params migration from version ${v}`);
    params = migration((isRecord(params) ? params : {}) as never);
  }
  // Older Material JSON is checked as the current version its migrations made of it.
  const current: Record<string, unknown> = { ...json, shadingModel: `${id}@${model.version}` };
  if (params !== undefined) current.params = params;
  const schema = cachedSchema(model);
  const issues: MaterialIssue[] = [];
  validate(current, schema, "", issues);
  if (issues.length > 0) throw new MaterialError(issues);
  // Every left-out field takes the default its JSON Schema states.
  const filled = (part: string): JsonRecord => {
    const given = isRecord(current[part]) ? current[part] : {};
    const { properties } = (schema.properties as Record<string, JsonRecord>)[part] ?? {};
    const out: Record<string, unknown> = {};
    for (const [key, property] of Object.entries(properties as Record<string, JsonRecord>)) {
      out[key] = key in given ? given[key] : property.default;
    }
    return out;
  };
  return {
    shadingModel: model.id,
    params: filled("params"),
    renderState: filled("renderState") as unknown as RenderState,
    switches: filled("switches") as Readonly<Record<string, boolean>>,
  };
}

/**
 * Material data as the Material JSON `readMaterial` reads back to it, leaving out what holds its
 * default; its Shading Model must be among `models`.
 */
export function writeMaterial(material: Material, models: Iterable<ShadingModel>): JsonObject {
  const model = Array.from(models).find((m) => m.id === material.shadingModel);
  if (!model) throw new Error(`No Shading Model "${material.shadingModel}" is registered.`);
  const { properties } = cachedSchema(model) as { properties: Record<string, JsonObject> };
  const json: Record<string, JsonValue> = { shadingModel: `${model.id}@${model.version}` };
  for (const part of ["params", "renderState", "switches"] as const) {
    const { properties: defaults } = properties[part] as { properties: Record<string, JsonObject> };
    const given = material[part] as Readonly<Record<string, unknown>>;
    const changed = Object.entries(defaults).filter(
      ([key, { default: d }]) => JSON.stringify(given[key]) !== JSON.stringify(d),
    );
    if (changed.length > 0)
      json[part] = Object.fromEntries(changed.map(([k]) => [k, given[k] as JsonValue]));
  }
  return json;
}
