import type { JsonValue, Optional, WorldOp } from "@icicle-engine/core/protocol-client";
import type { Session } from "./app-sessions.ts";
import type { AssetFile } from "./asset-browser.ts";
import { assetRef, baseName, fileOf, nameOf, refPath } from "./asset-path.ts";
import type { DroppedAsset } from "./drag.ts";
import type { TreeEntity } from "./entity-tree.ts";
import { fieldEditor } from "./field-editor.ts";
import { m } from "./i18n/i18n.ts";
import { derived, takesChildren } from "./tree-drop.ts";

/** The Component an Entity spawned from each kind of Asset has, the field that takes it, and the Scene Id base with no name. */
const spawned: Readonly<Record<string, { component: string; field: string; name: string }>> = {
  "icicle.scene": { component: "icicle.SceneInstance", field: "scene", name: "Scene" },
  "icicle.mesh": { component: "icicle.MeshRenderer", field: "mesh", name: "Mesh" },
  "icicle.texture": { component: "icicle.Sprite", field: "texture", name: "Sprite" },
  "icicle.vfx": { component: "icicle.ParticleSystem", field: "effect", name: "Vfx" },
};

/** The kinds of Asset a drop always spawns an Entity of, even on an Entity with a field that takes them. */
const spawnOnly = new Set(["icicle.scene", "icicle.mesh"]);

/**
 * The Asset `path`, `#` name and all, of `kind` as a drop takes it. Its Scene Id base is a model
 * Scene's file name with no extension, the last segment of any other `#` name, or else the file
 * name less its extension.
 */
export function droppedAsset(kind: string, path: string): DroppedAsset {
  const name = nameOf(path);
  const base = baseName(fileOf(path));
  const raw =
    name === "scene"
      ? base.split(".")[0]
      : name !== undefined
        ? baseName(name)
        : base.includes(".")
          ? base.slice(0, base.lastIndexOf("."))
          : base;
  const safe = (raw ?? "").replace(/[^A-Za-z0-9_.:-]+/g, "_");
  // A name in another script leaves no letter or digit, as a translated default name does.
  const named = /[A-Za-z0-9]/.test(safe) ? safe : "";
  return { ref: assetRef(kind, path), kind, name: named || (spawned[kind]?.name ?? "Entity") };
}

/** What dropping the source file drops: the file where it is an Asset itself, else its model's Scene, else its image. */
export function fileAsset(
  file: Pick<AssetFile, "path" | "kind" | "assets">,
): Optional<DroppedAsset> {
  if (file.kind !== undefined) return droppedAsset(file.kind, file.path);
  const found =
    file.assets.find((a) => a.kind === "icicle.scene" && a.path.endsWith("#scene")) ??
    file.assets.find((a) => a.kind === "icicle.texture" && a.path === file.path);
  return found && droppedAsset(found.kind, found.path);
}

/**
 * The change giving `e` the Asset in the first field of its Components, by `schemas`
 * (`registry.schema`), that references that kind of Asset.
 */
export function assetMutation(
  asset: DroppedAsset,
  e: TreeEntity,
  schemas: Readonly<Record<string, unknown>>,
): Optional<WorldOp> {
  if (spawnOnly.has(asset.kind)) return undefined;
  for (const component of e.components) {
    const editor = fieldEditor(schemas[component]);
    if (editor.kind !== "object") continue;
    const field = Object.keys(editor.fields).find((key) => {
      const f = editor.fields[key];
      return f?.kind === "asset" && f.assetKind === asset.kind;
    });
    if (field !== undefined)
      return {
        op: "mutate",
        entity: e.entity,
        components: { [component]: { [field]: asset.ref } },
      };
  }
  return undefined;
}

export interface AssetDropContext {
  readonly entities: ReadonlyMap<number, TreeEntity>;
  /** `registry.schema` of each Component the App has. */
  readonly schemas: Readonly<Record<string, unknown>>;
  /** The Project path of the Scene the App has open. */
  readonly scene: Optional<string>;
  /** A Scene Id for a new Entity from a base name. */
  readonly sceneId: (name: string) => string;
}

export interface AssetDropTarget {
  /** The Entity dropped on: hit in the viewport, or the middle of its tree row. */
  readonly on?: Optional<number>;
  /** Where an Entity spawned goes: a root at a world point, or in the tree among `parent`'s children, before `before` or last. */
  readonly place:
    | { readonly at: readonly number[] }
    | { readonly parent?: Optional<number>; readonly before?: Optional<number> };
}

/**
 * The ops of one drop of `asset`: a change to the Entity dropped on where it takes the Asset, else
 * a new Entity where the drop places it; none for a kind of Asset no drop takes. Throws, with what
 * to tell the user, for a drop that is refused.
 */
export function assetDropOps(
  asset: DroppedAsset,
  { on, place }: AssetDropTarget,
  ctx: AssetDropContext,
): Optional<WorldOp[]> {
  const target = on === undefined ? undefined : ctx.entities.get(on);
  const change = target && assetMutation(asset, target, ctx.schemas);
  if (change && target) {
    if (derived(target, ctx.entities)) throw new Error(m().assets.dropDerived);
    return [change];
  }
  if (asset.kind === "icicle.material") throw new Error(m().assets.dropNoTarget);
  const spawn = spawned[asset.kind];
  if (!spawn) return undefined;
  if (!(spawn.component in ctx.schemas))
    throw new Error(m().assets.dropMissingComponent({ component: spawn.component }));
  const path = refPath(asset.ref);
  // shortcut: the Scene's Project path ends in its Asset Path, unknown asset root and all; pass the root if a Scene outside it ever opens.
  if (asset.kind === "icicle.scene" && (ctx.scene === path || ctx.scene?.endsWith(`/${path}`)))
    throw new Error(m().assets.dropSelf);
  const components: Record<string, JsonValue> = {
    [spawn.component]: { [spawn.field]: asset.ref },
    "icicle.Transform": "at" in place ? { translation: [...place.at] } : {},
  };
  const ops: WorldOp[] = [{ op: "spawn", components, sceneId: ctx.sceneId(asset.name) }];
  if ("at" in place) return ops;
  const parent = place.parent === undefined ? undefined : ctx.entities.get(place.parent);
  if (parent) {
    if (!takesChildren(parent, ctx.entities)) throw new Error(m().assets.dropDerived);
    components["icicle.ChildOf"] = { parent: parent.entity };
  }
  if (place.before !== undefined)
    ops.push({
      op: "reparent",
      entity: "~0",
      parent: parent?.entity ?? null,
      before: place.before,
    });
  return ops;
}

/** Drops `asset` on `target` in the Session's App as one Undo Group, and selects what it spawns. */
export async function dropAsset(
  {
    tree,
    schemas,
    scene,
    undo,
    inspect,
  }: Pick<Session, "tree" | "schemas" | "scene" | "undo" | "inspect">,
  asset: DroppedAsset,
  target: AssetDropTarget,
): Promise<void> {
  const ops = assetDropOps(asset, target, {
    entities: tree.entities(),
    schemas,
    scene: scene.path(),
    sceneId: tree.freshSceneId,
  });
  if (!ops) return;
  const { results } = await undo.apply(ops);
  if (ops[0]?.op === "spawn") await inspect.select(results[0]?.entity);
}
