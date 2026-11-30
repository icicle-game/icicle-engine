import type { Optional } from "@icicle-engine/types";
import { type AssetManifest, endsIn, NotFoundError, parseAssetManifest } from "./asset.ts";
import { isAssetId, isPassedOver, withoutAssetId } from "./asset-id.ts";
import { assetIdsSeenFile, createAssetIndex } from "./asset-index.ts";
import { assetPath } from "./asset-ref.ts";
import { scriptExtensions } from "./code-kinds.ts";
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
export const projectManifestFile = "project.icicle";

/** The hint for a directory without a Project Manifest. */
export const noProjectManifestHint: string = `A Project directory holds ${projectManifestFile}.`;

/** A reference of the Asset Kind `kind` to a file that ends in one of `endings`: an imported Asset has no file to load. */
const fileRef = (kind: string, endings: readonly string[], like: string) =>
  schema.raw<string>({ type: "string" }, (value, path) => {
    const prefix = `${kind}:`;
    const file =
      typeof value === "string" && value.startsWith(prefix) && value.slice(prefix.length);
    if (file && isAssetId(file)) return undefined;
    if (!file || file.includes("#") || !endings.some((e) => endsIn(file, e))) {
      return {
        path,
        message: `must be an "${prefix}" reference to a ${endings.join(", ")} file, like "${prefix}${like}"`,
      };
    }
    try {
      assetPath(file);
    } catch (e) {
      return { path, message: `names a bad file: ${(e as Error).message.slice(0, -1)}` };
    }
    return undefined;
  });

/** A directory in the Project, as Asset Paths under it start: no `.`, `..`, `\\` or trailing `/`, where Assets are found. */
const mountedDir = (what: string, like: string) =>
  schema.raw<string>({ type: "string" }, (value, path) => {
    let canonical: Optional<string>;
    try {
      if (typeof value === "string" && !value.includes("#")) canonical = assetPath(value);
    } catch {
      // No path: told of below.
    }
    return canonical !== undefined &&
      canonical === value &&
      !value.startsWith("@") &&
      !value.split("/").some(isPassedOver)
      ? undefined
      : { path, message: `must be ${what}: a directory in the Project, like "${like}"` };
  });

const manifestSchema = schema.object({
  format: schema.literal("icicle.project@2"),
  game: fileRef("icicle.script", scriptExtensions, "src/game.ts"),
  assets: mountedDir("the asset directory", "assets"),
  code: mountedDir("the directory of the Game's code", "src"),
  startScene: schema.optional(fileRef("icicle.scene", [sceneSuffix], "assets/main.scene")),
  settings: schema.optional(
    schema.raw<JsonObject>({ type: "object" }, (value, path) =>
      typeof value === "object" && value !== null && !Array.isArray(value)
        ? undefined
        : { path, message: "must be an object" },
    ),
  ),
});

/** The directories of a Project its Assets are in; Asset Paths start with one of them. */
export const projectDirs = ({
  assets,
  code,
}: Pick<ProjectManifest, "assets" | "code">): readonly [assets: string, code: string] => [
  assets,
  code,
];

/** Checks a parsed Project Manifest; fails with `icicle.invalid_input` at the first bad field. */
export function parseProjectManifest(json: unknown): ProjectManifest {
  const mismatch = manifestSchema.check(json, "");
  if (mismatch) {
    const where = mismatch.path ? `"${mismatch.path}"` : "it";
    const message = `Invalid Project Manifest: ${where} ${mismatch.message}.`;
    throw new IcicleError("icicle.invalid_input", message, { path: mismatch.path });
  }
  const manifest = json as ProjectManifest;
  const [assets, code] = projectDirs(manifest).map((dir) => `${dir}/`.toLowerCase()) as [
    string,
    string,
  ];
  // In any letter case, as file systems may take them for one.
  if (assets.startsWith(code) || code.startsWith(assets)) {
    const message = 'Invalid Project Manifest: "code" must be a directory apart from "assets".';
    throw new IcicleError("icicle.invalid_input", message, { path: "code" });
  }
  return manifest;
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
  /** Whether its Assets are what `icicle bake` wrote to `baked`. */
  readonly baked: boolean;
  /** The Project Manifest, and where the Game and the start Scene are now, unless no file is it. */
  info(): Promise<ProjectInfo>;
  /** The path of the Game module now from the Project root; rejects when no file is it. */
  game(): Promise<string>;
  /** The path of the start Scene's file now from the Project root, none without one; rejects when no file is it. */
  startScene(): Promise<Optional<string>>;
  /** The path of the file to read for the Scene at `path`, both from the Project root. */
  sceneFile(path: string): string;
}

export interface OpenOptions {
  /** Whether to run what `icicle bake` made of it, if it did; true by default. */
  readonly baked?: boolean;
  /**
   * The Asset Ids of the code and the files ending in one of `authored` in the Project's directories
   * `dirs`, by path from its root.
   */
  readonly ids?: (
    dirs: readonly string[],
    authored: readonly string[],
  ) =>
    | Iterable<readonly [path: string, id: string]>
    | Promise<Iterable<readonly [path: string, id: string]>>;
}

/** What a reference's Asset is in: an Asset Id or an Asset Path. */
const targetOf = (ref: string) => ref.slice(ref.indexOf(":") + 1);

/** The Asset Paths of the files with the Asset Id `ref` names, sorted. */
const holdersOf = (ref: string, ids: Iterable<readonly [path: string, id: string]>): string[] =>
  [...ids].flatMap(([path, id]) => (id === targetOf(ref) ? [path] : [])).sort();

/**
 * The Asset Path of the file the Project Manifest's reference `ref` names, whose id is among `ids`.
 * When no file has it, or several do, it is where the last-seen cache, whose text is `seen`, has it,
 * as an editing session gives it back there or leaves it there; undefined otherwise.
 */
export function projectFile(
  ref: string,
  ids: Iterable<readonly [path: string, id: string]>,
  seen = "",
): Optional<string> {
  const target = targetOf(ref);
  if (!isAssetId(target)) return assetPath(target);
  const found = holdersOf(ref, ids);
  if (found.length === 1) return found[0];
  const index = createAssetIndex();
  index.recall(seen);
  const last = index.lastPathOf(target);
  return last !== undefined && (found.length === 0 || found.includes(last)) ? last : undefined;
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
  try {
    packed = parseAssetManifest(await read("baked/manifest.json"));
  } catch (e) {
    if (baked && !(e instanceof NotFoundError)) {
      const hint = "Run icicle bake again to write it anew.";
      throw bad("Asset Manifest", "baked/manifest.json", e, hint);
    }
  }
  const files = baked ? packed?.assets : undefined;
  const { startScene } = manifest;
  const held = async (ref: string) =>
    isAssetId(targetOf(ref))
      ? [...((await ids?.(projectDirs(manifest), [sceneSuffix])) ?? [])]
      : [];
  const now = async (ref: string) =>
    projectFile(ref, await held(ref)) ??
    projectFile(ref, await held(ref), await read(assetIdsSeenFile).catch(() => ""));
  const gamePath = async (): Promise<Optional<string>> => packed?.game ?? now(manifest.game);
  const startScenePath = async (): Promise<Optional<string>> => {
    if (startScene === undefined) return undefined;
    return files && packed ? projectFile(startScene, Object.entries(packed.ids)) : now(startScene);
  };
  const lost = async (what: string, key: string, ref: string) => {
    const several = holdersOf(ref, await held(ref));
    return several.length > 0
      ? new IcicleError(
          "icicle.invalid_input",
          `The ${what} "${ref}" is several files: ${several.map((p) => `"${p}"`).join(", ")}.`,
          {
            hint: "icicle ids --fix leaves the one with the shortest path its Asset Id and gives the others their own.",
            candidates: several,
          },
        )
      : new IcicleError(
          "icicle.invalid_input",
          `The ${what} "${ref}" names no file: no file has that Asset Id.`,
          {
            hint: `Set ${key} in ${projectManifestFile} to "${ref.slice(0, ref.indexOf(":"))}:<its path>", then run icicle ids.`,
          },
        );
  };
  return {
    root,
    manifest,
    baked: files !== undefined,
    async info() {
      const [game, scene] = [await gamePath(), await startScenePath()];
      return {
        ...manifest,
        ...(game !== undefined && { gamePath: game }),
        ...(scene !== undefined && { startScenePath: scene }),
      };
    },
    async game() {
      const path = await gamePath();
      if (path !== undefined) return path;
      throw await lost("Game", "game", manifest.game);
    },
    async startScene() {
      const path = await startScenePath();
      if (startScene === undefined || path !== undefined) return path;
      throw await lost("start Scene", "startScene", startScene);
    },
    sceneFile(path) {
      const asset = segmentsOf(path).join("/");
      const inside = files && !path.startsWith("/") && Object.hasOwn(files, asset);
      return inside ? `baked/${files[asset]}` : path;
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
