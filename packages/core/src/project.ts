import type { Optional } from "@icicle-engine/types";
import { type AssetManifest, endsIn, NotFoundError, parseAssetManifest } from "./asset.ts";
import { isAssetId, withoutAssetId } from "./asset-id.ts";
import { assetPath } from "./asset-ref.ts";
import type { JsonObject } from "./component.ts";
import {
  IcicleError,
  type ProjectInfo,
  type ProjectManifest,
  sceneSuffix,
} from "./protocol-client.ts";
import { invalidParams, unknownName } from "./protocol-error.ts";
import type { Scene } from "./scene.ts";
import { schema } from "./schema.ts";
import { parseToml, TomlSyntaxError, tomlText } from "./toml.ts";

/** The Project Manifest's file name in the Project root. */
export const projectManifestFile = "icicle.toml";

/** The hint for a directory without a Project Manifest. */
export const noProjectManifestHint: string = `A Project directory holds ${projectManifestFile}.`;

/** A path relative to the Project root that stays inside it. */
const inside = () =>
  schema.raw<string>({ type: "string" }, (value, path) =>
    typeof value !== "string"
      ? { path, message: "must be a string" }
      : value === "" || /^([a-zA-Z]:)?[\\/]/.test(value) || value.split(/[\\/]/).includes("..")
        ? { path, message: "must be a path inside the Project root" }
        : undefined,
  );

/** An `icicle.scene:` reference to a Scene file: an imported Scene has no file to load. */
const sceneFileRef = () =>
  schema.raw<string>({ type: "string" }, (value, path) => {
    const prefix = "icicle.scene:";
    const file =
      typeof value === "string" && value.startsWith(prefix) && value.slice(prefix.length);
    if (file && isAssetId(file)) return undefined;
    if (!file || file.includes("#") || !endsIn(file, sceneSuffix)) {
      return { path, message: `must be an "${prefix}" reference to a ${sceneSuffix} file` };
    }
    try {
      assetPath(file);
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

/** A Project as a Host runs it: its own assets, or what `icicle bake` made of them. */
export interface OpenedProject {
  /** The directory or URL it was opened at. */
  readonly root: string;
  readonly manifest: ProjectManifest;
  /** The path of the asset root: `baked` when `baked`. */
  readonly assets: string;
  /** Whether `assets` holds what `icicle bake` wrote. */
  readonly baked: boolean;
  /** The Project Manifest, and where the start Scene is now, unless no file is it. */
  info(): Promise<ProjectInfo>;
  /** The path of the start Scene's file now from the Project root, none without one; rejects when no file is it. */
  startScene(): Promise<Optional<string>>;
  /** The path of the file to read for the Scene at `path`, both from the Project root. */
  sceneFile(path: string): string;
}

export interface OpenOptions {
  /** Whether to run what `icicle bake` made of it, if it did; true by default. */
  readonly baked?: boolean;
  /** The Asset Ids of the files under the Project's asset root, by path from it. */
  readonly ids?: (
    assets: string,
  ) =>
    | Iterable<readonly [path: string, id: string]>
    | Promise<Iterable<readonly [path: string, id: string]>>;
}

/** The segments of `path`, without `.` or empty ones, nor `..` but those leaving the root. */
function segmentsOf(path: string): string[] {
  const out: string[] = [];
  for (const s of path.split("/")) {
    if (s === ".." && out.length > 0 && out.at(-1) !== "..") out.pop();
    else if (s !== "" && s !== ".") out.push(s);
  }
  return out;
}

/**
 * Opens the Project at `root`, whose files `read` gives as text by their path from it, or a
 * NotFoundError. One with `baked/manifest.json`, as `icicle bake` writes it, is baked, unless
 * `baked` is false.
 */
export async function openProject(
  root: string,
  read: (path: string) => Promise<string>,
  { baked = true, ids }: OpenOptions = {},
): Promise<OpenedProject> {
  const bad = (what: string, file: string, e: unknown, hint: string) =>
    new IcicleError(
      "icicle.invalid_input",
      `Cannot read the ${what} "${root.replace(/\/$/, "")}/${file}": ${(e as Error).message}`,
      { hint },
    );
  const text = await read(projectManifestFile).catch((e: unknown) => {
    throw bad("Project Manifest", projectManifestFile, e, noProjectManifestHint);
  });
  const manifest = projectManifestOf(text);
  let packed: Optional<AssetManifest>;
  if (baked) {
    try {
      packed = parseAssetManifest(await read("baked/manifest.json"));
    } catch (e) {
      if (!(e instanceof NotFoundError)) {
        const hint = "Run icicle bake again to write it anew.";
        throw bad("Asset Manifest", "baked/manifest.json", e, hint);
      }
    }
  }
  const files = packed?.assets;
  const target = manifest.startScene?.slice("icicle.scene:".length);
  const startScenePath = async (): Promise<Optional<string>> => {
    let scene = target;
    if (target !== undefined && isAssetId(target)) {
      const held = packed ? Object.entries(packed.ids) : ((await ids?.(manifest.assets)) ?? []);
      const found = [...held].filter(([, id]) => id === target).map(([path]) => path);
      scene = found.length === 1 ? found[0] : undefined;
    }
    return scene === undefined ? undefined : `${manifest.assets}/${scene}`;
  };
  return {
    root,
    manifest,
    assets: files ? "baked" : manifest.assets,
    baked: files !== undefined,
    async info() {
      const path = await startScenePath();
      return { ...manifest, ...(path !== undefined && { startScenePath: path }) };
    },
    async startScene() {
      const path = await startScenePath();
      if (target === undefined || path !== undefined) return path;
      throw new IcicleError(
        "icicle.invalid_input",
        `The start Scene "${manifest.startScene}" names no file: no one file has that Asset Id.`,
        {
          hint: "icicle ids lists the Project's ids; set startScene in icicle.toml to its Scene's.",
        },
      );
    },
    sceneFile(path) {
      const under = segmentsOf(manifest.assets);
      const segments = segmentsOf(path);
      const inside = !path.startsWith("/") && under.every((s, i) => segments[i] === s);
      const asset = segments.slice(under.length).join("/");
      return files && inside && Object.hasOwn(files, asset) ? `baked/${files[asset]}` : path;
    },
  };
}

/**
 * The Scene in the file `name`, whose text `read` gives; fails at `path` with `icicle.unknown_name`
 * when `read` finds no file, and with `icicle.invalid_params` when it is not a Scene file.
 */
export async function readScene(
  name: string,
  read: () => Promise<string>,
  path = "scene",
): Promise<Scene> {
  try {
    return parseToml(withoutAssetId(await read())) as unknown as Scene;
  } catch (e) {
    const { name: error, message } = e as Error;
    if (error === "NotFoundError") throw unknownName("Scene", name, [], path);
    throw invalidParams(path, `is the Scene "${name}", which cannot be read: ${message}`);
  }
}
