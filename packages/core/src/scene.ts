import type { Nullable, Optional } from "@icicle-engine/types";
import type { AssetHandle } from "./asset.ts";
import {
  type AnyComponent,
  type Component,
  type Entity,
  type Field,
  isEntity,
  type JsonObject,
  type JsonValue,
} from "./component.ts";
import { createHasher } from "./hash.ts";
import { ChildOf } from "./hierarchy.ts";
import { checkTree, commitWrite, prepareWrite, type WriteSource } from "./prepared-write.ts";
import type { Scene, SceneEntity, WorldDetail } from "./protocol-client.ts";
import type { Registry } from "./registry.ts";
import type { AnyResource } from "./resource.ts";
import { tomlText } from "./toml.ts";
import {
  assetsOf,
  coverage,
  encodeValue,
  inlineKinds,
  isObject,
  isSceneInstance,
  mapLeaves,
  migrated,
  NO_ENTITY,
  refersToEntities,
  refOf,
  SceneError,
  SceneId,
  sceneIdPattern,
  sceneIds,
  sceneValueJson,
  valueSchema,
  versioned,
  zeroWords,
} from "./value-codec.ts";
import type { World, WorldData } from "./world.ts";

export type { Scene, SceneEntity } from "./protocol-client.ts";

const utf8 = new TextEncoder();

const fail = (path: string, reason: string): never => {
  throw new SceneError(path, reason);
};

/**
 * The Entities the World Hash and Scenes cover, in Hierarchy pre-order: each root in root order,
 * then its subtree, children in sibling order; a Scene Instance's subtree is left out. `ranks[i]`
 * is the place of `entities[i]` among its siblings, or among the roots.
 */
function covered(world: WorldData): { entities: Entity[]; ranks: number[] } {
  const entities: Entity[] = [];
  const ranks: number[] = [];
  // A stack of sibling lists and the next place in each, so a deep Hierarchy cannot overflow.
  const stack: [readonly Entity[], number][] = [[world.roots(), 0]];
  while (stack.length > 0) {
    const top = stack[stack.length - 1] as [readonly Entity[], number];
    const [siblings, rank] = top;
    if (rank === siblings.length) {
      stack.pop();
      continue;
    }
    top[1]++;
    const e = siblings[rank] as Entity;
    entities.push(e);
    ranks.push(rank);
    if (!isSceneInstance(world, e)) {
      stack.push([world.children(e), 0]);
    }
  }
  return { entities, ranks };
}

/** The World Hash and the ids of what it cannot cover. */
export interface WorldHash {
  /** 16 hex digits. */
  readonly hash: string;
  /** Object Components and Object Resources that are state but have no serializer. */
  readonly uncovered: readonly string[];
}

/** Words written one after another into one buffer that grows; a written span never changes. */
function wordWriter(w: WorldData) {
  let words = zeroWords(4096);
  let length = 0;
  /** Where `n` more words start. */
  const reserve = (n: number): number => {
    if (length + n > words.u32.length) {
      const grown = zeroWords(Math.max(2 * words.u32.length, length + n) * 4);
      grown.u32.set(words.u32.subarray(0, length));
      words = grown;
    }
    length += n;
    return length - n;
  };
  const writer = {
    get length() {
      return length;
    },
    /** The words written since `from`. */
    since: (from: number): Uint32Array => words.u32.subarray(from, length),
    number(n: number) {
      words.u32[reserve(1)] = n;
    },
    /** Its UTF-8 byte length, then the bytes padded with zeros to whole words. */
    text(s: string) {
      const bytes = utf8.encode(s);
      writer.number(bytes.length);
      const at = reserve(Math.ceil(bytes.length / 4));
      new Uint8Array(words.u32.buffer, at * 4, bytes.length).set(bytes);
    },
    /** A value, its Entity leaves through `ref`. */
    value(x: AnyComponent | AnyResource, v: unknown, ref: (e: Entity) => number) {
      if (x.object) {
        writer.text(JSON.stringify(v === undefined ? null : x.serialize?.save(v)));
        return;
      }
      // An Asset counts by its reference string, so the hash does not depend on Handle allocation
      // order; an anonymous one by its inline JSON, so neither does it depend on the name.
      const refs: string[] = [];
      const leaf = (f: Field<unknown>, held: unknown) => {
        if (isEntity(f)) return ref(held as Entity);
        if (f.asset === undefined) return held;
        const inline = held === 0 ? undefined : assetsOf(w).inline(held as AssetHandle);
        refs.push(inline ? JSON.stringify(inline) : (refOf(w, held as AssetHandle) ?? ""));
        return 0;
      };
      const at = reserve(x.layout.size / 4);
      for (const [name, field] of Object.entries(x.fields)) {
        const mapped = mapLeaves(field, (v as Record<string, unknown>)[name], leaf);
        field.write(words, at + (x.layout.offsets[name] as number) / 4, mapped);
      }
      for (const r of refs) writer.text(r);
    },
  };
  return writer;
}

/** Lexicographic, then shorter first. */
const compare = (a: ArrayLike<number>, b: ArrayLike<number>): number => {
  const n = Math.min(a.length, b.length);
  for (let i = 0; i < n; i++) if (a[i] !== b[i]) return (a[i] as number) - (b[i] as number);
  return a.length - b.length;
};

/**
 * The Entities in an order that depends only on their content: by their own words, then by the
 * classes of the Entities each refers to and is referred to by, until no class splits. A class
 * left with several members has one set apart and the rest refined again. `targets[i]` lists
 * what Entity `i`'s Entity leaves refer to, -1 for none.
 */
function canonicalOrder(
  records: readonly Uint32Array[],
  targets: readonly number[][],
): { order: readonly number[]; position: Int32Array } {
  const n = records.length;
  const order = [...records.keys()].sort((a, b) =>
    compare(records[a] as Uint32Array, records[b] as Uint32Array),
  );
  // A class is a run of `order`; its id is where it starts.
  const cls = new Int32Array(n);
  const size = new Int32Array(n);
  order.forEach((i, p) => {
    const before = order[p - 1] as number;
    const same = p > 0 && compare(records[before] as Uint32Array, records[i] as Uint32Array) === 0;
    const c = same ? (cls[before] as number) : p;
    cls[i] = c;
    size[c] = (size[c] as number) + 1;
  });
  const leaves = targets.reduce((most, t) => Math.max(most, t.length), 1);
  const incoming: number[][] = records.map(() => []);
  const neighbors: number[][] = targets.map((to) => to.filter((t) => t >= 0));
  targets.forEach((to, i) => {
    to.forEach((t, leaf) => {
      if (t < 0) return;
      (incoming[t] as number[]).push(i, leaf);
      (neighbors[t] as number[]).push(i);
    });
  });
  const signature = (i: number): number[] => {
    const from = incoming[i] as number[];
    const by: number[] = [];
    for (let k = 0; k < from.length; k += 2) {
      by.push((cls[from[k] as number] as number) * leaves + (from[k + 1] as number));
    }
    const to = (targets[i] as number[]).map((t) => (t < 0 ? -1 : (cls[t] as number)));
    return to.concat(by.sort((a, b) => a - b));
  };

  const mark = new Int32Array(n).fill(-1);
  let wave = 0;
  const pos = new Int32Array(n);
  const place = (i: number, p: number) => {
    order[p] = i;
    pos[i] = p;
  };
  order.forEach(place);
  /** Splits class `s`: its `touched` members move to its end, grouped by signature. */
  const split = (s: number, touched: number[], changed: number[]) => {
    let tail = s + (size[s] as number);
    for (const y of touched) {
      tail--;
      place(order[tail] as number, pos[y] as number);
      place(y, tail);
    }
    const sig = new Map(touched.map((i) => [i, signature(i)]));
    const of = (i: number) => sig.get(i) as number[];
    touched.sort((a, b) => compare(of(a), of(b)));
    // The untouched keep the class; each signature among the touched starts its own.
    let start = s;
    touched.forEach((i, k) => {
      const p = tail + k;
      place(i, p);
      if (p > s && (k === 0 || compare(of(touched[k - 1] as number), of(i)) !== 0)) start = p;
      size[start] = start === p ? 1 : (size[start] as number) + 1;
      if (start !== s) {
        cls[i] = start;
        changed.push(i);
      }
    });
    if (tail > s) size[s] = tail - s;
  };
  /** Refines every class with a member next to an Entity whose class changed. */
  const refine = (changed: number[]) => {
    while (changed.length > 0) {
      wave++;
      const touched = new Map<number, number[]>();
      for (const x of changed) {
        for (const y of neighbors[x] as number[]) {
          if (mark[y] === wave) continue;
          mark[y] = wave;
          const s = cls[y] as number;
          const list = touched.get(s);
          if (list) list.push(y);
          else touched.set(s, [y]);
        }
      }
      changed = [];
      for (const s of [...touched.keys()].sort((a, b) => a - b)) {
        if ((size[s] as number) > 1) split(s, touched.get(s) as number[], changed);
      }
    }
  };
  refine([...records.keys()]);
  for (let s = 0; s < n; ) {
    if (size[s] === 1) {
      s++;
      continue;
    }
    // Its members are alike so far: set the first apart, at the class's end, and refine again.
    const end = s + (size[s] as number) - 1;
    const x = order[s] as number;
    place(order[end] as number, s);
    place(x, end);
    size[s] = end - s;
    size[end] = 1;
    cls[x] = end;
    refine([x]);
  }
  // Every class has one member now, so its id is its position.
  return { order, position: cls };
}

/** The covered Entities with their words and Entity leaves, and the canonical order of them. */
function canonical(w: WorldData) {
  const { components, resources, uncovered } = coverage(w.registry);
  const { entities, ranks } = covered(w);
  const index = new Map(entities.map((e, i) => [e, i]));
  const out = wordWriter(w);
  // Each Entity's words, its Entity leaves zero; what those leaves refer to goes in `targets`.
  const targets: number[][] = [];
  const records = entities.map((e, i) => {
    const [archetype] = w.locate(e);
    const own = components.filter((c) => archetype.has(c));
    const to: number[] = [];
    const ref = (t: Entity) => {
      to.push(index.get(t) ?? -1);
      return 0;
    };
    const from = out.length;
    out.number(own.length);
    for (const c of own) {
      out.number(components.indexOf(c));
      out.value(c, w.get(e, c as never), ref);
    }
    // Last, so Entities still order by their Components first.
    out.number(ranks[i] as number);
    targets.push(to);
    return out.since(from);
  });
  const { order, position } = canonicalOrder(records, targets);
  const rank = (t: number) => (t < 0 ? NO_ENTITY : (position[t] as number));
  return { components, resources, uncovered, entities, index, out, records, targets, order, rank };
}

/**
 * A canonical hash of the World's state. It depends only on content, Hierarchy order included,
 * never on how Entities were allocated: Entities count in an order of their content and their
 * place among their siblings, and each Entity leaf by the position of the Entity it refers to.
 */
export function worldHash(world: World): WorldHash {
  const w = world as WorldData;
  const { components, resources, uncovered, entities, index, out, records, targets, order, rank } =
    canonical(w);
  const h = createHasher();
  const hash = (u32: Uint32Array) =>
    h.bytes(new Uint8Array(u32.buffer, u32.byteOffset, u32.byteLength));
  let from = out.length;
  out.number(components.length);
  for (const c of components) {
    out.text(c.id);
    out.number(c.version);
  }
  out.number(entities.length);
  hash(out.since(from));
  for (const i of order) {
    hash(records[i] as Uint32Array);
    from = out.length;
    for (const t of targets[i] as number[]) out.number(rank(t));
    hash(out.since(from));
  }
  from = out.length;
  out.number(resources.length);
  for (const r of resources) {
    out.text(r.id);
    out.number(r.version);
    out.value(r, w.resource(r as never), (e) => rank(index.get(e) ?? -1));
  }
  hash(out.since(from));
  return { hash: h.digest(), uncovered };
}

/** What the World Hash covers, item by item: Entities in its canonical order, then Resources. */
export function worldDetail(world: World): WorldDetail {
  const w = world as WorldData;
  const { components, resources, entities, records, targets, order, rank } = canonical(w);
  const ids = new Map<Entity, string>();
  order.forEach((i, k) => {
    const e = entities[i] as Entity;
    ids.set(e, w.locate(e)[0].has(SceneId) ? (w.get(e, SceneId) as string) : `~${k}`);
  });
  const idOf = (e: Entity): JsonValue => ids.get(e) ?? null;
  const json = (x: AnyComponent | AnyResource, v: unknown): JsonValue => encodeValue(w, x, v, idOf);
  return {
    entities: order.map((i) => {
      const e = entities[i] as Entity;
      const h = createHasher();
      for (const u32 of [records[i] as Uint32Array, Uint32Array.from(targets[i] as number[], rank)])
        h.bytes(new Uint8Array(u32.buffer, u32.byteOffset, u32.byteLength));
      const [archetype] = w.locate(e);
      const own = components.filter((c) => c !== SceneId && archetype.has(c));
      const values = own.map((c) => [c.id, json(c, w.get(e, c as never))]);
      const id = ids.get(e) as string;
      return { id, entity: e, hash: h.digest(), components: Object.fromEntries(values) };
    }),
    resources: Object.fromEntries(resources.map((r) => [r.id, json(r, w.resource(r as never))])),
  };
}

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
  const { entities } = covered(w);
  const positions = new Map(entities.map((e, i) => [e, i]));
  const idOf = (e: Entity): Nullable<string> => {
    const rank = positions.get(e);
    if (rank === undefined) return null;
    return w.locate(e)[0].has(SceneId) ? (w.get(e, SceneId) as string) : `~${rank}`;
  };
  const json = (x: AnyComponent | AnyResource, v: unknown, path: string): JsonValue =>
    sceneValueJson(w, x, v, path, idOf);

  const used = new Set<AnyComponent>();
  const saved = entities.map((e, i): SceneEntity => {
    const [archetype] = w.locate(e);
    const own = components.filter((c) => archetype.has(c) && c !== SceneId);
    const required = new Set(own.flatMap((c) => [...requiredBy(c)]));
    const values: Record<string, JsonValue> = {};
    for (const c of own) {
      const value = json(c, w.get(e, c as never), `entities[${i}].components.${c.id}`);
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
      resources: Object.fromEntries(
        present.map((r) => [r.id, json(r, w.resource(r as never), `resources.${r.id}`)]),
      ),
    }),
    entities: saved,
  };
  return { scene, uncovered };
}

/**
 * Spawns the Scene's Entities in file order and sets its Resources; returns the Entities in
 * file order. `replace` despawns every Entity first, which restores the World Hash the Scene was
 * saved with; `additive` keeps them, and a Scene Id the World already has is an error.
 * The whole Scene is checked before the World changes; a SceneError says where it is wrong.
 * `under` spawns the Scene as that Entity's subtree, as a Scene Instance does: its Resources are
 * left out, and its Scene Ids are prefixed with `under`'s and `/`, or dropped when it has none.
 */
export function loadScene(
  world: World,
  scene: Scene,
  mode: "replace" | "additive" = "additive",
  under?: Entity,
): Entity[] {
  const w = world as WorldData;
  const prefix =
    under === undefined ? "" : w.locate(under)[0].has(SceneId) ? `${w.get(under, SceneId)}/` : null;
  const sceneIdOf = (id: string) =>
    id.startsWith("~") || prefix === null ? undefined : prefix + id;
  if (!isObject(scene) || scene.format !== "icicle.scene@1") {
    fail("format", 'must be "icicle.scene@1"');
  }
  const { components, resources } = coverage(w.registry);
  const componentVersions = versioned(scene.components, "components", components);
  const resourceVersions = versioned(scene.resourceVersions, "resourceVersions", resources);

  // A Scene without Entities, or an Entity without Components, may leave the key out.
  const entities: readonly SceneEntity[] = scene.entities ?? [];
  if (!Array.isArray(entities)) fail("entities", "must be an array");
  const positions = new Map<string, number>();
  const taken = mode === "additive" ? sceneIds(w) : new Map<string, Entity>();
  entities.forEach((e: unknown, i) => {
    const id = isObject(e) ? e.id : undefined;
    if (typeof id !== "string" || !(sceneIdPattern.test(id) || /^~\d+$/.test(id))) {
      fail(`entities[${i}].id`, "must be a Scene Id of [A-Za-z0-9_.:/-] or ~<n>");
    }
    if (positions.has(id as string)) fail(`entities[${i}].id`, `repeats "${id}"`);
    const owner = taken.get(sceneIdOf(id as string) ?? "");
    if (owner !== undefined) fail(`entities[${i}].id`, `already names Entity ${owner}`);
    positions.set(id as string, i);
  });

  /** A Scene file names its Entities by id: until they are spawned, each is its position in the file. */
  const source: WriteSource = {
    inlineAssets: true,
    entity: (id, at) =>
      positions.get(id as string) ?? fail(at, "must be the id of an Entity in the file"),
  };
  const prepare = (
    [x, version]: [AnyComponent | AnyResource, number],
    raw: unknown,
    path: string,
  ): unknown => prepareWrite(w, x, migrated(x, version, raw), path, source);

  const refers = (c: AnyComponent) => !c.object && Object.values(c.fields).some(refersToEntities);
  const plans = entities.map((e, i) => {
    const sceneId = sceneIdOf(e.id);
    const now: [AnyComponent, unknown][] = sceneId === undefined ? [] : [[SceneId, sceneId]];
    const later: [AnyComponent, unknown][] = [];
    const own = e.components ?? {};
    if (!isObject(own)) fail(`entities[${i}].components`, "must be an object");
    for (const [id, raw] of Object.entries(own)) {
      const path = `entities[${i}].components.${id}`;
      const found = componentVersions.get(id) ?? fail(path, "is not in the components table");
      (refers(found[0]) ? later : now).push([found[0], prepare(found, raw, path)]);
    }
    return { now, later };
  });
  checkTree(
    plans.map(
      ({ later }) => (later.find(([c]) => c === ChildOf)?.[1] as Optional<ChildOf>)?.parent,
    ),
    (i) => {
      const { now, later } = plans[i] as (typeof plans)[number];
      return [...now, ...later].some(([c]) => [c, ...requiredBy(c)].some((r) => r.sceneInstance));
    },
    (i) => `entities[${i}].components.${ChildOf.id}.parent`,
  );
  const resourcesJson = under === undefined && isObject(scene.resources) ? scene.resources : {};
  const values = Object.entries(resourcesJson).map(([id, raw]): [AnyResource, unknown] => {
    const path = `resources.${id}`;
    const found = resourceVersions.get(id) ?? fail(path, "is not in the resourceVersions table");
    return [found[0], prepare(found, raw, path)];
  });
  for (const write of [...plans.flatMap(({ now, later }) => [...now, ...later]), ...values]) {
    write[1] = commitWrite(w, write[0], write[1]);
  }

  if (mode === "replace") {
    const all = w.archetypes.flatMap((a) =>
      a.chunks.flatMap((c) => [...c.entities.subarray(0, c.length)]),
    );
    for (const e of all) if (w.alive(e)) w.despawn(e);
  }
  const spawned: Entity[] = [];
  /** The value with the Entities its positions in the file became. */
  const placed = (c: AnyComponent | AnyResource, value: unknown) =>
    c.object
      ? value
      : Object.fromEntries(
          Object.entries(value as Record<string, unknown>).map(([name, v]) => [
            name,
            mapLeaves((c as Component).fields[name] as Field<unknown>, v, (f, x) =>
              isEntity(f) ? (spawned[x as number] ?? NO_ENTITY) : x,
            ),
          ]),
        );
  // Components that refer to Entities go in once every Entity exists, so a parent may come after its child.
  for (const { now } of plans) spawned.push(w.spawn(...(now as never[])));
  plans.forEach(({ later }, i) => {
    for (const [c, value] of later)
      w.insert(spawned[i] as Entity, c as Component, placed(c, value) as never);
    if (under !== undefined && !later.some(([c]) => c === ChildOf)) {
      w.insert(spawned[i] as Entity, ChildOf, { parent: under });
    }
  });
  for (const [r, value] of values) w.insertResource(r as never, placed(r, value) as never);
  return spawned;
}

/** JSON Schema 2020-12 of this App's Scene files, with every value at its current version. */
export function sceneSchema(registry: Registry): JsonObject {
  const { components, resources } = coverage(registry);
  const inline = inlineKinds(registry);
  const saved = components.filter((c) => c !== SceneId);
  const table = (
    xs: readonly (AnyComponent | AnyResource)[],
    of: (x: AnyComponent | AnyResource) => JsonValue,
  ) => ({
    type: "object",
    properties: Object.fromEntries(xs.map((x) => [x.id, of(x)])),
    additionalProperties: false,
  });
  const versions = (xs: readonly (AnyComponent | AnyResource)[]) =>
    table(xs, (x) => ({ type: "integer", minimum: 1, maximum: x.version }));
  const value = (x: AnyComponent | AnyResource): JsonValue => valueSchema(x, inline);
  return {
    $schema: "https://json-schema.org/draft/2020-12/schema",
    title: "icicle.scene@1",
    type: "object",
    required: ["format", "components", "entities"],
    properties: {
      format: { const: "icicle.scene@1" },
      components: versions(saved),
      resourceVersions: versions(resources),
      resources: table(resources, value),
      entities: {
        type: "array",
        items: {
          type: "object",
          required: ["id", "components"],
          properties: {
            id: { type: "string", pattern: "^([A-Za-z0-9_.:/-]+|~[0-9]+)$" },
            components: table(saved, value),
          },
          additionalProperties: false,
        },
      },
    },
    additionalProperties: false,
  };
}

/** A Scene as its canonical file text. */
export const sceneText = (scene: Scene, registry: Registry): string =>
  tomlText(scene as unknown as JsonObject, sceneSchema(registry));
