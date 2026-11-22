import type { Field, Fields, JsonObject } from "@icicle-engine/core";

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
}

// The field a param() wraps, which decides the stored type.
const bases = new WeakMap<Field<unknown>, Field<unknown>>();
export const baseOf = (field: Field<unknown>): Field<unknown> => bases.get(field) ?? field;

/** A Material Schema field with a default, a range or a description for authors and agents. */
export function param<V>(field: Field<V>, options: ParamOptions<V>): Field<V> {
  const { default: value, min, max, doc } = options;
  const range = {
    ...(min !== undefined && { minimum: min }),
    ...(max !== undefined && { maximum: max }),
  };
  const { items } = field.json;
  const json: JsonObject = {
    ...field.json,
    ...(items ? { items: { ...(items as JsonObject), ...range } } : range),
    ...(value !== undefined && { default: value as JsonObject[string] }),
    ...(doc !== undefined && { description: doc }),
  };
  const wrapped = { ...field, json };
  bases.set(wrapped, baseOf(field));
  return wrapped;
}

/** A texture as an asset reference such as `"icicle.texture:rocks.png"`, or null for none; stored as a u32 Texture Handle. */
export const texture: Field<string | null> = {
  align: 4,
  size: 4,
  json: { type: ["string", "null"], pattern: "^icicle\\.texture:" },
};
