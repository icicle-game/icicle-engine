import type { AppSession } from "../app-session.ts";
import type { EntityIndex } from "../selection/entities.ts";
import { entityNumber } from "../selection/ids.ts";

/**
 * A set of Hierarchy rows by key. A Scene Id stands for its Entity in every App; the number of an
 * Entity without one holds in the shown App alone, until that App is replaced.
 */
export interface RowSet {
  has(key: string): boolean;
  /** Puts the row in the set or takes it out; whether that changed the set. */
  set(key: string, on: boolean): boolean;
  /** The Scene Ids in the set, which outlive the Play App. */
  readonly sceneIds: readonly string[];
  /** The keys in the set that may name an Entity of the shown App. */
  readonly keys: readonly string[];
  /** Keeps the shown App's Entities in the set under their keys in `to`; whether any changed. */
  follow(from: EntityIndex, to: EntityIndex): boolean;
  clear(): void;
}

/** An empty row set over `main` and the Play App `game`, of which `world` is the shown one. */
export function createRowSet(main: AppSession, game: AppSession, world: () => AppSession): RowSet {
  const named = new Set<string>();
  /** The keys that hold in one App alone. */
  const owned = new Map([main, game].map((app) => [app, new Set<string>()]));
  for (const [app, own] of owned) app.onReplaced(() => own.clear());
  const ownKeys = () => owned.get(world()) as Set<string>;

  const rows: RowSet = {
    has: (key) => named.has(key) || ownKeys().has(key),
    set(key, on) {
      if (rows.has(key) === on) return false;
      if (on) (entityNumber(key) === undefined ? named : ownKeys()).add(key);
      else {
        named.delete(key);
        ownKeys().delete(key);
      }
      return true;
    },
    get sceneIds() {
      return [...named];
    },
    get keys() {
      return [...named, ...ownKeys()];
    },
    follow(from, to) {
      const moved = rows.keys.flatMap((key) => {
        const entity = from.entityOf(key);
        const next = entity === undefined ? key : to.idOf(entity);
        return next === key || to.entityOf(next) !== entity ? [] : [{ key, next }];
      });
      const inMain = world() === main;
      // An Entity renamed in the Play App still has its name in main, and not the new one.
      for (const { key } of moved) {
        if (inMain) rows.set(key, false);
        else ownKeys().delete(key);
      }
      for (const { next } of moved) {
        if (inMain) rows.set(next, true);
        else ownKeys().add(next);
      }
      return moved.length > 0;
    },
    clear() {
      named.clear();
      for (const own of owned.values()) own.clear();
    },
  };
  return rows;
}
