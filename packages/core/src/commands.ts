import { type AnyComponent, type Entity, entity } from "./component.ts";
import type { Init, World } from "./world.ts";

/**
 * Structural changes a System records; they apply at the next Sync Point.
 * `spawn` returns a temporary (negative) Entity that the same Commands may use as a target or
 * in `entity` fields; replay swaps it for the real Entity.
 */
export interface Commands {
  spawn<const T extends readonly AnyComponent[]>(
    ...components: { [K in keyof T]: Init<T[K]> }
  ): Entity;
  insert<C extends AnyComponent>(e: Entity, ...init: Init<C>): void;
  remove(e: Entity, c: AnyComponent): void;
  /** Despawns its descendants too. */
  despawn(e: Entity): void;
}

/** Commands in record order, which a Sync Point replays onto the World. */
export interface CommandBuffer extends Commands {
  /** Applies and forgets every record; a record whose target is no longer alive is skipped. */
  replay(world: World): void;
}

type Pair = [AnyComponent, unknown?];
/** The World as replay calls it, without the typed Component values. */
interface Target {
  spawn(...inits: Pair[]): Entity;
  insert(e: Entity, ...init: Pair): void;
  remove(e: Entity, c: AnyComponent): void;
  despawn(e: Entity): void;
  alive(e: Entity): boolean;
}
type Op = (world: Target, real: (e: Entity) => Entity) => void;

/** The buffer's own copy of a value, so later changes by the caller do not leak in. */
const own = ([c, value]: Pair): Pair =>
  c.object || value === undefined ? [c, value] : [c, { ...value }];

/** Makes temporary Entities in the copy's `entity` fields real. */
function resolve([c, value]: Pair, real: (e: Entity) => Entity): Pair {
  if (c.object || value === undefined) return [c, value];
  const fields = value as Record<string, unknown>;
  for (const [name, field] of Object.entries(c.fields)) {
    // shortcut: only plain `entity` fields are resolved, not arrays of them; resolve those when a Component needs it.
    if (field === entity && typeof fields[name] === "number") fields[name] = real(fields[name]);
  }
  return [c, value];
}

// shortcut: records are closures on the App Thread; Task Pool Systems need a binary stream of schema bytes.
export function createCommandBuffer(): CommandBuffer {
  let records: Op[] = [];
  let spawned = 0;
  /** Real Entities by temporary Entity, filled during replay. */
  const reals: Entity[] = [];
  /** Runs `op` on `e` made real, unless that Entity is gone by then. */
  const onTarget = (e: Entity, op: (world: Target, target: Entity) => void): void => {
    records.push((world, real) => {
      const target = real(e);
      if (world.alive(target)) op(world, target);
    });
  };

  const buffer = {
    spawn(...inits: Pair[]) {
      const temp = -++spawned;
      const copies = inits.map(own);
      records.push((world, real) => {
        reals[-temp - 1] = world.spawn(...copies.map((init) => resolve(init, real)));
      });
      return temp;
    },
    insert(e: Entity, ...init: Pair) {
      const copy = own(init);
      records.push((world, real) => {
        const target = real(e);
        if (world.alive(target)) world.insert(target, ...resolve(copy, real));
      });
    },
    remove(e: Entity, c: AnyComponent) {
      onTarget(e, (world, target) => world.remove(target, c));
    },
    despawn(e: Entity) {
      onTarget(e, (world, target) => world.despawn(target));
    },
    replay(world: World) {
      const pending = records;
      records = [];
      spawned = 0;
      const real = (e: Entity): Entity => {
        if (e >= 0) return e;
        const found = reals[-e - 1];
        if (found === undefined) {
          throw new Error(`Entity ${e} is not a temporary Entity spawned by these Commands.`);
        }
        return found;
      };
      for (const record of pending) record(world as unknown as Target, real);
      reals.length = 0;
    },
  };
  return buffer as unknown as CommandBuffer;
}
