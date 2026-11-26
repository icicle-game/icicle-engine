import type { JsonObject, JsonValue } from "@icicle-engine/core/protocol-client";

/** How the inspector edits one field, read off the field's JSON Schema alone. */
export type FieldEditor =
  /** `min` and `max` are its hard range; `slider` the range it is usually edited in, outside which values stay valid. */
  | {
      readonly kind: "number";
      readonly integer: boolean;
      readonly min?: number;
      readonly max?: number;
      readonly slider?: { readonly min: number; readonly max: number; readonly step?: number };
    }
  /** An RGB, or with `alpha` RGBA, color stored in `space`. */
  | {
      readonly kind: "color";
      readonly alpha: boolean;
      readonly space: "linear" | "srgb";
      readonly premultiplied: boolean;
    }
  | { readonly kind: "boolean" }
  | { readonly kind: "enum"; readonly options: readonly string[] }
  /** A fixed-length string holds up to `maxBytes` of UTF-8. */
  | { readonly kind: "string"; readonly nullable: boolean; readonly maxBytes?: number }
  /** A reference string `"<assetKind>:<Asset Path>"`, or null: no Asset. */
  | { readonly kind: "asset"; readonly assetKind: string }
  /** Without a `length`, items can be added and removed. */
  | { readonly kind: "array"; readonly length?: number; readonly items: FieldEditor }
  /** Each property edited on its own; the `optional` ones can be left out. */
  | {
      readonly kind: "object";
      readonly fields: Readonly<Record<string, FieldEditor>>;
      readonly optional: readonly string[];
    }
  /** References `"<assetKind>:<Asset Path>"` by name, such as a model's Material remaps; "" for none. */
  | { readonly kind: "assetMap"; readonly assetKind: string }
  /** An Entity, picked by Scene Id. */
  | { readonly kind: "entity" }
  /** Shown, not edited. */
  | { readonly kind: "json" };

/** The engine's metadata a JSON Schema has under `x-icicle`: a Component's, or a field's. */
export interface SchemaMeta {
  /** A Component's: the Plugin that registers it. */
  readonly plugin?: string;
  /** A Component's: the Components it needs alongside it on an Entity. */
  readonly requires?: readonly string[];
  /** A Component's: the engine makes it from another, so edits to it do not last. */
  readonly derived?: boolean;
  /** A Component's: an Object Component. */
  readonly object?: boolean;
  readonly maxBytes?: number;
  readonly entity?: boolean;
  readonly asset?: string;
  readonly slider?: { min: number; max: number; step?: number };
  readonly color?: { space: "linear" | "srgb"; premultiplied: boolean };
  /** A Material parameter's: false while shading does not use it yet. */
  readonly evaluated?: boolean;
}

export const schemaMeta = (schema: unknown): SchemaMeta =>
  (((schema ?? {}) as Record<string, unknown>)["x-icicle"] ?? {}) as SchemaMeta;

export function fieldEditor(schema: unknown): FieldEditor {
  const s = (schema ?? {}) as Record<string, unknown>;
  const meta = schemaMeta(s);
  if (meta.entity) return { kind: "entity" };
  if (meta.color) return { kind: "color", alpha: s.minItems === 4, ...meta.color };
  if (Array.isArray(s.enum)) return { kind: "enum", options: s.enum as string[] };
  const types = Array.isArray(s.type) ? s.type : [s.type];
  if (types.includes("number") || types.includes("integer")) {
    return {
      kind: "number",
      integer: !types.includes("number"),
      ...(typeof s.minimum === "number" && { min: s.minimum }),
      ...(typeof s.maximum === "number" && { max: s.maximum }),
      ...(meta.slider && { slider: meta.slider }),
    };
  }
  if (types.includes("boolean")) return { kind: "boolean" };
  if (meta.asset) return { kind: "asset", assetKind: meta.asset };
  // An Asset field's pattern is `^(<Asset Kind, regex-escaped>:|$)`: a reference, or "" for none.
  const asset = typeof s.pattern === "string" && /^\^\((.+):\|\$\)$/.exec(s.pattern)?.[1];
  if (asset) return { kind: "asset", assetKind: asset.replace(/\\(.)/g, "$1") };
  if (types.includes("string")) {
    const { maxBytes } = meta;
    return { kind: "string", nullable: types.includes("null"), ...(maxBytes && { maxBytes }) };
  }
  if (s.type === "array") {
    const items = fieldEditor(s.items);
    const fixed = typeof s.minItems === "number" && s.minItems === s.maxItems;
    return fixed
      ? { kind: "array", length: s.minItems as number, items }
      : { kind: "array", items };
  }
  if (s.type === "object" && typeof s.additionalProperties === "object") {
    const item = fieldEditor(s.additionalProperties);
    if (item.kind === "asset") return { kind: "assetMap", assetKind: item.assetKind };
  }
  if (s.type === "object" && typeof s.properties === "object" && s.properties !== null) {
    const required = (s.required ?? []) as string[];
    const keys = Object.keys(s.properties);
    return {
      kind: "object",
      fields: Object.fromEntries(
        Object.entries(s.properties).map(([key, field]) => [key, fieldEditor(field)]),
      ),
      optional: keys.filter((key) => !required.includes(key)),
    };
  }
  return { kind: "json" };
}

/** The value a new item or setting starts from. */
export function blank(editor: FieldEditor): JsonValue {
  switch (editor.kind) {
    case "number":
      return 0;
    case "boolean":
      return false;
    case "color":
      return editor.alpha ? [0, 0, 0, 1] : [0, 0, 0];
    case "enum":
      return editor.options[0] ?? null;
    case "string":
      return editor.nullable ? null : "";
    case "array":
      return Array.from({ length: editor.length ?? 0 }, () => blank(editor.items));
    case "object":
      return Object.fromEntries(
        Object.entries(editor.fields).flatMap(([key, field]) =>
          editor.optional.includes(key) ? [] : [[key, blank(field)]],
        ),
      );
    default:
      return null;
  }
}

/** Where the selected Entities' values differ. */
export const MIXED: unique symbol = Symbol("mixed");

/** A field's value as shown for the selected Entities: `MIXED` where theirs differ. */
export type Shown = JsonValue | typeof MIXED | readonly Shown[] | { readonly [key: string]: Shown };

const isObject = (v: Shown): v is { readonly [key: string]: Shown } =>
  typeof v === "object" && v !== null && !Array.isArray(v);

// JSON text in which `MIXED` differs from every value, null included.
const text = (v: Shown) => JSON.stringify(v, (_, x) => (x === MIXED ? "\0mixed" : x));

/**
 * The selected Entities' `values` of one field as shown together: arrays of one length item by item,
 * objects property by property, and `MIXED` wherever they differ.
 */
export function mergeShown(values: readonly JsonValue[]): Shown {
  const [first = null, ...rest] = values;
  if (rest.every((v) => text(v) === text(first))) return first;
  if (Array.isArray(first) && rest.every((v) => Array.isArray(v) && v.length === first.length)) {
    return first.map((_, i) => mergeShown(values.map((v) => (v as JsonValue[])[i] ?? null)));
  }
  if (isObject(first) && rest.every(isObject)) {
    const objects = values as readonly JsonObject[];
    const keys = new Set(objects.flatMap((v) => Object.keys(v)));
    return Object.fromEntries(
      [...keys].map((key) => [
        key,
        objects.every((v) => key in v)
          ? mergeShown(objects.map((v) => v[key] as JsonValue))
          : MIXED,
      ]),
    );
  }
  return MIXED;
}

/**
 * The JSON Merge Patch from the `shown` value of a field to `next`: arrays name only the items that
 * changed, keyed by index, and objects only the properties, so edits of different items made from
 * the same shown value commute. What is still `MIXED` is left as each Entity has it.
 */
export function fieldPatch(shown: Shown, next: Shown): JsonValue {
  if (isObject(shown) && isObject(next)) {
    const keys = new Set([...Object.keys(shown), ...Object.keys(next)]);
    return Object.fromEntries(
      [...keys].flatMap((key) => {
        if (!(key in next)) return [[key, null]];
        const item = next[key] as Shown;
        return item === MIXED || text(item) === text(shown[key] as Shown)
          ? []
          : [[key, fieldPatch(shown[key] ?? null, item)]];
      }),
    );
  }
  if (!Array.isArray(shown) || !Array.isArray(next) || shown.length !== next.length) {
    return next as JsonValue;
  }
  return Object.fromEntries(
    (next as readonly Shown[]).flatMap((item, i) =>
      item === MIXED || text(item) === text(shown[i] as Shown)
        ? []
        : [[i, fieldPatch(shown[i] ?? null, item)]],
    ),
  );
}

/**
 * The value with the JSON Merge Patch applied, as asset.configure applies it: null deletes a
 * property, and an object patches an array item by item, keyed by index.
 */
export function mergePatch(value: JsonValue, patch: JsonValue): JsonValue {
  if (!isObject(patch)) return patch;
  if (Array.isArray(value)) {
    return value.map((item, i) => (i in patch ? mergePatch(item, patch[i] as JsonValue) : item));
  }
  const out: Record<string, JsonValue> = isObject(value) ? { ...value } : {};
  for (const [key, item] of Object.entries(patch)) {
    if (item === null) delete out[key];
    else out[key] = mergePatch(out[key] ?? null, item);
  }
  return out;
}

/** One JSON Merge Patch that does what `first` and then `then` do. */
export function morePatch(first: JsonObject, then: JsonObject): JsonObject {
  const out: Record<string, JsonValue> = { ...first };
  for (const [key, item] of Object.entries(then)) {
    const before = out[key];
    out[key] =
      !isObject(item) || before === undefined || before === null
        ? item
        : isObject(before)
          ? morePatch(before, item)
          : mergePatch(before, item);
  }
  return out;
}
