import type { JsonObject } from "./component.ts";
import { IcicleError, type ProjectManifest } from "./protocol-client.ts";
import { schema } from "./schema.ts";

/** The Project Manifest's file name in the Project root. */
export const projectManifestFile = "icicle.json";

/** A path relative to the Project root that stays inside it. */
const inside = () =>
  schema.raw<string>({ type: "string" }, (value, path) =>
    typeof value !== "string"
      ? { path, message: "must be a string" }
      : value === "" || /^([a-zA-Z]:)?[\\/]/.test(value) || value.split(/[\\/]/).includes("..")
        ? { path, message: "must be a path inside the Project root" }
        : undefined,
  );

const manifestSchema = schema.object({
  format: schema.literal("icicle.project@1"),
  game: inside(),
  assets: inside(),
  startScene: schema.optional(inside()),
  settings: schema.optional(
    schema.raw<JsonObject>({ type: "object" }, (value, path) =>
      typeof value === "object" && value !== null && !Array.isArray(value)
        ? undefined
        : { path, message: "must be an object" },
    ),
  ),
});

/** Checks parsed `icicle.json`; fails with `icicle.invalid_input` at the first bad field. */
export function parseProjectManifest(json: unknown): ProjectManifest {
  const mismatch = manifestSchema.check(json, "");
  if (mismatch) {
    const where = mismatch.path ? `"${mismatch.path}"` : "it";
    const message = `Invalid Project Manifest: ${where} ${mismatch.message}.`;
    throw new IcicleError("icicle.invalid_input", message, { path: mismatch.path });
  }
  return json as ProjectManifest;
}
