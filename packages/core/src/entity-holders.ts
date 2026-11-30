import type { Optional } from "@icicle-engine/types";
import { type AnyComponent, type Entity, type Field, isEntity } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { type AnyResource, ResourceKind } from "./resource.ts";
import { mapLeaves, refersToEntities, restorable } from "./value-codec.ts";
import type { WorldData } from "./world.ts";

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

/** Scans the World once, at the first `holding`. */
export function createEntityHolders(w: WorldData): EntityHolders {
  type Place = readonly [Optional<Entity>, AnyComponent | AnyResource];
  /** By Entity; places that held it once may no longer. */
  let places: Optional<Map<Entity, Place[]>>;
  const pointing = new Map<AnyComponent | AnyResource, [string, Field<unknown>][]>();
  const pointingFields = (x: AnyComponent | AnyResource): [string, Field<unknown>][] => {
    let found = pointing.get(x);
    if (!found) {
      const state = "state" in x ? x.state : restorable(x) && x !== ChildOf;
      found =
        x.object || !state ? [] : Object.entries(x.fields).filter(([, f]) => refersToEntities(f));
      pointing.set(x, found);
    }
    return found;
  };
  const entitiesIn = (field: Field<unknown>, value: unknown): Entity[] => {
    const found: Entity[] = [];
    mapLeaves(field, value, (f, leaf) => isEntity(f) && found.push(leaf as Entity));
    return found;
  };
  const wrote: EntityHolders["wrote"] = (entity, x, value) => {
    if (!places) return;
    for (const [name, field] of pointingFields(x)) {
      for (const e of entitiesIn(field, (value as Record<string, unknown>)[name])) {
        if (!w.alive(e)) continue;
        const known = places.get(e);
        if (known) known.push([entity, x]);
        else places.set(e, [[entity, x]]);
      }
    }
  };
  return {
    wrote,
    holding(entities) {
      if (!places) {
        places = new Map();
        for (const { value: r } of w.registry.entries(ResourceKind)) {
          if (pointingFields(r).length > 0) wrote(undefined, r, w.resource(r as never));
        }
        for (const archetype of w.archetypes) {
          const components = archetype.components.filter((c) => pointingFields(c).length > 0);
          if (components.length === 0) continue;
          for (const chunk of archetype.chunks) {
            for (let row = 0; row < chunk.length; row++) {
              const e = chunk.entities[row] as Entity;
              for (const c of components) wrote(e, c, w.get(e, c as never));
            }
          }
        }
      }
      const found: EntityHolder[] = [];
      const seen = new Map<Optional<Entity>, Set<AnyComponent | AnyResource>>();
      for (const [entity, x] of [...entities].flatMap((e) => places?.get(e) ?? [])) {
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
