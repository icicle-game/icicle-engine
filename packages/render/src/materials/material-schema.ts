import {
  createField,
  type Field,
  type Fields,
  f32,
  i32,
  type JsonObject,
  type JsonValue,
  type Layout,
  type Nullable,
  type Optional,
  u32,
  vec2f,
  vec2i,
  vec2u,
  vec3f,
  vec3i,
  vec3u,
  vec4f,
  vec4i,
  vec4u,
} from "@icicle-engine/core";
import type { ShaderLibrary } from "../shaders/link-shader.ts";

/** The JS value of a Material's params: one property per Material Schema field. */
export type MaterialParams<S extends Fields> = {
  -readonly [K in keyof S]: S[K] extends Field<infer V> ? V : never;
};

export interface ParamOptions<V> {
  readonly default?: V;
  /** Lower bound of the value, or of each component of a vector. */
  readonly min?: number;
  readonly max?: number;
  readonly doc?: string;
  /** What an Inspector labels it with, short enough for its label column; the key humanized otherwise. */
  readonly title?: string;
  /** False for a param the Shading Model stores and validates but does not evaluate yet. */
  readonly evaluated?: false;
}

const notEvaluated = "Not evaluated yet: stored and validated, but it changes nothing.";

// The field a param() wraps, which decides the stored type.
const bases = new WeakMap<Field<unknown>, Field<unknown>>();
/** The field that decides the stored type, seen through param() and core's hints such as .color(), which keep its write. */
export const baseOf = (field: Field<unknown>): Field<unknown> => {
  const cached = bases.get(field);
  if (cached) return cached;
  let resolved = field;
  for (const base of wgslTypes.keys()) {
    if (base.write === field.write) {
      resolved = base;
      break;
    }
  }
  bases.set(field, resolved);
  return resolved;
};

/** A Material Schema field with a default, a range or a description for authors and agents. */
export function param<V>(field: Field<V>, options: ParamOptions<NoInfer<V>>): Field<V> {
  const { default: value, min, max, doc, title, evaluated } = options;
  const description = evaluated === false ? [doc, notEvaluated].filter(Boolean).join(" ") : doc;
  const range = {
    ...(min !== undefined && { minimum: min }),
    ...(max !== undefined && { maximum: max }),
  };
  const { items } = field.json;
  const json: JsonObject = {
    ...field.json,
    ...(items ? { items: { ...(items as JsonObject), ...range } } : range),
    ...(value !== undefined && { default: value as JsonObject[string] }),
    ...(title !== undefined && { title }),
    ...(description !== undefined && { description }),
    ...(evaluated === false && {
      "x-icicle": { ...(field.json["x-icicle"] as JsonObject), evaluated },
    }),
  };
  const wrapped = createField({ ...field, json });
  bases.set(wrapped, baseOf(field));
  return wrapped;
}

/**
 * A texture as an asset reference such as `"icicle.texture:rocks.png"`, an image Cameras render to
 * as `"icicle.image:<image>"`, or null for none; stored as a u32 Texture Handle.
 */
export const texture: Field<Nullable<string>> = createField({
  align: 4,
  size: 4,
  json: {
    type: ["string", "null"],
    pattern: "^icicle\\.(texture|image):",
    "x-icicle": { asset: "icicle.texture" },
  },
  write: (words, at, value) => {
    if (value !== null) {
      throw new Error(
        `Texture ${value} is stored as its Texture Handle, which only the Material Table can resolve.`,
      );
    }
    words.u32[at] = 0;
  },
  // A Texture Handle does not lead back to its asset reference.
  read: () => null,
});

const wgslTypes = new Map<Field<unknown>, string>([
  [f32, "f32"],
  [i32, "i32"],
  [u32, "u32"],
  [vec2f, "vec2f"],
  [vec3f, "vec3f"],
  [vec4f, "vec4f"],
  [vec2i, "vec2i"],
  [vec3i, "vec3i"],
  [vec4i, "vec4i"],
  [vec2u, "vec2u"],
  [vec3u, "vec3u"],
  [vec4u, "vec4u"],
  [texture, "u32"],
]);

/** The WGSL type of a Material Schema field, or nothing when a Material Schema cannot hold it. */
export function wgslTypeOf(field: Field<unknown>): Optional<string> {
  const base = baseOf(field);
  return "enum" in base.json ? "u32" : wgslTypes.get(base);
}

/** `baseColor` → `base_color`; `icicle.positionOnly` → `icicle_position_only`. */
export const snakeCase = (name: string): string =>
  name.replaceAll(".", "_").replace(/[A-Z]/g, (c) => `_${c.toLowerCase()}`);

/** The Shader Library `<id>_params`: a `Params` struct and `load`, which decodes it from the Material Table. */
export function paramsLibrary(id: string, schema: Fields, layout: Layout): ShaderLibrary {
  const members: string[] = [];
  const loads: string[] = [];
  for (const [name, field] of Object.entries(schema)) {
    const type = wgslTypeOf(field) ?? "";
    const offset = layout.offsets[name] ?? 0;
    const row = offset >> 4;
    const lane = (offset & 15) >> 2;
    const lanes = "xyzw".slice(lane, lane + Math.ceil(field.size / 4));
    const word = `materials[${row === 0 ? "base" : `base + ${row}u`}].${lanes}`;
    members.push(`  ${snakeCase(name)}: ${type},\n`);
    loads.push(`    ${/u(32)?$/.test(type) ? word : `bitcast<${type}>(${word})`},\n`);
  }
  // WGSL has no empty structs.
  if (members.length === 0) {
    members.push("  unused: u32,\n");
    loads.push("    0u,\n");
  }
  const code = `import icicle_material_table::materials;

struct Params {
${members.join("")}}

fn load(base: u32) -> Params {
  return Params(
${loads.join("")}  );
}
`;
  return { name: `${snakeCase(id)}_params`, edition: "2026_pre", modules: { "./lib.wesl": code } };
}

/** The value a Material gets for a param it leaves out. */
export function defaultOf(field: Field<unknown>): JsonValue {
  const { json } = field;
  if (json.default !== undefined) return json.default;
  if (Array.isArray(json.enum)) return json.enum[0] ?? null;
  if (baseOf(field) === texture) return null;
  return json.type === "array" ? Array<number>(Number(json.minItems)).fill(0) : 0;
}
