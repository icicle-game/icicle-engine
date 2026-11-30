import type { JsonObject, Optional } from "@icicle-engine/core";
import { fileName } from "./payloads.ts";

export type Vec3 = readonly [number, number, number];

/** The Component that shows an Asset of each placeable Asset Kind, and its field for it. */
const RECIPES: Readonly<Record<string, readonly [string, string]>> = {
  "icicle.scene": ["icicle.SceneInstance", "scene"],
  "icicle.mesh": ["icicle.MeshRenderer", "mesh"],
  "icicle.vfx": ["icicle.ParticleSystem", "effect"],
};

/**
 * The Drop Recipe of an Asset: the Components of an Entity at `at` that shows the Asset of `kind`
 * at `path`; nothing for a kind that is not placed, such as a texture.
 */
export function dropRecipe(kind: string, path: string, at: Vec3): Optional<JsonObject> {
  const recipe = RECIPES[kind];
  if (!recipe) return undefined;
  const [component, field] = recipe;
  return {
    "icicle.Transform": { translation: [...at] },
    [component]: { [field]: `${kind}:${path}` },
  };
}

/** Whether a Drop Recipe places Assets of `kind`. */
export const placeable = (kind: string): boolean => RECIPES[kind] !== undefined;

/** What `asset.kinds` and `asset.importers` say of the files they claim. */
export interface KindTable {
  readonly kinds: readonly { readonly id: string; readonly extensions: readonly string[] }[];
  readonly importers: readonly {
    readonly extensions: readonly string[];
    readonly produces: readonly string[];
  }[];
}

/**
 * The Asset an Asset Path places and its kind: an authored file's own kind, or the Scene an
 * imported model makes; a sub-Asset `file#mesh/Name` is of kind `icicle.mesh`.
 */
export function placedAsset(
  path: string,
  table: KindTable,
): Optional<{ readonly kind: string; readonly path: string }> {
  const [file = path, sub] = path.split("#", 2);
  // shortcut: sub-Asset names start with their kind's last segment, as the glTF Importer names them.
  if (sub !== undefined) return { kind: `icicle.${sub.split("/", 1)[0]}`, path };
  const dot = file.lastIndexOf(".");
  const ext = dot < 0 ? "" : file.slice(dot).toLowerCase();
  const own = table.kinds.find((k) => k.extensions.includes(ext));
  if (own) return { kind: own.id, path };
  const importer = table.importers.find((i) => i.extensions.includes(ext));
  // shortcut: an imported model's Scene is its `#scene` sub-Asset, as the glTF Importer makes it.
  if (importer?.produces.includes("icicle.scene")) {
    return { kind: "icicle.scene", path: `${path}#scene` };
  }
  const made = importer?.produces[0];
  return made === undefined ? undefined : { kind: made, path };
}

/** The Scene Id a placed Asset gets: its file's name without the ending, `-2`, `-3`… when taken. */
export async function uniqueSceneId(
  path: string,
  taken: (sceneId: string) => Promise<boolean>,
): Promise<string> {
  const name = fileName(path);
  const dot = name.lastIndexOf(".");
  const stem = (dot > 0 ? name.slice(0, dot) : name) || "asset";
  let id = stem;
  for (let n = 2; await taken(id); n++) id = `${stem}-${n}`;
  return id;
}
