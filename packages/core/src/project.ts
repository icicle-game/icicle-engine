import type { Nullable } from "@icicle-engine/types";
import { assetPath } from "./asset.ts";
import type { JsonObject } from "./component.ts";
import { IcicleError, type ProjectManifest } from "./protocol-client.ts";
import { schema } from "./schema.ts";
import { parseToml, TomlSyntaxError, tomlText } from "./toml.ts";

/** The Project Manifest's file name in the Project root. */
export const projectManifestFile = "project.iproject";

/** The hint for a directory without a Project Manifest. */
export const noProjectManifestHint =
  "A Project with icicle.json is converted by `icicle migrate <dir>`.";

/** A path relative to the Project root that stays inside it. */
const inside = () =>
  schema.raw<string>({ type: "string" }, (value, path) =>
    typeof value !== "string"
      ? { path, message: "must be a string" }
      : value === "" || /^([a-zA-Z]:)?[\\/]/.test(value) || value.split(/[\\/]/).includes("..")
        ? { path, message: "must be a path inside the Project root" }
        : undefined,
  );

/** An `icicle.scene:` reference to an `.iscene` file: an imported Scene has no file to load. */
const sceneFileRef = () =>
  schema.raw<string>({ type: "string" }, (value, path) => {
    const ref = typeof value === "string" && /^icicle\.scene:([^#]+\.iscene)$/.exec(value);
    if (!ref) return { path, message: 'must be an "icicle.scene:" reference to an .iscene file' };
    try {
      assetPath(ref[1] as string);
    } catch (e) {
      return { path, message: `names a bad file: ${(e as Error).message.slice(0, -1)}` };
    }
    return undefined;
  });

const manifestSchema = schema.object({
  format: schema.literal("icicle.project@2"),
  game: inside(),
  assets: inside(),
  startScene: schema.optional(sceneFileRef()),
  settings: schema.optional(
    schema.raw<JsonObject>({ type: "object" }, (value, path) =>
      typeof value === "object" && value !== null && !Array.isArray(value)
        ? undefined
        : { path, message: "must be an object" },
    ),
  ),
});

/** Checks a parsed Project Manifest; fails with `icicle.invalid_input` at the first bad field. */
export function parseProjectManifest(json: unknown): ProjectManifest {
  const format = (json as Nullable<{ format?: unknown }>)?.format;
  if (format === "icicle.project@1") {
    const message = `Project Manifest format "${format}" is older than this engine's; convert the Project with \`icicle migrate <dir>\`.`;
    throw new IcicleError("icicle.invalid_input", message, { path: "format" });
  }
  const mismatch = manifestSchema.check(json, "");
  if (mismatch) {
    const where = mismatch.path ? `"${mismatch.path}"` : "it";
    const message = `Invalid Project Manifest: ${where} ${mismatch.message}.`;
    throw new IcicleError("icicle.invalid_input", message, { path: mismatch.path });
  }
  return json as ProjectManifest;
}

/** The Project Manifest in `text`; fails with `icicle.invalid_input` when it is not TOML or not valid. */
export function projectManifestOf(text: string): ProjectManifest {
  let json: unknown;
  try {
    json = parseToml(text);
  } catch (e) {
    if (!(e instanceof TomlSyntaxError)) throw e;
    throw new IcicleError("icicle.invalid_input", `Invalid Project Manifest: ${e.message}`);
  }
  return parseProjectManifest(json);
}

/** The canonical TOML text of a Project Manifest. */
export const projectText = (manifest: ProjectManifest): string =>
  tomlText(manifest as unknown as JsonObject, manifestSchema.json);
