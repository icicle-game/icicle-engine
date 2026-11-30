import type { JsonObject, JsonValue, Optional } from "@icicle-engine/core";
import { MIXED, type Mixed } from "../fields/fields.ts";
import type { NumberSpec } from "../fields/number.ts";

/** How the Inspector shows and edits a field, from its JSON Schema and Field Hints. */
export type FieldShape =
  | { readonly kind: "number"; readonly spec: NumberSpec }
  | { readonly kind: "vector"; readonly size: number; readonly spec: NumberSpec }
  /** A unit quaternion `[x, y, z, w]`, shown as Euler degrees. */
  | { readonly kind: "rotation" }
  | { readonly kind: "color"; readonly alpha: boolean; readonly linear: boolean }
  | { readonly kind: "enum"; readonly options: readonly string[] }
  | { readonly kind: "bool" }
  | { readonly kind: "string" }
  | { readonly kind: "asset"; readonly assetKind: string }
  /** An object's fields, or a fixed-length array's items keyed by index, in a collapsible group. */
  | { readonly kind: "group"; readonly fields: readonly SchemaField[] }
  /** What the Inspector cannot edit, such as an Entity reference, shown as its JSON text. */
  | { readonly kind: "json" };

export interface SchemaField {
  readonly key: string;
  /** Data: the schema's `title`, else the key humanized; the same in every language. */
  readonly label: string;
  /** What a reset puts back: the schema's `default`, else the type's zero. */
  readonly default: JsonValue;
  readonly shape: FieldShape;
}

/** `castShadows` and `max_steps` as `Cast Shadows` and `Max Steps`. */
export function humanize(key: string): string {
  return key
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .split(/[\s_-]+/)
    .filter((w) => w !== "")
    .map((w) => w[0]?.toUpperCase() + w.slice(1))
    .join(" ");
}

/** `icicle.MeshRenderer` as `Mesh Renderer`. */
export const componentTitle = (id: string): string => humanize(id.slice(id.lastIndexOf(".") + 1));

const meta = (json: JsonObject): JsonObject => (json["x-icicle"] as Optional<JsonObject>) ?? {};
const num = (v: JsonValue | undefined): Optional<number> => (typeof v === "number" ? v : undefined);

function numberSpec(json: JsonObject): NumberSpec {
  const hints = meta(json);
  const slider = hints.slider as Optional<JsonObject>;
  const spec = {
    integer: json.type === "integer" ? true : undefined,
    unit: typeof hints.unit === "string" ? hints.unit : undefined,
    min: num(json.minimum),
    max: num(json.maximum),
    softMin: num(slider?.min),
    softMax: num(slider?.max),
    step: num(slider?.step),
  };
  return Object.fromEntries(Object.entries(spec).filter(([, v]) => v !== undefined));
}

const zeroOf = (json: JsonObject): JsonValue => {
  if (json.default !== undefined) return json.default;
  if (json.type === "number" || json.type === "integer") return 0;
  if (json.type === "boolean") return false;
  if (json.type === "string") return "";
  if (Array.isArray(json.enum)) return json.enum[0] ?? null;
  return null;
};

function shapeOf(json: JsonObject): FieldShape {
  const hints = meta(json);
  if (typeof hints.asset === "string") return { kind: "asset", assetKind: hints.asset };
  if (hints.entity === true) return { kind: "json" };
  if (Array.isArray(json.enum)) {
    return { kind: "enum", options: json.enum.filter((o) => typeof o === "string") };
  }
  if (json.type === "number" || json.type === "integer") {
    return { kind: "number", spec: numberSpec(json) };
  }
  if (json.type === "boolean") return { kind: "bool" };
  if (json.type === "string") return { kind: "string" };
  if (json.type === "array" && typeof json.minItems === "number") {
    const n = json.minItems;
    const items = (json.items as Optional<JsonObject>) ?? {};
    const color = hints.color as Optional<JsonObject>;
    if (color) return { kind: "color", alpha: n === 4, linear: color.space !== "srgb" };
    if (hints.rotation === true && n === 4) return { kind: "rotation" };
    const numeric = items.type === "number" || items.type === "integer";
    if (numeric && n >= 2 && n <= 4) {
      const spec = numberSpec(items);
      const unit = meta(json).unit;
      return { kind: "vector", size: n, spec: typeof unit === "string" ? { ...spec, unit } : spec };
    }
    return {
      kind: "group",
      fields: Array.from({ length: n }, (_, i) => ({
        key: String(i),
        label: String(i),
        default: (json.default as Optional<JsonValue[]>)?.[i] ?? zeroOf(items),
        shape: shapeOf(items),
      })),
    };
  }
  if (json.type === "object" && json.properties)
    return { kind: "group", fields: schemaFields(json) };
  return { kind: "json" };
}

/** The fields of a Component or Resource Schema, in its order. */
export function schemaFields(schema: JsonObject): SchemaField[] {
  const properties = (schema.properties as Optional<Record<string, JsonObject>>) ?? {};
  return Object.entries(properties).map(([key, json]) => ({
    key,
    label: typeof json.title === "string" ? json.title : humanize(key),
    default: zeroOf(json),
    shape: shapeOf(json),
  }));
}

const DEG = 180 / Math.PI;

/** A unit quaternion `[x, y, z, w]` as Euler degrees about X, then Y, then Z. */
export function eulerOf([x, y, z, w]: readonly number[] = [0, 0, 0, 1]): number[] {
  const [qx = 0, qy = 0, qz = 0, qw = 1] = [x, y, z, w];
  const sinp = 2 * (qw * qy - qz * qx);
  return [
    Math.atan2(2 * (qw * qx + qy * qz), 1 - 2 * (qx * qx + qy * qy)) * DEG,
    (Math.abs(sinp) >= 1 ? Math.sign(sinp) * (Math.PI / 2) : Math.asin(sinp)) * DEG,
    Math.atan2(2 * (qw * qz + qx * qy), 1 - 2 * (qy * qy + qz * qz)) * DEG,
  ].map((v) => (Math.abs(v) < 1e-9 ? 0 : v));
}

/** Euler degrees about X, then Y, then Z, as the unit quaternion `[x, y, z, w]`. */
export function quaternionOf([ex = 0, ey = 0, ez = 0]: readonly number[]): number[] {
  const [hx, hy, hz] = [ex / DEG / 2, ey / DEG / 2, ez / DEG / 2];
  const [cx, sx, cy, sy, cz, sz] = [
    Math.cos(hx),
    Math.sin(hx),
    Math.cos(hy),
    Math.sin(hy),
    Math.cos(hz),
    Math.sin(hz),
  ];
  return [
    sx * cy * cz - cx * sy * sz,
    cx * sy * cz + sx * cy * sz,
    cx * cy * sz - sx * sy * cz,
    cx * cy * cz + sx * sy * sz,
  ];
}

const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);

/** The value the Entities share; a vector differing in some components shows those mixed. */
export function merged(values: readonly unknown[]): unknown {
  const [first, ...rest] = values;
  if (rest.every((v) => same(v, first))) return first;
  if (Array.isArray(first) && rest.every((v) => Array.isArray(v) && v.length === first.length)) {
    return first.map((c, i) =>
      rest.every((v) => same((v as unknown[])[i], c)) ? c : (MIXED satisfies Mixed),
    );
  }
  return MIXED;
}
