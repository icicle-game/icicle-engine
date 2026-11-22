import {
  type AnyComponent,
  ComponentKind,
  type Entity,
  entity,
  type Field,
  type Fields,
  type Layout,
} from "./component.ts";
import { createHasher } from "./hash.ts";
import type { Registry } from "./registry.ts";
import { type AnyResource, ResourceKind } from "./resource.ts";
import type { World, WorldData } from "./world.ts";

/** Never alive: an index this high is never allocated. */
const NO_ENTITY = Number.MAX_SAFE_INTEGER;

/** Applies `leaf` to every scalar of a field's value. */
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
  for (const archetype of world.archetypes) {
    for (const chunk of archetype.chunks) all.push(...chunk.entities.subarray(0, chunk.length));
  }
  return all.sort((a, b) => a - b);
}

/** The words of a POD value with every Entity mapped through `rank`. */
function podBytes(
  fields: Fields,
  layout: Layout,
  value: unknown,
  rank: (e: Entity) => number,
): Uint8Array {
  const buffer = new ArrayBuffer(layout.size);
  const words = {
    f32: new Float32Array(buffer),
    u32: new Uint32Array(buffer),
    i32: new Int32Array(buffer),
  };
  for (const [name, field] of Object.entries(fields)) {
    const v = mapLeaves(field, (value as Record<string, unknown>)[name], (f, x) =>
      f === entity ? rank(x as Entity) : x,
    );
    field.write(words, (layout.offsets[name] as number) / 4, v);
  }
  return new Uint8Array(buffer);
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
