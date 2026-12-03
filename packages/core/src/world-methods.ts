import type { Nullable, Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import { endsIn } from "./asset.ts";
import { assetIdOf, withAssetId } from "./asset-id.ts";
import { changeFeed } from "./change-feed.ts";
import {
  type AnyComponent,
  ComponentKind,
  type Entity,
  type Field,
  isEntity,
  type JsonObject,
  type JsonValue,
} from "./component.ts";
import { createEntityHolders } from "./entity-holders.ts";
import { ChildOf } from "./hierarchy.ts";
import { defineMethod } from "./inspection-method.ts";
import { MessageKind } from "./message.ts";
import type { HostFiles } from "./plugin.ts";
import { restoreInvalidPreview } from "./pose-preview-state.ts";
import {
  checkChildOf,
  checkMove,
  commitWrite,
  prepareWrite,
  protocolSource,
  resolveEntity,
  type WriteSource,
} from "./prepared-write.ts";
import { readScene } from "./project.ts";
import {
  type Applied,
  type AppliedOne,
  type ComponentValues,
  type EntityInfo,
  type EntityRef,
  IcicleError,
  type Scene,
  sceneSuffix,
  type WorldOp,
} from "./protocol-client.ts";
import { invalidParams, unknownName } from "./protocol-error.ts";
import type { Kind, Registrable, Verb } from "./registry.ts";
import { type AnyResource, ResourceKind } from "./resource.ts";
import { loadScene, saveScene, sceneSchema, sceneText, worldDetail, worldHash } from "./scene.ts";
import { SceneId, sceneIdPattern } from "./scene-id.ts";
import { type Schema, schema } from "./schema.ts";
import { Time } from "./time.ts";
import { TomlValueError } from "./toml.ts";
import { globalMatrix, Transform, transformUnder } from "./transform.ts";
import {
  asInvalidParams,
  assetsOf,
  buildSubtreeSpawnOps,
  collectSubtree,
  encodeValue,
  insideInstance,
  isObject,
  mapLeaves,
  NO_ENTITY,
  restorable,
  SceneError,
  sceneIdOf,
} from "./value-codec.ts";
import type { World, WorldData } from "./world.ts";

const join = (path: string, key: string): string => (path ? `${path}.${key}` : key);

const describe = (w: WorldData, e: Entity): EntityInfo => {
  const sceneId = sceneIdOf(w, e);
  return sceneId === undefined ? { entity: e } : { entity: e, sceneId };
};

/** The registered value of a kind by name; fails with icicle.unknown_name and close names. */
function named<T extends { readonly id: string }, V extends Verb>(
  w: WorldData,
  kind: Kind<T, V>,
  what: string,
  name: string,
  path: string,
): T {
  const found = w.registry.entry(kind, name);
  if (found) return found.value;
  const ids = w.registry.entries(kind).map((e) => e.id);
  throw unknownName(what, name, ids, path, {
    hint: "Call registry.schema to list every Component, Resource and Message.",
  });
}
export const componentNamed = (w: WorldData, name: string, path: string): AnyComponent =>
  named(w, ComponentKind, "Component", name, path);
const resourceNamed = (w: WorldData, name: string, path: string): AnyResource =>
  named(w, ResourceKind, "Resource", name, path);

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
        throw invalidParams(at, `is not an item of the array of ${items.length}`);
      }
      items[Number(key)] = mergePatch(items[Number(key)] ?? null, value, at);
    }
    return items;
  }
  const out = new Map(isObject(target) ? Object.entries(target) : []);
  for (const [key, value] of Object.entries(patch)) {
    if (value === null) out.delete(key);
    else out.set(key, mergePatch(out.get(key) ?? null, value, join(path, key)));
  }
  return Object.fromEntries(out);
}

/** The Entity's Components and their values. */
function snapshot(w: WorldData, e: Entity): Map<AnyComponent, unknown> {
  const [archetype] = w.locate(e);
  return new Map(archetype.components.map((c) => [c, w.get(e, c as never)]));
}

/** Only the named fields of a value. */
const pick = <T>(value: unknown, names: readonly string[]): Record<string, T> =>
  Object.fromEntries(names.map((name) => [name, (value as Record<string, T>)[name] as T]));

const isGone = (e: unknown): boolean => e instanceof IcicleError && e.kind === "icicle.no_entity";

/** The op that puts `e` back under `parent` (a root without one), just before `next` (last without one, or once it is gone). */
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
  restore: true,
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

/** An insert of Component values already prepared, checked and committed. */
export interface PreparedInsertOp {
  readonly op: "insert_prepared";
  readonly entity: Entity;
  readonly entries: readonly (readonly [AnyComponent, unknown])[];
}

/** An op accepted by `applyOps`: either a protocol `WorldOp` or a pre-decoded insert. */
export type ApplyOp = WorldOp | PreparedInsertOp;

type Inverse = (base: number) => WorldOp[];

/**
 * Runs a batch of ops in order, rolling back all writes if any op throws.
 * `pathOf(i)` is where op `i` sits in the params, for errors. A `rollback` puts Entities back where
 * they were, also where only a Scene Instance may put them.
 */
function applyBatch(
  w: WorldData,
  ops: readonly ApplyOp[],
  pathOf: (i: number) => string,
  rollback = false,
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
  const source = protocolSource(target);
  /** As `target` has it, but an Entity that is gone is none. */
  const targetOrNone: typeof target = (ref, path) => {
    try {
      return target(ref, path);
    } catch (e) {
      if (isGone(e)) return NO_ENTITY;
      throw e;
    }
  };
  const restoreSource = protocolSource(targetOrNone);
  /** How an inverse refers to an Entity: by Scene Id when it has one. */
  const ref = (e: Entity): EntityRef => sceneIdOf(w, e) ?? e;
  /** Where the inverse spawns again each Entity the batch despawned; filled as the inverse is put together. */
  const respawns = new Map<Entity, number>();
  const holders = createEntityHolders(w);
  /** As `insideInstance` has it; checkMove lets nothing in it move into a Scene Instance. */
  const outside = new Set<Entity>();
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

  /** Checks the JSON of one value, for the Entity `e` if it is there already, and prepares it. */
  const prepare = (
    c: AnyComponent | AnyResource,
    json: JsonValue,
    path: string,
    e?: Entity,
    restore?: boolean,
  ): unknown => {
    if (c === SceneId) {
      if (typeof json !== "string" || !sceneIdPattern.test(json)) {
        throw invalidParams(path, "must be a Scene Id of [A-Za-z0-9_.:/-]");
      }
      const owner = w.sceneIds.get(json);
      if (owner !== undefined && (e === undefined || sceneIdOf(w, e) !== json)) {
        throw new IcicleError(
          "icicle.conflict",
          `Scene Id "${json}" already names Entity ${owner}.`,
          { path },
        );
      }
      return json;
    }
    // Without its parent an Entity has no place to go back to.
    return prepareWrite(w, c, json, path, restore && c !== ChildOf ? restoreSource : source);
  };
  /** The Entities of a field's value, those that are gone as none. */
  const living = (field: Field<unknown>, value: unknown): unknown =>
    mapLeaves(field, value, (f, e) => (isEntity(f) && !w.alive(e as Entity) ? NO_ENTITY : e));
  /**
   * Whether a value holds the fields `want` gives, or for an Object value, equals it. A value that
   * `points` holds an Entity that is gone by any that is gone, others never do.
   */
  const holds = (
    c: AnyComponent | AnyResource,
    value: unknown,
    want: JsonValue,
    path: string,
    points?: boolean,
  ): boolean => {
    if (c.object) return JSON.stringify(encodeValue(w, c, value, ref)) === JSON.stringify(want);
    const same = (from: WriteSource, as: (field: Field<unknown>, value: unknown) => unknown) => {
      const given = commitWrite(w, c, prepareWrite(w, c, want, path, from));
      const of = (v: unknown, name: string) => (v as Record<string, unknown>)[name];
      return Object.keys(want as JsonObject).every((name) => {
        const field = c.fields[name] as Field<unknown>;
        return sameValue(field, as(field, of(given, name)), as(field, of(value, name)));
      });
    };
    try {
      return same(source, (_, v) => v);
    } catch (e) {
      if (!isGone(e)) throw e;
      return points === true && same(restoreSource, living);
    }
  };
  const prepareAll = (
    values: ComponentValues,
    path: string,
    e?: Entity,
    restore?: boolean,
  ): [AnyComponent, unknown][] =>
    Object.entries(values).map(([name, json]) => {
      const at = join(path, name);
      const c = componentNamed(w, name, at);
      return [c, prepare(c, json, at, e, restore)];
    });
  /** The values to write to `e`, or to a new Entity, once they all and their ChildOf are checked. */
  const commitAll = (
    e: Optional<Entity>,
    prepared: readonly (readonly [AnyComponent, unknown])[],
    path: string,
    restore = rollback,
  ): [AnyComponent, unknown][] => {
    checkChildOf(w, e, prepared, join(path, "entity"), join(path, "components"), restore, outside);
    return prepared.map(([c, value]) => [c, commitWrite(w, c, value)]);
  };

  /** Fails with icicle.conflict unless the Entity's Components hold what `expect` says. */
  const expectValues = (
    e: Entity,
    expect: ComponentValues,
    path: string,
    points?: boolean,
  ): void => {
    const [archetype] = w.locate(e);
    for (const [name, want] of Object.entries(expect)) {
      const at = join(path, name);
      const c = componentNamed(w, name, at);
      const has = archetype.has(c);
      const value = has ? w.get(e, c as never) : undefined;
      if (want === null ? has : !has || !holds(c, value, want, at, points)) {
        throw new IcicleError(
          "icicle.conflict",
          `Entity ${e} does not hold the expected ${name}.`,
          {
            path: at,
            details: { expected: want, actual: has ? encodeValue(w, c, value, ref) : null },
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
    for (const [c, v] of values) if (restorable(c)) out[c.id] = encodeValue(w, c, v, to);
    return out;
  };

  // Writes between Steps count as one System run, so change detection sees them.
  w.tick = (w.tick + 1) >>> 0;
  const results: Nullable<EntityInfo>[] = [];
  const inverses: Inverse[] = [];

  /** Runs `run`, and takes back what it wrote if it throws. */
  const orElse = <T>(run: () => T, takeBack: () => void): T => {
    try {
      return run();
    } catch (e) {
      takeBack();
      throw e;
    }
  };

  /**
   * Runs `write` on the Entity; its inverse removes the Components the write added and
   * restores the old values of those it changed or removed, only of the fields in `restore` when
   * given. If the write or putting its inverse together throws, the Entity is as it was.
   */
  const change = (
    e: Entity,
    write: () => void,
    restore?: ComponentValues,
  ): [EntityInfo, Inverse] => {
    const before = snapshot(w, e);
    const parent = w.get(e, ChildOf)?.parent;
    const next = w.nextSibling(e);
    const buildInverse = (): Inverse => {
      const after = snapshot(w, e);
      for (const [c, value] of after) holders.wrote(e, c, value);
      // Restoring ChildOf puts it last among its old siblings, its old place only when it was last.
      const moved = w.get(e, ChildOf)?.parent !== parent && next !== undefined;
      const gained = [...after.keys()].filter((c) => !before.has(c));
      // What is below it was made by it from now on.
      if (gained.some((c) => c.sceneInstance)) outside.clear();
      return deferred((to) => {
        const now = (c: AnyComponent) =>
          after.has(c) ? encodeValue(w, c, after.get(c), to) : null;
        const restored: Record<string, JsonValue> = {};
        const expect: Record<string, JsonValue> = {};
        for (const c of gained) if (restorable(c)) expect[c.id] = now(c);
        for (const [c, old] of before) {
          const was = encodeValue(w, c, old, to);
          if (!restorable(c) || JSON.stringify(was) === JSON.stringify(now(c))) continue;
          const only = c.object ? undefined : restore?.[c.id];
          const part = (json: JsonValue): JsonValue =>
            only === undefined ? json : pick(json, Object.keys(only as JsonObject));
          restored[c.id] = part(was);
          expect[c.id] = part(now(c));
        }
        const entity = to(e);
        const ops: WorldOp[] = [];
        if (gained.length > 0) {
          ops.push({
            op: "remove",
            entity,
            components: gained.map((c) => c.id),
            restore: true,
            expect,
          });
        }
        if (Object.keys(restored).length > 0) {
          ops.push({
            ...(restore ? { op: "mutate" } : { op: "insert" }),
            entity,
            components: restored,
            restore: true,
            ...(ops.length === 0 && { expect }),
          });
        }
        if (moved) ops.push(backTo(to, e, parent, next));
        return ops;
      });
    };
    return orElse(
      () => {
        write();
        return [describe(w, e), buildInverse()];
      },
      () => {
        for (const c of snapshot(w, e).keys()) if (!before.has(c)) w.remove(e, c);
        for (const [c, old] of before) insert(e, c, old);
        w.reorder(e, next);
      },
    );
  };

  /** What a restore does that has nothing left to write. */
  const nothing: [Nullable<EntityInfo>, Inverse] = [null, () => []];
  /** Applies op `i`; returns its result and its inverse as a function of where that inverse starts in a batch. */
  const applyOne = (op: ApplyOp, i: number): [Nullable<EntityInfo>, Inverse] => {
    const path = pathOf(i);
    if (op.op !== "insert_prepared" && "entity" in op && op.restore) {
      const at = join(path, "entity");
      if (targetOrNone(op.entity, at) === NO_ENTITY) {
        if (op.op === "mutate" || !op.expect) return nothing;
        throw new IcicleError("icicle.conflict", `Entity ${op.entity} is gone.`, { path: at });
      }
    }
    if (op.op === "mutate" && op.restore) {
      const [archetype] = w.locate(target(op.entity, join(path, "entity")));
      const at = join(path, "components");
      for (const name of Object.keys(op.components)) {
        if (!archetype.has(componentNamed(w, name, join(at, name)))) return nothing;
      }
    }
    if ("expect" in op && "entity" in op && op.expect) {
      const points = op.op === "mutate" && op.restore;
      expectValues(
        target(op.entity, join(path, "entity")),
        op.expect,
        join(path, "expect"),
        points,
      );
    }
    switch (op.op) {
      case "spawn": {
        const prepared = prepareAll(op.components, join(path, "components"), undefined, op.restore);
        if (op.sceneId !== undefined) {
          prepared.push([SceneId, prepare(SceneId, op.sceneId, join(path, "sceneId"))]);
        }
        const e = w.spawn(
          ...(commitAll(undefined, prepared, path, rollback || op.restore) as never[]),
        );
        spawned[i] = e;
        const after = snapshot(w, e);
        for (const [c, value] of after) holders.wrote(e, c, value);
        const inverse = orElse(
          () =>
            deferred((to) => [
              { op: "despawn", entity: to(e), restore: true, expect: encodeState(after, to) },
            ]),
          () => w.despawn(e),
        );
        return [describe(w, e), inverse];
      }
      case "despawn": {
        const e = target(op.entity, join(path, "entity"));
        // Breadth first, like despawn itself, so each parent respawns before its children.
        const doomed = collectSubtree(w, e);
        const values = doomed.map((d) => snapshot(w, d));
        const info = describe(w, e);
        const parent = w.get(e, ChildOf)?.parent;
        const next = w.nextSibling(e);
        const derived = insideInstance(w, e, outside);
        const gone = new Set(doomed);
        const dying = new Set([e]);
        for (const d of dying) for (const child of w.children(d)) dying.add(child);
        const held = holders
          .holding(gone)
          .filter((h) => h.entity === undefined || !dying.has(h.entity));
        const spawns = deferred((to) => {
          const ops = buildSubtreeSpawnOps(w, doomed, values, { refOf: to });
          // A spawn goes last among its siblings, its old place only when it was last.
          if (next !== undefined) ops.push(backTo(to, e, parent, next));
          // What points at them held numbers that died with them.
          const dead = (x: Entity) => (gone.has(x) ? x : to(x));
          for (const { entity, of, value, fields } of held) {
            const restored = pick<JsonValue>(encodeValue(w, of, value, to), fields);
            const expect = pick<JsonValue>(encodeValue(w, of, value, dead), fields);
            ops.push(
              entity === undefined
                ? { op: "set_resource", resource: of.id, value: restored, restore: true, expect }
                : {
                    op: "mutate",
                    entity: to(entity),
                    components: { [of.id]: restored },
                    restore: true,
                    expect: { [of.id]: expect },
                  },
            );
          }
          // A spawn that restores may go into a Scene Instance, where nothing else may.
          return derived
            ? ops.map((op) => (op.op === "spawn" ? { ...op, restore: true } : op))
            : ops;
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
        const at = join(path, "components");
        const inits = commitAll(e, prepareAll(op.components, at, e, op.restore), path);
        return change(e, () => {
          for (const [c, value] of inits) insert(e, c, value);
        });
      }
      case "insert_prepared": {
        return change(op.entity, () => {
          for (const [c, value] of op.entries) insert(op.entity, c, value);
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
            throw invalidParams(at, `is required by "${by.id}", which stays on Entity ${e}`);
          }
        }
        if (!rollback && gone.includes(ChildOf)) {
          checkMove(w, e, undefined, join(path, "entity"), "", false, outside);
        }
        return change(e, () => {
          for (const c of gone) w.remove(e, c);
        });
      }
      case "mutate": {
        const e = target(op.entity, join(path, "entity"));
        const [archetype] = w.locate(e);
        const prepared = Object.entries(op.components).map(([name, patch]) => {
          const at = join(join(path, "components"), name);
          const c = componentNamed(w, name, at);
          if (!archetype.has(c))
            throw invalidParams(at, `is not on Entity ${e}; insert it instead`);
          const current = encodeValue(w, c, w.get(e, c as never), (x) => x);
          return [c, prepare(c, mergePatch(current, patch, at), at, e, op.restore)] as const;
        });
        const inits = commitAll(e, prepared, path);
        const write = () => {
          for (const [c, value] of inits) insert(e, c, value);
        };
        return change(e, write, op.restore ? op.components : undefined);
      }
      case "reparent": {
        const e = target(op.entity, join(path, "entity"));
        const parent = op.parent === null ? undefined : target(op.parent, join(path, "parent"));
        const was = w.get(e, ChildOf)?.parent;
        // A restore may only put the Entity back among the siblings it has.
        if (!rollback && !(op.restore && parent === was)) {
          checkMove(w, e, parent, join(path, "entity"), join(path, "parent"), false, outside);
        }
        const find = op.restore ? targetOrNone : target;
        let before = op.before == null ? undefined : find(op.before, join(path, "before"));
        if (before === e) throw invalidParams(join(path, "before"), "is the Entity itself");
        const sibling =
          before === undefined || (w.alive(before) && w.get(before, ChildOf)?.parent === parent);
        if (!sibling && op.restore) before = undefined;
        else if (!sibling) {
          throw invalidParams(
            join(path, "before"),
            parent === undefined ? "is not a root" : `is not a child of Entity ${parent}`,
          );
        }
        const next = w.nextSibling(e);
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
        const moved = parent !== was || w.nextSibling(e) !== next;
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
                  components: { [Transform.id]: encodeValue(w, Transform, old, to) },
                  restore: true,
                  expect: { [Transform.id]: encodeValue(w, Transform, now, to) },
                },
              ]
            : []),
        ]);
        return [describe(w, e), inverse];
      }
      case "set_resource": {
        const r = resourceNamed(w, op.resource, join(path, "resource"));
        const was = w.resource(r as never);
        if (
          op.expect !== undefined &&
          !holds(r, was, op.expect, join(path, "expect"), op.restore)
        ) {
          throw new IcicleError(
            "icicle.conflict",
            `Resource ${r.id} does not hold the expected value.`,
            {
              path: join(path, "expect"),
              details: { expected: op.expect, actual: encodeValue(w, r, was, ref) },
            },
          );
        }
        const given = commitWrite(
          w,
          r,
          prepare(r, op.value, join(path, "value"), undefined, op.restore),
        );
        const only = op.restore && !r.object ? Object.keys(op.value as JsonObject) : undefined;
        const part = (x: JsonValue): JsonValue => (only ? pick(x, only) : x);
        const value = only ? { ...(was as object), ...pick(given, only) } : given;
        w.insertResource(r as never, value as never);
        const is = w.resource(r as never);
        holders.wrote(undefined, r, is);
        const inverse = orElse(
          () =>
            deferred((to) => [
              {
                op: "set_resource",
                resource: r.id,
                value: part(encodeValue(w, r, was, to)),
                restore: true,
                expect: part(encodeValue(w, r, is, to)),
              },
            ]),
          () => w.insertResource(r as never, was as never),
        );
        return [null, inverse];
      }
    }
    throw new Error(`Unknown op "${(op as WorldOp).op}".`);
  };

  const undo = (): WorldOp[] => {
    const inverse: WorldOp[] = [];
    for (const of of inverses.reverse()) inverse.push(...of(inverse.length));
    return inverse;
  };
  try {
    ops.forEach((op, i) => {
      const [result, inverse] = asInvalidParams(() => applyOne(op, i));
      results.push(result);
      inverses.push(inverse);
    });
  } catch (e) {
    // Undo the ops that went in, so a failed batch leaves the World as it was.
    applyBatch(w, undo(), () => "", true);
    throw e;
  }
  return { results, inverse: undo() };
}

/**
 * Applies a batch of ops in order, all or nothing, ends any pose preview invalidated by the
 * write, and returns the results, inverse ops, and Change Feed cursor.
 */
export function applyOps(
  w: WorldData,
  ops: readonly ApplyOp[],
  pathOf: (i: number) => string,
): Applied {
  const done = applyBatch(w, ops, pathOf);
  restoreInvalidPreview(w);
  return { ...done, cursor: changeFeed(w).cursor() };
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
const entityInfo = schema.object(entityShape);

const writeShape = { entity: entityRef, components: values, expect: schema.optional(values) };
/** Each op's params, besides `op` itself and `restore`. */
const opShapes = {
  spawn: { components: values, sceneId: schema.optional(schema.string()) },
  despawn: { entity: entityRef, expect: schema.optional(values) },
  insert: writeShape,
  remove: { entity: entityRef, components: names, expect: schema.optional(values) },
  mutate: writeShape,
  reparent: {
    entity: entityRef,
    parent: schema.union(entityRef, schema.literal(null)),
    before: schema.optional(schema.union(entityRef, schema.literal(null))),
    keepWorldTransform: schema.optional(schema.boolean()),
    expect: schema.optional(values),
  },
  set_resource: {
    resource: schema.string(),
    value: json,
    expect: schema.optional(json),
  },
} as const satisfies Record<WorldOp["op"], object>;

/** One op: picks the op's Schema by its `op`, so errors point into that op. */
export const worldOp: Schema<WorldOp> = (() => {
  const variants = new Map<unknown, Schema<unknown>>(
    Object.entries(opShapes).map(([op, shape]) => [
      op,
      schema.object({
        op: schema.literal(op),
        ...shape,
        restore: schema.optional(schema.boolean()),
      }),
    ]),
  );
  return schema.raw<WorldOp>(
    { oneOf: [...variants.values()].map((s) => s.json) },
    (value, path) => {
      if (!isObject(value)) return { path, message: "must be an object" };
      const variant = variants.get(value.op);
      if (variant) return variant.check(value, path);
      const ops = [...variants.keys()].map((op) => JSON.stringify(op));
      return { path: join(path, "op"), message: `must be one of ${ops.join(", ")}` };
    },
  );
})();

const applied = {
  inverse: schema.array(worldOp),
  cursor: schema.string(),
};

const appliedOne = schema.object({ ...entityShape, ...applied });

/** `world.apply` with one op that writes an Entity. */
const applyOne = (app: App, op: Exclude<WorldOp, { op: "set_resource" }>): AppliedOne => {
  const { results, inverse, cursor } = applyOps(app.world as WorldData, [op], () => "");
  return { ...(results[0] as EntityInfo), inverse, cursor };
};

const worldHashMethod = defineMethod({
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
  }),
  handle: ({ detail }, app) => ({
    frame: app.world.resource(Time).frame,
    ...worldHash(app.world),
    ...(detail && worldDetail(app.world)),
  }),
});

const worldApply = defineMethod({
  id: "world.apply",
  summary:
    "Applies writes in order, all or nothing, and returns the ops that undo them; an op with expect fails with icicle.conflict unless the World holds those values.",
  effect: "write",
  params: schema.object({ ops: schema.array(worldOp) }),
  result: schema.object({
    results: schema.array(schema.union(entityInfo, schema.null())),
    ...applied,
  }),
  handle: ({ ops }, app) => applyOps(app.world as WorldData, ops, (i) => `ops[${i}]`),
});

const worldSpawnEntity = defineMethod({
  id: "world.spawn_entity",
  summary: "Spawns an Entity with these Components, and a Scene Id if given.",
  effect: "write",
  params: schema.object(opShapes.spawn),
  result: appliedOne,
  handle: (params, app) => applyOne(app, { op: "spawn", ...params }),
});

/**
 * The ops that copy an Entity and its subtree. Entity fields that point into the subtree point at
 * the copies; a field pointing at a copy spawned later goes in after every spawn. A copy with a
 * Scene Id gets `<id without -n>-<lowest free n>`. The copy goes right after the original.
 */
function duplicateOps(w: WorldData, root: Entity): WorldOp[] {
  const subtree = collectSubtree(w, root);
  const indexOf = new Map(subtree.map((e, i) => [e, i]));
  const taken = new Set(w.sceneIds.keys());
  const fresh = (id: string): string => {
    const base = id.replace(/-\d+$/, "");
    let n = 1;
    while (taken.has(`${base}-${n}`)) n++;
    taken.add(`${base}-${n}`);
    return `${base}-${n}`;
  };
  const snapshots = subtree.map((e) => snapshot(w, e));
  const ops = buildSubtreeSpawnOps(w, subtree, snapshots, {
    refOf: (x) => {
      const j = indexOf.get(x);
      return j === undefined ? x : `~${j}`;
    },
    includeSceneId: false,
    sceneIdFor: (e) => {
      const id = sceneIdOf(w, e);
      return id === undefined ? undefined : fresh(id);
    },
  });
  const place: WorldOp = {
    op: "reparent",
    entity: "~0",
    parent: w.get(root, ChildOf)?.parent ?? null,
    before: w.nextSibling(root) ?? null,
  };
  return [...ops, place];
}

const worldDuplicate = defineMethod({
  id: "world.duplicate",
  summary:
    "Copies an Entity and its subtree right after it, under the same parent, and returns the copy and the ops that undo it. Entity fields that point into the subtree point into the copy; each copy with a Scene Id gets <id>-<lowest free n>; derived Components and a Scene Instance's subtree are left to the engine.",
  effect: "write",
  params: schema.object({ entity: entityRef }),
  result: appliedOne,
  handle({ entity }, app) {
    const w = app.world as WorldData;
    const ops = duplicateOps(w, resolveEntity(w, entity, "entity"));
    const { results, inverse, cursor } = applyOps(w, ops, () => "entity");
    return { ...(results[0] as EntityInfo), inverse, cursor };
  },
});

/** The values of the Entity's Components, all or the named ones it has. */
function readComponents(
  w: WorldData,
  e: Entity,
  only: Optional<readonly AnyComponent[]>,
): ComponentValues {
  const [archetype] = w.locate(e);
  const out: Record<string, JsonValue> = {};
  for (const c of only ?? archetype.components) {
    if (archetype.has(c)) out[c.id] = encodeValue(w, c, w.get(e, c as never), (x) => x);
  }
  return out;
}

const worldGetComponents = defineMethod({
  id: "world.get_components",
  summary: "Reads an Entity's Components, all or the named ones it has, with every field.",
  effect: "read",
  params: schema.object({ entity: entityRef, components: schema.optional(names) }),
  result: schema.object({ ...entityShape, components: values }),
  handle({ entity, components }, app) {
    const w = app.world as WorldData;
    const e = resolveEntity(w, entity, "entity");
    const only = components?.map((name, i) => componentNamed(w, name, `components[${i}]`));
    return { ...describe(w, e), components: readComponents(w, e, only) };
  },
});

const worldQuery = defineMethod({
  id: "world.query",
  summary:
    "Lists the Entities that have every `with` Component and no `without` one, a page at a time, with the selected Components and, with `names`, every Component name each has.",
  effect: "read",
  params: schema.object({
    with: names,
    without: schema.optional(names),
    select: schema.optional(schema.union(names, schema.literal("all"))),
    limit: schema.optional(schema.integer(1)),
    cursor: schema.optional(schema.string()),
    names: schema.optional(schema.boolean()),
  }),
  result: schema.object({
    total: schema.integer(),
    entities: schema.array(
      schema.object({ ...entityShape, components: values, names: schema.optional(names) }),
    ),
    next: schema.optional(schema.string()),
  }),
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
      throw invalidParams("cursor", "is not the next of an earlier page");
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
});

const worldGetResources = defineMethod({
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
        all.map((r) => [r.id, encodeValue(w, r, w.resource(r as never), (x) => x)]),
      ),
    };
  },
});

const worldInsertResources = defineMethod({
  id: "world.insert_resources",
  summary: "Sets Resource values; omitted fields are zero, and omitted Entities none.",
  effect: "write",
  params: schema.object({ resources: values }),
  result: schema.object(applied),
  handle({ resources }, app) {
    const ops = Object.entries(resources).map(
      ([resource, value]): WorldOp => ({ op: "set_resource", resource, value }),
    );
    const { inverse, cursor } = applyOps(app.world as WorldData, ops, () => "resources");
    return { inverse, cursor };
  },
});

const worldWriteMessages = defineMethod({
  id: "world.write_messages",
  summary:
    "Writes Messages that Systems read in the next Step; omitted fields are zero, and omitted Entities none.",
  effect: "write",
  params: schema.object({ message: schema.string(), values: schema.array(values) }),
  result: schema.null(),
  handle(params, app) {
    const w = app.world as WorldData;
    const m = named(w, MessageKind, "Message", params.message, "message");
    const source = protocolSource((id, path) => resolveEntity(w, id, path));
    const all = asInvalidParams(() =>
      params.values.map((v, i) => prepareWrite(w, m, v, `values[${i}]`, source)),
    );
    for (const value of all) w.messages.write(m, commitWrite(w, m, value) as never);
    return null;
  },
});

const worldReadMessages = defineMethod({
  id: "world.read_messages",
  summary:
    "Reads unexpired Messages of a type from the Message buffer since a sequence cursor (defaulting to the earliest live message).",
  effect: "read",
  params: schema.object({
    message: schema.string(),
    since: schema.optional(schema.integer(0)),
    limit: schema.optional(schema.integer(0)),
  }),
  result: schema.object({
    values: schema.array(values),
    cursor: schema.integer(),
    dropped: schema.integer(),
  }),
  handle(params, app) {
    const w = app.world as WorldData;
    const m = named(w, MessageKind, "Message", params.message, "message");
    const [first, end] = w.messages.live(m);
    const requested = params.since ?? first;
    const dropped = Math.max(0, first - requested);
    const from = Math.max(first, Math.min(requested, end));
    const max = params.limit ?? end - from;
    const to = Math.min(end, from + max);
    const out: JsonObject[] = [];
    for (const raw of w.messages.read(m, from, to)) {
      out.push(encodeValue(w, m, raw, (x) => x) as JsonObject);
    }
    return { values: out, cursor: to, dropped };
  },
});

const worldHierarchy = defineMethod({
  id: "world.hierarchy",
  summary:
    "Lists every live Entity in Hierarchy order: each root in root order, then its subtree depth first, children in sibling order.",
  effect: "read",
  params: schema.empty(),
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
});

const worldChanges = defineMethod({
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
});

/** The `world.*` Inspection Methods. */
export const worldMethods: readonly Registrable[] = [
  worldHashMethod,
  worldApply,
  worldSpawnEntity,
  defineMethod({
    id: "world.despawn_entity",
    summary: "Despawns an Entity and its descendants.",
    effect: "write",
    params: schema.object(opShapes.despawn),
    result: appliedOne,
    handle: (params, app) => applyOne(app, { op: "despawn", ...params }),
  }),
  defineMethod({
    id: "world.insert_components",
    summary: "Inserts Components, or replaces their values.",
    effect: "write",
    params: schema.object(opShapes.insert),
    result: appliedOne,
    handle: (params, app) => applyOne(app, { op: "insert", ...params }),
  }),
  defineMethod({
    id: "world.remove_components",
    summary: "Removes Components the Entity has.",
    effect: "write",
    params: schema.object(opShapes.remove),
    result: appliedOne,
    handle: (params, app) => applyOne(app, { op: "remove", ...params }),
  }),
  defineMethod({
    id: "world.mutate_components",
    summary:
      "Changes Components the Entity has by a JSON Merge Patch of each value; an object patches an array item by item, keyed by index.",
    effect: "write",
    params: schema.object(opShapes.mutate),
    result: appliedOne,
    handle: (params, app) => applyOne(app, { op: "mutate", ...params }),
  }),
  defineMethod({
    id: "world.reparent_entity",
    summary:
      "Makes an Entity a child of another, or a root, at a place among its siblings; with keepWorldTransform its world placement stays.",
    effect: "write",
    params: schema.object(opShapes.reparent),
    result: appliedOne,
    handle: (params, app) => applyOne(app, { op: "reparent", ...params }),
  }),
  worldDuplicate,
  worldHierarchy,
  worldGetComponents,
  worldQuery,
  worldGetResources,
  worldInsertResources,
  worldWriteMessages,
  worldReadMessages,
  worldChanges,
];

const sceneJson = schema.raw<Scene>({ type: "object" }, (v, path) =>
  isObject(v) ? undefined : { path, message: "must be an object" },
);

function filesOf(app: App): HostFiles {
  const { files } = app.host;
  if (files) return files;
  throw new IcicleError("icicle.bad_state", "This Host has no files to read or write a Scene in.", {
    hint: "Pass the Scene itself instead of a path.",
  });
}

/** The `scene.*` Inspection Methods. */
export const sceneMethods: readonly Registrable[] = [
  defineMethod({
    id: "scene.schema",
    summary: "Gives the JSON Schema of this App's Scene files.",
    effect: "read",
    params: schema.empty(),
    result: schema.raw<JsonObject>({ type: "object" }),
    handle: (_, app) => sceneSchema(app.registry),
  }),
  defineMethod({
    id: "scene.save",
    summary:
      "Saves the World as a Scene, to the .scene file at path if given, covering what the World Hash covers, and lists what it cannot cover.",
    effect: "read",
    writeParams: ["path"],
    params: schema.object({ path: schema.optional(schema.string()) }),
    result: schema.object({
      scene: schema.optional(sceneJson),
      path: schema.optional(schema.string()),
      uncovered: schema.array(schema.string()),
    }),
    async handle({ path }, app) {
      if (path !== undefined && !endsIn(path, sceneSuffix)) {
        throw invalidParams("path", `must end in ${sceneSuffix}`);
      }
      let saved: ReturnType<typeof saveScene>;
      let text: string;
      try {
        saved = saveScene(app.world);
        if (path === undefined) return saved;
        text = sceneText(saved.scene, app.registry);
      } catch (e) {
        if (!(e instanceof SceneError || e instanceof TomlValueError)) throw e;
        throw new IcicleError("icicle.bad_state", `The World cannot be saved: ${e.message}.`, {
          path: e.path,
        });
      }
      const files = filesOf(app);
      const assets = assetsOf(app.world as WorldData);
      // The file keeps its Asset Id, one whose line was lost gets it back as files get theirs, and a
      // new one of an editing session gets one.
      const id = await files.read(path).then(
        (bytes) => assetIdOf(new TextDecoder().decode(bytes)),
        () => (app.host.assignIds ? assets.newId() : undefined),
      );
      const written = id === undefined ? text : withAssetId(text, id);
      await files.write(path, new TextEncoder().encode(written));
      await assets.refreshIds();
      return { path, uncovered: saved.uncovered };
    },
  }),
  defineMethod({
    id: "scene.load",
    summary:
      "Loads a Scene: replace despawns every Entity first, additive fails on a Scene Id already in use.",
    effect: "write",
    params: schema.object({
      scene: schema.optional(sceneJson),
      path: schema.optional(schema.string()),
      mode: schema.enum("replace", "additive"),
    }),
    result: schema.object({ entities: schema.array(schema.integer()) }),
    async handle({ scene: given, path, mode }, app) {
      if ((given === undefined) === (path === undefined)) {
        throw invalidParams("", "must give exactly one of scene and path");
      }
      const text = async () => new TextDecoder().decode(await filesOf(app).read(path as string));
      const scene = given ?? (await readScene(path as string, text, "path"));
      const w = app.world as WorldData;
      // Writes between Steps count as one System run, so change detection sees them.
      w.tick = (w.tick + 1) >>> 0;
      const entities = asInvalidParams(() => loadScene(w, scene, mode), "scene");
      restoreInvalidPreview(w);
      return { entities };
    },
  }),
];
