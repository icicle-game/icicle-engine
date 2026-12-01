import type { Optional } from "@icicle-engine/types";
import type {
  AnyComponent,
  Component,
  ComponentValue,
  Entity,
  ObjectComponent,
  Words,
} from "./component.ts";
import type { ArchetypeData, Chunk, ChunkData, Column, Stamps, WorldData } from "./world.ts";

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
  /**
   * Split each Chunk into up to this many row ranges, fewer when the Chunks are many; 1 by default.
   * Its terms must be POD. A few Entities that take far longer than the rest are usually neighbors
   * in one range: give them a Tag, so that they have an Archetype and Slices of their own.
   */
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

/**
 * One row's words of one Component, decoded into a copy of its own: what a field holds is as laid
 * out in WGSL, an enum as its index, an Entity as two u32. The only way past the cursors, for all but
 * Transform propagation, to a Component that has field defaults, as columns hold those encoded.
 */
export interface RowWords<C extends Component = Component> extends Words {
  /** Word offset of each field. */
  readonly at: { readonly [K in keyof C["fields"]]: number };
  /**
   * Copies the row of any Chunk of the same World here, marking nothing as changed; false, and
   * nothing copied, when its Archetype lacks the Component.
   */
  load(chunk: Chunk, row: number): boolean;
  /**
   * Writes every word here to the row, which must have the Component, and marks the Chunk's column
   * as changed now. Throws unless the Query has a `write` term of the Component.
   */
  store(chunk: Chunk, row: number): void;
}

type ComponentOfTerm<T> = T extends Term<infer C> ? Extract<C, Component> : never;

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
  /**
   * The Query's one copy of a row's words of a term's Component, which each `load` overwrites.
   * Throws when the Query has no such term.
   */
  row<C extends ComponentOfTerm<T[number]>>(c: C): RowWords<C>;
}

/** Change ticks older than this, relative to the World tick, count as this old so wrapped comparisons stay right. */
export const MAX_TICK_AGE: number = 2 ** 30;

/** Slices past which splitting Chunks further would cost more than it evens out; the same on every thread. */
const ENOUGH_SLICES = 512;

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

class RowCopy implements RowWords {
  readonly f32: Float32Array;
  readonly u32: Uint32Array;
  readonly i32: Int32Array;
  readonly at: Readonly<Record<string, number>>;
  private readonly mask: Int32Array;
  private chunk: Optional<Chunk>;
  private column: Optional<Column>;
  private ticks: Optional<Uint32Array>;
  private slot = 0;
  private readonly world: WorldData;
  private readonly component: Component;
  private readonly writes: boolean;
  private readonly stamps: Stamps;
  constructor(world: WorldData, c: Component, writes: boolean) {
    this.world = world;
    this.component = c;
    this.writes = writes;
    this.stamps = world.stamps(c);
    const buffer = new ArrayBuffer(c.layout.size);
    this.f32 = new Float32Array(buffer);
    this.u32 = new Uint32Array(buffer);
    this.i32 = new Int32Array(buffer);
    this.mask = new Int32Array(c.layout.size / 4);
    const at: Record<string, number> = {};
    for (const [name, bytes] of Object.entries(c.layout.offsets)) {
      at[name] = bytes / 4;
      this.mask.set(c.fields[name]?.mask ?? [], bytes / 4);
    }
    this.at = at;
  }
  private columnOf(chunk: Chunk): Optional<Column> {
    if (chunk !== this.chunk) {
      this.chunk = chunk;
      this.column = chunk.column(this.component);
      this.ticks = (chunk as StampedChunk).ticks;
      this.slot = (chunk as StampedChunk).slots.get(this.component) ?? 0;
    }
    return this.column;
  }
  load(chunk: Chunk, row: number): boolean {
    const column = this.columnOf(chunk);
    if (!column) return false;
    const { i32, mask } = this;
    const n = mask.length;
    const from = column.i32;
    const base = row * n;
    for (let i = 0; i < n; i++) i32[i] = (from[base + i] as number) ^ (mask[i] as number);
    return true;
  }
  store(chunk: Chunk, row: number): void {
    if (!this.writes) {
      throw new Error(`The Query does not write Component "${this.component.id}".`);
    }
    const column = this.columnOf(chunk) as Column;
    const { i32, mask } = this;
    const n = mask.length;
    const to = column.i32;
    const base = row * n;
    for (let i = 0; i < n; i++) to[base + i] = (i32[i] as number) ^ (mask[i] as number);
    (this.ticks as Uint32Array)[this.slot] = this.world.tick;
    this.stamps.count++;
  }
}

/** Gives a term's value for one row; `fresh` asks for a value no other row will reuse. */
type Reader = (chunk: ChunkData, slot: number, row: number, fresh: boolean) => unknown;

function readerOf({ component: c, access }: Term): Reader {
  if (c.object) return (chunk, slot, row) => (chunk.held[slot] as unknown[])[row];
  const Cursor = cursorClass(c, access === "write");
  const shared = new Cursor();
  return (chunk, slot, row, fresh) => {
    const cursor = fresh ? new Cursor() : shared;
    cursor.column = chunk.columnAt(slot) as Column;
    cursor.base = row * (cursor.column?.stride ?? 0);
    return cursor;
  };
}

type RowVisitor = (...row: unknown[]) => void;

/** Slots in one matched Archetype. */
interface Match {
  readonly archetype: ArchetypeData;
  /** By term; undefined for an `opt` term the Archetype lacks. */
  readonly terms: readonly Optional<number>[];
  readonly changed: readonly number[];
  readonly writes: readonly number[];
}

type StampedChunk = Chunk & Pick<ChunkData, "ticks" | "slots">;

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
  slices(partitions?: number): readonly Slice[];
  /** How many those are, which costs less than to list them. */
  sliceCount(partitions?: number): number;
  /** Those from `from` to `to`, that one excluded. */
  slicesIn(from: number, to: number, partitions?: number): readonly Slice[];
  /** Limits `forEach`, `chunks`, `forEachChunk`, `get`, `has`, `locate` and `any` to one slice; undefined lifts the limit. */
  only: Optional<Slice>;
  readonly world: WorldData;
}

export function bindQuery<T extends readonly Term[]>(
  world: WorldData,
  { terms, filters }: QuerySpec<T>,
): QueryData<T> {
  const { found } = world;
  const changed = filters.changed ?? [];
  const required = [
    ...terms.filter((t) => t.access !== "opt").map((t) => t.component),
    ...(filters.with ?? []),
    ...changed,
  ];
  const excluded = filters.without ?? [];
  const writes = terms.filter((t) => t.access === "write").map((t) => t.component);
  const writeStamps = writes.map(world.stamps);
  const changedStamps = changed.map(world.stamps);
  const matches: Match[] = [];
  /** By Archetype id. */
  const matched: Optional<Match>[] = [];
  /** How each matched Archetype matches, in iteration order. */
  const archetypes = (): readonly Match[] => {
    // Archetypes are only ever appended, so only new ones need matching.
    while (matched.length < world.archetypes.length) {
      const archetype = world.archetypes[matched.length] as ArchetypeData;
      const { slots } = archetype;
      const match = required.every((c) => slots.has(c)) &&
        !excluded.some((c) => slots.has(c)) && {
          archetype,
          terms: terms.map((t) => slots.get(t.component)),
          changed: changed.map((c) => slots.get(c) as number),
          writes: writes.map((c) => slots.get(c) as number),
        };
      matched.push(match || undefined);
      if (match) matches.push(match);
    }
    return matches;
  };
  const matchOf = (archetype: ArchetypeData): Optional<Match> => {
    const { id } = archetype;
    if (id >= matched.length) archetypes();
    return matched[id];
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
    const slots = match.changed;
    if (lastRun === undefined) return true;
    for (let i = 0; i < slots.length; i++) {
      if ((((chunk.ticks[slots[i] as number] as number) - lastRun) | 0) <= 0) return false;
    }
    return true;
  };
  /** Whether the Chunk passes `changed`; if so, marks its written columns as changed now. */
  const reach = (chunk: ChunkData, match: Match): boolean => {
    if (!passesChanged(chunk, match)) return false;
    for (let i = 0; i < writeStamps.length; i++) {
      const slot = match.writes[i] as number;
      // Workers that share its cache line need not write it again.
      if (chunk.ticks[slot] !== tick) chunk.ticks[slot] = tick as number;
      // Even when another thread marked it, as this thread's `any` may have answered before that.
      (writeStamps[i] as Stamps).count++;
    }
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

  const eachRow = (
    fn: RowVisitor,
    chunk: ChunkData,
    match: Match,
    from: number,
    to: number,
  ): void => {
    const { entities } = chunk;
    const args: unknown[] = [];
    for (let row = from; row < to; row++) {
      values(args, chunk, match, row, false);
      const e = entities[row];
      // Passing that few on one by one costs much less than spreading them.
      if (terms.length === 1) fn(args[0], e);
      else if (terms.length === 2) fn(args[0], args[1], e);
      else if (terms.length === 3) fn(args[0], args[1], args[2], e);
      else fn(...args, e);
    }
  };

  const sliceChunk = (chunk: ChunkData, from: number, to: number): StampedChunk =>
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
          ticks: chunk.ticks,
          slots: chunk.slots,
        };

  /** How the Archetype of a matched Entity matches, whose row is then in `found`; undefined for another. */
  const find = (e: Entity): Optional<Match> => {
    if (!world.find(e)) return undefined;
    begin();
    const { chunk, row } = found;
    const { only } = q;
    if (only && (only[1] !== chunk || row < only[2] || row >= only[3])) return undefined;
    const match = matchOf(found.archetype);
    return match && reach(chunk, match) ? match : undefined;
  };

  const scan = (): boolean => {
    for (const match of archetypes()) {
      for (const chunk of match.archetype.chunks) {
        if (chunk.length > 0 && passesChanged(chunk, match)) return true;
      }
    }
    return false;
  };
  /** What `any` answered last, and for what. */
  let answered = { any: false, tick, lastRun, revision: -1, stamps: 0 };

  /** The Slices last asked for, and for what. */
  let sliced = { structure: -1, partitions: 0, slices: [] as readonly Slice[] };

  /** The Slices of the range last asked for, and for what. */
  let ranged = { structure: -1, partitions: 0, from: 0, to: 0, slices: [] as readonly Slice[] };
  /** How many Archetypes that match have Chunks, and how many of those, and for what. */
  let counted = { structure: -1, archetypes: 0, chunks: 0 };
  /** Whether each Slice is a Chunk. */
  const wholeChunks = (partitions: number): boolean => {
    if (counted.structure !== world.structure) {
      counted = { structure: world.structure, archetypes: 0, chunks: 0 };
      for (const { archetype } of archetypes()) {
        const n = archetype.chunkCount;
        if (n > 0) counted.archetypes++;
        counted.chunks += n;
      }
    }
    return partitions === 1 || counted.archetypes >= ENOUGH_SLICES;
  };
  /** The Chunks from `from` to `to` in iteration order, as Slices. */
  const chunksIn = (from: number, to: number): Slice[] => {
    const slices: Slice[] = [];
    let at = 0;
    for (const { archetype } of archetypes()) {
      if (at >= to) break;
      const n = archetype.chunkCount;
      if (at + n > from) {
        const { chunks } = archetype;
        for (let i = Math.max(0, from - at); i < n && at + i < to; i++) {
          const chunk = chunks[i] as ChunkData;
          slices.push([archetype, chunk, 0, chunk.length]);
        }
      }
      at += n;
    }
    return slices;
  };

  const rows = new Map<AnyComponent, RowCopy>();
  const q: QueryData<T> = {
    world,
    begin,
    get lastRun() {
      return lastRun;
    },
    resume(previous) {
      tick = world.tick;
      lastRun = previous;
    },
    slices(partitions = 1) {
      const { structure } = world;
      if (sliced.structure === structure && sliced.partitions === partitions) return sliced.slices;
      if (wholeChunks(partitions)) {
        sliced = { structure, partitions, slices: chunksIn(0, counted.chunks) };
        return sliced.slices;
      }
      const matches = archetypes().flatMap(({ archetype: a }) => (a.chunks.length > 0 ? [a] : []));
      // Each Archetype has its share of the Slices, so one of many Chunks leaves another's few split.
      const parts = matches.map(({ chunks }) =>
        Math.min(
          partitions,
          chunks[0]?.entities.length ?? 1,
          Math.ceil(ENOUGH_SLICES / (matches.length * chunks.length)),
        ),
      );
      // A Chunk's ranges go to different rounds and whole Chunks take turns, as a Task Pool task is a run of Slices.
      const rounds = Array.from({ length: Math.max(1, ...parts) }, (): Slice[] => []);
      let turn = 0;
      matches.forEach((archetype, a) => {
        const n = parts[a] as number;
        for (const chunk of archetype.chunks) {
          const first = n < rounds.length ? turn++ : 0;
          for (let part = 0; part < n; part++) {
            const from = Math.floor((part * chunk.length) / n);
            const to = Math.floor(((part + 1) * chunk.length) / n);
            const round = (first + Math.floor((part * rounds.length) / n)) % rounds.length;
            if (to > from) rounds[round]?.push([archetype, chunk, from, to]);
          }
        }
      });
      sliced = { structure, partitions, slices: rounds.flat() };
      return sliced.slices;
    },
    sliceCount(partitions = 1) {
      return wholeChunks(partitions) ? counted.chunks : q.slices(partitions).length;
    },
    slicesIn(from, to, partitions = 1) {
      const { structure } = world;
      const last = ranged;
      if (
        last.structure === structure &&
        last.partitions === partitions &&
        last.from === from &&
        last.to === to
      ) {
        return last.slices;
      }
      const slices = wholeChunks(partitions)
        ? chunksIn(from, to)
        : q.slices(partitions).slice(from, to);
      ranged = { structure, partitions, from, to, slices };
      return slices;
    },
    only: undefined,
    *chunks() {
      begin();
      if (q.only) {
        const [archetype, chunk, from, to] = q.only;
        const match = matchOf(archetype);
        if (match && reach(chunk, match)) yield sliceChunk(chunk, from, to);
        return;
      }
      for (const match of archetypes()) {
        for (const chunk of match.archetype.chunks) {
          if (reach(chunk, match)) yield chunk;
        }
      }
    },
    forEachChunk(fn) {
      begin();
      const { only } = q;
      if (only) {
        const match = matchOf(only[0]);
        if (match && reach(only[1], match)) fn(only[1], only[2], only[3]);
        return;
      }
      for (const match of archetypes()) {
        for (const chunk of match.archetype.chunks) {
          if (reach(chunk, match)) fn(chunk, 0, chunk.length);
        }
      }
    },
    forEach(fn) {
      begin();
      const { only } = q;
      if (only) {
        const match = matchOf(only[0]);
        if (match && reach(only[1], match))
          eachRow(fn as RowVisitor, only[1], match, only[2], only[3]);
        return;
      }
      for (const match of archetypes()) {
        for (const chunk of match.archetype.chunks) {
          if (reach(chunk, match)) eachRow(fn as RowVisitor, chunk, match, 0, chunk.length);
        }
      }
    },
    get(e) {
      const match = find(e);
      return match && (values([], found.chunk, match, found.row, true) as TermValues<T>);
    },
    has(e) {
      return find(e) !== undefined;
    },
    locate(e, out) {
      if (!find(e)) return false;
      out.chunk = found.chunk;
      out.row = found.row;
      return true;
    },
    row<C extends Component>(c: C) {
      let row = rows.get(c);
      if (!row) {
        const own = terms.filter((t) => t.component === c && !c.object);
        if (own.length === 0) {
          throw new Error(`The Query has no term of Component "${c.id}" to load.`);
        }
        row = new RowCopy(
          world,
          c,
          own.some((t) => t.access === "write"),
        );
        rows.set(c, row);
      }
      return row as RowWords as RowWords<C>;
    },
    any() {
      begin();
      if (q.only) {
        const [archetype, chunk, from, to] = q.only;
        if (to <= from) return false;
        const match = matchOf(archetype);
        return match !== undefined && passesChanged(chunk, match);
      }
      if (archetypes().length === 0) return false;
      let stamps = 0;
      for (const s of changedStamps) stamps += s.count;
      // Within one run, writes turn the answer from false to true; only the structure turns it back.
      if (
        answered.tick === tick &&
        answered.lastRun === lastRun &&
        answered.revision === world.revision &&
        (answered.any || answered.stamps === stamps)
      ) {
        return answered.any;
      }
      answered = { any: scan(), tick, lastRun, revision: world.revision, stamps };
      return answered.any;
    },
  };
  return q;
}
