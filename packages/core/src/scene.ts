import {
  type AnyComponent,
  type Component,
  ComponentKind,
  type Entity,
  entity,
  type Field,
  type Fields,
  f32,
  type JsonValue,
  type Layout,
  type ObjectComponent,
  objectComponent,
  type Words,
} from "./component.ts";
import { createHasher } from "./hash.ts";
import { ChildOf } from "./hierarchy.ts";
import type { Registry } from "./registry.ts";
import { type AnyResource, ResourceKind } from "./resource.ts";
import type { World, WorldData } from "./world.ts";

/** Never alive: an index this high is never allocated. */
const NO_ENTITY = Number.MAX_SAFE_INTEGER;

/**
 * Applies `leaf` to every scalar of a field's value. The World Hash, saving and loading each
 * translate values that only hold within one run, such as Entities, here, keyed by field type.
 */
const mapLeaves = (
  field: Field<unknown>,
  value: unknown,
  leaf: (field: Field<unknown>, value: unknown) => unknown,
): unknown => {
  const { of } = field;
  return of ? (value as unknown[]).map((v) => mapLeaves(of, v, leaf)) : leaf(field, value);
};

const byId = (a: { id: string }, b: { id: string }): number => (a.id < b.id ? -1 : 1);

/** What the World Hash and Scenes cover, sorted by id, and what they cannot. */
function coverage(registry: Registry) {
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

/** The Entities the World Hash and Scenes cover, ascending: an Entity's position is its rank. */
function covered(world: WorldData): Entity[] {
  const all: Entity[] = [];
  const instances = new Set<Entity>();
  for (const archetype of world.archetypes) {
    const instance = archetype.components.some((c) => c.sceneInstance);
    for (const chunk of archetype.chunks) {
      const rows = chunk.entities.subarray(0, chunk.length);
      all.push(...rows);
      if (instance) for (const e of rows) instances.add(e);
    }
  }
  const parentOf = (e: Entity) => (world.get(e, ChildOf) as { parent: Entity } | undefined)?.parent;
  const inInstance = (e: Entity): boolean => {
    for (let p = parentOf(e); p !== undefined; p = parentOf(p)) if (instances.has(p)) return true;
    return false;
  };
  return all.filter((e) => instances.size === 0 || !inInstance(e)).sort((a, b) => a - b);
}

const zeroWords = (bytes: number): Words => {
  const buffer = new ArrayBuffer(bytes);
  return {
    f32: new Float32Array(buffer),
    u32: new Uint32Array(buffer),
    i32: new Int32Array(buffer),
  };
};

/** The words of a POD value with every Entity mapped through `rank`. */
function podBytes(
  fields: Fields,
  layout: Layout,
  value: unknown,
  rank: (e: Entity) => number,
): Uint8Array {
  const words = zeroWords(layout.size);
  for (const [name, field] of Object.entries(fields)) {
    const v = mapLeaves(field, (value as Record<string, unknown>)[name], (f, x) =>
      f === entity ? rank(x as Entity) : x,
    );
    field.write(words, (layout.offsets[name] as number) / 4, v);
  }
  return new Uint8Array(words.u32.buffer);
}

/** The World Hash and the ids of what it cannot cover. */
export interface WorldHash {
  /** 16 hex digits. */
  readonly hash: string;
  /** Object Components and Object Resources that are state but have no serializer. */
  readonly uncovered: readonly string[];
}

/**
 * A canonical hash of the World's state. Entities count by their rank in ascending order,
 * so the hash survives Entities being allocated differently, as after loading a Scene.
 */
export function worldHash(world: World): WorldHash {
  const w = world as WorldData;
  const { components, resources, uncovered } = coverage(w.registry);
  const entities = covered(w);
  const ranks = new Map(entities.map((e, i) => [e, i]));
  const rank = (e: Entity) => ranks.get(e) ?? NO_ENTITY;
  const h = createHasher();
  const number = (n: number) => h.bytes(new Uint8Array(new Uint32Array([n]).buffer));
  const text = (s: string) => {
    const bytes = new TextEncoder().encode(s);
    number(bytes.length);
    h.bytes(bytes);
  };
  const value = (x: AnyComponent | AnyResource, v: unknown) => {
    if (!x.object) h.bytes(podBytes(x.fields, x.layout, v, rank));
    else text(JSON.stringify(v === undefined ? null : x.serialize?.save(v)));
  };

  number(components.length);
  for (const c of components) {
    text(c.id);
    number(c.version);
  }
  number(entities.length);
  for (const e of entities) {
    const [archetype] = w.locate(e);
    const own = components.filter((c) => archetype.has(c));
    number(own.length);
    for (const c of own) {
      number(components.indexOf(c));
      value(c, w.get(e, c as never));
    }
  }
  number(resources.length);
  for (const r of resources) {
    text(r.id);
    number(r.version);
    value(r, w.resource(r as never));
  }
  return { hash: h.digest(), uncovered };
}

/**
 * An Entity's stable name, valid across runs, made of `[A-Za-z0-9_.:/-]`.
 * Unique within a World; Scenes refer to Entities by it.
 */
export const SceneId: ObjectComponent<string> = objectComponent<string>("icicle.SceneId", 1, {
  serialize: { save: (id) => id, load: (json) => json as string },
});

/** One Entity of a Scene: its Scene Id, or `~<rank>` for an Entity without one. */
export interface SceneEntity {
  readonly id: string;
  /** Values by registered Component name. */
  readonly components: Readonly<Record<string, JsonValue>>;
}

/** A Scene file's contents; Entities are listed in the order they spawn. */
export interface Scene {
  readonly format: "icicle.scene@1";
  /** The version of each Component the file uses. */
  readonly components: Readonly<Record<string, number>>;
  readonly resourceVersions?: Readonly<Record<string, number>>;
  /** State Resource values by registered name. */
  readonly resources?: Readonly<Record<string, JsonValue>>;
  readonly entities: readonly SceneEntity[];
}

// shortcut: JSON text drops -0 and cannot hold NaN or infinities, so such f32 values do not survive a Scene file; encode them as strings if games need them.
/** The shortest decimal that reads back as the same f32. */
const shortestF32 = (x: number): number => {
  for (let digits = 1; digits < 9; digits++) {
    const y = Number(x.toPrecision(digits));
    if (Object.is(Math.fround(y), x)) return y;
  }
  return x;
};

const refersToEntities = (field: Field<unknown>): boolean =>
  field === entity || (field.of !== undefined && refersToEntities(field.of));

/** Every Component that inserting `c` adds, directly or not. */
const requiredBy = (c: AnyComponent, into = new Set<AnyComponent>()): Set<AnyComponent> => {
  for (const r of c.requires) {
    if (!into.has(r)) requiredBy(r, into.add(r));
  }
  return into;
};

/**
 * The World as Scene data, covering exactly what the World Hash covers: loading it into an
 * empty World gives the same World Hash. Entities without a Scene Id stay without one.
 */
export function saveScene(world: World): { scene: Scene; uncovered: readonly string[] } {
  const w = world as WorldData;
  const { components, resources, uncovered } = coverage(w.registry);
  const entities = covered(w);
  const ranks = new Map(entities.map((e, i) => [e, i]));
  const idOf = (e: Entity): string | null => {
    const rank = ranks.get(e);
    if (rank === undefined) return null;
    return w.locate(e)[0].has(SceneId) ? (w.get(e, SceneId) as string) : `~${rank}`;
  };
  /** The JSON of a value, without the fields that hold their default. */
  const json = (x: AnyComponent | AnyResource, v: unknown): JsonValue => {
    if (x.object) return x.serialize?.save(v) ?? null;
    const out: Record<string, JsonValue> = {};
    for (const [name, field] of Object.entries(x.fields)) {
      const value = (v as Record<string, unknown>)[name];
      const words = zeroWords(field.size);
      field.write(words, 0, value);
      if (!refersToEntities(field) && words.u32.every((word) => word === 0)) continue;
      out[name] = mapLeaves(field, value, (f, leaf) =>
        f === entity ? idOf(leaf as Entity) : f === f32 ? shortestF32(leaf as number) : leaf,
      ) as JsonValue;
    }
    return out;
  };

  const used = new Set<AnyComponent>();
  const saved = entities.map((e): SceneEntity => {
    const [archetype] = w.locate(e);
    const own = components.filter((c) => archetype.has(c) && c !== SceneId);
    const required = new Set(own.flatMap((c) => [...requiredBy(c)]));
    const values: Record<string, JsonValue> = {};
    for (const c of own) {
      const value = json(c, w.get(e, c as never));
      const allDefault = !c.object && Object.keys(value as object).length === 0;
      if (allDefault && required.has(c)) continue;
      values[c.id] = value;
      used.add(c);
    }
    return { id: idOf(e) as string, components: values };
  });

  const versions = (xs: Iterable<AnyComponent | AnyResource>) =>
    Object.fromEntries([...xs].map((x) => [x.id, x.version]));
  const present = resources.filter((r) => !r.object || w.resource(r as never) !== undefined);
  const scene: Scene = {
    format: "icicle.scene@1",
    components: versions(components.filter((c) => used.has(c))),
    ...(present.length > 0 && {
      resourceVersions: versions(present),
      resources: Object.fromEntries(present.map((r) => [r.id, json(r, w.resource(r as never))])),
    }),
    entities: saved,
  };
  return { scene, uncovered };
}

/** Why a Scene cannot load, and where in it. */
export class SceneError extends Error {
  /** Like `entities[2].components.game.Health.hp`. */
  readonly path: string;
  constructor(path: string, message: string) {
    super(`${path} ${message}`);
    this.name = "SceneError";
    this.path = path;
  }
}

const fail = (path: string, message: string): never => {
  throw new SceneError(path, message);
};
const isObject = (v: unknown): v is Record<string, unknown> =>
  typeof v === "object" && v !== null && !Array.isArray(v);
const sceneIdPattern = /^[A-Za-z0-9_.:/-]+$/;

/**
 * Spawns the Scene's Entities in file order and sets its Resources; returns the Entities in
 * file order. In an empty World this restores the World Hash the Scene was saved with.
 * The whole Scene is checked before the World changes; a SceneError says where it is wrong.
 */
export function loadScene(world: World, scene: Scene): Entity[] {
  const w = world as WorldData;
  if (!isObject(scene) || scene.format !== "icicle.scene@1") {
    fail("format", 'must be "icicle.scene@1"');
  }
  const { components, resources } = coverage(w.registry);
  const versioned = <X extends AnyComponent | AnyResource>(
    table: unknown,
    path: string,
    known: readonly X[],
  ): Map<string, [X, number]> => {
    const found = new Map<string, [X, number]>();
    for (const [id, version] of Object.entries(isObject(table) ? table : {})) {
      const x = known.find((k) => k.id === id && k !== SceneId);
      if (!x) return fail(`${path}.${id}`, "is not saved state of this App");
      const migrate = "migrate" in x ? x.migrate : {};
      if (
        !Number.isInteger(version) ||
        (version as number) < 1 ||
        (version as number) > x.version
      ) {
        fail(`${path}.${id}`, `must be a version from 1 to ${x.version}`);
      }
      for (let v = version as number; v < x.version; v++) {
        if (!migrate[v]) fail(`${path}.${id}`, `has no migration from version ${v}`);
      }
      found.set(id, [x, version as number]);
    }
    return found;
  };
  const componentVersions = versioned(scene.components, "components", components);
  const resourceVersions = versioned(scene.resourceVersions, "resourceVersions", resources);

  if (!Array.isArray(scene.entities)) fail("entities", "must be an array");
  const positions = new Map<string, number>();
  scene.entities.forEach((e: unknown, i) => {
    const id = isObject(e) ? e.id : undefined;
    if (typeof id !== "string" || !(sceneIdPattern.test(id) || /^~\d+$/.test(id))) {
      fail(`entities[${i}].id`, "must be a Scene Id of [A-Za-z0-9_.:/-] or ~<n>");
    }
    if (positions.has(id as string)) fail(`entities[${i}].id`, `repeats "${id}"`);
    positions.set(id as string, i);
  });

  /** Checks one scalar; an Entity becomes its position in the file, or -1 for none. */
  const leaf = (f: Field<unknown>, v: unknown, path: string): unknown => {
    const { json } = f;
    if (f === entity) {
      if (v === null) return -1;
      return positions.get(v as string) ?? fail(path, "must be the id of an Entity in the file");
    }
    if (Array.isArray(json.enum)) {
      return json.enum.includes(v as JsonValue) ? v : fail(path, `must be one of ${json.enum}`);
    }
    const ok =
      json.type === "integer"
        ? Number.isInteger(v) &&
          (v as number) >= (json.minimum as number) &&
          (v as number) <= (json.maximum as number)
        : typeof v === "number" && Number.isFinite(v);
    return ok
      ? v
      : fail(path, `must be ${json.type === "integer" ? "an integer in range" : "a number"}`);
  };
  const leaves = (f: Field<unknown>, v: unknown, path: string): unknown => {
    const { of } = f;
    if (!of) return leaf(f, v, path);
    if (!Array.isArray(v) || v.length !== f.json.minItems) {
      return fail(path, `must be an array of ${f.json.minItems}`);
    }
    return v.map((item, i) => leaves(of, item, `${path}[${i}]`));
  };
  /** The value to write, its Entities still positions in the file. */
  const decode = (
    [x, version]: [AnyComponent | AnyResource, number],
    raw: unknown,
    path: string,
  ): unknown => {
    let json = raw;
    for (let v = version; v < x.version; v++)
      json = (x as AnyComponent).migrate[v]?.(json as never);
    if (x.object) return x.serialize?.load(json as JsonValue);
    if (!isObject(json)) return fail(path, "must be an object");
    const value: Record<string, unknown> = {};
    for (const [name, v] of Object.entries(json)) {
      const field = x.fields[name] ?? fail(`${path}.${name}`, "is not a field");
      value[name] = leaves(field, v, `${path}.${name}`);
    }
    return value;
  };

  const refers = (c: AnyComponent) => !c.object && Object.values(c.fields).some(refersToEntities);
  const plans = scene.entities.map((e, i) => {
    const now: [AnyComponent, unknown][] = e.id.startsWith("~") ? [] : [[SceneId, e.id]];
    const later: [AnyComponent, unknown][] = [];
    if (!isObject(e.components)) fail(`entities[${i}].components`, "must be an object");
    for (const [id, raw] of Object.entries(e.components)) {
      const path = `entities[${i}].components.${id}`;
      const found = componentVersions.get(id) ?? fail(path, "is not in the components table");
      (refers(found[0]) ? later : now).push([found[0], decode(found, raw, path)]);
    }
    return { now, later };
  });
  const values = Object.entries(isObject(scene.resources) ? scene.resources : {}).map(
    ([id, raw]): [AnyResource, unknown] => {
      const path = `resources.${id}`;
      const found = resourceVersions.get(id) ?? fail(path, "is not in the resourceVersions table");
      return [found[0], decode(found, raw, path)];
    },
  );

  // Components that refer to Entities go in once every Entity exists, so a parent may come after its child.
  const spawned = plans.map(({ now }) => w.spawn(...(now as never[])));
  const resolve = (c: AnyComponent, value: unknown) =>
    Object.fromEntries(
      Object.entries(value as Record<string, unknown>).map(([name, v]) => [
        name,
        mapLeaves((c as Component).fields[name] as Field<unknown>, v, (f, x) =>
          f === entity ? (x === -1 ? NO_ENTITY : spawned[x as number]) : x,
        ),
      ]),
    );
  plans.forEach(({ later }, i) => {
    for (const [c, value] of later)
      w.insert(spawned[i] as Entity, c as Component, resolve(c, value));
  });
  for (const [r, value] of values) w.insertResource(r as never, value as never);
  return spawned;
}
