import type { IconName } from "@icicle-engine/ui";

/** The icon each Component gives its Entity, the most telling first. */
const ENTITY_ICONS: readonly (readonly [string, IconName])[] = [
  ["icicle.Camera", "camera"],
  ["icicle.DirectionalLight", "light-directional"],
  ["icicle.PointLight", "light-point"],
  ["icicle.SpotLight", "light-spot"],
  ["icicle.SkyEnvironment", "light-directional"],
  ["icicle.PostProcess", "vfx"],
  ["icicle.ToonLight", "light-directional"],
  ["icicle.AudioSource", "audio"],
  ["icicle.AudioListener", "audio"],
  ["icicle.AudioVolume", "audio"],
  ["icicle.TriggerVolume", "collider"],
  ["icicle.KillVolume", "warning"],
  ["icicle.PhysicsVolume", "force-field"],
  ["icicle.BlockingVolume", "collider"],
  ["icicle.NavBoundsVolume", "grid"],
  ["icicle.NavModifierVolume", "grid"],
  ["icicle.LightmapImportanceVolume", "light-point"],
  ["icicle.Volume", "collider"],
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
