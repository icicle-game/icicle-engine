import type { IconName } from "@icicle-engine/ui";

/** The icon each Component gives its Entity, the most telling first. */
const ENTITY_ICONS: readonly (readonly [string, IconName])[] = [
  ["icicle.Camera", "camera"],
  ["icicle.ToonLight", "light-directional"],
  ["icicle.ParticleSystem", "vfx"],
  ["icicle.vrm.Model", "avatar"],
  ["icicle.Skeleton", "skeleton"],
  ["icicle.MeshRenderer", "mesh"],
  ["icicle.SkinnedMesh", "mesh"],
  ["icicle.Sprite", "sprite"],
  ["icicle.SceneInstance", "scene"],
];

/** The icon of an Entity with these Components: its most telling one's, else a plain `entity`. */
export const entityIcon = (components: readonly string[]): IconName =>
  ENTITY_ICONS.find(([c]) => components.includes(c))?.[1] ?? "entity";

/** A Component's own icon. */
export const componentIcon = (component: string): IconName =>
  // A Transform tells nothing of its Entity.
  component === "icicle.Transform"
    ? "transform"
    : (ENTITY_ICONS.find(([c]) => c === component)?.[1] ?? "component");

export type AssetStripe =
  | "scene"
  | "mesh"
  | "material"
  | "texture"
  | "animation"
  | "audio"
  | "vfx"
  | "other";

const ASSET_LOOKS: Readonly<
  Record<string, { readonly icon: IconName; readonly stripe: AssetStripe }>
> = {
  "icicle.scene": { icon: "scene", stripe: "scene" },
  "icicle.gltf": { icon: "model", stripe: "mesh" },
  "icicle.mesh": { icon: "mesh", stripe: "mesh" },
  "icicle.vrm": { icon: "avatar", stripe: "mesh" },
  "icicle.material": { icon: "material", stripe: "material" },
  "icicle.texture": { icon: "texture", stripe: "texture" },
  "icicle.image": { icon: "texture", stripe: "texture" },
  "icicle.animationClip": { icon: "animation", stripe: "animation" },
  "icicle.audio": { icon: "audio", stripe: "audio" },
  "icicle.vfx": { icon: "vfx", stripe: "vfx" },
};

/** An Asset Kind's icon and the asset type color of its tile's stripe; a plain file for any other. */
export const assetLook = (kind: string): { icon: IconName; stripe: AssetStripe } =>
  ASSET_LOOKS[kind] ?? { icon: "file", stripe: "other" };
