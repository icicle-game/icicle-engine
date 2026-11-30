import type { JsonObject, Optional } from "@icicle-engine/core";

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

/** The Scene Id a placed Asset of the file name `stem` gets: that, `-2`, `-3`… when taken. */
export async function uniqueSceneId(
  stem: string,
  taken: (sceneId: string) => Promise<boolean>,
): Promise<string> {
  let id = stem;
  for (let n = 2; await taken(id); n++) id = `${stem}-${n}`;
  return id;
}
