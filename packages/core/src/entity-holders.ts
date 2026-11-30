import type { Optional } from "@icicle-engine/types";
import { type AnyComponent, type Entity, type Field, isEntity } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { type AnyResource, ResourceKind } from "./resource.ts";
import { mapLeaves, NO_ENTITY, refersToEntities, restorable } from "./value-codec.ts";
import type { ArchetypeData, ChunkData, WorldData } from "./world.ts";

/** A Component of `entity`, or a Resource, whose `fields` hold an Entity. */
export interface EntityHolder {
  readonly entity: Optional<Entity>;
  readonly of: AnyComponent | AnyResource;
  readonly value: Record<string, unknown>;
  readonly fields: readonly string[];
}

/** Finds what points at an Entity through the fields an op can restore; ChildOf is the Hierarchy's. */
export interface EntityHolders {
  /** Has to see each value written since the first `holding`. */
  wrote(entity: Optional<Entity>, of: AnyComponent | AnyResource, value: unknown): void;
  /** The holders of these Entities, as they are now. */
  holding(entities: ReadonlySet<Entity>): EntityHolder[];
}

type Place = readonly [Optional<Entity>, AnyComponent | AnyResource];
/** By the Entity held; places that held it once may no longer. */
type Places = Map<Entity, Place[]>;

const pointing = new WeakMap<AnyComponent | AnyResource, [string, Field<unknown>][]>();
function pointingFields(x: AnyComponent | AnyResource): [string, Field<unknown>][] {
  let found = pointing.get(x);
  if (!found) {
    const state = "state" in x ? x.state : restorable(x) && x !== ChildOf;
    found =
      x.object || !state ? [] : Object.entries(x.fields).filter(([, f]) => refersToEntities(f));
    pointing.set(x, found);
  }
  return found;
}

function entitiesIn(field: Field<unknown>, value: unknown): Entity[] {
  const found: Entity[] = [];
  mapLeaves(field, value, (f, leaf) => isEntity(f) && found.push(leaf as Entity));
  return found;
}

function note(places: Places, place: Place, value: unknown): void {
  for (const [name, field] of pointingFields(place[1])) {
    for (const e of entitiesIn(field, (value as Record<string, unknown>)[name])) {
      if (e === NO_ENTITY) continue;
      const known = places.get(e);
      if (known) known.push(place);
      else places.set(e, [place]);
    }
  }
}

/** What a Chunk held at change tick `tick`, when its columns had the change ticks `ticks`. */
interface Look {
  readonly tick: number;
  readonly ticks: Uint32Array;
  readonly places: Places;
}
const looks = new WeakMap<ChunkData, Look>();

/** The places in the Chunks of an Archetype; reads only those written since they were last read. */
function placesIn(w: WorldData, { components, chunks }: ArchetypeData): Places[] {
  const slots = [...components.keys()].filter(
    (slot) => pointingFields(components[slot] as AnyComponent).length > 0,
  );
  if (slots.length === 0) return [];
  return chunks.map((chunk) => {
    const look = looks.get(chunk);
    // A write at the very tick of the look may have come after it.
    const unwritten = (slot: number) =>
      look?.ticks[slot] === chunk.ticks[slot] && chunk.ticks[slot] !== look?.tick;
    if (look && slots.every(unwritten)) return look.places;
    const places: Places = new Map();
    for (let row = 0; row < chunk.length; row++) {
      const e = chunk.entities[row] as Entity;
      for (const slot of slots) {
        const c = components[slot] as AnyComponent;
        note(places, [e, c], w.get(e, c as never));
      }
    }
    looks.set(chunk, { tick: w.tick, ticks: chunk.ticks.slice(), places });
    return places;
  });
}

/** For one batch of writes; looks at the World at the first `holding`. */
export function createEntityHolders(w: WorldData): EntityHolders {
  /** What was there at the first `holding`, then what was written since. */
  let known: Optional<Places[]>;
  const written: Places = new Map();
  return {
    wrote(entity, x, value) {
      if (known) note(written, [entity, x], value);
    },
    holding(entities) {
      if (!known) {
        const resources: Places = new Map();
        for (const { value: r } of w.registry.entries(ResourceKind)) {
          if (pointingFields(r).length > 0) note(resources, [undefined, r], w.resource(r as never));
        }
        known = [resources, ...w.archetypes.flatMap((a) => placesIn(w, a)), written];
      }
      const places = known;
      const found: EntityHolder[] = [];
      const seen = new Map<Optional<Entity>, Set<AnyComponent | AnyResource>>();
      for (const [entity, x] of [...entities].flatMap((e) =>
        places.flatMap((p) => p.get(e) ?? []),
      )) {
        const of = seen.get(entity) ?? new Set();
        seen.set(entity, of);
        if (of.has(x)) continue;
        of.add(x);
        if (entity !== undefined && !(w.alive(entity) && w.locate(entity)[0].has(x as never))) {
          continue;
        }
        const value = entity === undefined ? w.resource(x as never) : w.get(entity, x as never);
        const fields = pointingFields(x)
          .filter(([name, field]) =>
            entitiesIn(field, (value as Record<string, unknown>)[name]).some((e) =>
              entities.has(e),
            ),
          )
          .map(([name]) => name);
        if (fields.length > 0) found.push({ entity, of: x, value: value as never, fields });
      }
      return found;
    },
  };
}
