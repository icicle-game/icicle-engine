import os
B=os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/")
def load(f): return open(B+f).read()
def save(f,s): open(B+f,"w").write(s)
def rep(s,a,b):
    assert s.count(a)==1,(s.count(a),a[:90]); return s.replace(a,b)
s=load("world.ts")
a=s.index("    const chunks = tables && chunksOf(id, tables.archetypes);"); b=s.index("    archetypes.push(archetype);\n    byKey.set")
s=s[:a]+'''    const archetype = new ArchetypeOf(
      id,
      sorted,
      slots,
      offsets,
      bytes,
      tables?.archetypes,
      listChunks,
    );
    archetype.changed = ++structure;
'''+s[b:]
a=s.index("  /** Reads an Archetype's Chunks from the table, again when there are others. */"); b=s.index("  /** The Chunk with that id, which some Archetype has. */")
s=s[:a]+'''  /** Lists an Archetype's Chunks as the table has them. */
  const listChunks = (id: number, list: ChunkData[]): void => {
    const table = (tables as NonNullable<typeof tables>).archetypes;
    const n = table[id * ARCHETYPE + A.chunkCount] as number;
    const from = table[id * ARCHETYPE + A.chunks] as number;
    const words = wordsTo(from + n * 4);
    list.length = n;
    for (let i = 0; i < n; i++) list[i] = chunkOf(words[from / 4 + i] as number);
  };
'''+s[b:]
s=rep(s,'''/**
 * A structural change: an Entity spawned''','''class ArchetypeOf implements ArchetypeData {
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
 * A structural change: an Entity spawned''')
save("world.ts",s)
q=load("query.ts")
q=rep(q,'''      const matches = archetypes().flatMap(({ archetype: a }) => (a.chunks.length > 0 ? [a] : []));
''','''      if (partitions === 1) {
        const slices: Slice[] = [];
        for (const { archetype } of archetypes()) {
          for (const chunk of archetype.chunks) {
            const { length } = chunk;
            if (length > 0) slices.push([archetype, chunk, 0, length]);
          }
        }
        sliced = { structure, partitions, slices };
        return slices;
      }
      const matches = archetypes().flatMap(({ archetype: a }) => (a.chunks.length > 0 ? [a] : []));
''')
a=q.index("  const visitMatched = ("); b=q.index("  /** How the Archetype of a matched Entity matches, whose row")
q=q[:a]+q[b:]
a=q.index("    forEachChunk(fn) {"); b=q.index("    get(e) {\n      const match = find(e);")
q=q[:a]+'''    forEachChunk(fn) {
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
        if (match && reach(only[1], match)) eachRow(fn as RowVisitor, only[1], match, only[2], only[3]);
        return;
      }
      for (const match of archetypes()) {
        for (const chunk of match.archetype.chunks) {
          if (reach(chunk, match)) eachRow(fn as RowVisitor, chunk, match, 0, chunk.length);
        }
      }
    },
'''+q[b:]
q=rep(q,'''  const sliceChunk = (''','''  const eachRow = (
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

  const sliceChunk = (''')
q=rep(q,"  const args: unknown[] = [];\n  const q: QueryData<T>","  const q: QueryData<T>")
q=rep(q,"/** Slots in one matched Archetype. */","type RowVisitor = (...row: unknown[]) => void;\n\n/** Slots in one matched Archetype. */")
save("query.ts",q)
