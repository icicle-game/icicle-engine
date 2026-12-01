import type { Optional } from "@icicle-engine/types";
import {
  type CommandRecord,
  encoderOf,
  type Pair,
  Recorded,
  replayRecord,
  unknownTemporary,
  type WordBuffer,
} from "./commands.ts";
import {
  type AnyComponent,
  type Component,
  ComponentKind,
  type ComponentValue,
  type Entity,
  type Field,
  type ObjectComponent,
  type Words,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import {
  A,
  ARCHETYPE,
  ARCHETYPES,
  CHUNKS,
  createKernels,
  DESPAWN,
  DONE,
  FULL,
  H,
  HAS,
  HEADER,
  HEAP,
  INSERT,
  type Kernels,
  LIST,
  LISTS,
  MARK,
  NEED_FREE,
  NEED_LIST,
  NEED_LOCATION,
  NEED_TRANSITION,
  RECORD,
  SLOW,
  SPAWN,
  TEMPORARIES,
  TEMPORARY,
  THREAD_BYTES,
} from "./kernels.ts";
import { added, createMessageStore, MessageKind, type MessageStore, removed } from "./message.ts";
import { bindQuery, type Query, type QuerySpec, type Term } from "./query.ts";
import { AppBuildError, type BuildIssue, type Registry } from "./registry.ts";
import {
  type AnyResource,
  type ObjectResource,
  type Resource,
  ResourceKind,
  type ResourceValue,
} from "./resource.ts";
import { SceneId } from "./scene-id.ts";

export interface WorldOptions {
  /** Rows per Chunk; a power of two. */
  readonly chunkRows?: number;
  /** Bytes per Page; a Chunk larger than this gets a Page of its own size. */
  readonly pageBytes?: number;
  /** Pages are SharedArrayBuffers, so Task Pool Workers can see them. */
  readonly shared?: boolean;
  /** The Pages are in this memory instead, where native/ecs.cpp reads them. */
  readonly memory?: Optional<WebAssembly.Memory>;
  /** Another thread's World made what is there, whose layouts this one adopts. */
  readonly attached?: boolean;
}

/** One Component's column in a Chunk: views over its words, row 0 first. */
export interface Column extends Words {
  /** Words per row. */
  readonly stride: number;
  /** Word offset of each field within a row. */
  readonly at: Readonly<Record<string, number>>;
}

/** A fixed number of rows of one Archetype; rows below `length` are live. */
export interface Chunk {
  readonly length: number;
  /** The Entity in each row. */
  readonly entities: Float64Array;
  /** Undefined when the Archetype lacks the Component or it is a Tag. */
  column(c: Component): Optional<Column>;
  /** The App Thread array of an Object Component; undefined when the Archetype lacks it. */
  objects<T>(c: ObjectComponent<T>): Optional<T[]>;
}

export interface Archetype {
  /** In registration order. */
  readonly components: readonly AnyComponent[];
  has(c: AnyComponent): boolean;
  /** In allocation order. */
  readonly chunks: readonly Chunk[];
}

/** A Component to add and its value; omitted fields are zero. */
export type Init<C extends AnyComponent = AnyComponent> = C extends Component
  ? readonly [C, Partial<ComponentValue<C>>?]
  : C extends ObjectComponent<infer T>
    ? readonly [C, T?]
    : never;

/** The Scene Ids in a World. */
export interface SceneIds {
  /**
   * The Entity with this Scene Id; of several, as only a System can make, the last in iteration
   * order.
   */
  get(id: string): Optional<Entity>;
  keys(): Iterable<string>;
}

/**
 * Entities and their Components; this API changes structure directly and runs between Steps.
 * Each change writes the Lifecycle Messages of the tracked Components it adds or removes.
 */
export interface World {
  spawn<const T extends readonly AnyComponent[]>(
    ...components: { [K in keyof T]: Init<T[K]> }
  ): Entity;
  /** Adds the Component, or replaces its value if the Entity has it. */
  insert<C extends AnyComponent>(e: Entity, ...init: Init<C>): void;
  /** Does nothing if the Entity lacks the Component. */
  remove(e: Entity, c: AnyComponent): void;
  /** Despawns its descendants too, breadth first. */
  despawn(e: Entity): void;
  /** False once despawned, even after its index is reused; the other methods throw for such an Entity. */
  alive(e: Entity): boolean;
  /** Its children in sibling order; none for an Entity that is not alive. */
  children(e: Entity): readonly Entity[];
  /** Whether a live Entity has at least one child. */
  hasChildren(e: Entity): boolean;
  /** Calls `fn` for each child of `e` in sibling order, doing nothing if it is not alive. */
  forEachChild(e: Entity, fn: (child: Entity) => void): void;
  /** The sibling after a live Entity, among its parent's children or the roots; none for the last. */
  nextSibling(e: Entity): Optional<Entity>;
  /** Kept up to date on every structural change. App Thread only. */
  readonly sceneIds: SceneIds;
  /** The Entities without a parent, in root order. App Thread only. */
  roots(): readonly Entity[];
  /**
   * Moves `e` among its siblings (its parent's children, or the roots) to just before `before`,
   * or to the end without it. Throws unless `before` is another Entity of the same list.
   */
  reorder(e: Entity, before?: Entity): void;
  get<C extends Component>(e: Entity, c: C): Optional<ComponentValue<C>>;
  get<T>(e: Entity, c: ObjectComponent<T>): Optional<T>;
  /** Iteration order: Archetype creation, then Chunk allocation, then row. */
  readonly archetypes: readonly Archetype[];
  query<const T extends readonly Term[]>(spec: QuerySpec<T>): Query<T>;
  /** The change tick that writes are stamped with; the Schedule raises it before each System run. */
  tick: number;
  /** Sets a Resource's value; omitted fields are zero. */
  insertResource<R extends Resource>(r: R, value?: Partial<ResourceValue<R>>): void;
  insertResource<T>(r: ObjectResource<T>, value: T): void;
  /** A copy of the value; every registered Resource has one, zeroed until inserted. */
  resource<R extends Resource>(r: R): ResourceValue<R>;
  /** Undefined until inserted. */
  resource<T>(r: ObjectResource<T>): Optional<T>;
}

export interface Info {
  readonly c: AnyComponent;
  readonly dense: number;
  /** Words per row; zero for Tags and Object Components. */
  readonly stride: number;
  readonly at: Readonly<Record<string, number>>;
  /** Each field's name, word offset and type. */
  readonly fields: readonly (readonly [string, number, Field<unknown>])[];
}

/** What inserting or removing one Component does to the Entities of an Archetype. */
interface Transition {
  readonly to: ArchetypeData;
  /** The slots of each Component both have: from, to, from, to. */
  readonly kept: readonly number[];
  readonly gainedSlots: readonly number[];
  readonly gainedComponents: readonly AnyComponent[];
  readonly gainedTracked: readonly Info[];
  /** Where native/ecs.cpp finds `kept`, then `gainedSlots`. */
  readonly address: number;
}

/** The Archetypes of spawns, by the Components they list, in order. */
interface SpawnList {
  archetype?: Optional<ArchetypeData>;
  readonly next: Map<AnyComponent, SpawnList>;
}

interface Page {
  /** Its place in allocation order. */
  readonly index: number;
  readonly buffer: ArrayBufferLike;
  /** Its first byte in the buffer, and the first after it. */
  readonly base: number;
  readonly end: number;
  /** Bytes below it have been handed out. */
  top: number;
  /** Offsets of returned Chunks, by byte size. */
  readonly free: Map<number, number[]>;
}

/** A Chunk's words: its first byte, its length, its Archetype, and another number each time it gets one. */
const CHUNK = 4;
const LENGTH = 1;
const STAMP = 3;
const noObjects: readonly Optional<unknown[]>[] = [];

/** A Chunk, whose views are made as they are asked for. */
export class ChunkData implements Chunk {
  /** Its slot in the location table's Chunk column. */
  readonly id: number;
  readonly archetype: ArchetypeData;
  /** The slot of each Component of its Archetype. */
  readonly slots: ReadonlyMap<AnyComponent, number>;
  /** The Page it is in, unless native/ecs.cpp keeps it. */
  readonly page: Optional<Page>;
  readonly offset: number;
  /** By Archetype slot. */
  readonly held: readonly Optional<unknown[]>[];
  private readonly buffer: ArrayBufferLike;
  private readonly rows: number;
  private readonly words: Uint32Array;
  private readonly at: number;
  private readonly stamp: number;
  private readonly columns: Optional<Column>[] = [];
  private rowEntities: Optional<Float64Array>;
  private slotTicks: Optional<Uint32Array>;
  constructor(
    archetype: ArchetypeData,
    buffer: ArrayBufferLike,
    page: Optional<Page>,
    offset: number,
    rows: number,
    id: number,
    words: Uint32Array,
    at: number,
  ) {
    this.archetype = archetype;
    this.slots = archetype.slots;
    this.buffer = buffer;
    this.page = page;
    this.offset = offset;
    this.rows = rows;
    this.id = id;
    this.words = words;
    this.at = at;
    this.stamp = words[at + STAMP] as number;
    this.held = archetype.objects
      ? archetype.infos.map((info) => (info.c.object ? new Array<unknown>(rows) : undefined))
      : noObjects;
  }
  get length(): number {
    return this.words[this.at + LENGTH] as number;
  }
  set length(n: number) {
    this.words[this.at + LENGTH] = n;
  }
  /** Whether it is still the Archetype's. */
  get current(): boolean {
    return this.words[this.at + STAMP] === this.stamp;
  }
  get entities(): Float64Array {
    this.rowEntities ??= new Float64Array(this.buffer, this.offset, this.rows);
    return this.rowEntities;
  }
  /** By Archetype slot: the change tick of the last write access to that column. */
  get ticks(): Uint32Array {
    this.slotTicks ??= new Uint32Array(
      this.buffer,
      this.offset + this.rows * 8,
      this.archetype.infos.length,
    );
    return this.slotTicks;
  }
  /** The column at an Archetype slot; undefined for a Tag or an Object Component. */
  columnAt(slot: number): Optional<Column> {
    const known = this.columns[slot];
    if (known) return known;
    const info = this.archetype.infos[slot] as Info;
    if (info.stride === 0) return undefined;
    const start = this.offset + (this.archetype.offsets[slot] as number);
    const words = this.rows * info.stride;
    const { buffer } = this;
    const column = {
      f32: new Float32Array(buffer, start, words),
      u32: new Uint32Array(buffer, start, words),
      i32: new Int32Array(buffer, start, words),
      stride: info.stride,
      at: info.at,
    };
    this.columns[slot] = column;
    return column;
  }
  column(c: AnyComponent): Optional<Column> {
    const slot = this.slots.get(c);
    return slot === undefined ? undefined : this.columnAt(slot);
  }
  objects<T>(c: ObjectComponent<T>): Optional<T[]> {
    const slot = this.slots.get(c);
    return slot === undefined ? undefined : (this.held[slot] as Optional<T[]>);
  }
}

export interface ArchetypeData extends Archetype {
  readonly id: number;
  readonly infos: readonly Info[];
  readonly slots: ReadonlyMap<AnyComponent, number>;
  /** Byte offset of each slot's column within a Chunk. */
  readonly offsets: readonly number[];
  /** Whether a slot is an Object Component's. */
  readonly objects: boolean;
  readonly bytes: number;
  readonly chunks: ChunkData[];
  /** How many they are. */
  readonly chunkCount: number;
  /** What `structure` was once its Chunks or their rows last changed. */
  changed: number;
  readonly tracked: readonly Info[];
  /** A Chunk it emptied and may fill again, its views with it; no one else uses its bytes meanwhile. */
  spare: Optional<ChunkData>;
  readonly inserting: Map<AnyComponent, Transition>;
  readonly removing: Map<AnyComponent, Transition>;
}

class ArchetypeOf implements ArchetypeData {
  changed = 0;
  spare: Optional<ChunkData>;
  readonly inserting: Map<AnyComponent, Transition> = new Map();
  readonly removing: Map<AnyComponent, Transition> = new Map();
  readonly id: number;
  readonly infos: readonly Info[];
  readonly components: readonly AnyComponent[];
  readonly tracked: readonly Info[];
  readonly objects: boolean;
  readonly slots: ReadonlyMap<AnyComponent, number>;
  readonly offsets: readonly number[];
  readonly bytes: number;
  private readonly table: Optional<Uint32Array>;
  private readonly version: number;
  private readonly listChunks: (id: number, list: ChunkData[]) => void;
  private readonly list: ChunkData[] = [];
  /** The version `list` is of. */
  private listed = 0;
  constructor(
    id: number,
    infos: readonly Info[],
    slots: ReadonlyMap<AnyComponent, number>,
    offsets: readonly number[],
    bytes: number,
    table: Optional<Uint32Array>,
    listChunks: (id: number, list: ChunkData[]) => void,
  ) {
    this.id = id;
    this.infos = infos;
    this.components = infos.map((i) => i.c);
    this.tracked = infos.filter((i) => i.c.track);
    this.objects = infos.some((i) => i.c.object);
    this.slots = slots;
    this.offsets = offsets;
    this.bytes = bytes;
    this.table = table;
    this.version = id * ARCHETYPE + A.version;
    this.listChunks = listChunks;
  }
  has(c: AnyComponent): boolean {
    return this.slots.has(c);
  }
  get chunkCount(): number {
    const { table } = this;
    return table ? (table[this.version + A.chunkCount - A.version] as number) : this.list.length;
  }
  get chunks(): ChunkData[] {
    const { table } = this;
    if (table && table[this.version] !== this.listed) {
      this.listed = table[this.version] as number;
      this.listChunks(this.id, this.list);
    }
    return this.list;
  }
}

/**
 * A structural change: an Entity spawned or despawned, Components inserted or removed, or an
 * Entity moved among its siblings, which names ChildOf.
 */
export type StructuralChange = "spawn" | "despawn" | "insert" | "remove" | "reorder";

/** Where an Entity's Components live. */
export type Row = readonly [ArchetypeData, ChunkData, number];

/** How often Queries marked columns of one Component as changed on this thread. */
export interface Stamps {
  count: number;
}

/** The World as the code built on its storage sees it. */
export interface WorldData extends World {
  readonly registry: Registry;
  readonly archetypes: readonly ArchetypeData[];
  /** Where a live Entity's row is; throws for an Entity that is not alive. */
  locate(e: Entity): Row;
  /** Puts where a live Entity's row is in `found`; false, leaving it, for one that is not alive. */
  find(e: Entity): boolean;
  readonly found: { archetype: ArchetypeData; chunk: ChunkData; row: number };
  stamps(c: AnyComponent): Stamps;
  /** Raised whenever rows come, go or move, and by every write other than a Query's. */
  readonly revision: number;
  /** The words a Resource's value lives in. */
  resourceWords(r: Resource): Words;
  /** Registered Messages and the Lifecycle Messages of tracked Components. */
  readonly messages: MessageStore;
  /** Called on every structural change while set; the Change Feed records through it. */
  observe: Optional<
    (kind: StructuralChange, e: Entity, components: readonly AnyComponent[]) => void
  >;
  /** Raised whenever what `layout` gives changes, and so whenever rows come, go or move. */
  readonly structure: number;
  /**
   * Where everything a Task Pool Worker reads lives in the Pages, in shared memory: in `into` when
   * it has room, so no thread may still read that.
   */
  layout(into?: Float64Array): Float64Array;
  /** The memory of the Pages from index `from` on, in allocation order. */
  pageBuffers(from: number): ArrayBufferLike[];
  /**
   * Takes the layout of another thread's World over the same Pages, which `pages` lists in order;
   * what did not change since the last one it took stays as it is.
   */
  adopt(layout: Float64Array, pages: readonly ArrayBufferLike[]): void;
  /** Copies of ready Assets' data, encoded by their Asset Kind, so every thread can read them. */
  readonly assetData: AssetDataStore;
  /** native/ecs.cpp on this thread, when the Pages are in its memory. */
  kernels: Optional<Kernels>;
  /** A registered Component as Commands record it; undefined for one that is not. */
  infoFor(c: AnyComponent): Optional<Info>;
  /** Applies Commands recorded as words. */
  replay(buffer: WordBuffer): void;
  /** A thread's own memory for them. */
  threadMemory(): number;
}

/** Ready Assets' data as bytes in the Pages, by Asset Handle. */
export interface AssetDataStore {
  /** Copies the bytes into the Pages as the Asset's data of `kind`; without bytes, drops what it had. */
  set(handle: number, kind: string, bytes?: Uint8Array): void;
  /**
   * The Asset's data as `decode` makes it from a copy of the bytes, decoded once per thread for
   * each `set`; undefined when it has none of `kind`.
   */
  get<T>(handle: number, kind: string, decode: (bytes: Uint8Array) => T): Optional<T>;
}

/** Where an Asset's data is in the Pages: [Page, byte offset, bytes, version, index of its Asset Kind]. */
type AssetBytes = readonly [number, number, number, number, number];

const roundUp = (align: number, n: number): number => Math.ceil(n / align) * align;
const INDEX = 2 ** 32;
/**
 * Location table words per Entity index: generation, Archetype, Chunk, row, then the Hierarchy's
 * links as index + 1, 0 for none: first child, last child, previous sibling, next sibling.
 */
const LOC = 8;
const FIRST = 4;
const LAST = 5;
const PREV = 6;
const NEXT = 7;

export function createWorld(registry: Registry, options: WorldOptions = {}): World {
  const rows = options.chunkRows ?? 256;
  const pageBytes = options.pageBytes ?? 2 ** 20;
  if (!Number.isInteger(rows) || rows < 1 || (rows & (rows - 1)) !== 0) {
    throw new RangeError(`chunkRows must be a power of two, not ${rows}.`);
  }
  if (!Number.isInteger(pageBytes) || pageBytes < 16 || pageBytes % 16 !== 0) {
    throw new RangeError(`pageBytes must be a positive multiple of 16, not ${pageBytes}.`);
  }

  const entries = registry.entries(ComponentKind);
  const infos = new Map<AnyComponent, Info>();
  entries.forEach(({ value: c }, dense) => {
    const at: Record<string, number> = {};
    if (!c.object)
      for (const [name, bytes] of Object.entries(c.layout.offsets)) at[name] = bytes / 4;
    const fields = Object.entries(c.object ? {} : c.fields).map(
      ([name, field]) => [name, at[name] as number, field] as const,
    );
    infos.set(c, { c, dense, stride: c.object ? 0 : c.layout.size / 4, at, fields });
  });
  const issues: BuildIssue[] = entries.flatMap(({ value: c, plugin }) =>
    c.requires
      .filter((r) => !infos.has(r))
      .map((r) => ({
        code: "component/unregistered-required",
        kind: ComponentKind.id,
        id: c.id,
        plugins: [plugin],
        message: `Component "${c.id}" requires "${r.id}", which is not registered.`,
      })),
  );
  if (issues.length > 0) throw new AppBuildError(issues);
  const infoOf = (c: AnyComponent): Info => {
    const info = infos.get(c);
    if (!info) throw new Error(`Component "${c.id}" is not registered.`);
    return info;
  };
  /** The given Components plus every Component they require, directly or not. */
  const withRequired = (components: Iterable<AnyComponent>): Info[] => {
    const all = new Set<Info>();
    const visit = (c: AnyComponent): void => {
      const info = infoOf(c);
      if (all.has(info)) return;
      all.add(info);
      for (const r of c.requires) visit(r);
    };
    for (const c of components) visit(c);
    return [...all];
  };

  /** Counters that native/ecs.cpp shares. */
  const st = options.memory
    ? new Uint32Array(options.memory.buffer, HEADER, H.words)
    : new Uint32Array(H.words);
  const attached = options.attached ?? false;
  if (options.memory && !attached) st[H.heap] = HEAP;
  let structure = 0;
  const pages: Page[] = [];
  /** A zeroed Page whose first `used` bytes are handed out. */
  const newPage = (bytes: number, used: number): Page => {
    const { memory } = options;
    let buffer: ArrayBufferLike;
    let base = 0;
    if (memory) [buffer, base] = reserve(memory, bytes);
    else buffer = options.shared ? new SharedArrayBuffer(bytes) : new ArrayBuffer(bytes);
    const page = {
      index: pages.length,
      buffer,
      base,
      end: base + bytes,
      top: base + used,
      free: new Map(),
    };
    pages.push(page);
    return page;
  };
  /** Zeroed bytes for good, and where they are. */
  const reserve = (memory: WebAssembly.Memory, bytes: number): [ArrayBufferLike, number] => {
    if (attached) throw new Error("Only the thread that made a World makes it larger.");
    const base = st[H.heap] as number;
    const end = roundUp(64, base + bytes);
    if (end >= 2 ** 32) throw new RangeError("The World's Pages are full: they are 4 GiB.");
    const missing = end - memory.buffer.byteLength;
    // Growing leaves the buffers handed out before as they are.
    if (missing > 0) memory.grow(Math.ceil(missing / 65536));
    st[H.heap] = end;
    return [memory.buffer as ArrayBufferLike, base];
  };
  /** Words of memory for native/ecs.cpp, and their address; kept for good. */
  const wordsFor = (n: number): [Uint32Array, number] => {
    const [buffer, base] = reserve(options.memory as WebAssembly.Memory, n * 4);
    return [new Uint32Array(buffer, base, n), base];
  };
  /** All of the memory's words, as far as byte `end` at least. */
  let memoryWords = new Uint32Array();
  const wordsTo = (end: number): Uint32Array => {
    if (end > memoryWords.byteLength) {
      const memory = options.memory as WebAssembly.Memory;
      // A thread that another grew it for may not know yet.
      if (end > memory.buffer.byteLength) memory.grow(0);
      memoryWords = new Uint32Array(memory.buffer);
    }
    return memoryWords;
  };
  if (options.memory && !attached) {
    st[H.rows] = rows;
    const transform = entries.find(({ value: c }) => c.id === "icicle.Transform")?.value;
    if (transform && !transform.object) {
      // What its default rotation and scale are stored with.
      const { rotation, scale } = transform.fields;
      st.set([rotation?.mask?.[3] ?? 0, ...(scale?.mask ?? [])], H.masks);
    }
    st[H.pageBytes] = pageBytes;
    st[H.chunkLimit] = CHUNKS;
    st[H.chunks] = wordsFor(CHUNKS * CHUNK)[1];
    st[H.archetypes] = wordsFor(ARCHETYPES * ARCHETYPE)[1];
    st[H.sizes] = wordsFor(ARCHETYPES * 2)[1];
    const [strides, at] = wordsFor(Math.max(1, entries.length));
    for (const i of infos.values()) {
      strides[i.dense] = i.stride + (i.c.track || i.c.object ? HAS : 0);
    }
    st[H.strides] = at;
    st[H.lists] = wordsFor(LISTS * LIST)[1];
    st[H.transitions] = wordsFor(4096 * 8)[1];
  }
  /** What native/ecs.cpp knows of Chunks and Archetypes, if it is used. */
  const tables = options.memory && {
    chunks: new Uint32Array(options.memory.buffer, st[H.chunks], CHUNKS * CHUNK),
    archetypes: new Uint32Array(options.memory.buffer, st[H.archetypes], ARCHETYPES * ARCHETYPE),
  };
  const kernels =
    options.memory && !attached
      ? createKernels(options.memory, reserve(options.memory, THREAD_BYTES)[1])
      : undefined;
  // shortcut: only a returned Chunk of the same byte size is reused; coalesce free space if Pages fragment.
  const allocate = (bytes: number): [Page, number] => {
    for (const page of pages) {
      const reused = page.free.get(bytes)?.pop();
      if (reused !== undefined) return [page, reused];
      if (page.top + bytes <= page.end) {
        page.top += bytes;
        return [page, page.top - bytes];
      }
    }
    for (const archetype of spares.get(bytes) ?? []) {
      const { id, page, offset } = takeSpare(archetype) as ChunkData;
      freeChunkIds.push(id);
      return [page as Page, offset];
    }
    const page = newPage(Math.max(pageBytes, bytes), bytes);
    return [page, page.base];
  };
  /** The Archetypes with a spare Chunk, by its bytes. */
  const spares = new Map<number, Set<ArchetypeData>>();
  const takeSpare = (archetype: ArchetypeData): Optional<ChunkData> => {
    const { spare } = archetype;
    if (spare) {
      archetype.spare = undefined;
      spares.get(archetype.bytes)?.delete(archetype);
    }
    return spare;
  };

  // Location Pages start zeroed: every index's first generation is 0.
  const locPages: Uint32Array[] = [];
  const locations: number[] = [];
  /** Where each is, for native/ecs.cpp. */
  let pageBases: Uint32Array = new Uint32Array();
  // A power of two, so an index splits into its place by bits.
  const locShift = Math.max(0, Math.floor(Math.log2(pageBytes / 4 / LOC)));
  const locMask = 2 ** locShift - 1;
  /** The location table's words an index is in, new ones if need be. */
  const loc = (index: number): Uint32Array => {
    const page = index >>> locShift;
    while (locPages.length <= page) {
      const { index, buffer, base } = newPage(pageBytes, pageBytes);
      locations.push(index, base);
      if (options.memory) {
        // Room for the next too, so that one that is missing reads as 0.
        if (locPages.length + 1 >= pageBases.length) {
          const [grown, address] = wordsFor(Math.max(64, pageBases.length * 2));
          grown.set(pageBases);
          pageBases = grown;
          st[H.locations] = address;
        }
        pageBases[locPages.length] = base;
        st[H.shift] = locShift;
        st[H.mask] = locMask;
      }
      locPages.push(new Uint32Array(buffer, base, pageBytes / 4));
    }
    return locPages[page] as Uint32Array;
  };
  /** Freed indices, reused first in, first out, in a ring of a power of two. */
  let free: Uint32Array = new Uint32Array();
  const roomForFree = (more: number): void => {
    const head = st[H.freeHead] as number;
    const count = ((st[H.freeTail] as number) - head) >>> 0;
    if (count + more <= free.length) return;
    let size = 64;
    while (size < count + more) size *= 2;
    const [grown, address] = options.memory ? wordsFor(size) : [new Uint32Array(size), 0];
    for (let i = 0; i < count; i++) grown[i] = free[(head + i) & (free.length - 1)] as number;
    free = grown;
    st[H.freeHead] = 0;
    st[H.freeTail] = count;
    st[H.free] = address;
    st[H.freeMask] = size - 1;
  };
  const newIndex = (): number => {
    const head = st[H.freeHead] as number;
    if (head === st[H.freeTail]) {
      const index = st[H.indices] as number;
      st[H.indices] = index + 1;
      return index;
    }
    st[H.freeHead] = head + 1;
    return free[head & (free.length - 1)] as number;
  };
  const locWords = (index: number): Uint32Array => locPages[index >>> locShift] as Uint32Array;
  const alive = (e: Entity): boolean => {
    if (!Number.isSafeInteger(e) || e < 0) return false;
    // The bits below 2^32.
    const index = e >>> 0;
    if (index >= (st[H.indices] as number)) return false;
    return locWords(index)[(index & locMask) * LOC] === (e - index) / INDEX;
  };

  // Ticks are u32 and wrap; Queries compare them by signed distance, and the App clamps old ones.
  let tick = 0;
  let revision = 0;
  const chunkTable: ChunkData[] = [];
  const freeChunkIds: number[] = [];
  const archetypes: ArchetypeData[] = [];
  const byKey = new Map<string, ArchetypeData>();
  const archetypeOf = (members: readonly Info[]): ArchetypeData => {
    const sorted = [...new Set(members)].sort((a, b) => a.dense - b.dense);
    const key = sorted.map((i) => i.dense).join(",");
    const found = byKey.get(key);
    if (found) return found;
    const offsets: number[] = [];
    let end = rows * 8 + sorted.length * 4;
    for (const info of sorted) {
      end = roundUp(16, end);
      offsets.push(end);
      end += rows * info.stride * 4;
    }
    const slots = new Map(sorted.map((info, slot) => [info.c, slot]));
    const id = archetypes.length;
    if (tables && id >= ARCHETYPES) {
      throw new RangeError(`A World has at most ${ARCHETYPES} Archetypes.`);
    }
    const bytes = roundUp(16, end);
    // First, as there may be no room for it.
    const [own, address] =
      tables && !attached ? wordsFor(sorted.length * 2 + entries.length) : [new Uint32Array(), 0];
    const archetype = new ArchetypeOf(
      id,
      sorted,
      slots,
      offsets,
      bytes,
      tables?.archetypes,
      listChunks,
    );
    archetype.changed = ++structure;
    archetypes.push(archetype);
    byKey.set(key, archetype);
    if (tables && !attached) {
      const of = (id: string) => sorted.findIndex((i) => i.c.id === id);
      const column = (id: string) => (of(id) < 0 ? 0 : (offsets[of(id)] as number));
      const tickOf = (id: string) => (of(id) < 0 ? 0 : rows * 8 + of(id) * 4);
      const [t, g] = ["icicle.Transform", "icicle.GlobalTransform"] as const;
      sorted.forEach((info, slot) => {
        own[slot * 2] = offsets[slot] as number;
        own[slot * 2 + 1] = info.stride;
        own[sorted.length * 2 + info.dense] = slot + 1;
      });
      let size = sizes.get(bytes);
      if (size === undefined) {
        size = sizes.size;
        sizes.set(bytes, size);
      }
      const at = id * ARCHETYPE;
      tables.archetypes.set(
        [
          column(t),
          column(g),
          tickOf(t),
          tickOf(g),
          tickOf("icicle.ChildOf"),
          sorted.some((i) => i.c.track || i.c.object) ? 1 : 0,
          sorted.length,
          address,
          address + sorted.length * 8,
        ],
        at,
      );
      tables.archetypes.set([bytes, size], at + A.bytes);
      tables.archetypes[at + A.childOf] = column("icicle.ChildOf");
    }
    return archetype;
  };
  /** By a Chunk's bytes, the number native/ecs.cpp gives them. */
  const sizes = new Map<number, number>();
  /** Lists an Archetype's Chunks as the table has them. */
  const listChunks = (id: number, list: ChunkData[]): void => {
    const table = (tables as NonNullable<typeof tables>).archetypes;
    const n = table[id * ARCHETYPE + A.chunkCount] as number;
    const from = table[id * ARCHETYPE + A.chunks] as number;
    const words = wordsTo(from + n * 4);
    list.length = n;
    for (let i = 0; i < n; i++) list[i] = chunkOf(words[from / 4 + i] as number);
  };
  /** The Chunk with that id, which some Archetype has. */
  const chunkOf = (id: number): ChunkData => {
    const known = chunkTable[id];
    if (known?.current) return known;
    const words = (tables as NonNullable<typeof tables>).chunks;
    const at = id * CHUNK;
    const offset = words[at] as number;
    const archetype = archetypes[words[at + 2] as number] as ArchetypeData;
    const { buffer } = wordsTo(offset + archetype.bytes);
    const chunk = new ChunkData(archetype, buffer, undefined, offset, rows, id, words, at);
    chunkTable[id] = chunk;
    return chunk;
  };

  const transition = (from: ArchetypeData, members: readonly Info[]): Transition => {
    const to = archetypeOf(members);
    const gained = to.infos.filter(({ c }) => !from.slots.has(c));
    const kept = from.infos.flatMap(({ c }, s) => {
      const d = to.slots.get(c);
      return d === undefined ? [] : [s, d];
    });
    const gainedSlots = gained.map(({ c }) => to.slots.get(c) as number);
    let address = 0;
    if (options.memory) {
      const [own, at] = wordsFor(kept.length + gainedSlots.length + 1);
      own.set(kept);
      own.set(gainedSlots, kept.length);
      address = at;
    }
    return {
      to,
      kept,
      gainedSlots,
      address,
      gainedComponents: gained.map(({ c }) => c),
      gainedTracked: gained.filter(({ c }) => c.track),
    };
  };
  // These only ever make the Archetypes that are asked for, as their order is the iteration order.
  const inserting = (from: ArchetypeData, c: AnyComponent): Transition => {
    let found = from.inserting.get(c);
    if (!found) {
      found = transition(from, [...from.infos, ...withRequired([c])]);
      from.inserting.set(c, found);
    }
    return found;
  };
  const removing = (from: ArchetypeData, c: AnyComponent): Transition => {
    let found = from.removing.get(c);
    if (!found) {
      found = transition(
        from,
        from.infos.filter((i) => i.c !== c),
      );
      from.removing.set(c, found);
    }
    return found;
  };
  let spawnLists: SpawnList = { next: new Map() };
  let spawnListCount = 0;
  const spawnedWith = (inits: readonly (readonly [AnyComponent, unknown?])[]): ArchetypeData => {
    let known: Optional<SpawnList> = spawnLists;
    for (let i = 0; known && i < inits.length; i++) {
      known = known.next.get((inits[i] as readonly [AnyComponent])[0]);
    }
    if (known?.archetype) return known.archetype;
    const archetype = archetypeOf(withRequired(inits.map(([c]) => c)));
    // Lists in orders that keep changing would fill memory for good.
    if (spawnListCount > 4096) {
      spawnLists = { next: new Map() };
      spawnListCount = 0;
    }
    let list = spawnLists;
    for (const [c] of inits) {
      let next = list.next.get(c);
      if (!next) {
        next = { next: new Map() };
        list.next.set(c, next);
        spawnListCount++;
      }
      list = next;
    }
    list.archetype = archetype;
    return archetype;
  };

  const full = () => new RangeError("The World's Pages are full.");
  const newChunk = (archetype: ArchetypeData): ChunkData => {
    if (kernels) {
      const id = kernels.addChunk(archetype.id) >>> 0;
      if (id === 0) throw full();
      // Now, for those who go over the Archetype's Chunks meanwhile.
      return archetype.chunks.at(-1) as ChunkData;
    }
    const spare = takeSpare(archetype);
    if (spare) {
      archetype.chunks.push(spare);
      return spare;
    }
    const [page, offset] = allocate(archetype.bytes);
    const chunk = chunkAt(archetype, page, offset, freeChunkIds.pop() ?? chunkTable.length);
    chunkTable[chunk.id] = chunk;
    archetype.chunks.push(chunk);
    return chunk;
  };
  /** Views of an empty Chunk at `offset` in the Page. */
  const chunkAt = (archetype: ArchetypeData, page: Page, offset: number, id: number): ChunkData =>
    new ChunkData(archetype, page.buffer, page, offset, rows, id, new Uint32Array(CHUNK), 0);

  const holders = new Map<string, Set<Entity>>();
  /** Takes note that the Entity's Scene Id goes from `old` to `id`. */
  const rename = (e: Entity, old: Optional<string>, id: Optional<string>): void => {
    if (old === id) return;
    if (old !== undefined) {
      const had = holders.get(old);
      had?.delete(e);
      if (had?.size === 0) holders.delete(old);
    }
    if (id === undefined) return;
    const has = holders.get(id);
    if (has) has.add(e);
    else holders.set(id, new Set([e]));
  };
  /** Whether `a` comes before `b` in iteration order. */
  const isBefore = (a: Entity, b: Entity): boolean => {
    const [archetypeA, chunkA, rowA] = locate(a);
    const [archetypeB, chunkB, rowB] = locate(b);
    if (archetypeA !== archetypeB) return archetypeA.id < archetypeB.id;
    if (chunkA === chunkB) return rowA < rowB;
    return archetypeA.chunks.indexOf(chunkA) < archetypeA.chunks.indexOf(chunkB);
  };
  const sceneIds: SceneIds = {
    get(id) {
      let last: Optional<Entity>;
      for (const e of holders.get(id) ?? []) if (last === undefined || isBefore(last, e)) last = e;
      return last;
    },
    keys: () => holders.keys(),
  };

  /** Sets one Component of a row; omitted fields become zero. */
  const write = (at: Row, c: AnyComponent, value: unknown): void => {
    const [archetype, chunk, row] = at;
    const slot = archetype.slots.get(c) as number;
    chunk.ticks[slot] = tick;
    revision++;
    const objects = chunk.held[slot];
    if (c === SceneId) {
      const e = chunk.entities[row] as Entity;
      rename(e, objects?.[row] as Optional<string>, value as Optional<string>);
    }
    if (objects) objects[row] = value;
    const column = chunk.columnAt(slot);
    if (!column || c.object) return;
    const { stride, u32 } = column;
    const base = row * stride;
    if (value instanceof Recorded) {
      for (let i = 0; i < stride; i++) u32[base + i] = value.words.u32[value.at + i] as number;
      return;
    }
    for (let i = base; i < base + stride; i++) u32[i] = 0;
    if (value === undefined || value === null) return;
    for (const [name, at, field] of (archetype.infos[slot] as Info).fields) {
      const v = (value as Record<string, unknown>)[name];
      if (v !== undefined) field.write(column, base + at, v);
    }
  };
  /** Gives one Component of a row just placed its default value. */
  const clear = (chunk: ChunkData, row: number, slot: number): void => {
    chunk.ticks[slot] = tick;
    revision++;
    const column = chunk.columnAt(slot);
    if (!column) return;
    const { stride, u32 } = column;
    const base = row * stride;
    for (let i = base; i < base + stride; i++) u32[i] = 0;
  };

  const read = ([archetype, chunk, row]: Row, c: AnyComponent): unknown => {
    const slot = archetype.slots.get(c);
    if (slot === undefined) return undefined;
    const objects = chunk.held[slot];
    if (objects) return objects[row];
    const value: Record<string, unknown> = {};
    const column = chunk.columnAt(slot);
    if (!column || c.object) return value;
    const base = row * column.stride;
    for (const [name, at, field] of (archetype.infos[slot] as Info).fields) {
      value[name] = field.read(column, base + at);
    }
    return value;
  };

  const found = { row: 0 } as WorldData["found"];
  const find = (e: Entity): boolean => {
    if (!Number.isSafeInteger(e) || e < 0) return false;
    const index = e >>> 0;
    if (index >= (st[H.indices] as number)) return false;
    const words = locWords(index);
    const at = (index & locMask) * LOC;
    // As `alive` does, here because every lookup comes by.
    if (words[at] !== (e - index) / INDEX) return false;
    found.archetype = archetypes[words[at + 1] as number] as ArchetypeData;
    const chunk = chunkTable[words[at + 2] as number];
    found.chunk = chunk?.current ? chunk : chunkOf(words[at + 2] as number);
    found.row = words[at + 3] as number;
    return true;
  };
  const locate = (e: Entity): Row => {
    if (!find(e)) throw new Error(`Entity ${e} is not alive.`);
    return [found.archetype, found.chunk, found.row];
  };

  /** Appends a row for `e`; the caller fills every column. */
  const place = (archetype: ArchetypeData, e: Entity): Row => {
    const last = archetype.chunks.at(-1);
    const chunk = last && last.length < rows ? last : newChunk(archetype);
    const row = chunk.length++;
    revision++;
    archetype.changed = ++structure;
    chunk.entities[row] = e;
    const index = e >>> 0;
    const words = loc(index);
    const at = (index & locMask) * LOC;
    words[at + 1] = archetype.id;
    words[at + 2] = chunk.id;
    words[at + 3] = row;
    return [archetype, chunk, row];
  };

  /** Copies one Component of a row. */
  const copy = (
    src: ChunkData,
    srcRow: number,
    s: number,
    dst: ChunkData,
    dstRow: number,
    d: number,
  ): void => {
    dst.ticks[d] = tick;
    const objects = src.held[s];
    if (objects) (dst.held[d] as unknown[])[dstRow] = objects[srcRow];
    const column = src.columnAt(s);
    if (!column) return;
    const n = column.stride;
    const from = column.u32;
    const to = (dst.columnAt(d) as Column).u32;
    for (let i = 0; i < n; i++) to[dstRow * n + i] = from[srcRow * n + i] as number;
  };

  /** Fills the hole with the Archetype's last row, so every Chunk but the last stays full. */
  const unplace = (hole: Row): void => {
    const [archetype, chunk, row] = hole;
    const tail = archetype.chunks.at(-1) as ChunkData;
    const tailRow = --tail.length;
    revision++;
    archetype.changed = ++structure;
    if (tail !== chunk || tailRow !== row) {
      for (let s = 0; s < archetype.infos.length; s++) copy(tail, tailRow, s, chunk, row, s);
      const moved = tail.entities[tailRow] as number;
      chunk.entities[row] = moved;
      const index = moved >>> 0;
      const words = locWords(index);
      const at = (index & locMask) * LOC;
      words[at + 2] = chunk.id;
      words[at + 3] = row;
    }
    for (const objects of tail.held) if (objects) objects[tailRow] = undefined;
    if (tail.length === 0) dropTail(archetype);
  };
  const dropTail = (archetype: ArchetypeData): void => {
    if (kernels) {
      kernels.dropChunk(archetype.id);
      // Now, for those who go over the Archetype's Chunks meanwhile.
      void archetype.chunks;
      return;
    }
    const tail = archetype.chunks.pop() as ChunkData;
    if (!archetype.spare) {
      archetype.spare = tail;
      const others = spares.get(archetype.bytes);
      if (others) others.add(archetype);
      else spares.set(archetype.bytes, new Set([archetype]));
      return;
    }
    freeChunkIds.push(tail.id);
    const { free } = tail.page as Page;
    if (!free.get(archetype.bytes)?.push(tail.offset)) free.set(archetype.bytes, [tail.offset]);
  };

  const move = (e: Entity, from: Row, { to, kept }: Transition): Row => {
    const row = place(to, e);
    for (let i = 0; i < kept.length; i += 2) {
      copy(from[1], from[2], kept[i] as number, row[1], row[2], kept[i + 1] as number);
    }
    unplace(from);
    return row;
  };

  const resources = new Map<AnyResource, Words | { object: unknown }>();
  const podResources: Resource[] = [];
  /** Page and byte offset of each POD Resource's value. */
  const resourceAts: number[] = [];
  const resourceWordsAt = (r: Resource, buffer: ArrayBufferLike, offset: number): void => {
    const words = Math.max(1, r.layout.size / 4);
    resources.set(r, {
      f32: new Float32Array(buffer, offset, words),
      u32: new Uint32Array(buffer, offset, words),
      i32: new Int32Array(buffer, offset, words),
    });
  };
  for (const { value: r } of registry.entries(ResourceKind)) {
    if (r.object) resources.set(r, { object: undefined });
    else if (attached) podResources.push(r);
    else {
      const [page, offset] = allocate(roundUp(16, Math.max(4, r.layout.size)));
      podResources.push(r);
      resourceAts.push(page.index, offset);
      resourceWordsAt(r, page.buffer, offset);
    }
  }
  const resourceAt = (r: AnyResource) => {
    const held = resources.get(r);
    if (!held) throw new Error(`Resource "${r.id}" is not registered.`);
    return held;
  };

  const messages = createMessageStore(
    [
      ...registry.entries(MessageKind).map((e) => e.value),
      ...entries.filter((e) => e.value.track).flatMap((e) => [added(e.value), removed(e.value)]),
    ],
    {
      allocate(bytes) {
        const [page, offset] = allocate(bytes);
        structure++;
        return [page.index, offset];
      },
      release(page, offset, bytes) {
        structure++;
        const { free } = pages[page] as Page;
        if (!free.get(bytes)?.push(offset)) free.set(bytes, [offset]);
      },
      buffer: (page) => (pages[page] as Page).buffer,
    },
  );

  const assetBytes = new Map<number, AssetBytes>();
  const assetKinds: string[] = [];
  /** What `structure` was once `assetBytes` last changed. */
  let assetsChanged = 0;
  /** Decoded data on this thread, by Handle, with the version it was decoded from. */
  const decoded = new Map<number, readonly [number, unknown]>();
  let assetVersion = 0;
  const assetData: AssetDataStore = {
    set(handle, kind, bytes) {
      decoded.delete(handle);
      assetsChanged = ++structure;
      const held = assetBytes.get(handle);
      if (held) {
        const [page, offset, length] = held;
        const { free } = pages[page] as Page;
        const size = roundUp(16, Math.max(16, length));
        if (!free.get(size)?.push(offset)) free.set(size, [offset]);
        assetBytes.delete(handle);
      }
      if (!bytes) return;
      const [page, offset] = allocate(roundUp(16, Math.max(16, bytes.length)));
      new Uint8Array(page.buffer, offset, bytes.length).set(bytes);
      if (!assetKinds.includes(kind)) assetKinds.push(kind);
      const k = assetKinds.indexOf(kind);
      assetBytes.set(handle, [page.index, offset, bytes.length, ++assetVersion, k]);
    },
    get<T>(handle: number, kind: string, decode: (bytes: Uint8Array) => T) {
      const held = assetBytes.get(handle);
      if (!held || assetKinds[held[4]] !== kind) return undefined;
      const [page, offset, length, version] = held;
      const known = decoded.get(handle);
      if (known?.[0] === version) return known[1] as T;
      // A copy: the Pages may be shared memory, which decoders like TextDecoder refuse.
      const data = decode(new Uint8Array((pages[page] as Page).buffer, offset, length).slice());
      decoded.set(handle, [version, data]);
      return data;
    },
  };

  /** Writes the Lifecycle Message for each Component in `tracked`. */
  const lifecycle = (kind: typeof added, e: Entity, tracked: readonly Info[]): void => {
    for (const { c } of tracked) messages.write(kind(c), { entity: e });
  };

  const hasChildren = (parent: Entity): boolean => {
    const index = parent >>> 0;
    if (index >= (st[H.indices] as number)) return false;
    // Most have none, and those need no look at the generation.
    return locWords(index)[(index & locMask) * LOC + FIRST] !== 0 && alive(parent);
  };
  const forEachChild = (parent: Entity, fn: (child: Entity) => void): void => {
    if (!alive(parent)) return;
    const index = parent >>> 0;
    let link = locWords(index)[(index & locMask) * LOC + FIRST] as number;
    while (link !== 0) {
      const child = locWords(link - 1);
      const at = ((link - 1) & locMask) * LOC;
      fn(link - 1 + (child[at] as number) * INDEX);
      link = child[at + NEXT] as number;
    }
  };
  const children = (parent: Entity): Entity[] => {
    const found: Entity[] = [];
    forEachChild(parent, (child) => void found.push(child));
    return found;
  };
  /** Sets one link word of the Entity index whose link is `link`. */
  const relink = (link: number, word: number, to: number): void => {
    locWords(link - 1)[((link - 1) & locMask) * LOC + word] = to;
  };
  const parentOf = (e: Entity): Optional<Entity> => {
    const [archetype, chunk, row] = locate(e);
    const slot = archetype.slots.get(ChildOf);
    if (slot === undefined) return undefined;
    const column = chunk.columnAt(slot) as Column;
    return ChildOf.fields.parent.read(column, row * column.stride + (column.at.parent as number));
  };
  /** One link word of the Entity index whose link is `link`. */
  const linkOf = (link: number, word: number): number =>
    locWords(link - 1)[((link - 1) & locMask) * LOC + word] as number;
  // The ends of the root list, as links. Only this thread has them: Systems read children alone.
  /** The sibling list `e` is on: its parent's link, 0 for the roots, undefined when its parent is gone. */
  const listOf = (e: Entity): Optional<number> => {
    const parent = parentOf(e);
    if (parent === undefined) return 0;
    return alive(parent) ? (parent >>> 0) + 1 : undefined;
  };
  /** The FIRST or LAST end of a sibling list. */
  const endOf = (list: number, word: number): number =>
    list > 0 ? linkOf(list, word) : (st[word === FIRST ? H.firstRoot : H.lastRoot] as number);
  const setEnd = (list: number, word: number, to: number): void => {
    if (list > 0) relink(list, word, to);
    else st[word === FIRST ? H.firstRoot : H.lastRoot] = to;
  };
  const detach = (e: Entity, list = listOf(e)): void => {
    if (list === undefined) return;
    const index = e >>> 0;
    const words = locWords(index);
    const at = (index & locMask) * LOC;
    const prev = words[at + PREV] as number;
    const next = words[at + NEXT] as number;
    if (prev === 0) setEnd(list, FIRST, next);
    else relink(prev, NEXT, next);
    if (next === 0) setEnd(list, LAST, prev);
    else relink(next, PREV, prev);
    words[at + PREV] = 0;
    words[at + NEXT] = 0;
  };
  /** Links `e` into `list` just before the link `before`, or last for 0. */
  const link = (e: Entity, list: number, before: number): void => {
    const me = (e >>> 0) + 1;
    const prev = before === 0 ? endOf(list, LAST) : linkOf(before, PREV);
    relink(me, PREV, prev);
    relink(me, NEXT, before);
    if (prev === 0) setEnd(list, FIRST, me);
    else relink(prev, NEXT, me);
    if (before === 0) setEnd(list, LAST, me);
    else relink(before, PREV, me);
  };
  /**
   * Puts `e` last among the children of the parent its ChildOf names, or among the roots without
   * one; despawns it when that parent is gone.
   */
  const attach = (e: Entity): void => {
    const list = listOf(e);
    if (list === undefined) world.despawn(e);
    else link(e, list, 0);
  };
  /** Frees one Entity's row and index, which there is room to keep, leaving its children alone. */
  const destroy = (e: Entity): void => {
    const row = locate(e);
    lifecycle(removed, e, row[0].tracked);
    world.observe?.("despawn", e, row[0].components);
    rename(e, read(row, SceneId) as Optional<string>, undefined);
    unplace(row);
    const index = e >>> 0;
    const words = locWords(index);
    const at = (index & locMask) * LOC;
    const generation = (words[at] as number) + 1;
    words[at] = generation;
    words.fill(0, at + FIRST, at + LOC);
    // A generation past 21 bits would leave the safe integers, so the index retires.
    if (generation < 2 ** 21) {
      const tail = st[H.freeTail] as number;
      free[tail & (free.length - 1)] = index;
      st[H.freeTail] = tail + 1;
    }
  };

  const dense = [...infos.values()];
  /** Where a run of Commands is while native/ecs.cpp replays it, and the real Entities of temporary ones. */
  let code: [Uint32Array, number] = [new Uint32Array(), 0];
  let reals: [Uint32Array, number] = [new Uint32Array(), 0];
  /** How many words of Commands native/ecs.cpp gets at once, unless one Command has more. */
  const RUN = 2 ** 18;
  const replayWords = ({ words, used, side, spawned }: WordBuffer): void => {
    structure++;
    if (reals[0].length < spawned * 2) {
      const n = Math.max(64, spawned * 4);
      reals = options.memory ? wordsFor(n) : [new Uint32Array(n), 0];
    }
    st[H.reals] = reals[1];
    st[H.realCount] = st[H.realBase] = 0;
    const real = (e: Entity): Entity => {
      if (e >= 0) return e;
      const i = -e - 1 + (st[H.realBase] as number);
      if (!Number.isInteger(i) || i >= (st[H.realCount] as number)) throw unknownTemporary(e);
      return (reals[0][i * 2] as number) + (reals[0][i * 2 + 1] as number) * INDEX;
    };
    const took = (e: Entity): void => {
      const i = st[H.realCount] as number;
      reals[0][i * 2] = e >>> 0;
      reals[0][i * 2 + 1] = Math.floor(e / INDEX);
      st[H.realCount] = i + 1;
    };
    /** The Component and value recorded at word `at`, and where the next would be. */
    const pairAt = (at: number): [Pair, number] => {
      const head = words.u32[at] as number;
      const info = dense[head % HAS] as Info;
      if (head < HAS) return [[info.c], at + 1];
      return [[info.c, new Recorded(words, at + 1, encoderOf(info))], at + 1 + info.stride];
    };
    const recordAt = (at: number): CommandRecord => {
      const head = words.u32[at] as number;
      const op = head & (TEMPORARIES - 1);
      if (op === RECORD) return side[words.u32[at + 2] as number] as CommandRecord;
      if (op === SPAWN) {
        const pairs: Pair[] = [];
        for (let n = head >>> 8, i = at + 2; n > 0; n--) {
          const [pair, next] = pairAt(i);
          pairs.push(pair);
          i = next;
        }
        return ["spawn", pairs];
      }
      const lo = words.u32[at + 2] as number;
      const hi = words.u32[at + 3] as number;
      const e = hi === TEMPORARY ? -lo - 1 : lo + hi * INDEX;
      if (op === DESPAWN) return ["despawn", e];
      if (op === INSERT) return ["insert", e, pairAt(at + 4)[0]];
      return ["remove", e, (dense[words.u32[at + 4] as number] as Info).c];
    };
    /** Replays the Command at word `at` here; where the next is. */
    const replayOne = (at: number): number => {
      const next = at + (words.u32[at + 1] as number);
      if (words.u32[at] === MARK) st[H.realBase] = st[H.realCount] as number;
      else replayRecord(recordAt(at), world, real, took);
      return next;
    };
    for (let from = 0; from < used; ) {
      const { kernels } = world;
      if (!kernels || world.observe) {
        from = replayOne(from);
        continue;
      }
      const least = words.u32[from + 1] as number;
      const want = Math.min(used - from, Math.max(RUN, least));
      if (code[0].length < want) code = wordsFor(Math.min(want * 2, Math.max(RUN, want)));
      const run = Math.min(used - from, code[0].length);
      code[0].set(words.u32.subarray(from, from + run));
      st[H.position] = 0;
      // Until it has got to the end, or to a Command that is not all there.
      for (;;) {
        const status = world.observe ? SLOW : kernels.replay(code[1], run, tick);
        revision++;
        if (status === DONE) break;
        const here = from + (st[H.position] as number);
        const argument = st[H.argument] as number;
        if (status === NEED_LOCATION) loc(argument);
        else if (status === NEED_FREE) roomForFree(1);
        else if (status === FULL) throw full();
        else if (status === NEED_LIST) {
          const pairs = recordAt(here)[1] as readonly Pair[];
          const archetype = spawnedWith(pairs);
          kernels.learnList(argument, st[H.listKey] as number, pairs.length, archetype.id);
        } else if (status === NEED_TRANSITION) {
          const record = recordAt(here) as readonly ["insert" | "remove", Entity, never];
          const { archetype } = locateReal(real(record[1]));
          const c = (record[0] === "insert" ? (record[2] as Pair)[0] : record[2]) as AnyComponent;
          const change = record[0] === "insert" ? inserting(archetype, c) : removing(archetype, c);
          new Uint32Array((options.memory as WebAssembly.Memory).buffer, argument, 8).set([
            archetype.id + 1,
            infoOf(c).dense * 2 + (record[0] === "remove" ? 1 : 0),
            change.to.id,
            change.kept.length / 2,
            change.address,
            change.gainedSlots.length,
            change.address + change.kept.length * 4,
          ]);
        } else st[H.position] = replayOne(here) - from;
      }
      from += st[H.position] as number;
    }
  };
  const locateReal = (e: Entity) => {
    const [archetype] = locate(e);
    return { archetype };
  };

  const stamps = new Map<AnyComponent, Stamps>();
  /** The `structure` of the layout it last adopted. */
  let adopted = -1;
  const world = {
    registry,
    archetypes,
    messages,
    observe: undefined,
    resourceWords: (r: Resource) => resourceAt(r) as Words,
    insertResource(r: AnyResource, value?: unknown) {
      const held = resourceAt(r);
      if (r.object) {
        (held as { object: unknown }).object = value;
        return;
      }
      const words = held as Words;
      words.u32.fill(0);
      for (const [name, field] of Object.entries(r.fields)) {
        const v = (value as Optional<Record<string, unknown>>)?.[name];
        if (v !== undefined) field.write(words, (r.layout.offsets[name] as number) / 4, v);
      }
    },
    resource(r: AnyResource) {
      const held = resourceAt(r);
      if (r.object) return (held as { object: unknown }).object;
      const value: Record<string, unknown> = {};
      for (const [name, field] of Object.entries(r.fields)) {
        value[name] = field.read(held as Words, (r.layout.offsets[name] as number) / 4);
      }
      return value;
    },
    get revision() {
      return revision;
    },
    get structure() {
      return structure;
    },
    get tick() {
      return tick;
    },
    set tick(value: number) {
      tick = value;
    },
    query: (spec: QuerySpec) => bindQuery(world, spec),
    stamps(c: AnyComponent) {
      const found = stamps.get(c) ?? { count: 0 };
      stamps.set(c, found);
      return found;
    },
    spawn(...inits) {
      const archetype = spawnedWith(inits);
      const head = st[H.freeHead] as number;
      const indices = st[H.indices] as number;
      let e: Entity;
      let row: Row;
      try {
        const index = newIndex();
        const generation = loc(index)[(index & locMask) * LOC] as number;
        e = index + generation * INDEX;
        row = place(archetype, e);
      } catch (error) {
        // No room: the index goes back.
        st[H.freeHead] = head;
        st[H.indices] = indices;
        throw error;
      }
      for (let slot = 0; slot < archetype.infos.length; slot++) clear(row[1], row[2], slot);
      for (const [c, value] of inits) write(row, c, value);
      lifecycle(added, e, archetype.tracked);
      world.observe?.("spawn", e, archetype.components);
      attach(e);
      return e;
    },
    insert(e: Entity, c: AnyComponent, value?: unknown) {
      // The same parent again keeps the Entity's place among its siblings.
      const named =
        c !== ChildOf
          ? undefined
          : value instanceof Recorded
            ? (value.field("parent") as Entity)
            : (value as Optional<{ parent?: Entity }>)?.parent;
      const moves = c === ChildOf && !(parentOf(e) === named && listOf(e) !== undefined);
      if (moves) {
        const parent = named ?? 0;
        for (let a: Optional<Entity> = parent; a !== undefined && alive(a); a = parentOf(a)) {
          if (a === e) {
            throw new Error(
              `Entity ${e} cannot be a child of ${parent}, which is itself or its descendant.`,
            );
          }
        }
      }
      let row = locate(e);
      const [from] = row;
      const list = moves ? listOf(e) : undefined;
      const change = inserting(from, c);
      // First, as there may be no room for it.
      if (change.to !== from) row = move(e, row, change);
      if (moves) detach(e, list);
      for (const slot of change.gainedSlots) clear(row[1], row[2], slot);
      write(row, c, value);
      lifecycle(added, e, change.gainedTracked);
      if (change.gainedSlots.length > 0) world.observe?.("insert", e, change.gainedComponents);
      if (moves) attach(e);
    },
    remove(e: Entity, c: AnyComponent) {
      const row = locate(e);
      const [archetype] = row;
      if (!archetype.slots.has(c)) return;
      const list = c === ChildOf ? listOf(e) : undefined;
      const name = c === SceneId ? (read(row, SceneId) as Optional<string>) : undefined;
      // First, as there may be no room for it.
      move(e, row, removing(archetype, c));
      if (c === ChildOf) detach(e, list);
      if (c === SceneId) rename(e, name, undefined);
      if (c.track) lifecycle(removed, e, [infoOf(c)]);
      world.observe?.("remove", e, [c]);
      if (c === ChildOf) attach(e);
    },
    reorder(e: Entity, before?: Entity) {
      const list = listOf(e);
      if (
        before !== undefined &&
        (before === e || !alive(before) || list === undefined || listOf(before) !== list)
      ) {
        throw new Error(
          `Entity ${before} is not a sibling of Entity ${e}, so it cannot go before it.`,
        );
      }
      const to = before === undefined ? 0 : (before >>> 0) + 1;
      if (list === undefined || linkOf((e >>> 0) + 1, NEXT) === to) return;
      detach(e);
      link(e, list, to);
      world.observe?.("reorder", e, [ChildOf]);
    },
    nextSibling(e: Entity) {
      locate(e);
      const next = linkOf((e >>> 0) + 1, NEXT);
      return next === 0 ? undefined : next - 1 + linkOf(next, 0) * INDEX;
    },
    roots() {
      const found: Entity[] = [];
      for (let link = st[H.firstRoot] as number; link !== 0; link = linkOf(link, NEXT)) {
        found.push(link - 1 + linkOf(link, 0) * INDEX);
      }
      return found;
    },
    despawn(e) {
      if (!hasChildren(e)) {
        roomForFree(1);
        detach(e);
        return destroy(e);
      }
      // Breadth first: the Entity, its children, then theirs.
      const doomed = [e];
      for (let i = 0; i < doomed.length; i++) doomed.push(...children(doomed[i] as Entity));
      roomForFree(doomed.length);
      detach(e);
      for (const d of doomed) destroy(d);
    },
    alive,
    children,
    hasChildren,
    forEachChild,
    locate,
    find,
    found,
    sceneIds,
    get: (e: Entity, c: AnyComponent) => read(locate(e), c),
    layout(into) {
      const out = [
        structure,
        pages.length,
        st[H.indices] as number,
        locations.length,
        ...locations,
      ];
      out.push(...resourceAts, archetypes.length);
      // The other threads find them in the tables.
      for (const { changed, infos, chunks } of tables ? [] : archetypes) {
        out.push(changed, infos.length, chunks.length);
        for (const { dense } of infos) out.push(dense);
        for (const c of chunks) out.push(c.id, (c.page as Page).index, c.offset, c.length);
      }
      messages.layout(out);
      // Last, so a thread that has them stops here.
      out.push(assetsChanged, assetKinds.length);
      for (const kind of assetKinds) {
        out.push(kind.length);
        for (let i = 0; i < kind.length; i++) out.push(kind.charCodeAt(i));
      }
      out.push(assetBytes.size);
      for (const [handle, held] of assetBytes) out.push(handle, ...held);
      const words =
        into && into.length >= out.length
          ? into
          : new Float64Array(new SharedArrayBuffer(16 * out.length));
      words.set(out);
      return words;
    },
    pageBuffers: (from: number) => pages.slice(from).map((p) => p.buffer),
    adopt(layout: Float64Array, buffers: readonly ArrayBufferLike[]) {
      let at = 0;
      const next = () => layout[at++] as number;
      const first = adopted < 0;
      revision++;
      structure++;
      const version = next();
      // This World's own Pages are never used once it adopts another's.
      if (first) pages.length = locations.length = locPages.length = 0;
      for (let i = pages.length, n = next(); i < n; i++) {
        const buffer = buffers[i] as ArrayBufferLike;
        const end = buffer.byteLength;
        // This thread hands out none of it, so where it starts does not matter.
        pages.push({ index: i, buffer, base: 0, end, top: end, free: new Map() });
      }
      const indices = next();
      if (!tables) st[H.indices] = indices;
      for (let i = 0, n = next(); i < n; i += 2) {
        const page = next();
        const base = next();
        if (i < locations.length) continue;
        locations.push(page, base);
        locPages.push(new Uint32Array((pages[page] as Page).buffer, base, pageBytes / 4));
      }
      for (const r of podResources) {
        const page = next();
        const offset = next();
        // Resources never move, so their views are made once.
        if (first) resourceWordsAt(r, (pages[page] as Page).buffer, offset);
      }
      const dense = [...infos.values()];
      const count = next();
      for (let a = archetypes.length; tables && a < count; a++) {
        const slots = (tables.archetypes[a * ARCHETYPE + A.slots] as number) / 4;
        const words = wordsTo((slots + dense.length) * 4);
        archetypeOf(dense.filter((i) => words[slots + i.dense] !== 0));
      }
      for (let a = 0; !tables && a < count; a++) {
        const changed = next();
        const from = at + 2;
        const chunksFrom = from + next();
        const end = chunksFrom + next() * 4;
        at = end;
        if (changed <= adopted) continue;
        const members = [...layout.slice(from, chunksFrom)];
        const archetype = archetypes[a] ?? archetypeOf(members.map((d) => dense[d] as Info));
        archetype.chunks.length = 0;
        for (at = chunksFrom; at < end; ) {
          const [id, p, offset, length] = [next(), next(), next(), next()] as const;
          const known = chunkTable[id];
          const chunk =
            known &&
            known.slots === archetype.slots &&
            known.page?.index === p &&
            known.offset === offset
              ? known
              : chunkAt(archetype, pages[p] as Page, offset, id);
          chunk.length = length;
          chunkTable[id] = chunk;
          archetype.chunks.push(chunk);
        }
      }
      at = messages.adopt(layout, at);
      if (next() > adopted) {
        assetKinds.length = 0;
        for (let n = next(); n > 0; n--) {
          const codes = Array.from({ length: next() }, next);
          assetKinds.push(String.fromCharCode(...codes));
        }
        assetBytes.clear();
        for (let n = next(); n > 0; n--) {
          assetBytes.set(next(), [next(), next(), next(), next(), next()]);
        }
        for (const [handle, [known]] of decoded) {
          if (assetBytes.get(handle)?.[3] !== known) decoded.delete(handle);
        }
      }
      adopted = version;
    },
    assetData,
    infoFor: (c: AnyComponent) => infos.get(c),
    replay: (buffer: WordBuffer) => replayWords(buffer),
    kernels,
    threadMemory: () => {
      return reserve(options.memory as WebAssembly.Memory, THREAD_BYTES)[1];
    },
  } as WorldData;
  return world;
}
