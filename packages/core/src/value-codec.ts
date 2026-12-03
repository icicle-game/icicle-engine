import type { Nullable, Optional } from "@icicle-engine/types";
import { type AssetHandle, AssetKindKind, type AssetStore, AssetsResource } from "./asset.ts";
import {
  type AnyComponent,
  ComponentKind,
  type Entity,
  type Field,
  type Fields,
  isEntity,
  type JsonObject,
  type JsonValue,
  type Words,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import type { Message } from "./message.ts";
import type { EntityRef, IcicleError, WorldOp } from "./protocol-client.ts";
import { invalidParams } from "./protocol-error.ts";
import { closest, type Registry } from "./registry.ts";
import { type AnyResource, ResourceKind } from "./resource.ts";
import { SceneId } from "./scene-id.ts";
import type { World, WorldData } from "./world.ts";

/** Never alive: an index this high is never allocated. */
export const NO_ENTITY: number = Number.MAX_SAFE_INTEGER;

const utf8 = new TextEncoder();

export const isObject = (v: unknown): v is Record<string, unknown> =>
  typeof v === "object" && v !== null && !Array.isArray(v);

export const zeroWords = (bytes: number): Words => {
  const buffer = new ArrayBuffer(bytes);
  return {
    f32: new Float32Array(buffer),
    u32: new Uint32Array(buffer),
    i32: new Int32Array(buffer),
  };
};

/** Why a Scene or Component value cannot load or encode, and where in it. */
export class SceneError extends Error {
  /** Like `entities[2].components.game.Health.hp`. */
  readonly path: string;
  /** Why the value at `path` is invalid, without the leading path. */
  readonly reason: string;
  /** What the value could have been, closest first. */
  readonly candidates?: Optional<readonly string[]>;
  readonly hint?: Optional<string>;
  constructor(
    path: string,
    reason: string,
    extra: { candidates?: Optional<readonly string[]>; hint?: Optional<string> } = {},
  ) {
    super(`${path} ${reason}`);
    this.name = "SceneError";
    this.path = path;
    this.reason = reason;
    if (extra.candidates !== undefined) this.candidates = extra.candidates;
    if (extra.hint !== undefined) this.hint = extra.hint;
  }

  /** Converts this error to an `icicle.invalid_params` error, optionally prefixing `path`. */
  toInvalidParams(prefix?: string): IcicleError {
    const path = prefix ? `${prefix}.${this.path}` : this.path;
    return invalidParams(path, this.reason, { candidates: this.candidates, hint: this.hint });
  }
}

/** Runs `run`, whose SceneError becomes an `icicle.invalid_params` error with `prefix` before its path. */
export function asInvalidParams<T>(run: () => T, prefix?: string): T {
  try {
    return run();
  } catch (e) {
    throw e instanceof SceneError ? e.toInvalidParams(prefix) : e;
  }
}

const fail = (
  path: string,
  reason: string,
  extra?: { candidates?: Optional<readonly string[]>; hint?: Optional<string> },
): never => {
  throw new SceneError(path, reason, extra);
};

/**
 * Applies `leaf` to every scalar of a field's value, with its index path like `[1][0]`. The World
 * Hash, saving and loading each translate values that only hold within one run, such as Entities,
 * here, keyed by field type.
 */
export const mapLeaves = (
  field: Field<unknown>,
  value: unknown,
  leaf: (field: Field<unknown>, value: unknown, at: string) => unknown,
  at = "",
): unknown => {
  const { of } = field;
  return of
    ? (value as unknown[]).map((v, i) => mapLeaves(of, v, leaf, `${at}[${i}]`))
    : leaf(field, value, at);
};

const byId = (a: { id: string }, b: { id: string }): number => (a.id < b.id ? -1 : 1);

/** What the World Hash and Scenes cover, sorted by id, and what they cannot. */
export function coverage(registry: Registry): {
  components: AnyComponent[];
  resources: AnyResource[];
  uncovered: string[];
} {
  const components = registry.entries(ComponentKind).map((e) => e.value);
  const resources = registry.entries(ResourceKind).map((e) => e.value);
  const state = components.filter((c) => !c.derived);
  const stateResources = resources.filter((r) => r.state);
  const covers = (x: AnyComponent | AnyResource) => !x.object || x.serialize !== undefined;
  return {
    components: state.filter(covers).sort(byId),
    resources: stateResources.filter(covers).sort(byId),
    uncovered: [...state, ...stateResources]
      .filter((x) => !covers(x))
      .map((x) => x.id)
      .sort(),
  };
}

/** Whether a Component is state that travels as JSON, so an op can restore or copy it. */
export const restorable = (c: AnyComponent): boolean => !c.derived && (!c.object || !!c.serialize);

/** The App's Assets, which turn Asset Handles into reference strings and back. */
export const assetsOf = (w: WorldData): AssetStore => {
  const assets = w.registry.entry(ResourceKind, AssetsResource.id) && w.resource(AssetsResource);
  if (!assets) throw new Error("This World has no Assets, so it cannot resolve Asset Handles.");
  return assets;
};

export const refOf = (w: WorldData, handle: AssetHandle): Nullable<string> =>
  handle === 0 ? null : assetsOf(w).info(handle).ref;

/** The Scene Id of a live Entity, if it has one. */
export const sceneIdOf = (w: World, e: Entity): Optional<string> =>
  w.alive(e) ? w.get(e, SceneId) : undefined;

/** The shortest decimal that reads back as the f32 nearest `value`. */
export const shortestF32 = (value: number): number => {
  const x = Math.fround(value);
  // Any decimal of 6 digits survives a normal f32, and 9 digits tell every f32 apart.
  for (let digits = Math.abs(x) < 2 ** -126 ? 1 : 6; digits < 9; digits++) {
    const y = Number(x.toPrecision(digits));
    if (Math.fround(y) === x) return x === 0 ? x : y;
  }
  return Number(x.toPrecision(9));
};

/**
 * A POD field's value as JSON: `ref` writes each Entity, `asset` each Asset Handle other than 0,
 * by default as its reference string, 0 is null, and an f32 is the shortest decimal that reads
 * back as it. Both get the leaf's index path, like `[1]`.
 */
const fieldJson = (
  w: WorldData,
  field: Field<unknown>,
  value: unknown,
  ref: (e: Entity, at: string) => JsonValue,
  asset: (handle: AssetHandle, at: string) => JsonValue = (h) => refOf(w, h),
): JsonValue =>
  mapLeaves(field, value, (f, leaf, at) =>
    isEntity(f)
      ? ref(leaf as Entity, at)
      : f.asset !== undefined
        ? leaf === 0
          ? null
          : asset(leaf as AssetHandle, at)
        : f.json.type === "number"
          ? shortestF32(leaf as number)
          : leaf,
  ) as JsonValue;

/** A Component, Resource, or Message value as JSON; `ref` writes each Entity, Assets as reference strings. */
export function encodeValue(
  w: WorldData,
  x: AnyComponent | AnyResource | Message,
  value: unknown,
  ref: (e: Entity) => JsonValue,
): JsonValue {
  if ("object" in x && x.object)
    return value === undefined ? null : (x.serialize?.save(value) ?? null);
  const out: Record<string, JsonValue> = {};
  for (const [name, field] of Object.entries(x.fields)) {
    out[name] = fieldJson(w, field, (value as Record<string, unknown>)[name], ref);
  }
  return out;
}

export const refersToEntities = (field: Field<unknown>): boolean =>
  isEntity(field) || (field.of !== undefined && refersToEntities(field.of));

/**
 * A value as a Scene holds it, at `path`: without the fields that hold their default, Entities
 * through `idOf`, Assets as reference strings or anonymous ones inline. Throws SceneError for an
 * anonymous Asset that cannot be inline.
 */
export function sceneValueJson(
  w: WorldData,
  x: AnyComponent | AnyResource,
  v: unknown,
  path: string,
  idOf: (e: Entity, at: string) => JsonValue,
): JsonValue {
  if (x.object) return x.serialize?.save(v) ?? null;
  const assetJson = (handle: AssetHandle, at: string): JsonValue => {
    const ref = refOf(w, handle) as string;
    if (!ref.includes(":#")) return ref;
    return (
      assetsOf(w).inline(handle) ??
      fail(at, `refers to the anonymous Asset "${ref}", which a Scene cannot hold inline`)
    );
  };
  const out: Record<string, JsonValue> = {};
  for (const [name, field] of Object.entries(x.fields)) {
    const value = (v as Record<string, unknown>)[name];
    const words = zeroWords(field.size);
    field.write(words, 0, value);
    if (!refersToEntities(field) && words.u32.every((word) => word === 0)) continue;
    const at = `${path}.${name}`;
    out[name] = fieldJson(
      w,
      field,
      value,
      (e, i) => idOf(e, `${at}${i}`),
      (h, i) => assetJson(h, `${at}${i}`),
    );
  }
  return out;
}

/**
 * A field's JSON Schema as a Scene file holds it: Entities are Scene Ids, `~<n>` or null, and an
 * Asset of a kind in `inline` may be an object.
 */
const sceneField = (field: Field<unknown>, inline: ReadonlySet<string>): JsonValue => {
  if (isEntity(field)) return { type: ["string", "null"] };
  if (field.of) return { ...field.json, items: sceneField(field.of, inline) };
  if (field.asset !== undefined && inline.has(field.asset)) {
    return { anyOf: [field.json, { type: "object" }] };
  }
  return field.json;
};

export const inlineKinds = (registry: Registry): ReadonlySet<string> =>
  new Set(
    registry
      .entries(AssetKindKind)
      .filter((e) => e.enabled && e.value.inline)
      .map((e) => e.id),
  );

// Fields that hold their default are left out, so none is required.
export const valueSchema = (
  x: AnyComponent | AnyResource,
  inline: ReadonlySet<string>,
): JsonObject =>
  x.object
    ? {}
    : {
        type: "object",
        properties: Object.fromEntries(
          Object.entries(x.fields).map(([name, field]) => [name, sceneField(field, inline)]),
        ),
        additionalProperties: false,
      };

/** The JSON Schema of one Component's or Resource's value as a Scene holds it. */
export const sceneValueSchema = (registry: Registry, x: AnyComponent | AnyResource): JsonObject =>
  valueSchema(x, inlineKinds(registry));

/**
 * Checks the JSON of a value with these fields and returns the value to write; fields it leaves
 * out stay out. `entityOf` turns each Entity leaf into the Entity to write; `assetOf`, when
 * given, turns each Asset leaf, a reference string of the field's Asset Kind, null, or an object
 * holding an anonymous Asset of that kind inline, into the value to write. Throws SceneError.
 */
export function decodeFields(
  fields: Fields,
  json: unknown,
  path: string,
  entityOf: (v: unknown, path: string) => unknown,
  assetOf?: (ref: Nullable<string | JsonObject>, path: string, kind: string) => unknown,
): Record<string, unknown> {
  const leaf = (f: Field<unknown>, v: unknown, at: string): unknown => {
    const { json } = f;
    if (isEntity(f)) return entityOf(v, at);
    if (f.asset !== undefined && assetOf) {
      // A Scene file writes no Asset as "".
      if (v === "") return assetOf(null, at, f.asset);
      const ref = typeof v === "string" && v.slice(0, v.indexOf(":")) === f.asset;
      if (v !== null && !ref && !isObject(v)) {
        return fail(at, `must be a "${f.asset}" reference, not ${JSON.stringify(v)}`);
      }
      return assetOf(v as Nullable<string | JsonObject>, at, f.asset);
    }
    if (Array.isArray(json.enum)) {
      const values = json.enum.map(String);
      return json.enum.includes(v as JsonValue)
        ? v
        : fail(at, `must be one of ${json.enum}`, {
            candidates: closest(String(v), values),
            hint: `Its values are ${values.join(", ")}.`,
          });
    }
    // A fixed-length string holds as many UTF-8 bytes as the field's size.
    if (json.type === "string") {
      return typeof v === "string" && utf8.encode(v).length <= f.size
        ? v
        : fail(at, `must be a string of at most ${f.size} UTF-8 bytes`);
    }
    if (json.type === "boolean") {
      return typeof v === "boolean" ? v : fail(at, "must be a boolean");
    }
    const ok =
      json.type === "integer"
        ? Number.isInteger(v) &&
          (v as number) >= (json.minimum as number) &&
          (v as number) <= (json.maximum as number)
        : typeof v === "number";
    if (!ok) {
      return json.type === "integer"
        ? fail(at, "must be an integer in range", {
            hint: `It is an integer from ${json.minimum} to ${json.maximum}.`,
          })
        : fail(at, "must be a number");
    }
    const min = json.minimum as Optional<number>;
    const max = json.maximum as Optional<number>;
    if (
      (min === undefined || (v as number) >= min) &&
      (max === undefined || (v as number) <= max)
    ) {
      return v;
    }
    const range =
      min === undefined ? `at most ${max}` : max === undefined ? `at least ${min}` : undefined;
    return range
      ? fail(at, `must be ${range}`, { hint: `It is a number of ${range}.` })
      : fail(at, `must be a number from ${min} to ${max}`, {
          hint: `It is a number from ${min} to ${max}.`,
        });
  };
  const leaves = (f: Field<unknown>, v: unknown, at: string): unknown => {
    const { of } = f;
    if (!of) return leaf(f, v, at);
    if (!Array.isArray(v) || v.length !== f.json.minItems) {
      return fail(at, `must be an array of ${f.json.minItems}`);
    }
    return v.map((item, i) => leaves(of, item, `${at}[${i}]`));
  };
  if (!isObject(json)) return fail(path, "must be an object");
  const value: Record<string, unknown> = {};
  for (const [name, v] of Object.entries(json)) {
    const names = Object.keys(fields);
    const field =
      (Object.hasOwn(fields, name) ? fields[name] : undefined) ??
      fail(`${path}.${name}`, "is not a field", {
        candidates: closest(name, names),
        hint: `Its fields are ${names.join(", ")}.`,
      });
    value[name] = leaves(field, v, `${path}.${name}`);
  }
  return value;
}

/**
 * The Components or Resources a version table names, each with its version, checked against
 * `known`: each is saved state, at a version from 1 to its current one, with every migration
 * from there. Throws SceneError at `path.<id>`.
 */
export function versioned<X extends AnyComponent | AnyResource>(
  table: unknown,
  path: string,
  known: readonly X[],
): Map<string, [X, number]> {
  const found = new Map<string, [X, number]>();
  for (const [id, version] of Object.entries(isObject(table) ? table : {})) {
    const x = known.find((k) => k.id === id && k !== SceneId);
    if (!x) {
      const ids = known.filter((k) => k !== SceneId).map((k) => k.id);
      return fail(`${path}.${id}`, "is not saved state of this App", {
        candidates: closest(id, ids),
      });
    }
    const migrate = "migrate" in x ? x.migrate : {};
    if (!Number.isInteger(version) || (version as number) < 1 || (version as number) > x.version) {
      fail(`${path}.${id}`, `must be a version from 1 to ${x.version}`);
    }
    for (let v = version as number; v < x.version; v++) {
      if (!migrate[v]) fail(`${path}.${id}`, `has no migration from version ${v}`);
    }
    found.set(id, [x, version as number]);
  }
  return found;
}

/** A value's JSON at `version`, migrated to the current version. */
export const migrated = (
  x: AnyComponent | AnyResource,
  version: number,
  json: unknown,
): unknown => {
  for (let v = version; v < x.version; v++) json = (x as AnyComponent).migrate[v]?.(json as never);
  return json;
};

/** Whether `e` carries a Component that spawns a derived Scene Instance subtree. */
export const isSceneInstance = (w: WorldData, e: Entity): boolean =>
  w.locate(e)[0].components.some((c) => c.sceneInstance);

/**
 * Whether a Scene Instance made the Entity. `outside`, when given, holds Entities that are no
 * Scene Instance and were made by none, and gains what this walk finds.
 */
export function insideInstance(w: WorldData, e: Entity, outside?: Set<Entity>): boolean {
  const walked: Entity[] = [];
  let a = w.get(e, ChildOf)?.parent;
  for (; a !== undefined && w.alive(a) && !outside?.has(a); a = w.get(a, ChildOf)?.parent) {
    if (isSceneInstance(w, a)) return true;
    walked.push(a);
  }
  for (const x of walked) outside?.add(x);
  return false;
}

/** `root` and its owned descendants in breadth-first order, stopping at Scene Instance subtrees. */
export function collectSubtree(w: WorldData, root: Entity): Entity[] {
  const subtree = [root];
  for (const e of subtree) {
    if (!isSceneInstance(w, e)) subtree.push(...w.children(e));
  }
  return subtree;
}

export interface SubtreeSpawnOptions {
  /** Maps an Entity referenced by a field (or `subtree[i]` for forward inserts) to its `EntityRef`. */
  readonly refOf: (e: Entity) => EntityRef;
  /** Optional per-entity `sceneId` on the spawn op. */
  readonly sceneIdFor?: Optional<(e: Entity, index: number) => Optional<string>>;
  /** Whether to include `SceneId` inside `components` (default true). */
  readonly includeSceneId?: Optional<boolean>;
}

/**
 * Builds `spawn` ops from Component snapshots aligned with `subtree`, then `insert` ops restoring
 * the Components that refer forward within `subtree`, or out of it to what may be gone by then.
 */
export function buildSubtreeSpawnOps(
  w: WorldData,
  subtree: readonly Entity[],
  snapshots: readonly ReadonlyMap<AnyComponent, unknown>[],
  options: SubtreeSpawnOptions,
): WorldOp[] {
  const { refOf: mapRef, sceneIdFor, includeSceneId = true } = options;
  const indexOf = new Map(subtree.map((e, i) => [e, i]));
  const spawns: WorldOp[] = [];
  const inserts: WorldOp[] = [];
  snapshots.forEach((values, i) => {
    const e = subtree[i] as Entity;
    const components: Record<string, JsonValue> = {};
    const ahead: Record<string, JsonValue> = {};
    for (const [c, value] of values) {
      if (!restorable(c) || (!includeSceneId && c === SceneId)) continue;
      let later = false;
      const json = encodeValue(w, c, value, (x) => {
        const j = indexOf.get(x);
        const ref = mapRef(x);
        // A number may name an Entity that is gone; a parent has to be there.
        later ||= j === undefined ? typeof ref === "string" && c !== ChildOf : j >= i;
        return ref;
      });
      (later ? ahead : components)[c.id] = json;
    }
    const sceneId = sceneIdFor?.(e, i);
    spawns.push({
      op: "spawn",
      components,
      ...(sceneId !== undefined && { sceneId }),
    });
    if (Object.keys(ahead).length > 0) {
      inserts.push({ op: "insert", entity: mapRef(e), components: ahead, restore: true });
    }
  });
  return [...spawns, ...inserts];
}
