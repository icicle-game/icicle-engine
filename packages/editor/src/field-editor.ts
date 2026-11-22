/** How the inspector edits one field, read off the field's JSON Schema alone. */
export type FieldEditor =
  | { readonly kind: "number"; readonly integer: boolean }
  | { readonly kind: "boolean" }
  | { readonly kind: "enum"; readonly options: readonly string[] }
  /** An Asset reference may be null: no Asset. */
  | { readonly kind: "string"; readonly nullable: boolean }
  | { readonly kind: "array"; readonly length: number; readonly items: FieldEditor }
  /** Shown, not edited. */
  | { readonly kind: "json" };

export function fieldEditor(schema: unknown): FieldEditor {
  const s = (schema ?? {}) as Record<string, unknown>;
  if (Array.isArray(s.enum)) return { kind: "enum", options: s.enum as string[] };
  const types = Array.isArray(s.type) ? s.type : [s.type];
  if (types.includes("number")) return { kind: "number", integer: false };
  if (types.includes("integer")) return { kind: "number", integer: true };
  if (types.includes("boolean")) return { kind: "boolean" };
  if (types.includes("string")) return { kind: "string", nullable: types.includes("null") };
  if (s.type === "array" && typeof s.minItems === "number" && s.minItems === s.maxItems) {
    return { kind: "array", length: s.minItems, items: fieldEditor(s.items) };
  }
  return { kind: "json" };
}
