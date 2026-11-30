/**
 * The one way JSON becomes values in a World: every value of a write is prepared, which checks it
 * all and changes nothing, then committed. ChildOfs are checked against the Hierarchy as well, as
 * the World itself despawns a child whose parent is gone.
 */
import type { Nullable, Optional } from "@icicle-engine/types";
import { type AssetHandle, decodeInlineAsset, type InlineAsset } from "./asset.ts";
import type { AnyComponent, Entity, Field, JsonObject, JsonValue } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import type { Message } from "./message.ts";
import { type EntityRef, IcicleError } from "./protocol-client.ts";
import { closest } from "./registry.ts";
import type { AnyResource } from "./resource.ts";
import {
  assetsOf,
  decodeFields,
  insideInstance,
  isSceneInstance,
  mapLeaves,
  NO_ENTITY,
  refersToEntities,
  SceneError,
} from "./value-codec.ts";
import type { World, WorldData } from "./world.ts";

/** What has a value to write. */
type Valued = AnyComponent | AnyResource | Message;

/** What only the source of a write knows. */
export interface WriteSource {
  /** What to hold for an Entity leaf that is not empty; throws when it names no Entity. */
  readonly entity: (ref: unknown, path: string) => number;
  /** Whether an Asset leaf may hold an anonymous Asset inline. */
  readonly inlineAssets: boolean;
}

/** The live Entity a number or Scene Id names. */
export function resolveEntity(w: World, ref: EntityRef, path: string): Entity {
  if (typeof ref === "number") {
    if (w.alive(ref)) return ref;
    throw new IcicleError("icicle.no_entity", `Entity ${ref} is not alive.`, {
      path,
      hint: "Entity numbers hold for one run and die with their Entity; refer to Entities by Scene Id.",
    });
  }
  const found = w.sceneIds.get(ref);
  if (found !== undefined) return found;
  throw new IcicleError("icicle.no_entity", `No Entity has Scene Id "${ref}".`, {
    path,
    candidates: closest(ref, [...w.sceneIds.keys()]),
  });
}

/** The values of Inspection Methods: an Entity is its number, alive or not, or what `resolve` takes. */
export const protocolSource = (resolve: (ref: string, path: string) => Entity): WriteSource => ({
  inlineAssets: false,
  entity(ref, path) {
    if (typeof ref === "string") return resolve(ref, path);
    if (Number.isSafeInteger(ref) && (ref as number) >= 0) return ref as number;
    throw new SceneError(path, "must be an Entity number, a Scene Id or null");
  },
});

/** An Asset leaf, checked and decoded without touching the AssetStore. */
type PreparedAsset = Nullable<string | InlineAsset>;

function prepareAsset(
  w: WorldData,
  ref: Nullable<string | JsonObject>,
  path: string,
  kind: string,
  inline: boolean,
): PreparedAsset {
  if (ref === null) return null;
  if (!inline && typeof ref !== "string") {
    throw new SceneError(path, `must be a "${kind}" reference, not ${JSON.stringify(ref)}`);
  }
  try {
    const assets = assetsOf(w);
    return typeof ref === "string"
      ? assets.canonical(ref)
      : decodeInlineAsset(w.registry, assets.canonical, kind, ref);
  } catch (e) {
    throw new SceneError(path, (e as Error).message);
  }
}

function commitAsset(w: WorldData, prepared: PreparedAsset): AssetHandle {
  if (prepared === null) return 0;
  const assets = assetsOf(w);
  return typeof prepared === "string" ? assets.load(prepared) : assets.loadInline(prepared);
}

/** A field of Entities with none in every leaf. */
const noEntities = (field: Field<unknown>): unknown => {
  const { of } = field;
  return of
    ? Array.from({ length: field.json.minItems as number }, () => noEntities(of))
    : NO_ENTITY;
};

/**
 * Checks a value's JSON, at its current version, without changing anything; commitWrite makes the
 * result the value to write. An Entity left out, null or "" is NO_ENTITY, other fields left out
 * stay out. Throws SceneError, or what `source` throws.
 */
export function prepareWrite(
  w: WorldData,
  x: Valued,
  json: unknown,
  path: string,
  source: WriteSource,
): unknown {
  if ("object" in x && x.object) {
    if (!x.serialize) throw new SceneError(path, "has no JSON form, so it cannot be written");
    return json === null ? undefined : x.serialize.load(json as JsonValue);
  }
  const value = decodeFields(
    x.fields,
    json,
    path,
    (v, at) => (v === null || v === "" ? NO_ENTITY : source.entity(v, at)),
    (ref, at, kind) => prepareAsset(w, ref, at, kind, source.inlineAssets),
  );
  for (const [name, field] of Object.entries(x.fields)) {
    if (!Object.hasOwn(value, name) && refersToEntities(field)) value[name] = noEntities(field);
  }
  return value;
}

/** The value to write for a prepared one: its Assets loaded. */
export function commitWrite(w: WorldData, x: Valued, prepared: unknown): unknown {
  if ("object" in x && x.object) return prepared;
  const out: Record<string, unknown> = {};
  for (const [name, v] of Object.entries(prepared as Record<string, unknown>)) {
    out[name] = mapLeaves(x.fields[name] as Field<unknown>, v, (f, leaf) =>
      f.asset !== undefined ? commitAsset(w, leaf as PreparedAsset) : leaf,
    );
  }
  return out;
}

const SELF_OR_BELOW = "is the Entity itself or its descendant";
const IN_INSTANCE = "is a Scene Instance or was made by one";

/** The parent of a live Entity, undefined for a root. */
const parentIn = (w: WorldData, e: Entity): Optional<Entity> => w.get(e, ChildOf)?.parent;

/**
 * Fails unless `e`, or a new Entity, may go under `parent`, or among the roots without one. A
 * Scene Instance's subtree is its Scene's: spawning it again would undo the move. To `restore` an
 * Entity where it was, only the parent has to be there. `outside` is as `insideInstance` has it.
 */
export function checkMove(
  w: WorldData,
  e: Optional<Entity>,
  parent: Optional<Entity>,
  entityPath: string,
  parentPath: string,
  restore = false,
  outside?: Set<Entity>,
): void {
  if (parent === NO_ENTITY) throw new SceneError(parentPath, "must name the parent");
  if (parent !== undefined) resolveEntity(w, parent, parentPath);
  if (restore) return;
  if (e !== undefined && insideInstance(w, e, outside)) {
    throw new SceneError(entityPath, "was made by a Scene Instance, whose Scene places it");
  }
  if (parent === undefined) return;
  // Only an Entity with children is above any other.
  const above = e !== undefined && w.hasChildren(e);
  for (let a: Optional<Entity> = parent; a !== undefined; a = above ? parentIn(w, a) : undefined) {
    if (a === e) throw new SceneError(parentPath, SELF_OR_BELOW);
  }
  if (isSceneInstance(w, parent) || insideInstance(w, parent, outside)) {
    throw new SceneError(parentPath, IN_INSTANCE);
  }
}

/** checkMove for the ChildOf among the values to write to `e`, or to a new Entity, if one moves it. */
export function checkChildOf(
  w: WorldData,
  e: Optional<Entity>,
  writes: Iterable<readonly [AnyComponent, unknown]>,
  entityPath: string,
  componentsPath: string,
  restore = false,
  outside?: Set<Entity>,
): void {
  for (const [c, value] of writes) {
    if (c !== ChildOf) continue;
    const { parent } = value as ChildOf;
    if (e !== undefined && parentIn(w, e) === parent && w.alive(parent)) continue;
    checkMove(w, e, parent, entityPath, `${componentsPath}.${ChildOf.id}.parent`, restore, outside);
  }
}

/**
 * checkMove for Entities to spawn together, whose ChildOfs name each other by position;
 * `pathOf(i)` is where Entity `i`'s parent is written.
 */
export function checkTree(
  parents: readonly Optional<number>[],
  instance: (i: number) => boolean,
  pathOf: (i: number) => string,
): void {
  const orphan = parents.indexOf(NO_ENTITY);
  if (orphan >= 0) throw new SceneError(pathOf(orphan), "must name the parent");
  /** Outside every Scene Instance and in no cycle, as is all above them. */
  const safe = new Set<number>();
  parents.forEach((parent, i) => {
    const walked = new Set<number>();
    for (let a = parent; a !== undefined && !safe.has(a); a = parents[a]) {
      if (a === i) throw new SceneError(pathOf(i), SELF_OR_BELOW);
      if (instance(a)) throw new SceneError(pathOf(i), IN_INSTANCE);
      // A cycle `i` is not in; the Entities in it fail.
      if (walked.has(a)) return;
      walked.add(a);
    }
    for (const a of walked) safe.add(a);
  });
}
