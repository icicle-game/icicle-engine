import type { Optional } from "@icicle-engine/types";
import type { JsonObject, JsonValue } from "./protocol-client.ts";
import { defineKind, type Kind } from "./registry.ts";

export type { JsonObject, JsonValue } from "./protocol-client.ts";

/** Typed views over the same 4-byte words, so any field reads and writes its own type in place. */
export interface Words {
  readonly f32: Float32Array;
  readonly u32: Uint32Array;
  readonly i32: Int32Array;
}

/** A Component Schema field type: its WGSL storage layout and the JS value it holds. */
export interface Field<V> {
  readonly align: number;
  readonly size: number;
  /** JSON Schema of the field's value. */
  readonly json: JsonObject;
  /** Writes `value` starting at word `at`. */
  write(words: Words, at: number, value: V): void;
  /** Reads the value starting at word `at`; all-zero words read as the default value. */
  read(words: Words, at: number): V;
  /** The item type of a fixed-length array, vector or matrix. */
  readonly of?: Field<unknown>;
  /** The Asset Kind an `asset(kind)` field refers to. */
  readonly asset?: string;
  /** Set by `animatable`: Animation Clips may drive it. */
  readonly animatable?: "value" | "rotation";
  /** Type-only: the JS value of this field. */
  readonly value?: V;
}

export type Fields = Readonly<Record<string, Field<unknown>>>;

/** Byte layout of one column element, following WGSL host-shareable struct rules. */
export interface Layout {
  readonly size: number;
  readonly align: number;
  readonly offsets: Readonly<Record<string, number>>;
}

/** Turns a value saved at one version into the value of the next version. */
export type Migration = (old: never) => unknown;

/** What every kind of Component declares besides its value. */
export interface ComponentTraits {
  readonly id: string;
  readonly version: number;
  /** Derived data is recomputed from state, so the World Hash and Scenes leave it out. */
  readonly derived: boolean;
  /** Makes its Entity a Scene Instance: the Entity's descendants are derived, and stay out of the World Hash and Scenes. */
  readonly sceneInstance: boolean;
  /** Required Components: inserting this one adds any of them the Entity lacks, with default values. */
  readonly requires: readonly AnyComponent[];
  /** Whether adding and removing this Component produces Lifecycle Messages. */
  readonly track: boolean;
  /** Keyed by the version each Migration upgrades from. */
  readonly migrate: Readonly<Record<number, Migration>>;
}

export interface Component<F extends Fields = Fields> extends ComponentTraits {
  readonly object: false;
  readonly fields: F;
  readonly layout: Layout;
}

/** Saves an Object Component value as JSON and loads it back. */
export interface Serializer<T> {
  save(value: T): JsonValue;
  load(json: JsonValue): T;
}

/** A Component whose value is any JS object, kept only on the App Thread. */
export interface ObjectComponent<T> extends ComponentTraits {
  readonly object: true;
  /** Without it, the World Hash and Scenes list this Component as uncovered. */
  readonly serialize: Optional<Serializer<T>>;
}

export type AnyComponent = Component | ObjectComponent<unknown>;

export interface ComponentOptions {
  readonly derived?: boolean;
  readonly sceneInstance?: boolean;
  readonly requires?: readonly AnyComponent[];
  readonly track?: boolean;
  readonly migrate?: Readonly<Record<number, Migration>>;
}

const traits = (id: string, version: number, options: ComponentOptions): ComponentTraits => ({
  id,
  version,
  derived: options.derived ?? false,
  sceneInstance: options.sceneInstance ?? false,
  requires: options.requires ?? [],
  track: options.track ?? false,
  migrate: options.migrate ?? {},
});

export interface ObjectComponentOptions<T> extends ComponentOptions {
  readonly serialize?: Serializer<T>;
}

/** A fixed-length array type; plain `T[]` when the length is not a literal. */
export type Tuple<T, N extends number, R extends T[] = []> = number extends N
  ? T[]
  : R["length"] extends N
    ? R
    : Tuple<T, N, [...R, T]>;

/** The JS value of a Component, or of anything else with a Component Schema: one property per field. */
export type ComponentValue<C extends { readonly fields: Fields }> = {
  -readonly [K in keyof C["fields"]]: C["fields"][K] extends Field<infer V> ? V : never;
};

const roundUp = (align: number, n: number): number => Math.ceil(n / align) * align;

const scalar = (json: JsonObject, view: keyof Words): Field<number> => ({
  align: 4,
  size: 4,
  json,
  write: (words, at, value) => {
    words[view][at] = value;
  },
  read: (words, at) => words[view][at] as number,
});
/** `n` items of one type; item `i` starts at word `word(i)`. */
const fixed = <V>(
  item: Field<unknown>,
  n: number,
  align: number,
  size: number,
  word: (i: number) => number,
): Field<V> => ({
  align,
  size,
  json: { type: "array", items: item.json, minItems: n, maxItems: n },
  of: item,
  write: (words, at, value) => {
    for (let i = 0; i < n; i++) item.write(words, at + word(i), (value as readonly unknown[])[i]);
  },
  read: (words, at) => {
    // A plain loop: Array.from with a map function costs several times as much on this hot path.
    const value: unknown[] = [];
    for (let i = 0; i < n; i++) value.push(item.read(words, at + word(i)));
    return value as V;
  },
});
const vec = <V>(item: Field<number>, n: number): Field<V> =>
  fixed(item, n, n === 2 ? 8 : 16, n * 4, (i) => i);

/** An index plus a generation packed in one safe integer. */
export type Entity = number;

export const f32: Field<number> = scalar({ type: "number" }, "f32");
export const i32: Field<number> = scalar(
  { type: "integer", minimum: -(2 ** 31), maximum: 2 ** 31 - 1 },
  "i32",
);
export const u32: Field<number> = scalar(
  { type: "integer", minimum: 0, maximum: 2 ** 32 - 1 },
  "u32",
);

// Each column is a vecR, so a column's stride is the vecR alignment.
const mat = <V>(c: number, r: number): Field<V> => {
  const column = vec(f32, r);
  const columnWords = roundUp(column.align, column.size) / 4;
  const word = (i: number) => Math.floor(i / r) * columnWords + (i % r);
  return fixed(f32, c * r, column.align, c * columnWords * 4, word);
};

export const vec2f: Field<Tuple<number, 2>> = vec(f32, 2);
export const vec3f: Field<Tuple<number, 3>> = vec(f32, 3);
export const vec4f: Field<Tuple<number, 4>> = vec(f32, 4);
export const vec2i: Field<Tuple<number, 2>> = vec(i32, 2);
export const vec3i: Field<Tuple<number, 3>> = vec(i32, 3);
export const vec4i: Field<Tuple<number, 4>> = vec(i32, 4);
export const vec2u: Field<Tuple<number, 2>> = vec(u32, 2);
export const vec3u: Field<Tuple<number, 3>> = vec(u32, 3);
export const vec4u: Field<Tuple<number, 4>> = vec(u32, 4);
/** Column-major: the value lists the C columns one after another. */
export const mat2x2f: Field<Tuple<number, 4>> = mat(2, 2);
export const mat2x3f: Field<Tuple<number, 6>> = mat(2, 3);
export const mat2x4f: Field<Tuple<number, 8>> = mat(2, 4);
export const mat3x2f: Field<Tuple<number, 6>> = mat(3, 2);
export const mat3x3f: Field<Tuple<number, 9>> = mat(3, 3);
export const mat3x4f: Field<Tuple<number, 12>> = mat(3, 4);
export const mat4x2f: Field<Tuple<number, 8>> = mat(4, 2);
export const mat4x3f: Field<Tuple<number, 12>> = mat(4, 3);
export const mat4x4f: Field<Tuple<number, 16>> = mat(4, 4);
/**
 * Stored as two u32, laid out like a `vec2<u32>`. Its JSON Schema marks it `x-icicle.entity`, so
 * clients can tell it from a plain integer: writes also take a Scene Id in its place.
 */
export const entity: Field<Entity> = {
  align: 8,
  size: 8,
  json: {
    type: "integer",
    minimum: 0,
    maximum: Number.MAX_SAFE_INTEGER,
    "x-icicle": { entity: true },
  },
  write: (words, at, value) => {
    words.u32[at] = value % 2 ** 32;
    words.u32[at + 1] = Math.floor(value / 2 ** 32);
  },
  read: (words, at) => (words.u32[at] as number) + (words.u32[at + 1] as number) * 2 ** 32,
};

/** Whether the field holds an Entity: `entity`, or a field made from it such as by `zeroReadsAs`. */
export const isEntity = (f: Field<unknown>): boolean =>
  (f.json["x-icicle"] as Optional<JsonObject>)?.entity === true;

/** A fixed-length array; each element is padded to its alignment. */
export function array<V, const N extends number>(of: Field<V>, length: N): Field<Tuple<V, N>> {
  const step = roundUp(of.align, of.size) / 4;
  return fixed(of, length, of.align, length * step * 4, (i) => i * step);
}

/** One of the given names, stored as its u32 index; zero reads as the first name. */
export function enumOf<const N extends string>(...names: N[]): Field<N> {
  return {
    align: 4,
    size: 4,
    json: { enum: names },
    write: (words, at, value) => {
      const index = names.indexOf(value);
      if (index < 0) throw new RangeError(`"${value}" is not one of ${names.join(", ")}.`);
      words.u32[at] = index;
    },
    read: (words, at) => names[words.u32[at] as number] as N,
  };
}

const utf8 = new TextEncoder();
const fromUtf8 = new TextDecoder();

/** A string of up to `bytes` UTF-8 bytes, a multiple of 4, stored zero-padded; zero reads as "". */
export function fixedString(bytes: number): Field<string> {
  if (!Number.isInteger(bytes / 4) || bytes <= 0) {
    throw new RangeError(
      `A fixed-length string takes a positive multiple of 4 bytes, not ${bytes}.`,
    );
  }
  return {
    align: 4,
    size: bytes,
    // maxLength counts code points, each at least one byte, so it is a looser bound than maxBytes.
    json: { type: "string", maxLength: bytes, "x-icicle": { maxBytes: bytes } },
    write: (words, at, value) => {
      const buffer = new Uint8Array(bytes);
      if (utf8.encodeInto(value, buffer).read < value.length) {
        throw new RangeError(`"${value}" is longer than ${bytes} UTF-8 bytes.`);
      }
      words.u32.set(new Uint32Array(buffer.buffer), at);
    },
    read: (words, at) => {
      const buffer = new Uint8Array(words.u32.buffer, words.u32.byteOffset + at * 4, bytes);
      const end = buffer.indexOf(0);
      return fromUtf8.decode(buffer.slice(0, end < 0 ? bytes : end));
    },
  };
}

const wordsOf = (n: number): Words => {
  const bytes = new ArrayBuffer(Math.max(4, n * 4));
  return { f32: new Float32Array(bytes), u32: new Uint32Array(bytes), i32: new Int32Array(bytes) };
};

/**
 * `base` whose all-zero words read as `fallback`: each word holds the value's bits XOR the
 * fallback's, so every value, including zero, round-trips exactly.
 */
export function zeroReadsAs<V>(base: Field<V>, fallback: NoInfer<V>): Field<V> {
  const n = base.size / 4;
  const masks = wordsOf(n);
  base.write(masks, 0, fallback);
  const scratch = wordsOf(n);
  return {
    ...base,
    json: { ...base.json, default: fallback as JsonValue },
    write: (words, at, value) => {
      base.write(words, at, value);
      for (let i = 0; i < n; i++)
        words.u32[at + i] = (words.u32[at + i] as number) ^ (masks.u32[i] as number);
    },
    read: (words, at) => {
      for (let i = 0; i < n; i++)
        scratch.u32[i] = (words.u32[at + i] as number) ^ (masks.u32[i] as number);
      return base.read(scratch, 0);
    },
  };
}

/**
 * `base`, marked in its JSON Schema as a field Animation Clips may drive. A `rotation` is a unit
 * quaternion `[x, y, z, w]`, which Channels slerp and blends renormalize.
 */
export function animatable<V>(base: Field<V>, as: "value" | "rotation" = "value"): Field<V> {
  const meta = { ...(base.json["x-icicle"] as JsonObject), animatable: true };
  return {
    ...base,
    animatable: as,
    json: { ...base.json, "x-icicle": as === "rotation" ? { ...meta, rotation: true } : meta },
  };
}

/** `base` with `hint` applied to its JSON Schema, or to each item's of a vector or fixed-length array. */
const eachItem = <V>(base: Field<V>, hint: (json: JsonObject) => JsonObject): Field<V> => {
  if (!base.of) return { ...base, json: hint(base.json) };
  const of = eachItem(base.of, hint);
  return { ...base, of, json: { ...base.json, items: of.json } };
};
const withMeta = (json: JsonObject, meta: JsonObject): JsonObject => ({
  ...json,
  "x-icicle": { ...(json["x-icicle"] as JsonObject), ...meta },
});

/** `base` whose values outside [min, max] are invalid: protocol writes and Scene loads reject them. */
export function bounds<V>(
  base: Field<V>,
  range: { readonly min?: number; readonly max?: number },
): Field<V> {
  return eachItem(base, (json) => ({
    ...json,
    ...(range.min !== undefined && { minimum: range.min }),
    ...(range.max !== undefined && { maximum: range.max }),
  }));
}

/** `base` edited with a slider from min to max; values outside it stay valid. */
export function slider<V>(
  base: Field<V>,
  range: { readonly min: number; readonly max: number; readonly step?: number },
): Field<V> {
  return eachItem(base, (json) => withMeta(json, { slider: { ...range } }));
}

/** `base`, a vec3f or vec4f, as an RGB or RGBA color: linear unless `space` says sRGB, alpha straight unless premultiplied. */
export function color<V>(
  base: Field<V>,
  options: { readonly space?: "linear" | "srgb"; readonly premultiplied?: boolean } = {},
): Field<V> {
  const n = base.json.minItems;
  if (base.of?.json.type !== "number" || base.of.of || (n !== 3 && n !== 4)) {
    throw new RangeError("A color is 3 or 4 f32: an RGB or RGBA field.");
  }
  const { space = "linear", premultiplied = false } = options;
  return { ...base, json: withMeta(base.json, { color: { space, premultiplied } }) };
}

/** Lays the fields out in order as one WGSL host-shareable struct. */
export function layoutOf(fields: Fields): Layout {
  const offsets: Record<string, number> = {};
  let align = 4;
  let end = 0;
  for (const [name, field] of Object.entries(fields)) {
    offsets[name] = roundUp(field.align, end);
    end = offsets[name] + field.size;
    align = Math.max(align, field.align);
  }
  return { size: roundUp(align, end), align, offsets };
}

export function component<const F extends Fields>(
  id: string,
  version: number,
  fields: F,
  options: ComponentOptions = {},
): Component<F> {
  return { ...traits(id, version, options), object: false, fields, layout: layoutOf(fields) };
}

/** A Component without fields: it takes no column. */
export function tag(id: string, options: ComponentOptions = {}): Component<Record<never, never>> {
  return component(id, 1, {}, options);
}

export function objectComponent<T>(
  id: string,
  version: number,
  options: ObjectComponentOptions<T> = {},
): ObjectComponent<T> {
  return { ...traits(id, version, options), object: true, serialize: options.serialize };
}

/** Components are data contracts: only their owner changes them, by raising the version. */
export const ComponentKind: Kind<AnyComponent> = defineKind<AnyComponent>("icicle.component", {
  verbs: ["add"],
  check: ({ version }) =>
    Number.isInteger(version) && version >= 1
      ? undefined
      : `its version must be a positive integer, not ${version}`,
});

/** A value as JSON, with no Asset as null. */
const asJson = (field: Field<unknown>, value: unknown): JsonValue => {
  const { of } = field;
  if (of) return (value as unknown[]).map((v) => asJson(of, v));
  return field.asset !== undefined ? null : (value as JsonValue);
};

/**
 * JSON Schema 2020-12 of a value with these fields, titled `id`. Each field's `default` is what
 * all-zero words read as, the value an omitted field gets.
 */
export function fieldsSchema(id: string, fields: Fields): JsonObject {
  const properties: Record<string, JsonValue> = {};
  for (const [name, field] of Object.entries(fields)) {
    const buffer = new ArrayBuffer(field.size);
    const zero = {
      f32: new Float32Array(buffer),
      u32: new Uint32Array(buffer),
      i32: new Int32Array(buffer),
    };
    properties[name] = { ...field.json, default: asJson(field, field.read(zero, 0)) };
  }
  return {
    $schema: "https://json-schema.org/draft/2020-12/schema",
    title: id,
    type: "object",
    properties,
    additionalProperties: false,
  };
}

/** JSON Schema 2020-12 of a Component's value, with engine metadata under `x-icicle`. */
export function jsonSchema(c: AnyComponent): JsonObject {
  const meta = {
    version: c.version,
    object: c.object,
    derived: c.derived,
    tag: !c.object && Object.keys(c.fields).length === 0,
    requires: c.requires.map((r) => r.id),
  };
  // An Object Component's saved JSON has whatever shape its serializer gives it.
  if (c.object) {
    const head = { $schema: "https://json-schema.org/draft/2020-12/schema", title: c.id };
    return { ...head, "x-icicle": meta };
  }
  return { ...fieldsSchema(c.id, c.fields), "x-icicle": meta };
}
