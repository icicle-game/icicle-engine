import type {
  AnyComponent,
  Component,
  ComponentValue,
  Entity,
  ObjectComponent,
} from "./component.ts";
import type { ArchetypeData, Chunk, ChunkData, Column, WorldData } from "./world.ts";

/** How a Query term reaches its Component; `opt` reads it when present and does not narrow the match. */
export type TermAccess = "read" | "write" | "opt";

export interface Term<C extends AnyComponent = AnyComponent, A extends TermAccess = TermAccess> {
  readonly component: C;
  readonly access: A;
}

export const read = <C extends AnyComponent>(component: C): Term<C, "read"> => ({
  component,
  access: "read",
});
export const write = <C extends AnyComponent>(component: C): Term<C, "write"> => ({
  component,
  access: "write",
});
export const opt = <C extends AnyComponent>(component: C): Term<C, "opt"> => ({
  component,
  access: "opt",
});

type Value<C> = C extends Component
  ? ComponentValue<C>
  : C extends ObjectComponent<infer T>
    ? T
    : never;

/** What a term gives for one row. */
export type TermValue<T> =
  T extends Term<infer C, infer A>
    ? A extends "write"
      ? Value<C>
      : A extends "read"
        ? Readonly<Value<C>>
        : Readonly<Value<C>> | undefined
    : never;

export type TermValues<T extends readonly Term[]> = { [K in keyof T]: TermValue<T[K]> };

export interface Filters {
  /** Components a matched Entity must have, without reading them. */
  readonly with?: readonly AnyComponent[];
  /** Components a matched Entity must not have. */
  readonly without?: readonly AnyComponent[];
}

/** A Query as a System parameter: what it reads and writes, before it is bound to a World. */
export interface QuerySpec<T extends readonly Term[] = readonly Term[]> {
  readonly terms: T;
  readonly filters: Filters;
}

export function query<const T extends readonly Term[]>(
  terms: T,
  filters: Filters = {},
): QuerySpec<T> {
  return { terms, filters };
}

/** A Query bound to a World. */
export interface Query<T extends readonly Term[] = readonly Term[]> {
  /** Calls `fn` once per matched row; the values it gets are only valid during that call. */
  forEach(fn: (...row: [...TermValues<T>, Entity]) => void): void;
  /** The matched Chunks, for hot paths that walk raw columns. */
  chunks(): Iterable<Chunk>;
  /** One Entity's values, valid until the World's structure changes; undefined if the Query does not match it. */
  get(e: Entity): TermValues<T> | undefined;
}

const noColumn = undefined as unknown as Column;

/** A class whose instances read, and when writable write, one row of a Component's column. */
function cursorClass(c: Component, writable: boolean) {
  class Cursor {
    column = noColumn;
    base = 0;
  }
  for (const [name, field] of Object.entries(c.fields)) {
    const at = (c.layout.offsets[name] as number) / 4;
    Object.defineProperty(Cursor.prototype, name, {
      get(this: Cursor) {
        return field.read(this.column, this.base + at);
      },
      ...(writable && {
        set(this: Cursor, value: unknown) {
          field.write(this.column, this.base + at, value);
        },
      }),
    });
  }
  return Cursor;
}

/** Gives a term's value for one row; `fresh` asks for a value no other row will reuse. */
type Reader = (chunk: ChunkData, slot: number, row: number, fresh: boolean) => unknown;

function readerOf({ component: c, access }: Term): Reader {
  if (c.object) return (chunk, slot, row) => (chunk.held[slot] as unknown[])[row];
  const Cursor = cursorClass(c, access === "write");
  const shared = new Cursor();
  return (chunk, slot, row, fresh) => {
    const cursor = fresh ? new Cursor() : shared;
    cursor.column = chunk.columns[slot] as Column;
    cursor.base = row * (cursor.column?.stride ?? 0);
    return cursor;
  };
}

export function bindQuery<T extends readonly Term[]>(
  world: WorldData,
  { terms, filters }: QuerySpec<T>,
): Query<T> {
  const required = [
    ...terms.filter((t) => t.access !== "opt").map((t) => t.component),
    ...(filters.with ?? []),
  ];
  const excluded = filters.without ?? [];
  const matched = new Set<ArchetypeData>();
  let scanned = 0;
  const archetypes = (): ReadonlySet<ArchetypeData> => {
    // Archetypes are only ever appended, so only new ones need matching.
    for (; scanned < world.archetypes.length; scanned++) {
      const archetype = world.archetypes[scanned] as ArchetypeData;
      if (required.every((c) => archetype.has(c)) && !excluded.some((c) => archetype.has(c))) {
        matched.add(archetype);
      }
    }
    return matched;
  };
  const readers = terms.map(readerOf);
  const slotsOf = (archetype: ArchetypeData) => terms.map((t) => archetype.slots.get(t.component));
  /** Fills `out` with the terms' values for one row. */
  const values = (
    out: unknown[],
    chunk: ChunkData,
    slots: readonly (number | undefined)[],
    row: number,
    fresh: boolean,
  ): unknown[] => {
    for (let i = 0; i < readers.length; i++) {
      const slot = slots[i];
      out[i] = slot === undefined ? undefined : (readers[i] as Reader)(chunk, slot, row, fresh);
    }
    return out;
  };

  function* chunks(): Generator<[ChunkData, (number | undefined)[]]> {
    for (const archetype of archetypes()) {
      const slots = slotsOf(archetype);
      for (const chunk of archetype.chunks) yield [chunk, slots];
    }
  }

  const args: unknown[] = [];
  return {
    *chunks() {
      for (const [chunk] of chunks()) yield chunk;
    },
    forEach(fn) {
      for (const [chunk, slots] of chunks()) {
        for (let row = 0; row < chunk.length; row++) {
          values(args, chunk, slots, row, false)[terms.length] = chunk.entities[row];
          (fn as (...row: unknown[]) => void)(...args);
        }
      }
    },
    get(e) {
      if (!world.alive(e)) return undefined;
      const [archetype, chunk, row] = world.locate(e);
      if (!archetypes().has(archetype)) return undefined;
      return values([], chunk, slotsOf(archetype), row, true) as TermValues<T>;
    },
  };
}
