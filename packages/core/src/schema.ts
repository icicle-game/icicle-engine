import type { Optional } from "@icicle-engine/types";
import type { JsonObject, JsonValue } from "./component.ts";

/** Where a value fails a Schema and why. */
export interface Mismatch {
  /** Like `items[0].name`; empty for the value itself. */
  readonly path: string;
  readonly message: string;
}

/** A JSON Schema 2020-12 together with the TS type and the validator it stands for. */
export interface Schema<T> {
  readonly json: JsonObject;
  /** Why `value` does not match, or nothing when it does. */
  check(value: unknown, path: string): Optional<Mismatch>;
  /** In an object, the property may be left out. */
  readonly optional?: true;
  /** Type-only: the value this Schema describes. */
  readonly value?: T;
}

/** The value a Schema describes. */
export type SchemaValue<S> = S extends Schema<infer T> ? T : never;

type Shape = Readonly<Record<string, Schema<unknown>>>;
type OptionalKeys<S extends Shape> = {
  [K in keyof S]: S[K] extends { readonly optional: true } ? K : never;
}[keyof S];
type ObjectValue<S extends Shape> = {
  [K in Exclude<keyof S, OptionalKeys<S>>]: SchemaValue<S[K]>;
} & { [K in OptionalKeys<S>]?: SchemaValue<S[K]> };

const typed = <T>(json: JsonObject, ok: (value: unknown) => boolean, what: string): Schema<T> => ({
  json,
  check: (value, path) => (ok(value) ? undefined : { path, message: `must be ${what}` }),
});

const join = (path: string, key: string): string => (path ? `${path}.${key}` : key);

function object<const S extends Shape>(shape: S): Schema<ObjectValue<S>> {
  const properties: Record<string, JsonValue> = {};
  for (const [key, s] of Object.entries(shape)) properties[key] = s.json;
  const required = Object.keys(shape).filter((key) => !shape[key]?.optional);
  return {
    json: { type: "object", properties, required, additionalProperties: false },
    check(value, path) {
      if (typeof value !== "object" || value === null || Array.isArray(value)) {
        return { path, message: "must be an object" };
      }
      for (const key of Object.keys(value)) {
        if (!Object.hasOwn(shape, key)) {
          return { path: join(path, key), message: "is not a known property" };
        }
      }
      for (const [key, s] of Object.entries(shape)) {
        const item = Object.hasOwn(value, key) ? value[key as keyof typeof value] : undefined;
        if (item === undefined) {
          if (s.optional) continue;
          return { path: join(path, key), message: "is required" };
        }
        const problem = s.check(item, join(path, key));
        if (problem) return problem;
      }
      return undefined;
    },
  };
}

function array<T>(items: Schema<T>): Schema<T[]> {
  return {
    json: { type: "array", items: items.json },
    check(value, path) {
      if (!Array.isArray(value)) return { path, message: "must be an array" };
      for (const [i, item] of value.entries()) {
        const problem = items.check(item, `${path}[${i}]`);
        if (problem) return problem;
      }
      return undefined;
    },
  };
}

function union<const S extends readonly Schema<unknown>[]>(
  ...options: S
): Schema<SchemaValue<S[number]>> {
  return {
    json: { anyOf: options.map((o) => o.json) },
    check(value, path) {
      const misses: string[] = [];
      for (const o of options) {
        const problem = o.check(value, path);
        if (!problem) return undefined;
        misses.push(problem.message.replace(/^must be /, ""));
      }
      return { path, message: `must match one of: ${misses.join("; ")}` };
    },
  };
}

function record<T>(values: Schema<T>): Schema<Record<string, T>> {
  return {
    json: { type: "object", additionalProperties: values.json },
    check(value, path) {
      if (typeof value !== "object" || value === null || Array.isArray(value)) {
        return { path, message: "must be an object" };
      }
      for (const [key, item] of Object.entries(value)) {
        const problem = values.check(item, join(path, key));
        if (problem) return problem;
      }
      return undefined;
    },
  };
}

type Scalar = string | number | boolean | null;

/** Builds the Schemas of Inspection Method params and results. */
export const schema = {
  object: object as typeof object,
  array: array as typeof array,
  union: union as typeof union,
  record: record as typeof record,
  /** Empty object `{}` Schema, matching `Record<never, never>`. */
  empty: (): Schema<Record<never, never>> => object({}),
  /** Literal `null` Schema. */
  null: (): Schema<null> => typed({ const: null }, (v) => v === null, "null"),
  string: (): Schema<string> => typed({ type: "string" }, (v) => typeof v === "string", "a string"),
  number: (): Schema<number> =>
    typed({ type: "number" }, (v) => typeof v === "number" && Number.isFinite(v), "a number"),
  /** At least `min`, when given. */
  integer: (min?: number): Schema<number> =>
    min === undefined
      ? typed({ type: "integer" }, (v) => Number.isSafeInteger(v), "an integer")
      : typed(
          { type: "integer", minimum: min },
          (v) => Number.isSafeInteger(v) && (v as number) >= min,
          `an integer >= ${min}`,
        ),
  boolean: (): Schema<boolean> =>
    typed({ type: "boolean" }, (v) => typeof v === "boolean", "true or false"),
  enum: <const V extends readonly Scalar[]>(...values: V): Schema<V[number]> =>
    typed(
      { enum: values },
      (v) => values.includes(v as Scalar),
      `one of ${values.map((v) => JSON.stringify(v)).join(", ")}`,
    ),
  literal: <const V extends Scalar>(value: V): Schema<V> =>
    typed({ const: value }, (v) => v === value, JSON.stringify(value)),
  /** A hand-written JSON Schema, such as a Component's; `check` is its only validation. */
  raw: <T>(json: JsonObject, check: Schema<T>["check"] = () => undefined): Schema<T> => ({
    json,
    check,
  }),
  /** Lets an object property be left out. */
  optional: <T>(s: Schema<T>): Schema<Optional<T>> & { readonly optional: true } => ({
    ...s,
    optional: true,
  }),
};
