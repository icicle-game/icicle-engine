import type { Optional } from "@icicle-engine/types";
import type { JsonObject, JsonValue } from "./protocol-client.ts";
import { type DefinedEntry, defineKind, type Kind } from "./registry.ts";

export type { JsonObject, JsonValue } from "./protocol-client.ts";

/** Typed views over the same 4-byte words, so any field reads and writes its own type in place. */
export interface Words {
  readonly f32: Float32Array;
  readonly u32: Uint32Array;
  readonly i32: Int32Array;
}

export interface BoundsRange {
  readonly min?: Optional<number>;
  readonly max?: Optional<number>;
}

export interface SliderRange {
  readonly min: number;
  readonly max: number;
  readonly step?: Optional<number>;
}

export interface ColorOptions {
  readonly space?: Optional<"linear" | "srgb">;
  readonly premultiplied?: Optional<boolean>;
}

/** Raw data shape of a Field before attaching fluent modifier methods. */
export interface FieldSpec<V> {
  readonly align: number;
  readonly size: number;
  /** JSON Schema of the field's value. */
  readonly json: JsonObject;
  /** Writes `value` starting at word `at`. */
  write(words: Words, at: number, value: V): void;
  /** Reads the value starting at word `at`; all-zero words read as the default value. */
  read(words: Words, at: number): V;
  /** The value's words are stored XORed with these, so all-zero words hold the default value; absent when all zero. */
  readonly mask?: Readonly<Uint32Array>;
  /** The item type of a fixed-length array, vector or matrix. */
  readonly of?: Field<unknown>;
  /** The word offset of each item, with `of`. */
  readonly itemAt?: (item: number) => number;
  /** The Asset Kind an `asset(kind)` field refers to. */
  readonly asset?: string;
  /** Set by `.animatable()`: Animation Clips may drive it. */
  readonly animate?: Optional<"value" | "rotation">;
  /** Type-only: the JS value of this field. */
  readonly value?: V;
}

/** A Component Schema field type: its WGSL storage layout, JS value and immutable modifier chain. */
export interface Field<V> extends FieldSpec<V> {
  /** All-zero words read as `fallback` via XOR encoding, so every value including zero round-trips. */
  default(fallback: NoInfer<V>): Field<V>;
  /** Marks this field in JSON Schema as drivable by Animation Clips (`"rotation"` for unit quaternions). */
  animatable(as?: "value" | "rotation"): Field<V>;
  /** Rejects values outside `[min, max]` in protocol writes and Scene loads. */
  bounds(range: BoundsRange): Field<V>;
  /** Field Hint: edit with a slider from `min` to `max`; values outside it remain valid. */
  slider(range: SliderRange): Field<V>;
  /** Field Hint: marks a 3- or 4-element `f32` vector as linear or sRGB RGB/RGBA color. */
  color(this: Field<Tuple<number, 3>> | Field<Tuple<number, 4>>, options?: ColorOptions): Field<V>;
  /** Field Hint: the unit an editor shows the value in, such as `m`; a vector's items share it. */
  unit(symbol: string): Field<V>;
  /** Field Hint: the name an editor shows instead of the field's key, as the JSON Schema `title`. */
  label(text: string): Field<V>;
}

export type Fields = Readonly<Record<string, Field<unknown>>>;

/** Maps a plain data interface `T` to its corresponding readonly `Field` record. */
export type FieldsFor<T extends object> = { readonly [K in keyof T]: Field<T[K]> };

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

export interface Component<F extends Fields = Fields>
  extends ComponentTraits,
    DefinedEntry<AnyComponent, "add"> {
  readonly object: false;
  readonly fields: F;
  readonly layout: Layout;
}

/** Shorthand for a Component whose fields match plain data interface `T`. */
export type ComponentOf<T extends object> = Component<FieldsFor<T>>;

/** A Component without fields: it takes no column. */
export type Tag = Component<Record<never, never>>;

/** Saves an Object Component value as JSON and loads it back. */
export interface Serializer<T> {
  save(value: T): JsonValue;
  load(json: JsonValue): T;
}

/** A Component whose value is any JS object, kept only on the App Thread. */
export interface ObjectComponent<T> extends ComponentTraits, DefinedEntry<AnyComponent, "add"> {
  readonly object: true;
  /** Without it, the World Hash and Scenes list this Component as uncovered. */
  readonly serialize: Optional<Serializer<T>>;
}

export type AnyComponent = Component | ObjectComponent<unknown>;

export interface ComponentOptions {
  /** Schema version, 1 by default; raise with `migrate` when fields change. */
  readonly version?: Optional<number>;
  readonly derived?: Optional<boolean>;
  readonly sceneInstance?: Optional<boolean>;
  readonly requires?: Optional<readonly AnyComponent[]>;
  readonly track?: Optional<boolean>;
  readonly migrate?: Optional<Readonly<Record<number, Migration>>>;
}

const traits = (id: string, options: ComponentOptions): ComponentTraits => ({
  id,
  version: options.version ?? 1,
  derived: options.derived ?? false,
  sceneInstance: options.sceneInstance ?? false,
  requires: options.requires ?? [],
  track: options.track ?? false,
  migrate: options.migrate ?? {},
});

export interface ObjectComponentOptions<T> extends ComponentOptions {
  readonly serialize?: Optional<Serializer<T>>;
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

/** Views of so many words at a byte offset. */
export const viewsOf = (buffer: ArrayBufferLike, at: number, words: number): Words => ({
  f32: new Float32Array(buffer, at, words),
  u32: new Uint32Array(buffer, at, words),
  i32: new Int32Array(buffer, at, words),
});
/** Zeroed words of their own, at least one. */
export const wordsOf = (n: number): Words =>
  viewsOf(new ArrayBuffer(Math.max(1, n) * 4), 0, Math.max(1, n));

/** `base` with `hint` applied to its JSON Schema, or to each item's of a vector or fixed-length array. */
const eachItem = <V>(base: Field<V>, hint: (json: JsonObject) => JsonObject): Field<V> => {
  if (!base.of) return createField({ ...base, json: hint(base.json) });
  const of = eachItem(base.of, hint);
  return createField({ ...base, of, json: { ...base.json, items: of.json } });
};

const withMeta = (json: JsonObject, meta: JsonObject): JsonObject => ({
  ...json,
  "x-icicle": { ...(json["x-icicle"] as JsonObject), ...meta },
});

function fieldDefault<V>(this: Field<V>, fallback: NoInfer<V>): Field<V> {
  const n = this.size / 4;
  const masks = wordsOf(n);
  this.write(masks, 0, fallback);
  const scratch = wordsOf(n);
  const made = createField<V>({
    ...this,
    json: { ...this.json, default: fallback as JsonValue },
    mask: masks.u32.slice(0, n).map((m, i) => m ^ (this.mask?.[i] ?? 0)),
    write: (words, at, value) => {
      this.write(words, at, value);
      for (let i = 0; i < n; i++)
        words.u32[at + i] = (words.u32[at + i] as number) ^ (masks.u32[i] as number);
    },
    read: (words, at) => {
      for (let i = 0; i < n; i++)
        scratch.u32[i] = (words.u32[at + i] as number) ^ (masks.u32[i] as number);
      return this.read(scratch, 0);
    },
  });
  // A field's `mask` is what the writer XORs with, those of the defaults below it included.
  if (floatsOf(this) > 0) floatWriters.set(made.write, floatsOf(this));
  return made;
}

/** The writers that store `n` floats, and then XOR them with the field's `mask`. */
const floatWriters = new WeakMap<object, number>();
/** How many f32 a field is, one word after another; 0 for any other. */
export const floatsOf = (f: Field<unknown>): number => floatWriters.get(f.write) ?? 0;

function fieldAnimatable<V>(this: Field<V>, as: "value" | "rotation" = "value"): Field<V> {
  if (as === "rotation" && (this.of?.json.type !== "number" || this.json.minItems !== 4)) {
    throw new RangeError("A rotation is 4 f32: a quaternion field.");
  }
  const meta = { ...(this.json["x-icicle"] as JsonObject), animatable: true };
  return createField({
    ...this,
    animate: as,
    json: { ...this.json, "x-icicle": as === "rotation" ? { ...meta, rotation: true } : meta },
  });
}

function fieldBounds<V>(this: Field<V>, range: BoundsRange): Field<V> {
  return eachItem(this, (json) => ({
    ...json,
    ...(range.min !== undefined && { minimum: range.min }),
    ...(range.max !== undefined && { maximum: range.max }),
  }));
}

function fieldSlider<V>(this: Field<V>, range: SliderRange): Field<V> {
  const slider: JsonObject = {
    min: range.min,
    max: range.max,
    ...(range.step !== undefined && { step: range.step }),
  };
  return eachItem(this, (json) => withMeta(json, { slider }));
}

function fieldColor<V>(this: Field<V>, options: ColorOptions = {}): Field<V> {
  const n = this.json.minItems;
  if (this.of?.json.type !== "number" || this.of.of || (n !== 3 && n !== 4)) {
    throw new RangeError("A color is 3 or 4 f32: an RGB or RGBA field.");
  }
  const { space = "linear", premultiplied = false } = options;
  return createField({ ...this, json: withMeta(this.json, { color: { space, premultiplied } }) });
}

function fieldUnit<V>(this: Field<V>, unit: string): Field<V> {
  return createField({ ...this, json: withMeta(this.json, { unit }) });
}

function fieldLabel<V>(this: Field<V>, text: string): Field<V> {
  return createField({ ...this, json: { ...this.json, title: text } });
}

const fieldMethods = {
  label: fieldLabel,
  default: fieldDefault,
  animatable: fieldAnimatable,
  bounds: fieldBounds,
  slider: fieldSlider,
  color: fieldColor,
  unit: fieldUnit,
};

/** Wraps a raw `FieldSpec` with shared immutable modifier methods (zero per-field closure cost). */
export function createField<V>(spec: FieldSpec<V>): Field<V> {
  return { ...spec, ...fieldMethods } as Field<V>;
}

const scalar = (json: JsonObject, view: keyof Words): Field<number> =>
  createField({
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
): Field<V> => {
  const mask = item.mask && new Uint32Array(size / 4);
  for (let i = 0; mask && i < n; i++) mask.set(item.mask ?? [], word(i));
  return createField({
    align,
    size,
    json: { type: "array", items: item.json, minItems: n, maxItems: n },
    of: item,
    itemAt: word,
    write: (words, at, value) => {
      for (let i = 0; i < n; i++) item.write(words, at + word(i), (value as readonly unknown[])[i]);
    },
    read: (words, at) => {
      // A plain loop: Array.from with a map function costs several times as much on this hot path.
      const value: unknown[] = [];
      for (let i = 0; i < n; i++) value.push(item.read(words, at + word(i)));
      return value as V;
    },
    ...(mask && { mask }),
  });
};
const vec = <V>(item: Field<number>, n: number): Field<V> => {
  const made = fixed<V>(item, n, n === 2 ? 8 : 16, n * 4, (i) => i);
  if (item === f32) floatWriters.set(made.write, n);
  return made;
};

/** An index plus a generation packed in one safe integer. */
export type Entity = number;

export const f32: Field<number> = createField({
  ...scalar({ type: "number" }, "f32"),
  write: (words, at, value) => {
    words.f32[at] = value;
    // Every NaN as one: JIT tiers, math functions and JSON give different bits. What JS makes NaN of fails this too.
    if (!(value <= Infinity)) words.u32[at] = 0x7fc00000;
  },
});
floatWriters.set(f32.write, 1);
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
export const entity: Field<Entity> = createField({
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
});

/** Whether the field holds an Entity: `entity`, or a field made from it such as by `.default()`. */
export const isEntity = (f: Field<unknown>): boolean =>
  (f.json["x-icicle"] as Optional<JsonObject>)?.entity === true;

/** A fixed-length array; each element is padded to its alignment. */
export function array<V, const N extends number>(of: Field<V>, length: N): Field<Tuple<V, N>> {
  const step = roundUp(of.align, of.size) / 4;
  return fixed(of, length, of.align, length * step * 4, (i) => i * step);
}

/** One of the given names, stored as its u32 index; zero reads as the first name. */
export function enumOf<const N extends string>(...names: N[]): Field<N> {
  return createField({
    align: 4,
    size: 4,
    json: { enum: names },
    write: (words, at, value) => {
      const index = names.indexOf(value);
      if (index < 0) throw new RangeError(`"${value}" is not one of ${names.join(", ")}.`);
      words.u32[at] = index;
    },
    read: (words, at) => names[words.u32[at] as number] as N,
  });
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
  return createField({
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
  });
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

/** Components are data contracts: only their owner changes them, by raising the version. */
export const ComponentKind: Kind<AnyComponent, "add"> = defineKind<AnyComponent, "add">(
  "icicle.component",
  {
    verbs: ["add"],
    check: ({ version }) =>
      Number.isInteger(version) && version >= 1
        ? undefined
        : `its version must be a positive integer, not ${version}`,
  },
);

export function defineComponent<const F extends Fields>(
  id: string,
  fields: F,
  options: ComponentOptions = {},
): Component<F> {
  return ComponentKind.define({
    ...traits(id, options),
    object: false,
    fields,
    layout: layoutOf(fields),
  } as unknown as Component<F>);
}

/** A Component without fields: it takes no column. */
export function defineTag(id: string, options: ComponentOptions = {}): Tag {
  return defineComponent(id, {}, options);
}

export function defineObjectComponent<T>(
  id: string,
  options: ObjectComponentOptions<T> = {},
): ObjectComponent<T> {
  return ComponentKind.define({
    ...traits(id, options),
    object: true,
    serialize: options.serialize,
  } as unknown as ObjectComponent<T>);
}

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
