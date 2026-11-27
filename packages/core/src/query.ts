import type { Optional } from "@icicle-engine/types";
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

/** What a term gives for one row; array-valued fields read as copies, so assign the whole array to write. */
export type TermValue<T> =
  T extends Term<infer C, infer A>
    ? A extends "write"
      ? Value<C>
      : A extends "read"
        ? Readonly<Value<C>>
        : Optional<Readonly<Value<C>>>
    : never;

export type TermValues<T extends readonly Term[]> = { [K in keyof T]: TermValue<T[K]> };

export interface Filters {
  /** Components a matched Entity must have, without reading them. */
  readonly with?: readonly AnyComponent[];
  /** Components a matched Entity must not have. */
  readonly without?: readonly AnyComponent[];
  /**
   * Components a matched Entity must have, in a Chunk whose column for each of them was
   * reached with write access since the Query's previous run; the whole Chunk matches. A System's
   * Queries run whenever the System does, used or not.
   */
  readonly changed?: readonly AnyComponent[];
}

/** A Query as a System parameter: what it reads and writes, before it is bound to a World. */
export interface QuerySpec<T extends readonly Term[] = readonly Term[]> {
  readonly terms: T;
  readonly filters: Filters;
}

/** A Query that slices its System across Task Pool Workers; its key name becomes `System.parallel`. */
export interface ParallelQuerySpec<T extends readonly Term[] = readonly Term[]>
  extends QuerySpec<T> {
  readonly parallel: true;
  readonly slicePartitions?: Optional<number>;
}

export interface ParallelQueryOptions extends Filters {
  /** Split each Chunk into up to this many row ranges, 1 by default. Its terms must be POD. */
  readonly slicePartitions?: Optional<number>;
}

export function query<const T extends readonly Term[]>(
  terms: T,
  filters: Filters = {},
): QuerySpec<T> {
  return { terms, filters };
}

export function parallelQuery<const T extends readonly Term[]>(
  terms: T,
  options: ParallelQueryOptions = {},
): ParallelQuerySpec<T> {
  const { slicePartitions, ...filters } = options;
  return {
    terms,
    filters,
    parallel: true,
    ...(slicePartitions !== undefined && { slicePartitions }),
  };
}

/** A Query's matched row location, filled in place by `Query.locate`. */
export interface RowLocation {
  chunk: Optional<Chunk>;
  row: number;
}

/** A Query bound to a World. */
export interface Query<T extends readonly Term[] = readonly Term[]> {
  /** Calls `fn` once per matched row; the values it gets are only valid during that call. */
  forEach(fn: (...row: [...TermValues<T>, Entity]) => void): void;
  /** Matched Chunks or their sliced row ranges. Only columns of `write` terms count as changed. */
  chunks(): Iterable<Chunk>;
  /**
   * Calls `fn` once per matched Chunk with its active row range `[from, to)`, without allocating
   * generators or sliced views. Only columns of `write` terms count as changed.
   */
  forEachChunk(fn: (chunk: Chunk, from: number, to: number) => void): void;
  /** One Entity's values, valid until the World's structure changes; undefined if the Query does not match it. */
  get(e: Entity): Optional<TermValues<T>>;
  /** Whether the Query matches `e`, including its `changed` filter and Slice limit. */
  has(e: Entity): boolean;
  /**
   * Locates a matched Entity into `out` and stamps `write` column change ticks without allocating.
   * Leaves `out` untouched and returns false when the Query does not match `e`.
   */
  locate(e: Entity, out: RowLocation): boolean;
  /** Whether at least one live row matches the Query and its `changed` filter. */
  any(): boolean;
}

/** Change ticks older than this, relative to the World tick, count as this old so wrapped comparisons stay right. */
export const MAX_TICK_AGE: number = 2 ** 30;

const noColumn = undefined as unknown as Column;

/** A class whose instances read, and when writable write, one row of a column with this schema. */
export function cursorClass(
  c: Pick<Component, "fields" | "layout">,
  writable: boolean,
): new () => { column: Column; base: number } {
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

/** Slots in one matched Archetype. */
interface Match {
  /** By term; undefined for an `opt` term the Archetype lacks. */
  readonly terms: readonly Optional<number>[];
  readonly changed: readonly number[];
  readonly writes: readonly number[];
}

/** A row range within one Chunk of a matched Archetype. */
export type Slice = readonly [ArchetypeData, ChunkData, from: number, to: number];

/** A bound Query as the Executor drives it. */
export interface QueryData<T extends readonly Term[] = readonly Term[]> extends Query<T> {
  /** Starts a run at the World tick unless one has; `changed` compares against the previous run. */
  begin(): void;
  /** The previous run's tick, as `changed` uses it; undefined in the first run. */
  readonly lastRun: Optional<number>;
  /** Starts a run at the World tick whose previous run was `lastRun`, as another thread's copy decided. */
  resume(lastRun: Optional<number>): void;
  /** Every matched row range in iteration order, `changed` aside. */
  slices(partitions?: number): Slice[];
  /** Limits `forEach`, `chunks`, `forEachChunk`, `get`, `has`, `locate` and `any` to one slice; undefined lifts the limit. */
  only: Optional<Slice>;
}

export function bindQuery<T extends readonly Term[]>(
  world: WorldData,
  { terms, filters }: QuerySpec<T>,
): QueryData<T> {
  const changed = filters.changed ?? [];
  const required = [
    ...terms.filter((t) => t.access !== "opt").map((t) => t.component),
    ...(filters.with ?? []),
    ...changed,
  ];
  const excluded = filters.without ?? [];
  const writes = terms.filter((t) => t.access === "write").map((t) => t.component);
  const matched = new Map<ArchetypeData, Match>();
  let scanned = 0;
  const archetypes = (): ReadonlyMap<ArchetypeData, Match> => {
    // Archetypes are only ever appended, so only new ones need matching.
    for (; scanned < world.archetypes.length; scanned++) {
      const archetype = world.archetypes[scanned] as ArchetypeData;
      const { slots } = archetype;
      if (required.every((c) => slots.has(c)) && !excluded.some((c) => slots.has(c))) {
        matched.set(archetype, {
          terms: terms.map((t) => slots.get(t.component)),
          changed: changed.map((c) => slots.get(c) as number),
          writes: writes.map((c) => slots.get(c) as number),
        });
      }
    }
    return matched;
  };

  // A run is everything done at one World tick; `changed` compares against the previous run's.
  // Ticks are u32 that wrap, so they compare by signed distance; the first run sees every Chunk as changed.
  let tick: Optional<number>;
  let lastRun: Optional<number>;
  const begin = (): void => {
    if (world.tick === tick) return;
    lastRun = tick;
    tick = world.tick;
    // A run older than this would compare wrongly once the tick wraps; treat it as this old.
    if (lastRun !== undefined && (tick - lastRun) >>> 0 > MAX_TICK_AGE) {
      lastRun = (tick - MAX_TICK_AGE) >>> 0;
    }
  };
  /** Whether the Chunk passes `changed`, without stamping `writes`. */
  const passesChanged = (chunk: ChunkData, match: Match): boolean => {
    for (const slot of match.changed) {
      if (lastRun !== undefined && (((chunk.ticks[slot] as number) - lastRun) | 0) <= 0)
        return false;
    }
    return true;
  };
  /** Whether the Chunk passes `changed`; if so, marks its written columns as changed now. */
  const reach = (chunk: ChunkData, match: Match): boolean => {
    if (!passesChanged(chunk, match)) return false;
    for (const slot of match.writes) chunk.ticks[slot] = tick as number;
    return true;
  };

  const readers = terms.map(readerOf);
  /** Fills `out` with the terms' values for one row. */
  const values = (
    out: unknown[],
    chunk: ChunkData,
    match: Match,
    row: number,
    fresh: boolean,
  ): unknown[] => {
    for (let i = 0; i < readers.length; i++) {
      const slot = match.terms[i];
      out[i] = slot === undefined ? undefined : (readers[i] as Reader)(chunk, slot, row, fresh);
    }
    return out;
  };

  const sliceChunk = (chunk: ChunkData, from: number, to: number): Chunk =>
    from === 0 && to === chunk.length
      ? chunk
      : {
          length: to - from,
          entities: chunk.entities.subarray(from, to),
          column(c) {
            const column = chunk.column(c);
            if (!column) return undefined;
            const start = from * column.stride;
            const end = to * column.stride;
            return {
              ...column,
              f32: column.f32.subarray(start, end),
              u32: column.u32.subarray(start, end),
              i32: column.i32.subarray(start, end),
            };
          },
          objects: () => undefined,
        };

  const visitMatched = (
    fn: (chunk: ChunkData, match: Match, from: number, to: number) => void,
  ): void => {
    begin();
    if (q.only) {
      const [archetype, chunk, from, to] = q.only;
      const match = archetypes().get(archetype);
      if (match && reach(chunk, match)) fn(chunk, match, from, to);
      return;
    }
    for (const [archetype, match] of archetypes()) {
      for (const chunk of archetype.chunks) {
        if (reach(chunk, match)) fn(chunk, match, 0, chunk.length);
      }
    }
  };

  let foundChunk: Optional<ChunkData>;
  let foundMatch: Optional<Match>;
  let foundRow = 0;

  /** Locates a matched Entity without allocating; callers clear `foundChunk`/`foundMatch` after reading. */
  const find = (e: Entity): boolean => {
    if (!world.alive(e)) return false;
    begin();
    const [archetype, chunk, row] = world.locate(e);
    if (q.only && (q.only[1] !== chunk || row < q.only[2] || row >= q.only[3])) return false;
    const match = archetypes().get(archetype);
    if (!match || !reach(chunk, match)) return false;
    foundChunk = chunk;
    foundMatch = match;
    foundRow = row;
    return true;
  };

  const args: unknown[] = [];
  const q: QueryData<T> = {
    begin,
    get lastRun() {
      return lastRun;
    },
    resume(previous) {
      tick = world.tick;
      lastRun = previous;
    },
    slices(partitions = 1) {
      const slices: Slice[] = [];
      const matches = archetypes();
      let parts = 1;
      if (partitions > 1) {
        for (const archetype of matches.keys()) {
          const first = archetype.chunks[0];
          if (!first) continue;
          parts = Math.min(partitions, first.entities.length);
          break;
        }
      }
      // Traverse the Chunks between ranges, spreading a Chunk's rows across Task Pool tasks.
      for (let part = 0; part < parts; part++) {
        for (const archetype of matches.keys()) {
          for (const chunk of archetype.chunks) {
            const from = Math.floor((part * chunk.length) / parts);
            const to = Math.floor(((part + 1) * chunk.length) / parts);
            if (to > from || parts === 1) slices.push([archetype, chunk, from, to]);
          }
        }
      }
      return slices;
    },
    only: undefined,
    *chunks() {
      begin();
      if (q.only) {
        const [archetype, chunk, from, to] = q.only;
        const match = archetypes().get(archetype);
        if (match && reach(chunk, match)) yield sliceChunk(chunk, from, to);
        return;
      }
      for (const [archetype, match] of archetypes()) {
        for (const chunk of archetype.chunks) {
          if (reach(chunk, match)) yield chunk;
        }
      }
    },
    forEachChunk(fn) {
      visitMatched((chunk, _match, from, to) => fn(chunk, from, to));
    },
    forEach(fn) {
      visitMatched((chunk, match, from, to) => {
        for (let row = from; row < to; row++) {
          values(args, chunk, match, row, false)[terms.length] = chunk.entities[row];
          (fn as (...row: unknown[]) => void)(...args);
        }
      });
    },
    get(e) {
      if (!find(e)) return undefined;
      const chunk = foundChunk as ChunkData;
      const match = foundMatch as Match;
      foundChunk = undefined;
      foundMatch = undefined;
      return values([], chunk, match, foundRow, true) as TermValues<T>;
    },
    has(e) {
      if (!find(e)) return false;
      foundChunk = undefined;
      foundMatch = undefined;
      return true;
    },
    locate(e, out) {
      if (!find(e)) return false;
      out.chunk = foundChunk;
      out.row = foundRow;
      foundChunk = undefined;
      foundMatch = undefined;
      return true;
    },
    any() {
      begin();
      if (q.only) {
        const [archetype, chunk, from, to] = q.only;
        if (to <= from) return false;
        const match = archetypes().get(archetype);
        return match !== undefined && passesChanged(chunk, match);
      }
      for (const [archetype, match] of archetypes()) {
        for (const chunk of archetype.chunks) {
          if (chunk.length > 0 && passesChanged(chunk, match)) return true;
        }
      }
      return false;
    },
  };
  return q;
}
