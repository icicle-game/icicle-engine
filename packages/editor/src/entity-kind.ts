/** What a tree row shows an Entity as, by the Components it has. */
export type EntityKind =
  | "scene"
  | "camera"
  | "vrm"
  | "skeleton"
  | "joint"
  | "mesh"
  | "sprite"
  | "animation"
  | "body"
  | "collider"
  | "entity";

/** The kinds a tree row can show, first match wins; each with its Components and filter word. */
export const entityKinds: readonly {
  kind: EntityKind;
  components: readonly string[];
  word: string;
}[] = [
  { kind: "scene", components: ["icicle.SceneInstance"], word: "t:SceneInstance" },
  { kind: "camera", components: ["icicle.Camera"], word: "t:Camera" },
  { kind: "vrm", components: ["icicle.vrm.Model"], word: "t:vrm.Model" },
  { kind: "skeleton", components: ["icicle.Skeleton"], word: "t:Skeleton" },
  { kind: "joint", components: ["icicle.Joint"], word: "t:Joint" },
  { kind: "mesh", components: ["icicle.MeshRenderer"], word: "t:MeshRenderer" },
  { kind: "sprite", components: ["icicle.Sprite"], word: "t:Sprite" },
  { kind: "animation", components: ["icicle.AnimationPlayer"], word: "t:AnimationPlayer" },
  { kind: "body", components: ["icicle.RigidBody", "icicle.RigidBody2D"], word: "t:RigidBody" },
  { kind: "collider", components: ["icicle.Collider", "icicle.Collider2D"], word: "t:Collider" },
];

/** The first kind of `entityKinds` with any of `components`, else `"entity"`. */
export function kindOf(components: readonly string[]): EntityKind {
  return (
    entityKinds.find((k) => k.components.some((c) => components.includes(c)))?.kind ?? "entity"
  );
}
