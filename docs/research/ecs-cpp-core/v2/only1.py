import re
t=''
def sub(a,b,n=1):
    global t
    assert t.count(a)==n,(t.count(a),a); t=t.replace(a,b)
def cut(a,b,new=''):
    global t
    assert t.count(a)==1,(t.count(a),a); i=t.index(a); j=t.index(b,i); t=t[:i]+new+t[j:]
S='packages/core/src/'
# ---- world.ts
p=S+'world.ts'; t=open(p).read()
sub('''  /** Pages are SharedArrayBuffers, so Task Pool Workers can see them. */
  readonly shared?: boolean;
  /** The Pages are in this memory instead, where native/ecs.cpp reads them. */
  readonly memory?: Optional<WebAssembly.Memory>;
  /** Another thread's World made what is there, whose layouts this one adopts. */
  readonly attached?: boolean;
''','''  /** What the Pages are in; memory of its own without it. */
  readonly memory?: WebAssembly.Memory;
  /** This thread's own part of `memory`, which is another thread's World's, whose layouts this one adopts. */
  readonly thread?: number;
''')
sub('''  /** Bytes per Page; a Chunk larger than this gets a Page of its own size. */''','''  /** Bytes per Page; what is larger than this gets a Page of its own size. */''')
cut('interface Page {','/** A Chunk\'s words')
sub('''  /** The Page it is in, unless native/ecs.cpp keeps it. */
  readonly page: Optional<Page>;
  readonly offset: number;
''','''  /** Its first byte in the memory. */
  readonly offset: number;
''')
sub('''    page: Optional<Page>,
    offset: number,''','''    offset: number,''')
sub('''    this.page = page;
''','')
sub('''  /** How many they are. */
  readonly chunkCount: number;
  /** What `structure` was once its Chunks or their rows last changed. */
  changed: number;
  readonly tracked: readonly Info[];
  /** A Chunk it emptied and may fill again, its views with it; no one else uses its bytes meanwhile. */
  spare: Optional<ChunkData>;
''','''  /** How many they are. */
  readonly chunkCount: number;
  readonly tracked: readonly Info[];
''')
sub('''  changed = 0;
  spare: Optional<ChunkData>;
  readonly inserting: Map<AnyComponent, Transition> = new Map();''','''  readonly inserting: Map<AnyComponent, Transition> = new Map();''')
sub('''  private readonly table: Optional<Uint32Array>;''','''  private readonly table: Uint32Array;''')
sub('''    table: Optional<Uint32Array>,
''','''    table: Uint32Array,
''')
cut('''  get chunkCount(): number {
    const { table } = this;''','''    return this.list;
  }
}
''','''  get chunkCount(): number {
    return this.table[this.version + A.chunkCount - A.version] as number;
  }
  get chunks(): ChunkData[] {
    const version = this.table[this.version] as number;
    if (version !== this.listed) {
      this.listed = version;
      this.listChunks(this.id, this.list);
    }
''')
sub('''   * Where everything a Task Pool Worker reads lives in the Pages, in shared memory: in `into` when
   * it has room, so no thread may still read that.
   */
  layout(into?: Float64Array): Float64Array;
  /** The memory of the Pages from index `from` on, in allocation order. */
  pageBuffers(from: number): ArrayBufferLike[];
  /**
   * Takes the layout of another thread's World over the same Pages, which `pages` lists in order;
   * what did not change since the last one it took stays as it is.
   */
  adopt(layout: Float64Array, pages: readonly ArrayBufferLike[]): void;''','''   * Where what a Task Pool Worker reads is in the Pages, as far as it is not in tables there itself:
   * in `into` when it has room, so no thread may still read that.
   */
  layout(into?: Float64Array): Float64Array;
  /** Takes the layout of another thread's World; what did not change since the last one it took stays as it is. */
  adopt(layout: Float64Array): void;''')
sub('''  /** native/ecs.cpp on this thread, when the Pages are in its memory. */
  kernels: Optional<Kernels>;''','''  /** native/ecs.cpp on this thread. */
  readonly kernels: Kernels;''')
sub('''/** Where an Asset's data is in the Pages: [Page, byte offset, bytes, version, index of its Asset Kind]. */
type AssetBytes = readonly [number, number, number, number, number];''','''/** Where an Asset's data is in the Pages: [address, bytes, version, index of its Asset Kind]. */
type AssetBytes = readonly [number, number, number, number];''')
cut('''  /** Counters that native/ecs.cpp shares. */
  const st =''','''  /** Words of memory for native/ecs.cpp, and their address; kept for good. */''','''  const memory = options.memory ?? pageMemory();
  const attached = options.thread !== undefined;
  /** Counters that native/ecs.cpp shares. */
  const st = new Uint32Array(memory.buffer, HEADER, H.words);
  if (!attached) st[H.heap] = HEAP;
  let structure = 0;
  /** Zeroed bytes for good: their address. */
  const reserve = (bytes: number): number => {
    if (attached) throw new Error("Only the thread that made a World makes it larger.");
    const base = st[H.heap] as number;
    const end = roundUp(64, base + bytes);
    if (end >= 2 ** 32) throw new RangeError("The World's Pages are full: they are 4 GiB.");
    const missing = end - memory.buffer.byteLength;
    // Growing leaves the buffers handed out before as they are.
    if (missing > 0) memory.grow(Math.ceil(missing / 65536));
    st[H.heap] = end;
    return base;
  };
''')
sub('''    const [buffer, base] = reserve(options.memory as WebAssembly.Memory, n * 4);
    return [new Uint32Array(buffer, base, n), base];''','''    const base = reserve(n * 4);
    return [new Uint32Array(memory.buffer, base, n), base];''')
sub('''      const memory = options.memory as WebAssembly.Memory;
      // A thread''','''      // A thread''')
sub('''    return memoryWords;
  };
  if (options.memory && !attached) {
    st[H.rows]''','''    return memoryWords;
  };
  const viewsOf = (at: number, words: number): Words => {
    const { buffer } = wordsTo(at + words * 4);
    return {
      f32: new Float32Array(buffer, at, words),
      u32: new Uint32Array(buffer, at, words),
      i32: new Int32Array(buffer, at, words),
    };
  };
  if (!attached) {
    st[H.rows]''')
sub('''  /** What native/ecs.cpp knows of Chunks and Archetypes, if it is used. */
  const tables = options.memory && {
    chunks: new Uint32Array(options.memory.buffer, st[H.chunks], CHUNKS * CHUNK),
    archetypes: new Uint32Array(options.memory.buffer, st[H.archetypes], ARCHETYPES * ARCHETYPE),
  };
''','''  /** What native/ecs.cpp knows of Chunks and Archetypes. */
  const tables = {
    chunks: new Uint32Array(memory.buffer, st[H.chunks], CHUNKS * CHUNK),
    archetypes: new Uint32Array(memory.buffer, st[H.archetypes], ARCHETYPES * ARCHETYPE),
  };
''')
cut('''  const kernels =
    options.memory''','''  /** Freed indices, reused first''','''  const kernels = createKernels(memory, options.thread ?? reserve(THREAD_BYTES));
  /** Addresses given back, by how many bytes are there. */
  const freed = new Map<number, number[]>();
  /** A Page's bytes that are not handed out yet. */
  let blockAt = 0;
  let blockEnd = 0;
  // shortcut: only what has the same byte size is reused; coalesce free space if Pages fragment.
  const allocate = (bytes: number): number => {
    const reused = freed.get(bytes)?.pop();
    if (reused !== undefined) return reused;
    if (bytes > pageBytes) return reserve(bytes);
    if (blockEnd - blockAt < bytes) {
      blockAt = reserve(pageBytes);
      blockEnd = blockAt + pageBytes;
    }
    blockAt += bytes;
    return blockAt - bytes;
  };
  const release = (at: number, bytes: number): void => {
    if (!freed.get(bytes)?.push(at)) freed.set(bytes, [at]);
  };

  // Location Pages start zeroed: every index's first generation is 0.
  const locPages: Uint32Array[] = [];
  /** Where each is, for native/ecs.cpp and the other threads. */
  let pageBases: Uint32Array = new Uint32Array();
  // A power of two, so an index splits into its place by bits.
  const locShift = Math.max(0, Math.floor(Math.log2(pageBytes / 4 / LOC)));
  const locMask = 2 ** locShift - 1;
  /** The location table's words an index is in, new ones if need be. */
  const loc = (index: number): Uint32Array => {
    const page = index >>> locShift;
    while (locPages.length <= page) {
      // Room for the next too, so that one that is missing reads as 0.
      if (locPages.length + 1 >= pageBases.length) {
        const [grown, address] = wordsFor(Math.max(64, pageBases.length * 2));
        grown.set(pageBases);
        pageBases = grown;
        st[H.locations] = address;
      }
      const [words, base] = wordsFor(LOC << locShift);
      pageBases[locPages.length] = base;
      st[H.shift] = locShift;
      st[H.mask] = locMask;
      locPages.push(words);
    }
    return locPages[page] as Uint32Array;
  };
  /** Those of an index that another thread made. */
  const locOf = (page: number): Uint32Array => {
    const bases = st[H.locations] as number;
    const base = wordsTo(bases + (page + 1) * 4)[bases / 4 + page] as number;
    const words = viewsOf(base, LOC << locShift).u32;
    locPages[page] = words;
    return words;
  };
''')
sub('''options.memory ? wordsFor(size) : [new Uint32Array(size), 0];''','''wordsFor(size);''')
sub('''  const locWords = (index: number): Uint32Array => locPages[index >>> locShift] as Uint32Array;''','''  const locWords = (index: number): Uint32Array =>
    locPages[index >>> locShift] ?? locOf(index >>> locShift);''')
sub('''  const freeChunkIds: number[] = [];
''','')
sub('''    if (tables && id >= ARCHETYPES) {''','''    if (id >= ARCHETYPES) {''')
sub('''    const [own, address] =
      tables && !attached ? wordsFor(sorted.length * 2 + entries.length) : [new Uint32Array(), 0];
''','''    const [own, address] = attached
      ? [new Uint32Array(), 0]
      : wordsFor(sorted.length * 2 + entries.length);
''')
sub('''      tables?.archetypes,
      listChunks,
    );
    archetype.changed = ++structure;
''','''      tables.archetypes,
      listChunks,
    );
    structure++;
''')
sub('''    if (tables && !attached) {
      const of''','''    if (!attached) {
      const of''')
sub('''    const table = (tables as NonNullable<typeof tables>).archetypes;
''','''    const table = tables.archetypes;
''')
sub('''    const words = (tables as NonNullable<typeof tables>).chunks;
''','''    const words = tables.chunks;
''')
sub('new ChunkData(archetype, buffer, undefined, offset, rows, id, words, at)','new ChunkData(archetype, buffer, offset, rows, id, words, at)')
sub('''    let address = 0;
    if (options.memory) {
      const [own, at] = wordsFor(kept.length + gainedSlots.length + 1);
      own.set(kept);
      own.set(gainedSlots, kept.length);
      address = at;
    }
''','''    const [own, address] = wordsFor(kept.length + gainedSlots.length + 1);
    own.set(kept);
    own.set(gainedSlots, kept.length);
''')
cut('''    if (kernels) {
      const id = kernels.addChunk''','''  const holders =''','''    const id = kernels.addChunk(archetype.id) >>> 0;
    if (id === 0) throw full();
    // Now, for those who go over the Archetype's Chunks meanwhile.
    return archetype.chunks.at(-1) as ChunkData;
  };

''')
sub('''archetype.changed = ++structure;''','''structure++;''',2)
cut('''    if (kernels) {
      kernels.dropChunk''','''  const move = ''','''    kernels.dropChunk(archetype.id);
    // Now, for those who go over the Archetype's Chunks meanwhile.
    void archetype.chunks;
  };

''')
sub('''  /** Page and byte offset of each POD Resource's value. */
  const resourceAts: number[] = [];
  const resourceWordsAt = (r: Resource, buffer: ArrayBufferLike, offset: number): void => {
    const words = Math.max(1, r.layout.size / 4);
    resources.set(r, {
      f32: new Float32Array(buffer, offset, words),
      u32: new Uint32Array(buffer, offset, words),
      i32: new Int32Array(buffer, offset, words),
    });
  };''','''  /** The address of each POD Resource's value. */
  const resourceAts: number[] = [];
  const resourceWordsAt = (r: Resource, at: number): void => {
    resources.set(r, viewsOf(at, Math.max(1, r.layout.size / 4)));
  };''')
sub('''      const [page, offset] = allocate(roundUp(16, Math.max(4, r.layout.size)));
      podResources.push(r);
      resourceAts.push(page.index, offset);
      resourceWordsAt(r, page.buffer, offset);''','''      const at = allocate(roundUp(16, Math.max(4, r.layout.size)));
      podResources.push(r);
      resourceAts.push(at);
      resourceWordsAt(r, at);''')
sub('''      allocate(bytes) {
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
''','''      allocate(bytes) {
        structure++;
        return allocate(bytes);
      },
      release(at, bytes) {
        structure++;
        release(at, bytes);
      },
      views: viewsOf,
''')
sub('''        const [page, offset, length] = held;
        const { free } = pages[page] as Page;
        const size = roundUp(16, Math.max(16, length));
        if (!free.get(size)?.push(offset)) free.set(size, [offset]);
        assetBytes.delete(handle);''','''        release(held[0], roundUp(16, Math.max(16, held[1])));
        assetBytes.delete(handle);''')
sub('''      const [page, offset] = allocate(roundUp(16, Math.max(16, bytes.length)));
      new Uint8Array(page.buffer, offset, bytes.length).set(bytes);''','''      const at = allocate(roundUp(16, Math.max(16, bytes.length)));
      new Uint8Array(memory.buffer, at, bytes.length).set(bytes);''')
sub('''      assetBytes.set(handle, [page.index, offset, bytes.length, ++assetVersion, k]);''','''      assetBytes.set(handle, [at, bytes.length, ++assetVersion, k]);''')
sub('''assetKinds[held[4]] !== kind''','''assetKinds[held[3]] !== kind''')
sub('''      const [page, offset, length, version] = held;''','''      const [at, length, version] = held;''')
sub('''      // A copy: the Pages may be shared memory, which decoders like TextDecoder refuse.
      const data = decode(new Uint8Array((pages[page] as Page).buffer, offset, length).slice());''','''      // A copy: the Pages are shared memory, which decoders like TextDecoder refuse.
      const data = decode(new Uint8Array(wordsTo(at + length).buffer, at, length).slice());''')
sub('''      reals = options.memory ? wordsFor(n) : [new Uint32Array(n), 0];''','''      reals = wordsFor(n);''')
sub('''      const { kernels } = world;
      if (!kernels || world.observe) {''','''      if (world.observe) {''')
sub('''(options.memory as WebAssembly.Memory).buffer, argument''','''memory.buffer, argument''')
cut('''      const out = [
        structure,
        pages.length,''','''      messages.layout(out);''','''      const out = [structure, ...resourceAts, archetypes.length];
''')
cut('''    pageBuffers: (from''','''      for (const r of podResources) {''','''    adopt(layout: Float64Array) {
      let at = 0;
      const next = () => layout[at++] as number;
      const first = adopted < 0;
      revision++;
      structure++;
      const version = next();
''')
sub('''        const page = next();
        const offset = next();
        // Resources never move, so their views are made once.
        if (first) resourceWordsAt(r, (pages[page] as Page).buffer, offset);''','''        const at = next();
        // Resources never move, so their views are made once.
        if (first) resourceWordsAt(r, at);''')
sub('''a = archetypes.length; tables && a < count; a++''','''a = archetypes.length; a < count; a++''')
cut('''      for (let a = 0; !tables && a < count; a++) {''','''      at = messages.adopt''')
sub('''assetBytes.set(next(), [next(), next(), next(), next(), next()]);''','''assetBytes.set(next(), [next(), next(), next(), next()]);''')
sub('''assetBytes.get(handle)?.[3] !== known''','''assetBytes.get(handle)?.[2] !== known''')
sub('''    threadMemory: () => {
      return reserve(options.memory as WebAssembly.Memory, THREAD_BYTES)[1];
    },''','''    threadMemory: () => reserve(THREAD_BYTES),''')
sub("  NEED_TRANSITION,\n  RECORD,","  NEED_TRANSITION,\n  pageMemory,\n  RECORD,")
open(p,'w').write(t)
# ---- message.ts
p=S+'message.ts'; t=open(p).read()
sub('''  allocate(bytes: number): readonly [number, number];
  release(page: number, offset: number, bytes: number): void;
  buffer(page: number): ArrayBufferLike;''','''  allocate(bytes: number): number;
  release(at: number, bytes: number): void;
  views(at: number, words: number): Words;''')
cut('''  const segment = (log: Log, at''','''  return {
    write(m, value) {''','''  const segment = (log: Log, at: number) => ({
    at,
    words: source.views(at, log.per * log.stride),
  });
''')
sub('''          const [page, offset] = (log.segments.shift() as Log["segments"][number]).at;
          source.release(page, offset, log.bytes);''','''          const { at } = log.segments.shift() as Log["segments"][number];
          source.release(at, log.bytes);''')
sub('''out.push(at[0], at[1]);''','''out.push(at);''')
sub('''          const place = [layout[at++] as number, layout[at++] as number] as const;
''','''          const place = layout[at++] as number;
''')
open(p,'w').write(t)
# ---- kernels.ts
p=S+'kernels.ts'; t=open(p).read()
cut('''/** Shared memory for a World's Pages;''','''let compiled:''','''/**
 * Shared memory for a World's Pages; every thread's views stay as they are when it grows. Pages that
 * are not cross-origin isolated have it too, only not as a SharedArrayBuffer to make or to send.
 */
export const pageMemory = (): WebAssembly.Memory =>
  new WebAssembly.Memory({ initial: FIRST_PAGES, maximum: MAX_PAGES, shared: true });

''')
sub('''/** Room for the tables, so that where there is none TypeScript does it all. */
''','''/** Room for the tables. */
''')
open(p,'w').write(t)
# ---- app / pool / worker
p=S+'app.ts'; t=open(p).read()
sub('''import { pageMemory } from "./kernels.ts";
''','')
i=t.index("  // A third-party Executor may take the Task Pool, which needs"); j=t.index("\n\n",i); print(t[i:j])
t=t[:i]+"  const world = createWorld(registry) as WorldData;"+t[j:]
sub('''          ...(world.kernels && {
            memory: world.kernels.memory,
            threads: Array.from({ length: workers }, () => world.threadMemory()),
          }),
''','''          memory: world.kernels.memory,
          threads: Array.from({ length: workers }, () => world.threadMemory()),
''')
open(p,'w').write(t)
p=S+'task-pool.ts'; t=open(p).read()
sub('''  readonly memory?: WebAssembly.Memory;
  readonly threads?: readonly number[];''','''  readonly memory: WebAssembly.Memory;
  readonly threads: readonly number[];''')
sub('''  readonly thread?: Optional<number>;''','''  readonly thread: number;''')
sub('''thread: init.threads?.[i],''','''thread: init.threads[i] as number,''')
sub('''  /** Pages this Worker has not got yet, in allocation order. */
  readonly pages?: readonly ArrayBufferLike[];
''','')
sub('return { ...fixed, pages: 0, structure: -1, sent, out };','return { ...fixed, structure: -1, sent, out };')
sub('''    const pages = fresh ? on.pageBuffers(w.pages) : [];
''','')
sub('''      pages.length === 0 &&
''','')
sub('''    w.pages += pages.length;
''','')
sub('''        ...(pages.length > 0 && { pages }),
''','')
open(p,'w').write(t)
p=S+'task-worker.ts'; t=open(p).read()
sub('''import { createKernels } from "./kernels.ts";
''','')
sub('''  readonly pages: ArrayBufferLike[];
''','')
sub('''    pages: [],
''','')
sub('''    if (m.pages) s.pages.push(...m.pages);
''','')
sub('s.world.adopt(m.layout, s.pages)','s.world.adopt(m.layout)')
cut('''  const world = createWorld(registry, {''','''  const rested = ''','''  const world = createWorld(registry, { memory: init.memory, thread: init.thread }) as WorldData;
''')
open(p,'w').write(t)
p=S+'transform.ts'; t=open(p).read()
open(p,'w').write(t)
