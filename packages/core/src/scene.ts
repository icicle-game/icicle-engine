import type { Nullable, Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import {
  type AssetHandle,
  AssetKindKind,
  type AssetStore,
  AssetsResource,
  decodeInlineAsset,
  type InlineAsset,
} from "./asset.ts";
import {
  type AnyComponent,
  type Component,
  ComponentKind,
  type Entity,
  type Field,
  type Fields,
  isEntity,
  type JsonObject,
  type JsonValue,
  type ObjectComponent,
  objectComponent,
  type Words,
} from "./component.ts";
import { createHasher } from "./hash.ts";
import { ChildOf } from "./hierarchy.ts";
import type { InspectionMethod } from "./inspection.ts";
import type { HostFiles } from "./plugin.ts";
import {
  IcicleError,
  type InspectionMethods,
  type Scene,
  type SceneEntity,
  type WorldDetail,
} from "./protocol-client.ts";
import { closest, type Registry } from "./registry.ts";
import { type AnyResource, ResourceKind } from "./resource.ts";
import { schema } from "./schema.ts";
import { parseDocument, TomlValueError, tomlText } from "./toml.ts";
import type { World, WorldData } from "./world.ts";

/** Never alive: an index this high is never allocated. */
export const NO_ENTITY: number = Number.MAX_SAFE_INTEGER;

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
    if (!world.locate(e)[0].components.some((c) => c.sceneInstance)) {
      stack.push([world.children(e), 0]);
    }
  }
  return { entities, ranks };
}

const zeroWords = (bytes: number): Words => {
  const buffer = new ArrayBuffer(bytes);
  return {
    f32: new Float32Array(buffer),
    u32: new Uint32Array(buffer),
    i32: new Int32Array(buffer),
  };
};

/** The App's Assets, which turn Asset Handles into reference strings and back. */
export const assetsOf = (w: WorldData): AssetStore => {
  const assets = w.registry.entries(ResourceKind).some((e) => e.value === AssetsResource)
    ? w.resource(AssetsResource)
    : undefined;
  if (!assets) throw new Error("This World has no Assets, so it cannot resolve Asset Handles.");
  return assets;
};
export const refOf = (w: WorldData, handle: AssetHandle): Nullable<string> =>
  handle === 0 ? null : assetsOf(w).info(handle).ref;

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
  const json = (x: AnyComponent | AnyResource, v: unknown): JsonValue => {
    if (x.object) return v === undefined ? null : (x.serialize?.save(v) ?? null);
    const fields = Object.entries(x.fields);
    const value = v as Record<string, unknown>;
    return Object.fromEntries(fields.map(([n, f]) => [n, fieldJson(w, f, value[n], idOf)]));
  };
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

/**
 * An Entity's stable name, valid across runs, made of `[A-Za-z0-9_.:/-]`.
 * Unique within a World; Scenes refer to Entities by it.
 */
export const SceneId: ObjectComponent<string> = objectComponent<string>("icicle.SceneId", 1, {
  serialize: { save: (id) => id, load: (json) => json as string },
});

export type { Scene, SceneEntity } from "./protocol-client.ts";

/** The shortest decimal that reads back as the same f32. */
export const shortestF32 = (x: number): number => {
  for (let digits = 1; digits < 9; digits++) {
    const y = Number(x.toPrecision(digits));
    if (Object.is(Math.fround(y), x)) return y;
  }
  return x;
};

/**
 * A POD field's value as JSON: `ref` writes each Entity, `asset` each Asset Handle other than 0,
 * by default as its reference string, 0 is null, and an f32 is the shortest decimal that reads
 * back as it. Both get the leaf's index path, like `[1]`.
 */
export const fieldJson = (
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

export const refersToEntities = (field: Field<unknown>): boolean =>
  isEntity(field) || (field.of !== undefined && refersToEntities(field.of));

/** A field of Entities with no target in any leaf, as file positions (-1 is none). */
export const noEntities = (field: Field<unknown>): unknown => {
  const { of } = field;
  return of ? Array.from({ length: field.json.minItems as number }, () => noEntities(of)) : -1;
};

/** Every Component that inserting `c` adds, directly or not. */
const requiredBy = (c: AnyComponent, into = new Set<AnyComponent>()): Set<AnyComponent> => {
  for (const r of c.requires) {
    if (!into.has(r)) requiredBy(r, into.add(r));
  }
  return into;
};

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
  /** An Asset's reference string, or an anonymous one's inline JSON. */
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

/** Why a Scene cannot load, and where in it. */
export class SceneError extends Error {
  /** Like `entities[2].components.game.Health.hp`. */
  readonly path: string;
  /** What the value could have been, closest first. */
  readonly candidates?: readonly string[];
  readonly hint?: string;
  constructor(
    path: string,
    message: string,
    extra: { candidates?: readonly string[]; hint?: string } = {},
  ) {
    super(`${path} ${message}`);
    this.name = "SceneError";
    this.path = path;
    Object.assign(this, extra);
  }
}

const fail = (
  path: string,
  message: string,
  extra?: { candidates?: readonly string[]; hint?: string },
): never => {
  throw new SceneError(path, message, extra);
};
export const isObject = (v: unknown): v is Record<string, unknown> =>
  typeof v === "object" && v !== null && !Array.isArray(v);
export const sceneIdPattern: RegExp = /^[A-Za-z0-9_.:/-]+$/;
const utf8 = new TextEncoder();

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
      fields[name] ??
      fail(`${path}.${name}`, "is not a field", {
        candidates: closest(name, names),
        hint: `Its fields are ${names.join(", ")}.`,
      });
    value[name] = leaves(field, v, `${path}.${name}`);
  }
  return value;
}

/** Every Scene Id in the World and its Entity. */
export function sceneIds(world: World): Map<string, Entity> {
  const ids = new Map<string, Entity>();
  for (const archetype of world.archetypes) {
    if (!archetype.has(SceneId)) continue;
    for (const chunk of archetype.chunks) {
      const held = chunk.objects(SceneId) as string[];
      for (let row = 0; row < chunk.length; row++) {
        ids.set(held[row] as string, chunk.entities[row] as Entity);
      }
    }
  }
  return ids;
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

  /** The value to write, its Entities still positions in the file. */
  const decode = (
    [x, version]: [AnyComponent | AnyResource, number],
    raw: unknown,
    path: string,
  ): unknown => {
    const json = migrated(x, version, raw);
    if (x.object) return x.serialize?.load(json as JsonValue);
    const value = decodeFields(
      x.fields,
      json,
      path,
      (v, at) =>
        v === null || v === ""
          ? -1
          : (positions.get(v as string) ?? fail(at, "must be the id of an Entity in the file")),
      // An Asset stays its canonical reference string, or the anonymous Asset to create, until
      // the whole Scene has been checked.
      (ref, at, kind) => {
        if (ref === null) return null;
        try {
          const assets = assetsOf(w);
          return typeof ref === "string"
            ? assets.canonical(ref)
            : decodeInlineAsset(w.registry, assets.canonical, kind, ref);
        } catch (e) {
          return fail(at, (e as Error).message);
        }
      },
    );
    // A Scene file names an Entity only by its Scene Id, so a field of Entities it leaves out has none.
    for (const [name, field] of Object.entries(x.fields)) {
      if (!(name in value) && refersToEntities(field)) value[name] = noEntities(field);
    }
    return value;
  };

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
      (refers(found[0]) ? later : now).push([found[0], decode(found, raw, path)]);
    }
    return { now, later };
  });
  const resourcesJson = under === undefined && isObject(scene.resources) ? scene.resources : {};
  const values = Object.entries(resourcesJson).map(([id, raw]): [AnyResource, unknown] => {
    const path = `resources.${id}`;
    const found = resourceVersions.get(id) ?? fail(path, "is not in the resourceVersions table");
    return [found[0], decode(found, raw, path)];
  });

  if (mode === "replace") {
    const all = w.archetypes.flatMap((a) =>
      a.chunks.flatMap((c) => [...c.entities.subarray(0, c.length)]),
    );
    for (const e of all) if (w.alive(e)) w.despawn(e);
  }
  const spawned: Entity[] = [];
  /** The value to write: Entities and Assets resolved to this World's. */
  const resolve = (c: AnyComponent | AnyResource, value: unknown) =>
    c.object
      ? value
      : Object.fromEntries(
          Object.entries(value as Record<string, unknown>).map(([name, v]) => [
            name,
            mapLeaves((c as Component).fields[name] as Field<unknown>, v, (f, x) => {
              if (isEntity(f)) return x === -1 ? NO_ENTITY : spawned[x as number];
              if (f.asset === undefined) return x;
              if (x === null) return 0;
              if (typeof x === "string") return assetsOf(w).load(x);
              return assetsOf(w).loadInline(x as InlineAsset);
            }),
          ]),
        );
  // Components that refer to Entities go in once every Entity exists, so a parent may come after its child.
  for (const { now } of plans) {
    spawned.push(w.spawn(...(now.map(([c, v]) => [c, resolve(c, v)]) as never[])));
  }
  plans.forEach(({ later }, i) => {
    for (const [c, value] of later)
      w.insert(spawned[i] as Entity, c as Component, resolve(c, value) as never);
    if (under !== undefined && !later.some(([c]) => c === ChildOf)) {
      w.insert(spawned[i] as Entity, ChildOf, { parent: under });
    }
  });
  for (const [r, value] of values) w.insertResource(r as never, resolve(r, value) as never);
  return spawned;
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

const inlineKinds = (registry: Registry): ReadonlySet<string> =>
  new Set(
    registry
      .entries(AssetKindKind)
      .filter((e) => e.enabled && e.value.inline)
      .map((e) => e.id),
  );
// Fields that hold their default are left out, so none is required.
const valueSchema = (x: AnyComponent | AnyResource, inline: ReadonlySet<string>): JsonObject =>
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

type Params<M extends keyof InspectionMethods> = InspectionMethods[M]["params"];
type Result<M extends keyof InspectionMethods> = InspectionMethods[M]["result"];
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

async function readSceneFile(app: App, path: string): Promise<Scene> {
  const files = filesOf(app);
  try {
    return parseDocument(new TextDecoder().decode(await files.read(path))) as unknown as Scene;
  } catch (e) {
    const message = `Invalid params: cannot read the Scene "${path}": ${(e as Error).message}`;
    throw new IcicleError("icicle.invalid_params", message, { path: "path" });
  }
}

/** The `scene.*` Inspection Methods. */
export const sceneMethods: readonly InspectionMethod<never, unknown>[] = [
  {
    id: "scene.schema",
    summary: "Gives the JSON Schema of this App's Scene files.",
    effect: "read",
    params: schema.object({}),
    result: schema.raw({ type: "object" }),
    handle: (_, app) => sceneSchema(app.registry),
  } satisfies InspectionMethod<Params<"scene.schema">, Result<"scene.schema">>,
  {
    id: "scene.save",
    summary:
      "Saves the World as a Scene, covering what the World Hash covers, and lists what it cannot cover.",
    effect: "read",
    params: schema.object({ path: schema.optional(schema.string()) }),
    result: schema.object({
      scene: schema.optional(sceneJson),
      path: schema.optional(schema.string()),
      uncovered: schema.array(schema.string()),
    }),
    async handle({ path }, app) {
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
      await filesOf(app).write(path, new TextEncoder().encode(text));
      return { path, uncovered: saved.uncovered };
    },
  } satisfies InspectionMethod<Params<"scene.save">, Result<"scene.save">>,
  {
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
        throw new IcicleError(
          "icicle.invalid_params",
          "Invalid params: give one of scene and path.",
        );
      }
      const scene = given ?? (await readSceneFile(app, path as string));
      const w = app.world as WorldData;
      // Writes between Steps count as one System run, so change detection sees them.
      w.tick = (w.tick + 1) >>> 0;
      try {
        return { entities: loadScene(w, scene, mode) };
      } catch (e) {
        if (!(e instanceof SceneError)) throw e;
        const path = `scene.${e.path}`;
        const message = `Invalid params: "${path}" ${e.message.slice(e.path.length + 1)}.`;
        throw new IcicleError("icicle.invalid_params", message, { path });
      }
    },
  } satisfies InspectionMethod<Params<"scene.load">, Result<"scene.load">>,
] as never;
