import { type AnyComponent, type Entity, isEntity } from "./component.ts";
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

/** A Component and its value, as Commands record it. */
export type Pair = readonly [AnyComponent, unknown?];

/** One recorded command; its Entities may be temporary. */
export type CommandRecord =
  | readonly ["spawn", readonly Pair[]]
  | readonly ["insert", Entity, Pair]
  | readonly ["remove", Entity, AnyComponent]
  | readonly ["despawn", Entity];

/** Commands in record order, which a Sync Point replays onto the World. */
export interface CommandBuffer extends Commands {
  /** Recorded and not yet replayed, in record order. */
  readonly records: readonly CommandRecord[];
  /** Applies and forgets every record; a record whose target is no longer alive is skipped. */
  replay(world: World): void;
}

/** The World as replay calls it, without the typed Component values. */
interface Target {
  spawn(...inits: Pair[]): Entity;
  insert(e: Entity, ...init: Pair): void;
  remove(e: Entity, c: AnyComponent): void;
  despawn(e: Entity): void;
  alive(e: Entity): boolean;
}

/** The buffer's own copy of a value, so later changes by the caller do not leak in. */
const own = ([c, value]: Pair): Pair =>
  c.object || value === undefined ? [c, value] : [c, { ...value }];

/** The names of each Component's `entity` fields. */
const entityFields = new WeakMap<AnyComponent, readonly string[]>();
function entityFieldsOf(c: AnyComponent): readonly string[] {
  let found = entityFields.get(c);
  if (!found) {
    // shortcut: only plain `entity` fields are resolved, not arrays of them; resolve those when a Component needs it.
    found = Object.entries(c.object ? {} : c.fields).flatMap(([name, field]) =>
      isEntity(field) ? [name] : [],
    );
    entityFields.set(c, found);
  }
  return found;
}

/** Makes temporary Entities in the copy's `entity` fields real. */
function resolve([c, value]: Pair, real: (e: Entity) => Entity): void {
  if (value === undefined) return;
  const fields = value as Record<string, unknown>;
  for (const name of entityFieldsOf(c)) {
    if (typeof fields[name] === "number") fields[name] = real(fields[name]);
  }
}

/** Empty, or holding records that another buffer recorded and no one else uses. */
export function createCommandBuffer(recorded: CommandRecord[] = []): CommandBuffer {
  let records = recorded;
  let spawned = 0;
  const buffer = {
    get records() {
      return records;
    },
    spawn(...inits: Pair[]) {
      records.push(["spawn", inits.map(own)]);
      return -++spawned;
    },
    insert(e: Entity, ...init: Pair) {
      records.push(["insert", e, own(init)]);
    },
    remove(e: Entity, c: AnyComponent) {
      records.push(["remove", e, c]);
    },
    despawn(e: Entity) {
      records.push(["despawn", e]);
    },
    replay(world: World) {
      const pending = records;
      records = [];
      spawned = 0;
      const target = world as unknown as Target;
      /** Real Entities by temporary Entity. */
      const reals: Entity[] = [];
      const real = (e: Entity): Entity => {
        if (e >= 0) return e;
        const found = reals[-e - 1];
        if (found === undefined) {
          throw new Error(`Entity ${e} is not a temporary Entity spawned by these Commands.`);
        }
        return found;
      };
      for (const record of pending) {
        if (record[0] === "spawn") {
          for (const init of record[1]) resolve(init, real);
          reals.push(target.spawn(...record[1]));
          continue;
        }
        const e = real(record[1]);
        if (!target.alive(e)) continue;
        if (record[0] === "insert") {
          resolve(record[2], real);
          target.insert(e, ...record[2]);
        } else if (record[0] === "remove") target.remove(e, record[2]);
        else target.despawn(e);
      }
    },
  };
  return buffer as unknown as CommandBuffer;
}
