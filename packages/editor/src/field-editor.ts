import type { JsonValue } from "@icicle-engine/core/protocol-client";

/** How the inspector edits one field, read off the field's JSON Schema alone. */
export type FieldEditor =
  | { readonly kind: "number"; readonly integer: boolean }
  | { readonly kind: "boolean" }
  | { readonly kind: "enum"; readonly options: readonly string[] }
  /** A fixed-length string holds up to `maxBytes` of UTF-8. */
  | { readonly kind: "string"; readonly nullable: boolean; readonly maxBytes?: number }
  /** A reference string `"<assetKind>:<Asset Path>"`, or null: no Asset. */
  | { readonly kind: "asset"; readonly assetKind: string }
  | { readonly kind: "array"; readonly length: number; readonly items: FieldEditor }
  /** An Entity, picked by Scene Id. */
  | { readonly kind: "entity" }
  /** Shown, not edited. */
  | { readonly kind: "json" };

export function fieldEditor(schema: unknown): FieldEditor {
  const s = (schema ?? {}) as Record<string, unknown>;
  const meta = (s["x-icicle"] ?? {}) as { maxBytes?: number; entity?: boolean };
  if (meta.entity) return { kind: "entity" };
  if (Array.isArray(s.enum)) return { kind: "enum", options: s.enum as string[] };
  const types = Array.isArray(s.type) ? s.type : [s.type];
  if (types.includes("number")) return { kind: "number", integer: false };
  if (types.includes("integer")) return { kind: "number", integer: true };
  if (types.includes("boolean")) return { kind: "boolean" };
  // An Asset field's pattern is `^<Asset Kind, regex-escaped>:`.
  const asset = typeof s.pattern === "string" && /^\^(.+):$/.exec(s.pattern)?.[1];
  if (asset) return { kind: "asset", assetKind: asset.replace(/\\(.)/g, "$1") };
  if (types.includes("string")) {
    const { maxBytes } = meta;
    return { kind: "string", nullable: types.includes("null"), ...(maxBytes && { maxBytes }) };
  }
  if (s.type === "array" && typeof s.minItems === "number" && s.minItems === s.maxItems) {
    return { kind: "array", length: s.minItems, items: fieldEditor(s.items) };
  }
  return { kind: "json" };
}

/**
 * The JSON Merge Patch from the `shown` value of a field to `next`: arrays name only the items that
 * changed, keyed by index, so edits of different items made from the same shown value commute.
 */
export function fieldPatch(shown: JsonValue, next: JsonValue): JsonValue {
  if (!Array.isArray(shown) || !Array.isArray(next) || shown.length !== next.length) return next;
  return Object.fromEntries(
    next.flatMap((item, i) =>
      JSON.stringify(item) === JSON.stringify(shown[i])
        ? []
        : [[i, fieldPatch(shown[i] ?? null, item)]],
    ),
  );
}
