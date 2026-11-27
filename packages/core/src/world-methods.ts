import type { Nullable, Optional } from "@icicle-engine/types";
import { changeFeed } from "./change-feed.ts";
import {
  type AnyComponent,
  ComponentKind,
  type Entity,
  type Field,
  type Fields,
  type JsonValue,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import type { InspectionMethod } from "./inspection.ts";
import { MessageKind } from "./message.ts";
import { restoreInvalidPreview } from "./pose-preview-state.ts";
import {
  type Applied,
  type ComponentValues,
  type EntityInfo,
  type EntityRef,
  IcicleError,
  type InspectionMethods,
  type WorldOp,
} from "./protocol-client.ts";
import { closest, type Kind } from "./registry.ts";
import { type AnyResource, ResourceKind } from "./resource.ts";
import {
  assetsOf,
  decodeFields,
  fieldJson,
  isObject,
  NO_ENTITY,
  SceneError,
  SceneId,
  sceneIdPattern,
  sceneIds,
  worldDetail,
  worldHash,
} from "./scene.ts";
import { type Schema, schema } from "./schema.ts";
import { Time } from "./time.ts";
import { globalMatrix, Transform, transformUnder } from "./transform.ts";
import type { World, WorldData } from "./world.ts";

type Params<M extends keyof InspectionMethods> = InspectionMethods[M]["params"];
type Result<M extends keyof InspectionMethods> = InspectionMethods[M]["result"];

const join = (path: string, key: string): string => (path ? `${path}.${key}` : key);

const sceneIdOf = (w: WorldData, e: Entity): Optional<string> =>
  w.alive(e) && w.locate(e)[0].has(SceneId) ? (w.get(e, SceneId) as string) : undefined;

const describe = (w: WorldData, e: Entity): EntityInfo => {
  const sceneId = sceneIdOf(w, e);
  return sceneId === undefined ? { entity: e } : { entity: e, sceneId };
};

/** The live Entity a number or Scene Id names. */
export function resolveEntity(w: World, ref: EntityRef, path: string): Entity {
  if (typeof ref === "number") {
    if (w.alive(ref)) return ref;
    throw new IcicleError("icicle.no_entity", `Entity ${ref} is not alive.`, {
      path,
      hint: "Entity numbers hold for one run and die with their Entity; refer to Entities by Scene Id.",
    });
  }
  const ids = sceneIds(w);
  const found = ids.get(ref);
  if (found !== undefined) return found;
  throw new IcicleError("icicle.no_entity", `No Entity has Scene Id "${ref}".`, {
    path,
    candidates: closest(ref, [...ids.keys()]),
  });
}

/** The registered value of a kind by name; fails with icicle.unknown_name and close names. */
function named<T extends { readonly id: string }>(
  w: WorldData,
  kind: Kind<T>,
  what: string,
  name: string,
  path: string,
): T {
  const entries = w.registry.entries(kind);
  const found = entries.find((e) => e.id === name);
  if (found) return found.value;
  const ids = entries.map((e) => e.id);
  throw new IcicleError("icicle.unknown_name", `No ${what} is registered as "${name}".`, {
    path,
    candidates: closest(name, ids),
    hint: "Call registry.schema to list every Component, Resource and Message.",
  });
}
const componentNamed = (w: WorldData, name: string, path: string): AnyComponent =>
  named(w, ComponentKind, "Component", name, path);
const resourceNamed = (w: WorldData, name: string, path: string): AnyResource =>
  named(w, ResourceKind, "Resource", name, path);

/** Something with a value of its own: a Component or a Resource. */
type Valued = AnyComponent | AnyResource;

const invalid = (path: string, message: string): IcicleError =>
  new IcicleError("icicle.invalid_params", `Invalid params: "${path}" ${message}.`, { path });

/**
 * Checks the fields a POD value's JSON gives; `target` resolves each Entity given by EntityRef,
 * and each Asset reference string loads to its Asset Handle.
 */
function decodeJson(
  w: WorldData,
  fields: Fields,
  json: JsonValue,
  path: string,
  target: (ref: EntityRef, path: string) => Entity,
): Record<string, unknown> {
  try {
    return decodeFields(
      fields,
      json,
      path,
      (v, at) => (v === null ? NO_ENTITY : typeof v === "number" ? v : target(v as EntityRef, at)),
      (ref, at, kind) => {
        if (ref === null) return 0;
        if (typeof ref !== "string") {
          throw new SceneError(at, `must be a "${kind}" reference, not ${JSON.stringify(ref)}`);
        }
        try {
          return assetsOf(w).load(ref);
        } catch (e) {
          throw new SceneError(at, (e as Error).message);
        }
      },
    );
  } catch (e) {
    if (!(e instanceof SceneError)) throw e;
    const { path: at, hint, candidates } = e;
    throw new IcicleError(
      "icicle.invalid_params",
      `Invalid params: "${at}" ${e.message.slice(at.length + 1)}.`,
      { path: at, ...(hint !== undefined && { hint }), ...(candidates && { candidates }) },
    );
  }
}

/** A value as JSON; `ref` writes each Entity it refers to, and Assets are their reference strings. */
function encode(w: WorldData, x: Valued, value: unknown, ref: (e: Entity) => JsonValue): JsonValue {
  if (x.object) return value === undefined ? null : (x.serialize?.save(value) ?? null);
  const out: Record<string, JsonValue> = {};
  for (const [name, field] of Object.entries(x.fields)) {
    out[name] = fieldJson(w, field, (value as Record<string, unknown>)[name], ref);
  }
  return out;
}

/** Whether two values of a field are stored as the same words. */
function sameValue(field: Field<unknown>, a: unknown, b: unknown): boolean {
  const words = (v: unknown) => {
    const buffer = new ArrayBuffer(field.size);
    const view = {
      f32: new Float32Array(buffer),
      u32: new Uint32Array(buffer),
      i32: new Int32Array(buffer),
    };
    field.write(view, 0, v);
    return view.u32;
  };
  const x = words(a);
  const y = words(b);
  return x.every((word, i) => word === y[i]);
}

/**
 * Applies a JSON Merge Patch: objects merge key by key, null deletes, anything else replaces. An
 * object patching an array patches the items its keys index, so writes to different items commute.
 */
export function mergePatch(target: JsonValue, patch: JsonValue, path: string): JsonValue {
  if (!isObject(patch)) return patch;
  if (Array.isArray(target)) {
    const items = [...target];
    for (const [key, value] of Object.entries(patch)) {
      const at = `${path}[${key}]`;
      if (!/^\d+$/.test(key) || Number(key) >= items.length) {
        throw invalid(at, `is not an item of the array of ${items.length}`);
      }
      items[Number(key)] = mergePatch(items[Number(key)] ?? null, value, at);
    }
    return items;
  }
  const out: Record<string, JsonValue> = isObject(target) ? { ...target } : {};
  for (const [key, value] of Object.entries(patch)) {
    if (value === null) delete out[key];
    else out[key] = mergePatch(out[key] ?? null, value, join(path, key));
  }
  return out;
}

/** Whether a value is state that travels as JSON, so an inverse can restore and expect it. */
const restorable = (c: AnyComponent): boolean => !c.derived && (!c.object || !!c.serialize);

/** The Entity's Components and their values. */
function snapshot(w: WorldData, e: Entity): Map<AnyComponent, unknown> {
  const [archetype] = w.locate(e);
  return new Map(archetype.components.map((c) => [c, w.get(e, c as never)]));
}

/** The sibling after `e`, among its parent's children or the roots. */
function nextOf(w: World, e: Entity): Optional<Entity> {
  const parent = w.get(e, ChildOf)?.parent;
  const list = parent === undefined ? w.roots() : w.children(parent);
  return list[list.indexOf(e) + 1];
}

/** The op that puts `e` back under `parent` (a root without one), just before `next` (last without one). */
const backTo = (
  to: (e: Entity) => EntityRef,
  e: Entity,
  parent: Optional<Entity>,
  next: Optional<Entity>,
): WorldOp => ({
  op: "reparent",
  entity: to(e),
  parent: parent === undefined ? null : to(parent),
  before: next === undefined ? null : to(next),
});

/**
 * `e`'s world matrix from the Transforms up its ancestors, stopping at one without a Transform as
 * propagation does; read fresh, as GlobalTransforms lag behind writes until the next Step.
 */
function worldMatrixOf(w: World, e: Optional<Entity>): Optional<number[]> {
  const chain: Transform[] = [];
  for (let a = e; a !== undefined; a = w.get(a, ChildOf)?.parent) {
    const t = w.get(a, Transform);
    if (!t) break;
    chain.push(t);
  }
  return chain.reduceRight<Optional<number[]>>((m, t) => globalMatrix(t, m), undefined);
}

type Inverse = (base: number) => WorldOp[];

/**
 * Applies a batch of ops in order, all or nothing, and returns the ops that undo it.
 * `pathOf(i)` is where op `i` sits in the params, for errors.
 */
export function applyOps(
  w: WorldData,
  ops: readonly WorldOp[],
  pathOf: (i: number) => string,
): Omit<Applied, "cursor"> {
  /** The Entity each spawn op of this batch spawned, by op index. */
  const spawned: Entity[] = [];
  const insert = w.insert as (e: Entity, c: AnyComponent, value: unknown) => void;
  const target = (ref: EntityRef, path: string): Entity => {
    const local = typeof ref === "string" ? /^~(\d+)$/.exec(ref) : null;
    if (!local) return resolveEntity(w, ref, path);
    const e = spawned[Number(local[1])];
    if (e !== undefined && w.alive(e)) return e;
    throw new IcicleError(
      "icicle.no_entity",
      `"${ref}" is not a live Entity spawned earlier in this batch.`,
      { path },
    );
  };
  const isInstance = (e: Entity) => w.locate(e)[0].components.some((c) => c.sceneInstance);
  /** Whether a Scene Instance made `e`: one is an ancestor of it. */
  const madeByInstance = (e: Entity): boolean => {
    for (let a = w.get(e, ChildOf)?.parent; a !== undefined; a = w.get(a, ChildOf)?.parent) {
      if (isInstance(a)) return true;
    }
    return false;
  };
  /** How an inverse refers to an Entity: by Scene Id when it has one. */
  const ref = (e: Entity): EntityRef => sceneIdOf(w, e) ?? e;
  /** Where the inverse spawns again each Entity the batch despawned; filled as the inverse is put together. */
  const respawns = new Map<Entity, number>();
  /**
   * Builds an op's inverse now, naming Entities as `ref` does now, and again as the inverse is put
   * together: an Entity a later op despawned is then named `~k` after its spawn in the inverse, as
   * its number changes each time the inverse spawns it.
   */
  const deferred = (build: (to: (e: Entity) => EntityRef) => WorldOp[]): (() => WorldOp[]) => {
    const names = new Map<Entity, EntityRef>();
    build((e) => {
      const name = ref(e);
      names.set(e, name);
      return name;
    });
    return () =>
      build((e) => {
        const k = respawns.get(e);
        return k === undefined ? (names.get(e) ?? e) : `~${k}`;
      });
  };

  /** Checks the JSON of one value and returns the value to write. */
  const decode = (c: Valued, json: JsonValue, path: string): unknown => {
    if (c === SceneId) {
      if (typeof json !== "string" || !sceneIdPattern.test(json)) {
        throw invalid(path, "must be a Scene Id of [A-Za-z0-9_.:/-]");
      }
      const owner = sceneIds(w).get(json);
      if (owner !== undefined) {
        throw new IcicleError(
          "icicle.conflict",
          `Scene Id "${json}" already names Entity ${owner}.`,
          { path },
        );
      }
      return json;
    }
    if (c.object) {
      if (!c.serialize) throw invalid(path, "has no JSON form, so it cannot be written");
      return json === null ? undefined : c.serialize.load(json);
    }
    return decodeJson(w, c.fields, json, path, target);
  };
  /** Whether a value holds the fields `want` gives, or for an Object value, equals it. */
  const holds = (c: Valued, value: unknown, want: JsonValue, path: string): boolean =>
    c.object
      ? JSON.stringify(encode(w, c, value, ref)) === JSON.stringify(want)
      : Object.entries(decodeJson(w, c.fields, want, path, target)).every(([name, v]) =>
          sameValue(c.fields[name] as Field<unknown>, v, (value as Record<string, unknown>)[name]),
        );
  const decodeAll = (values: ComponentValues, path: string): [AnyComponent, unknown][] =>
    Object.entries(values).map(([name, json]) => {
      const at = join(path, name);
      const c = componentNamed(w, name, at);
      return [c, decode(c, json, at)];
    });

  /** Fails with icicle.conflict unless the Entity's Components hold what `expect` says. */
  const expectValues = (e: Entity, expect: ComponentValues, path: string): void => {
    const [archetype] = w.locate(e);
    for (const [name, want] of Object.entries(expect)) {
      const at = join(path, name);
      const c = componentNamed(w, name, at);
      const has = archetype.has(c);
      const value = has ? w.get(e, c as never) : undefined;
      if (want === null ? has : !has || !holds(c, value, want, at)) {
        throw new IcicleError(
          "icicle.conflict",
          `Entity ${e} does not hold the expected ${name}.`,
          {
            path: at,
            details: { expected: want, actual: has ? encode(w, c, value, ref) : null },
          },
        );
      }
    }
  };
  /** The JSON of every restorable Component of a snapshot. */
  const encodeState = (
    values: Map<AnyComponent, unknown>,
    to: (e: Entity) => EntityRef,
  ): Record<string, JsonValue> => {
    const out: Record<string, JsonValue> = {};
    for (const [c, v] of values) if (restorable(c)) out[c.id] = encode(w, c, v, to);
    return out;
  };

  /** Applies op `i`; returns its result and its inverse as a function of where that inverse starts in a batch. */
  const applyOne = (op: WorldOp, i: number): [Nullable<EntityInfo>, Inverse] => {
    const path = pathOf(i);
    if ("entity" in op && op.expect) {
      expectValues(target(op.entity, join(path, "entity")), op.expect, join(path, "expect"));
    }
    switch (op.op) {
      case "spawn": {
        const inits = decodeAll(op.components, join(path, "components"));
        if (op.sceneId !== undefined) {
          inits.push([SceneId, decode(SceneId, op.sceneId, join(path, "sceneId"))]);
        }
        const e = w.spawn(...(inits as never[]));
        spawned[i] = e;
        const after = snapshot(w, e);
        const inverse = deferred((to) => [
          { op: "despawn", entity: to(e), expect: encodeState(after, to) },
        ]);
        return [describe(w, e), inverse];
      }
      case "despawn": {
        const e = target(op.entity, join(path, "entity"));
        // Breadth first, like despawn itself, so each parent respawns before its children.
        const doomed = [e];
        const { children } = w;
        for (const d of doomed) {
          // A Scene Instance spawns its subtree again, so the inverse leaves the subtree out.
          if (!w.locate(d)[0].components.some((c) => c.sceneInstance)) doomed.push(...children(d));
        }
        const values = doomed.map((d) => snapshot(w, d));
        const info = describe(w, e);
        const parent = w.get(e, ChildOf)?.parent;
        const next = nextOf(w, e);
        // A field pointing at an Entity respawned later goes in after every spawn.
        const spawns = deferred((to) => {
          const ops: WorldOp[] = [];
          const inserts: WorldOp[] = [];
          for (const [n, v] of values.entries()) {
            const components: Record<string, JsonValue> = {};
            const ahead: Record<string, JsonValue> = {};
            for (const [c, value] of v) {
              if (!restorable(c)) continue;
              let later = false;
              const json = encode(w, c, value, (x) => {
                if (doomed.indexOf(x) >= n) later = true;
                return to(x);
              });
              (later ? ahead : components)[c.id] = json;
            }
            ops.push({ op: "spawn", components });
            if (Object.keys(ahead).length > 0) {
              inserts.push({ op: "insert", entity: to(doomed[n] as Entity), components: ahead });
            }
          }
          // A spawn goes last among its siblings, its old place only when it was last.
          const place = next === undefined ? [] : [backTo(to, e, parent, next)];
          return [...ops, ...inserts, ...place];
        });
        w.despawn(e);
        const inverse: Inverse = (base) => {
          for (const [n, d] of doomed.entries()) respawns.set(d, base + n);
          return spawns();
        };
        return [info, inverse];
      }
      case "insert": {
        const e = target(op.entity, join(path, "entity"));
        const inits = decodeAll(op.components, join(path, "components"));
        return change(e, () => {
          for (const [c, value] of inits) insert(e, c, value);
        });
      }
      case "remove": {
        const e = target(op.entity, join(path, "entity"));
        const gone = op.components.map((name, n) =>
          componentNamed(w, name, `${join(path, "components")}[${n}]`),
        );
        const [archetype] = w.locate(e);
        for (const [n, c] of gone.entries()) {
          const by = archetype.components.find((k) => !gone.includes(k) && k.requires.includes(c));
          if (by) {
            const at = `${join(path, "components")}[${n}]`;
            throw invalid(at, `is required by "${by.id}", which stays on Entity ${e}`);
          }
        }
        return change(e, () => {
          for (const c of gone) w.remove(e, c);
        });
      }
      case "mutate": {
        const e = target(op.entity, join(path, "entity"));
        const [archetype] = w.locate(e);
        const inits = Object.entries(op.components).map(([name, patch]) => {
          const at = join(join(path, "components"), name);
          const c = componentNamed(w, name, at);
          if (!archetype.has(c)) throw invalid(at, `is not on Entity ${e}; insert it instead`);
          const current = encode(w, c, w.get(e, c as never), (x) => x);
          return [c, decode(c, mergePatch(current, patch, at), at)] as const;
        });
        return change(e, () => {
          for (const [c, value] of inits) insert(e, c, value);
        });
      }
      case "reparent": {
        const e = target(op.entity, join(path, "entity"));
        const parent = op.parent === null ? undefined : target(op.parent, join(path, "parent"));
        // A Scene Instance's subtree is its Scene's: spawning it again would undo the move.
        if (madeByInstance(e)) {
          throw invalid(
            join(path, "entity"),
            "was made by a Scene Instance, whose Scene places it",
          );
        }
        if (parent !== undefined && (isInstance(parent) || madeByInstance(parent))) {
          throw invalid(join(path, "parent"), "is a Scene Instance or was made by one");
        }
        for (let a = parent; a !== undefined; a = w.get(a, ChildOf)?.parent) {
          if (a === e)
            throw invalid(join(path, "parent"), "is the Entity itself or its descendant");
        }
        const before = op.before == null ? undefined : target(op.before, join(path, "before"));
        if (before === e) throw invalid(join(path, "before"), "is the Entity itself");
        if (before !== undefined && w.get(before, ChildOf)?.parent !== parent) {
          throw invalid(
            join(path, "before"),
            parent === undefined ? "is not a root" : `is not a child of Entity ${parent}`,
          );
        }
        const was = w.get(e, ChildOf)?.parent;
        const next = nextOf(w, e);
        const old = w.get(e, Transform);
        // The world placement changes only with the parent; under a parent that cannot be inverted it is lost.
        const placed =
          op.keepWorldTransform && old && parent !== was
            ? transformUnder(worldMatrixOf(w, e) as number[], worldMatrixOf(w, parent))
            : undefined;
        if (parent !== was) {
          if (parent === undefined) w.remove(e, ChildOf);
          else insert(e, ChildOf, { parent });
        }
        w.reorder(e, before);
        if (placed) insert(e, Transform, placed);
        const now = w.get(e, Transform);
        const moved = parent !== was || nextOf(w, e) !== next;
        const inverse = deferred((to) => [
          ...(moved
            ? [
                {
                  ...backTo(to, e, was, next),
                  expect: { [ChildOf.id]: parent === undefined ? null : { parent: to(parent) } },
                },
              ]
            : []),
          ...(placed
            ? [
                {
                  op: "insert" as const,
                  entity: to(e),
                  components: { [Transform.id]: encode(w, Transform, old, to) },
                  expect: { [Transform.id]: encode(w, Transform, now, to) },
                },
              ]
            : []),
        ]);
        return [describe(w, e), inverse];
      }
      case "set_resource": {
        const r = resourceNamed(w, op.resource, join(path, "resource"));
        const was = w.resource(r as never);
        if (op.expect !== undefined && !holds(r, was, op.expect, join(path, "expect"))) {
          throw new IcicleError(
            "icicle.conflict",
            `Resource ${r.id} does not hold the expected value.`,
            {
              path: join(path, "expect"),
              details: { expected: op.expect, actual: encode(w, r, was, ref) },
            },
          );
        }
        w.insertResource(r as never, decode(r, op.value, join(path, "value")) as never);
        const is = w.resource(r as never);
        const inverse = deferred((to) => [
          {
            op: "set_resource",
            resource: r.id,
            value: encode(w, r, was, to),
            expect: encode(w, r, is, to),
          },
        ]);
        return [null, inverse];
      }
    }
    throw new Error(`Unknown op "${(op as WorldOp).op}".`);
  };
  /**
   * Runs `write` on the Entity; its inverse removes the Components the write added and
   * restores the old values of those it changed or removed.
   */
  const change = (e: Entity, write: () => void): [EntityInfo, Inverse] => {
    const before = snapshot(w, e);
    const parent = w.get(e, ChildOf)?.parent;
    const next = nextOf(w, e);
    write();
    const after = snapshot(w, e);
    // Restoring ChildOf puts it last among its old siblings, its old place only when it was last.
    const moved = w.get(e, ChildOf)?.parent !== parent && next !== undefined;
    const gained = [...after.keys()].filter((c) => !before.has(c));
    const inverse = deferred((to) => {
      const now = (c: AnyComponent) => (after.has(c) ? encode(w, c, after.get(c), to) : null);
      const restored: Record<string, JsonValue> = {};
      const expect: Record<string, JsonValue> = {};
      for (const c of gained) if (restorable(c)) expect[c.id] = now(c);
      for (const [c, old] of before) {
        const was = encode(w, c, old, to);
        if (!restorable(c) || JSON.stringify(was) === JSON.stringify(now(c))) continue;
        restored[c.id] = was;
        expect[c.id] = now(c);
      }
      const entity = to(e);
      const ops: WorldOp[] = [];
      if (gained.length > 0) {
        ops.push({ op: "remove", entity, components: gained.map((c) => c.id), expect });
      }
      if (Object.keys(restored).length > 0) {
        ops.push({
          op: "insert",
          entity,
          components: restored,
          ...(ops.length === 0 && { expect }),
        });
      }
      if (moved) ops.push(backTo(to, e, parent, next));
      return ops;
    });
    return [describe(w, e), inverse];
  };

  // Writes between Steps count as one System run, so change detection sees them.
  w.tick = (w.tick + 1) >>> 0;
  const results: Nullable<EntityInfo>[] = [];
  const inverses: Inverse[] = [];
  const undo = (): WorldOp[] => {
    const inverse: WorldOp[] = [];
    for (const of of inverses.reverse()) inverse.push(...of(inverse.length));
    return inverse;
  };
  try {
    ops.forEach((op, i) => {
      const [result, inverse] = applyOne(op, i);
      results.push(result);
      inverses.push(inverse);
    });
  } catch (e) {
    // Undo the ops that went in, so a failed batch leaves the World as it was.
    applyOps(w, undo(), () => "");
    throw e;
  }
  return { results, inverse: undo() };
}

/** An Entity number or a Scene Id, as Inspection Method params take Entities. */
export const entityRef: Schema<EntityRef> = schema.raw<EntityRef>(
  { type: ["integer", "string"] },
  (v, path) =>
    Number.isSafeInteger(v) || typeof v === "string"
      ? undefined
      : { path, message: "must be an Entity number or a Scene Id" },
);
const values = schema.raw<ComponentValues>(
  { type: "object", additionalProperties: true },
  (v, path) => (isObject(v) ? undefined : { path, message: "must be an object" }),
);
const json = schema.raw<JsonValue>({});
const names = schema.array(schema.string());
const entityShape = { entity: schema.integer(), sceneId: schema.optional(schema.string()) };
const entityInfo: Schema<EntityInfo> = schema.object(entityShape) as Schema<never>;

/** Each op's params, besides `op` itself. */
const opShapes = {
  spawn: { components: values, sceneId: schema.optional(schema.string()) },
  despawn: { entity: entityRef, expect: schema.optional(values) },
  insert: { entity: entityRef, components: values, expect: schema.optional(values) },
  remove: { entity: entityRef, components: names, expect: schema.optional(values) },
  mutate: { entity: entityRef, components: values, expect: schema.optional(values) },
  reparent: {
    entity: entityRef,
    parent: schema.union(entityRef, schema.literal(null)),
    before: schema.optional(schema.union(entityRef, schema.literal(null))),
    keepWorldTransform: schema.optional(schema.boolean()),
    expect: schema.optional(values),
  },
  set_resource: { resource: schema.string(), value: json, expect: schema.optional(json) },
} as const;
type OpName = keyof typeof opShapes;

/** One op: picks the op's Schema by its `op`, so errors point into that op. */
export const worldOp: Schema<WorldOp> = (() => {
  const variants = Object.fromEntries(
    Object.entries(opShapes).map(([op, shape]) => [
      op,
      schema.object({ op: schema.literal(op), ...shape }),
    ]),
  ) as Record<string, Schema<unknown>>;
  return schema.raw<WorldOp>(
    { oneOf: Object.values(variants).map((s) => s.json) },
    (value, path) => {
      if (!isObject(value)) return { path, message: "must be an object" };
      const variant = variants[value.op as string];
      if (variant) return variant.check(value, path);
      const ops = Object.keys(variants).map((op) => JSON.stringify(op));
      return { path: join(path, "op"), message: `must be one of ${ops.join(", ")}` };
    },
  );
})();

const applied = {
  inverse: schema.array(worldOp),
  cursor: schema.string(),
};

/** `world.apply` with the one op that a single-write method stands for. */
const single = <K extends OpName>(
  op: K,
  id: string,
  summary: string,
): InspectionMethod<Params<"world.spawn_entity">, Result<"world.spawn_entity">> => ({
  id,
  summary,
  effect: "write",
  params: schema.object(opShapes[op]) as Schema<never>,
  result: schema.object({ ...entityShape, ...applied }) as never,
  handle(params, app) {
    const w = app.world as WorldData;
    const { results, inverse } = applyOps(w, [{ op, ...params } as WorldOp], () => "");
    restoreInvalidPreview(w);
    return { ...(results[0] as EntityInfo), inverse, cursor: changeFeed(w).cursor() };
  },
});

const worldHashMethod: InspectionMethod<Params<"world.hash">, Result<"world.hash">> = {
  id: "world.hash",
  summary: "Hashes the World's state; Entities count by rank, so a Scene round trip keeps it.",
  effect: "read",
  params: schema.object({ detail: schema.optional(schema.boolean()) }),
  result: schema.object({
    frame: schema.integer(),
    hash: schema.string(),
    uncovered: names,
    entities: schema.optional(
      schema.array(
        schema.object({
          id: schema.string(),
          entity: schema.integer(),
          hash: schema.string(),
          components: values,
        }),
      ),
    ),
    resources: schema.optional(values),
  }) as never,
  handle: ({ detail }, app) => ({
    frame: app.world.resource(Time).frame,
    ...worldHash(app.world),
    ...(detail && worldDetail(app.world)),
  }),
};

const worldApply: InspectionMethod<Params<"world.apply">, Result<"world.apply">> = {
  id: "world.apply",
  summary:
    "Applies writes in order, all or nothing, and returns the ops that undo them; an op with expect fails with icicle.conflict unless the World holds those values.",
  effect: "write",
  params: schema.object({ ops: schema.array(worldOp) }),
  result: schema.object({
    results: schema.array(schema.union(entityInfo, schema.literal(null))),
    ...applied,
  }),
  handle({ ops }, app) {
    const done = applyOps(app.world as WorldData, ops, (i) => `ops[${i}]`);
    restoreInvalidPreview(app.world);
    return { ...done, cursor: changeFeed(app.world).cursor() };
  },
};

const worldSpawnEntity = single(
  "spawn",
  "world.spawn_entity",
  "Spawns an Entity with these Components, and a Scene Id if given.",
);

/**
 * The ops that copy an Entity and its subtree. Entity fields that point into the subtree point at
 * the copies; a field pointing at a copy spawned later goes in after every spawn. A copy with a
 * Scene Id gets `<id without -n>-<lowest free n>`. The copy goes right after the original.
 */
function duplicateOps(w: WorldData, root: Entity): WorldOp[] {
  // Breadth first, so each parent spawns before its children; a Scene Instance spawns its own.
  const subtree = [root];
  for (const e of subtree) {
    if (!w.locate(e)[0].components.some((c) => c.sceneInstance)) subtree.push(...w.children(e));
  }
  const taken = new Set(sceneIds(w).keys());
  const fresh = (id: string): string => {
    const base = id.replace(/-\d+$/, "");
    let n = 1;
    while (taken.has(`${base}-${n}`)) n++;
    taken.add(`${base}-${n}`);
    return `${base}-${n}`;
  };
  const spawns: WorldOp[] = [];
  const inserts: WorldOp[] = [];
  subtree.forEach((e, i) => {
    const components: Record<string, JsonValue> = {};
    const ahead: Record<string, JsonValue> = {};
    for (const [c, value] of snapshot(w, e)) {
      if (!restorable(c) || c === SceneId) continue;
      let later = false;
      const json = encode(w, c, value, (x) => {
        const j = subtree.indexOf(x);
        if (j >= i) later = true;
        return j < 0 ? x : `~${j}`;
      });
      (later ? ahead : components)[c.id] = json;
    }
    const sceneId = sceneIdOf(w, e);
    spawns.push({
      op: "spawn",
      components,
      ...(sceneId !== undefined && { sceneId: fresh(sceneId) }),
    });
    if (Object.keys(ahead).length > 0)
      inserts.push({ op: "insert", entity: `~${i}`, components: ahead });
  });
  const place: WorldOp = {
    op: "reparent",
    entity: "~0",
    parent: w.get(root, ChildOf)?.parent ?? null,
    before: nextOf(w, root) ?? null,
  };
  return [...spawns, ...inserts, place];
}

const worldDuplicate: InspectionMethod<Params<"world.duplicate">, Result<"world.duplicate">> = {
  id: "world.duplicate",
  summary:
    "Copies an Entity and its subtree right after it, under the same parent, and returns the copy and the ops that undo it. Entity fields that point into the subtree point into the copy; each copy with a Scene Id gets <id>-<lowest free n>; derived Components and a Scene Instance's subtree are left to the engine.",
  effect: "write",
  params: schema.object({ entity: entityRef }),
  result: schema.object({ ...entityShape, ...applied }) as never,
  handle({ entity }, app) {
    const w = app.world as WorldData;
    const ops = duplicateOps(w, resolveEntity(w, entity, "entity"));
    const { results, inverse } = applyOps(w, ops, () => "entity");
    restoreInvalidPreview(w);
    return { ...(results[0] as EntityInfo), inverse, cursor: changeFeed(w).cursor() };
  },
};

/** The values of the Entity's Components, all or the named ones it has. */
function readComponents(
  w: WorldData,
  e: Entity,
  only: Optional<readonly AnyComponent[]>,
): ComponentValues {
  const [archetype] = w.locate(e);
  const out: Record<string, JsonValue> = {};
  for (const c of only ?? archetype.components) {
    if (archetype.has(c)) out[c.id] = encode(w, c, w.get(e, c as never), (x) => x);
  }
  return out;
}

const worldGetComponents: InspectionMethod<
  Params<"world.get_components">,
  Result<"world.get_components">
> = {
  id: "world.get_components",
  summary: "Reads an Entity's Components, all or the named ones it has, with every field.",
  effect: "read",
  params: schema.object({ entity: entityRef, components: schema.optional(names) }),
  result: schema.object({ ...entityShape, components: values }) as never,
  handle({ entity, components }, app) {
    const w = app.world as WorldData;
    const e = resolveEntity(w, entity, "entity");
    const only = components?.map((name, i) => componentNamed(w, name, `components[${i}]`));
    return { ...describe(w, e), components: readComponents(w, e, only) };
  },
};

const worldQuery: InspectionMethod<Params<"world.query">, Result<"world.query">> = {
  id: "world.query",
  summary:
    "Lists the Entities that have every `with` Component and no `without` one, a page at a time, with the selected Components and, with `names`, every Component name each has.",
  effect: "read",
  params: schema.object({
    with: names,
    without: schema.optional(names),
    select: schema.optional(schema.union(names, schema.literal("all"))),
    limit: schema.optional(schema.integer()),
    cursor: schema.optional(schema.string()),
    names: schema.optional(schema.boolean()),
  }),
  result: schema.object({
    total: schema.integer(),
    entities: schema.array(
      schema.object({ ...entityShape, components: values, names: schema.optional(names) }),
    ),
    next: schema.optional(schema.string()),
  }) as never,
  handle(params, app) {
    const w = app.world as WorldData;
    const list = (key: "with" | "without" | "select", names: readonly string[] = []) =>
      names.map((name, i) => componentNamed(w, name, `${key}[${i}]`));
    const all = list("with", params.with);
    const none = list("without", params.without);
    const select =
      params.select === "all" ? undefined : list("select", params.select ?? params.with);
    const matches: Entity[] = [];
    for (const archetype of w.archetypes) {
      if (!all.every((c) => archetype.has(c)) || none.some((c) => archetype.has(c))) continue;
      for (const chunk of archetype.chunks)
        matches.push(...chunk.entities.subarray(0, chunk.length));
    }
    // shortcut: the cursor is an offset, so a page shifts if the World changes between calls; follow the Change Feed for exact sync.
    if (params.cursor !== undefined && !/^\d+$/.test(params.cursor)) {
      throw invalid("cursor", "is not the next of an earlier page");
    }
    const from = Number(params.cursor ?? 0);
    const to = from + (params.limit ?? 100);
    const entities = matches.slice(from, to).map((e) => {
      const out = { ...describe(w, e), components: readComponents(w, e, select) };
      if (!params.names) return out;
      const [archetype] = w.locate(e);
      return { ...out, names: archetype.components.map((c) => c.id).sort() };
    });
    return to < matches.length
      ? { total: matches.length, entities, next: String(to) }
      : { total: matches.length, entities };
  },
};

const worldGetResources: InspectionMethod<
  Params<"world.get_resources">,
  Result<"world.get_resources">
> = {
  id: "world.get_resources",
  summary: "Reads Resources, all or the named ones, with every field.",
  effect: "read",
  params: schema.object({ resources: schema.optional(names) }),
  result: schema.object({ resources: values }),
  handle({ resources }, app) {
    const w = app.world as WorldData;
    const all = resources?.map((name, i) => resourceNamed(w, name, `resources[${i}]`)) ?? [
      ...w.registry.entries(ResourceKind).map((e) => e.value),
    ];
    return {
      resources: Object.fromEntries(
        all.map((r) => [r.id, encode(w, r, w.resource(r as never), (x) => x)]),
      ),
    };
  },
};

const worldInsertResources: InspectionMethod<
  Params<"world.insert_resources">,
  Result<"world.insert_resources">
> = {
  id: "world.insert_resources",
  summary: "Sets Resource values; omitted fields are zero.",
  effect: "write",
  params: schema.object({ resources: values }),
  result: schema.object(applied),
  handle({ resources }, app) {
    const ops = Object.entries(resources).map(
      ([resource, value]): WorldOp => ({ op: "set_resource", resource, value }),
    );
    const { inverse } = applyOps(app.world as WorldData, ops, () => "resources");
    return { inverse, cursor: changeFeed(app.world).cursor() };
  },
};

const worldWriteMessages: InspectionMethod<
  Params<"world.write_messages">,
  Result<"world.write_messages">
> = {
  id: "world.write_messages",
  summary: "Writes Messages that Systems read in the next Step; omitted fields are zero.",
  effect: "write",
  params: schema.object({ message: schema.string(), values: schema.array(values) }),
  result: schema.literal(null),
  handle(params, app) {
    const w = app.world as WorldData;
    const m = named(w, MessageKind, "Message", params.message, "message");
    const target = (ref: EntityRef, path: string) => resolveEntity(w, ref, path);
    const all = params.values.map((v, i) => decodeJson(w, m.fields, v, `values[${i}]`, target));
    for (const value of all) w.messages.write(m, value);
    return null;
  },
};

const worldHierarchy: InspectionMethod<Params<"world.hierarchy">, Result<"world.hierarchy">> = {
  id: "world.hierarchy",
  summary:
    "Lists every live Entity in Hierarchy order: each root in root order, then its subtree depth first, children in sibling order.",
  effect: "read",
  params: schema.object({}),
  result: schema.object({ order: schema.array(schema.integer()) }),
  handle(_, app) {
    const w = app.world;
    const order: Entity[] = [];
    const stack = [...w.roots()].reverse();
    for (let e = stack.pop(); e !== undefined; e = stack.pop()) {
      order.push(e);
      stack.push(...[...w.children(e)].reverse());
    }
    return { order };
  },
};

const worldChanges: InspectionMethod<Params<"world.changes">, Result<"world.changes">> = {
  id: "world.changes",
  summary:
    "Reads the Change Feed since a cursor: Entities spawned and despawned, Components inserted and removed, and Components that may hold new values. A spawn or despawn gives the Entity's Scene Id when it has one, so an Entity spawned again under a Scene Id, as when a Scene Instance's subtree is spawned again, pairs with the one gone.",
  effect: "read",
  params: schema.object({
    since: schema.optional(schema.string()),
    components: schema.optional(names),
  }),
  result: schema.object({
    cursor: schema.string(),
    structural: schema.array(
      schema.object({
        kind: schema.enum("spawn", "despawn", "insert", "remove", "reorder"),
        entity: schema.integer(),
        sceneId: schema.optional(schema.string()),
        components: names,
      }),
    ),
    changed: schema.array(schema.object({ entity: schema.integer(), components: names })),
  }),
  handle({ since, components }, app) {
    const w = app.world as WorldData;
    const only = components?.map((name, i) => componentNamed(w, name, `components[${i}]`));
    const feed = changeFeed(w);
    if (since === undefined) return { cursor: feed.cursor(), structural: [], changed: [] };
    return feed.read(since, only, "since");
  },
};

/** The `world.*` Inspection Methods. */
export const worldMethods: readonly InspectionMethod<never, unknown>[] = [
  worldHashMethod,
  worldApply,
  worldSpawnEntity,
  single("despawn", "world.despawn_entity", "Despawns an Entity and its descendants."),
  single("insert", "world.insert_components", "Inserts Components, or replaces their values."),
  single("remove", "world.remove_components", "Removes Components the Entity has."),
  single(
    "mutate",
    "world.mutate_components",
    "Changes Components the Entity has by a JSON Merge Patch of each value; an object patches an array item by item, keyed by index.",
  ),
  single(
    "reparent",
    "world.reparent_entity",
    "Makes an Entity a child of another, or a root, at a place among its siblings; with keepWorldTransform its world placement stays.",
  ),
  worldDuplicate,
  worldHierarchy,
  worldGetComponents,
  worldQuery,
  worldGetResources,
  worldInsertResources,
  worldWriteMessages,
  worldChanges,
] as never;
