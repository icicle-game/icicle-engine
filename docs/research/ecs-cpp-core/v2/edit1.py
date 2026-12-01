import os,re
B=os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/")
s=open(B+"world.ts").read()
def R(a,b,cnt=1):
    global s
    assert s.count(a)>=1,("MISSING",a[:80])
    assert cnt==0 or s.count(a)==cnt,("COUNT",s.count(a),a[:80])
    s=s.replace(a,b)
R('''  DONE,
  EMPTIED,
  H,''','''  DONE,
  H,''')
R('''  NEED_CHUNK,
''','')
R('''  readonly memory?: Optional<WebAssembly.Memory>;
}
''','''  readonly memory?: Optional<WebAssembly.Memory>;
  /** Another thread's World made what is there, whose layouts this one adopts. */
  readonly attached?: boolean;
}
''')
R('''  /** Byte offset of each slot's column within a Chunk. */
  readonly offsets: readonly number[];''','''  /** Byte offset of each slot's column within a Chunk. */
  readonly offsets: readonly number[];
  /** Whether a slot is an Object Component's. */
  readonly objects: boolean;''')
R('''export interface ChunkData extends Chunk {
  length: number;
  /** Its slot in the location table's Chunk column. */
  readonly id: number;
  /** The slot of each Component of its Archetype. */
  readonly slots: ReadonlyMap<AnyComponent, number>;
  readonly page: Page;
  readonly offset: number;
  /** By Archetype slot. */
  readonly columns: readonly Optional<Column>[];
  readonly held: readonly Optional<unknown[]>[];
  /** By Archetype slot: the change tick of the last write access to that column. */
  readonly ticks: Uint32Array;
}
''','''/** A Chunk's words: its first byte, its length, its Archetype, and another number each time it gets one. */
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
''')
# ChunkData columns: sparse array -> prefilled to keep elements packed
s=s.replace("chunk.columns[slot]","chunk.columnAt(slot)").replace("src.columns[s]","src.columnAt(s)").replace("(dst.columns[d] as Column)","(dst.columnAt(d) as Column)")
# ---- memory
a=s.index("  let heap = HEAP;\n"); b=s.index("  /** Counters that native/ecs.cpp shares. */")
s=s[:a]+'''  /** Zeroed bytes for good, and where they are. */
  const reserve = (memory: WebAssembly.Memory, bytes: number): [ArrayBufferLike, number] => {
    const base = st[H.heap] as number;
    const end = roundUp(64, base + bytes);
    if (end > 2 ** 32) throw new RangeError("The World's Pages are over 4 GiB.");
    st[H.heap] = end;
    const missing = end - memory.buffer.byteLength;
    // Growing leaves the buffers handed out before as they are.
    if (missing > 0) memory.grow(Math.ceil(missing / 65536));
    return [memory.buffer as ArrayBufferLike, base];
  };
'''+s[b:]
a=s.index("  /** Counters that native/ecs.cpp shares. */"); b=s.index("  /** Words of memory for native/ecs.cpp, and their address; kept for good. */")
st='''  /** Counters that native/ecs.cpp shares. */
  const st = options.memory
    ? new Uint32Array(options.memory.buffer, HEADER, H.words)
    : new Uint32Array(H.words);
'''
s=s[:a]+s[b:]
R("  let structure = 0;\n  const pages: Page[] = [];\n",st+"  const attached = options.attached ?? false;\n  if (options.memory && !attached) st[H.heap] = HEAP;\n  let structure = 0;\n  const pages: Page[] = [];\n")
R('''    return [new Uint32Array(buffer, base, n), base];
  };
''','''    return [new Uint32Array(buffer, base, n), base];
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
''')
R('''    for (const archetype of spares.get(bytes) ?? []) {
      const { id, page, offset } = takeSpare(archetype) as ChunkData;
      freeChunkIds.push(id);
      return [page, offset];
    }''','''    for (const archetype of spares.get(bytes) ?? []) {
      const { id, page, offset } = takeSpare(archetype) as ChunkData;
      freeChunkIds.push(id);
      return [page as Page, offset];
    }''')
# locations: own growable table kept small
R('''        // Room for the next too, so that one that is missing reads as 0.
        locationTable.at(locPages.length + 1, 0);
        locationTable.at(locPages.length, 0)[0] = base;
        st[1] = locShift;
        st[2] = locMask;''','''        // Room for the next too, so that one that is missing reads as 0.
        if (locPages.length + 1 >= pageBases.length) {
          const [grown, address] = wordsFor(Math.max(64, pageBases.length * 2));
          grown.set(pageBases);
          pageBases = grown;
          st[H.locations] = address;
        }
        pageBases[locPages.length] = base;
        st[H.shift] = locShift;
        st[H.mask] = locMask;''')
R('''  const locations: number[] = [];
''','''  const locations: number[] = [];
  /** Where each is, for native/ecs.cpp. */
  let pageBases: Uint32Array = new Uint32Array();
''')
# archetypes
a=s.index("    const slots = new Map(sorted.map((info, slot) => [info.c, slot]));\n    const archetype: ArchetypeData = {"); b=s.index("  const transition = (from: ArchetypeData")
s=s[:a]+'''    const slots = new Map(sorted.map((info, slot) => [info.c, slot]));
    const id = archetypes.length;
    const bytes = roundUp(16, end);
    const chunks = tables && chunksOf(id, tables.archetypes);
    const archetype: ArchetypeData = {
      id,
      infos: sorted,
      slots,
      offsets,
      objects: sorted.some((i) => i.c.object),
      bytes,
      components: sorted.map((i) => i.c),
      has: (c) => slots.has(c),
      ...(chunks ? {} : { chunks: [] }),
      changed: ++structure,
      tracked: sorted.filter((i) => i.c.track),
      spare: undefined,
      inserting: new Map(),
      removing: new Map(),
    } as unknown as ArchetypeData;
    if (chunks) Object.defineProperty(archetype, "chunks", { get: chunks, enumerable: true });
    archetypes.push(archetype);
    byKey.set(key, archetype);
    if (tables && !attached) {
      if (id >= ARCHETYPES) throw new RangeError(`A World has at most ${ARCHETYPES} Archetypes.`);
      const of = (id: string) => sorted.findIndex((i) => i.c.id === id);
      const column = (id: string) => (of(id) < 0 ? 0 : (offsets[of(id)] as number));
      const tickOf = (id: string) => (of(id) < 0 ? 0 : rows * 8 + of(id) * 4);
      const [t, g] = ["icicle.Transform", "icicle.GlobalTransform"] as const;
      const [own, address] = wordsFor(sorted.length * 2 + entries.length);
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
  /** Reads an Archetype's Chunks from the table, again when there are others. */
  const chunksOf = (id: number, table: Uint32Array): (() => ChunkData[]) => {
    const list: ChunkData[] = [];
    let seen = 0;
    const at = id * ARCHETYPE;
    return () => {
      const version = table[at + A.version] as number;
      if (version === seen) return list;
      seen = version;
      const n = table[at + A.chunkCount] as number;
      const from = table[at + A.chunks] as number;
      const words = wordsTo(from + n * 4);
      list.length = n;
      for (let i = 0; i < n; i++) list[i] = chunkOf(words[from / 4 + i] as number);
      return list;
    };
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

'''+s[b:]
# chunks
a=s.index("  /** Tells native/ecs.cpp which Chunk is an Archetype's last. */"); b=s.index("  const holders = new Map<string, Set<Entity>>();")
s=s[:a]+'''  const newChunk = (archetype: ArchetypeData): ChunkData => {
    if (kernels) return chunkOf(kernels.addChunk(archetype.id) >>> 0);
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

'''+s[b:]
R('''    found.chunk = chunkTable[words[at + 2] as number] as ChunkData;
''','''    const chunk = chunkTable[words[at + 2] as number];
    found.chunk = chunk?.current ? chunk : chunkOf(words[at + 2] as number);
''')
s=s.replace("    noteLength(chunk);\n","").replace("    noteLength(tail);\n","")
R('''    const tail = archetype.chunks.pop() as ChunkData;
    if (options.memory) noteTail(archetype);
    if (!archetype.spare) {''','''    if (kernels) {
      kernels.dropChunk(archetype.id);
      return;
    }
    const tail = archetype.chunks.pop() as ChunkData;
    if (!archetype.spare) {''')
R("    const { free } = tail.page;\n","    const { free } = tail.page as Page;\n")
# replay
R('''    const kernels = world.kernels as Kernels;
    if (code[0]''','''    const kernels = world.kernels as Kernels;
    structure++;
    if (code[0]''')
a=s.index("      if (dirty[0].length < archetypes.length) {"); b=s.index("      else if (status === NEED_LOCATION) loc(argument);")
s=s[:a]+'''      const at = st[H.position] as number;
      if (at >= used) break;
      const status = world.observe ? -1 : kernels.replay(code[1], used, tick);
      revision++;
      if (status === DONE) break;
      const here = st[H.position] as number;
      const argument = st[H.argument] as number;
      if (status === NEED_LOCATION) loc(argument);
'''+s[b+len("      else if (status === NEED_LOCATION) loc(argument);\n"):]
a=s.index("        const list = new Uint32Array((options.memory as WebAssembly.Memory).buffer, argument, 32);"); b=s.index("      } else if (status === NEED_TRANSITION) {")
s=s[:a]+'''        const archetype = spawnedWith(pairs);
        kernels.learnList(argument, st[H.listKey] as number, pairs.length, archetype.id);
'''+s[b:]
R("  let dirty: [Uint32Array, number] = [new Uint32Array(), 0];\n","")
# layout
R('''      for (const { changed, infos, chunks } of archetypes) {
        out.push(changed, infos.length, chunks.length);
        for (const { dense } of infos) out.push(dense);
        for (const c of chunks) out.push(c.id, c.page.index, c.offset, c.length);
      }''','''      // The other threads find them in the tables.
      for (const { changed, infos, chunks } of tables ? [] : archetypes) {
        out.push(changed, infos.length, chunks.length);
        for (const { dense } of infos) out.push(dense);
        for (const c of chunks) out.push(c.id, (c.page as Page).index, c.offset, c.length);
      }''')
R('''      st[H.indices] = next();
      for (let i = 0, n = next(); i < n; i += 2) {''','''      const indices = next();
      if (!tables) st[H.indices] = indices;
      for (let i = 0, n = next(); i < n; i += 2) {''')
R('''      for (let a = 0, n = next(); a < n; a++) {
        const changed = next();''','''      const count = next();
      for (let a = archetypes.length; tables && a < count; a++) {
        const slots = (tables.archetypes[a * ARCHETYPE + A.slots] as number) / 4;
        const words = wordsTo((slots + dense.length) * 4);
        archetypeOf(dense.filter((i) => words[slots + i.dense] !== 0));
      }
      for (let a = 0; !tables && a < count; a++) {
        const changed = next();''')
R('''            known.page.index === p &&''','''            known.page?.index === p &&''')
R('''    kernels: undefined,
    threadMemory''','''    kernels,
    threadMemory''')
a=s.index("  if (options.memory) {\n    st[H.rows] = rows;\n    const [strides, at]"); 
b=s.index("  if (options.memory) world.kernels = createKernels(options.memory, world.threadMemory());\n")
s=s[:a]+s[b+len("  if (options.memory) world.kernels = createKernels(options.memory, world.threadMemory());\n"):]
open(B+"world.ts","w").write(s)

k=open(B+"kernels.ts").read()
a=k.index("  replay(code: number"); b=k.index("/** Words of the Header")
k=k[:a]+'''  replay(code: number, end: number, tick: number): number;
  learnList(list: number, code: number, count: number, archetype: number): void;
  /** Gives an Archetype another Chunk, its last; its id. */
  addChunk(archetype: number): number;
  /** Takes an Archetype's last Chunk, which is empty. */
  dropChunk(archetype: number): void;
}

'''+k[b:]
a=k.index("/** Words of the Header"); b=k.index("/** Commands as words:")
names="locations shift mask chunks archetypes masks - - - firstRoot lastRoot indices freeHead freeTail free freeMask rows strides lists transitions position argument structure listKey reals realCount heap blockAt blockEnd pageBytes sizes chunkCount chunkLimit stamps".split()
used=["locations","shift","mask","chunks","archetypes","masks","firstRoot","lastRoot","indices","freeHead","freeTail","free","freeMask","rows","strides","lists","transitions","position","argument","listKey","reals","realCount","heap","pageBytes","sizes","chunkLimit"]
k=k[:a]+'''/** Words of the Header in native/ecs.cpp. */
export const H: Readonly<
  Record<
'''+"".join(f'    | "{n}"\n' for n in used)+'''    | "words",
    number
  >
> = {
'''+"".join(f"  {n}: {names.index(n)},\n" for n in used)+'''  words: 64,
};
/** Words of an Archetype in native/ecs.cpp, how many, and of how many there is room for. */
export const A: Readonly<
  Record<"slots" | "version" | "chunks" | "chunkCount" | "bytes" | "childOf", number>
> = { slots: 8, version: 10, chunks: 11, chunkCount: 12, bytes: 15, childOf: 19 };
export const ARCHETYPE = 32;
export const ARCHETYPES: number = 2 ** 16;
/** Of how many Chunks there is room for. */
export const CHUNKS: number = 2 ** 18;
/** Words of a SpawnList in native/ecs.cpp, and how many of them there are. */
export const LIST = 96;
export const LISTS = 1024;
/** What `replay` returns. */
export const DONE = 0;
export const NEED_LIST = 2;
export const NEED_TRANSITION = 3;
export const NEED_LOCATION = 4;
'''+k[b:]
k=k.replace("const MAX_PAGES = 2 ** 14;","const MAX_PAGES = 2 ** 16;")
k=k.replace('''    replay: exports.replay as Kernels["replay"],
''','''    replay: exports.replay as Kernels["replay"],
    learnList: exports.learnList as Kernels["learnList"],
    addChunk: exports.addChunk as Kernels["addChunk"],
    dropChunk: exports.dropChunk as Kernels["dropChunk"],
''')
open(B+"kernels.ts","w").write(k)
w=open(B+"world.ts").read()
w=w.replace("import {\n  createKernels,","import {\n  A,\n  ARCHETYPE,\n  ARCHETYPES,\n  CHUNKS,\n  createKernels,",1).replace("  type Kernels,\n","  type Kernels,\n  LIST,\n  LISTS,\n",1)
open(B+"world.ts","w").write(w)
q=open(B+"query.ts").read()
q=q.replace("cursor.column = chunk.columns[slot] as Column;","cursor.column = chunk.columnAt(slot) as Column;")
open(B+"query.ts","w").write(q)
t=open(B+"task-worker.ts").read()
t=t.replace("const world = createWorld(registry) as WorldData;","const world = createWorld(registry, {\n    memory: init.memory,\n    attached: init.memory !== undefined,\n  }) as WorldData;")
open(B+"task-worker.ts","w").write(t)
b=open(os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/scripts/build-wasm.sh")).read()
b=b.replace("--max-memory=1073741824","--max-memory=4294967296").replace("  -Wl,--export-dynamic\n","")
b=b.replace("--export=__stack_pointer \\\n","--export=__stack_pointer\n")
open(os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/scripts/build-wasm.sh"),"w").write(b)
