import os,re
R=os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/")
B=R+"src/"
def load(f): return open(B+f).read()
def save(f,s): open(B+f,"w").write(s)
def rep(s,a,b):
    assert s.count(a)==1,(s.count(a),a[:100]); return s.replace(a,b)
# ================= ecs.cpp
p=R+"native/ecs.cpp"; s=open(p).read()
s=rep(s,'''static inline void ensure(u32 end) {
  const u32 have = __builtin_wasm_memory_size(0);
  const u32 want = (u32)(((uint64_t)end + 65535) >> 16);
  if (want > have && __builtin_wasm_memory_grow(0, want - have) == (__SIZE_TYPE__)-1) __builtin_trap();
}''','''/** Whether there is memory up to `end`, more of it if need be. */
static inline bool ensure(u32 end) {
  const u32 have = __builtin_wasm_memory_size(0);
  const u32 want = (u32)(((uint64_t)end + 65535) >> 16);
  return want <= have || __builtin_wasm_memory_grow(0, want - have) != (__SIZE_TYPE__)-1;
}''')
s=rep(s,"static inline void ensure(u32) {}","static inline bool ensure(u32) { return true; }")
a=s.index("static u32 reserve(Header &h, u32 bytes) {"); b=s.index("static u32 unspare(")
s=s[:a]+'''/** Bytes for good, or 0 when there are none left. */
static u32 reserve(Header &h, u32 bytes) {
  const u32 at = h.heap, end = at + ((bytes + 63) & ~63u);
  if (end < at || bytes > 0xffffffc0u || !ensure(end)) return 0;
  return h.heap = end, at;
}
'''+s[b:]
a=s.index("/** Gives the Archetype another Chunk, its last, and returns its id. */"); b=s.index("/** Takes its last Chunk, which is empty, from the Archetype. */")
s=s[:a]+'''/** Gives the Archetype another Chunk, its last; false, changing nothing, when there is no room for it. */
static bool addChunk(Header &h, u32 archetype) {
  Archetype &a = h.archetypes[archetype];
  if (a.chunkCount == a.chunkRoom) {
    const u32 room = a.chunkRoom ? a.chunkRoom * 2 : 4, to = reserve(h, room * 4);
    if (!to) return false;
    for (u32 i = 0; i < a.chunkCount; i++) at_<u32>(to)[i] = a.chunks[i];
    a.chunks.a = to, a.chunkRoom = room;
  }
  u32 id;
  if (a.spare)
    id = unspare(h, a);
  else {
    Size &size = h.sizes[a.size];
    const bool own = a.bytes > h.pageBytes, fits = !own && h.blockEnd - h.blockAt >= a.bytes;
    if (size.free) {
      id = size.free - 1;
      size.free = h.chunks[id].archetype;
    } else if (!fits && size.spares)
      id = unspare(h, h.archetypes[size.spares - 1]);
    else {
      if (h.chunkCount == h.chunkLimit) return false;
      if (!fits) {
        const u32 got = reserve(h, own ? a.bytes : h.pageBytes);
        if (!got) return false;
        if (own)
          h.chunks[h.chunkCount].base = got;
        else
          h.blockAt = got, h.blockEnd = got + h.pageBytes;
      }
      id = h.chunkCount++;
      if (!own) {
        h.chunks[id].base = h.blockAt;
        h.blockAt += a.bytes;
      }
    }
    Chunk &c = h.chunks[id];
    c.archetype = archetype, c.length = 0, c.stamp = ++h.stamps;
  }
  a.chunks[a.chunkCount++] = id;
  a.tail = id + 1;
  a.version++;
  return true;
}
'''+s[b:]
s=rep(s,'EXPORT("addChunk") u32 addChunkOf(u32 archetype) { return addChunk(header(), archetype); }','// Its id + 1, or 0 when there is no room for it.\nEXPORT("addChunk") u32 addChunkOf(u32 archetype) {\n  return addChunk(header(), archetype) ? header().archetypes[archetype].tail : 0;\n}')
s=rep(s,'EXPORT("reserve") u32 reserveBytes(u32 bytes) { return reserve(header(), bytes); }\n','')
s=rep(s,"enum { DONE, SLOW, NEED_LIST, NEED_TRANSITION, NEED_LOCATION };","enum { DONE, SLOW, NEED_LIST, NEED_TRANSITION, NEED_LOCATION, NEED_FREE, FULL };")
s=rep(s,'''/** Appends a row for an Entity; every column of it is still to be written. */''','''/** Makes room for a row of the Archetype; false when there is none. */
static inline bool roomFor(Header &h, u32 id) {
  const Archetype &a = h.archetypes[id];
  return (a.tail && h.chunks[a.tail - 1].length < h.rows) || addChunk(h, id);
}
/** Appends a row, for which there is room, for an Entity; every column of it is still to be written. */''')
s=rep(s,"  if (!a.tail || h.chunks[a.tail - 1].length == h.rows) addChunk(h, id);\n","")
s=rep(s,'''// Replays the Commands in `code` from `h.position` on, up to the first that JavaScript has to help with.''','''// Replays the Commands in `code` from `h.position` on, up to the first that JavaScript has to help with
// or that is not all there.''')
s=rep(s,'''    const u32 *c = code + pos;
    const u32 op = c[0] & 255;
    if (op == SPAWN) {''','''    const u32 *c = code + pos;
    if (end - pos < 2 || c[1] > end - pos) return DONE;
    const u32 op = c[0] & 255;
    if (op == SPAWN) {''')
s=rep(s,'''      if (!reuse) {
        if (!h.locations[index >> h.shift]) return h.argument = index, NEED_LOCATION;
        h.indices++;
      } else
        h.freeHead++;''','''      if (!reuse && !h.locations[index >> h.shift]) return h.argument = index, NEED_LOCATION;
      if (!roomFor(h, id)) return FULL;
      if (reuse)
        h.freeHead++;
      else
        h.indices++;''')
s=rep(s,"    if (op == DESPAWN) {\n      if (at.prev)","    if (op == DESPAWN) {\n      if (!h.free || h.freeTail - h.freeHead > h.freeMask) return NEED_FREE;\n      if (at.prev)")
s=rep(s,"      if (h.archetypes[id].slow) return SLOW;\n","      if (h.archetypes[id].slow) return SLOW;\n      if (!roomFor(h, id)) return FULL;\n")
open(p,"w").write(s)
# ================= kernels.ts
s=load("kernels.ts")
s=rep(s,"export const NEED_LOCATION = 4;","export const NEED_LOCATION = 4;\nexport const NEED_FREE = 5;\nexport const FULL = 6;")
s=rep(s,"  /** Gives an Archetype another Chunk, its last; its id. */","  /** Gives an Archetype another Chunk, its last; its id + 1, or 0 when there is no room for it. */")
s=rep(s,"export const MARK = 6;","export const MARK = 6;\n/** Added to SPAWN and INSERT when a value has temporary Entities in it. */\nexport const TEMPORARIES = 64;")
s=rep(s,"new WebAssembly.Memory({ initial: 1,","new WebAssembly.Memory({ initial: FIRST_PAGES,")
s=rep(s,"const MAX_PAGES = 2 ** 16;","const MAX_PAGES = 2 ** 16;\n/** Room for the tables, so that where there is none TypeScript does it all. */\nconst FIRST_PAGES = 2 ** 8;")
save("kernels.ts",s)
# ================= commands.ts
s=load("commands.ts")
a=s.index("/** The buffer's own copy of a value,"); b=s.index("/** Applies one record, whose values no one else uses;")
s=s[:a]+'''/** Makes temporary Entities in what was recorded real. */
function resolve([, value]: Pair, real: (e: Entity) => Entity): void {
  if (!(value instanceof Recorded)) return;
  const { words, at, encoder } = value;
  for (const f of encoder.entities) {
    const to = at + f.at;
    const { u32 } = words;
    const mask = f.mask;
    const lo = ((u32[to] as number) ^ (mask?.[0] ?? 0)) >>> 0;
    const hi = ((u32[to + 1] as number) ^ (mask?.[1] ?? 0)) >>> 0;
    // shortcut: only plain `entity` fields are resolved, not arrays of them; resolve those when a Component needs it.
    if (hi === TEMPORARY) f.field.write(words, to, real(-lo - 1));
  }
}

'''+s[b:]
a=s.index("/** Commands as words, for native/ecs.cpp;"); b=s.index("const wordsOf = (n: number): Words => {")
s=s[:a]+'''/** Commands as words; those there are no words for are in `side`. */
export interface WordBuffer {
  readonly words: Words;
  readonly used: number;
  readonly side: readonly CommandRecord[];
  readonly spawned: number;
}

'''+s[b:]
a=s.index("/** How to record one Component's value. */"); b=s.index("/** Words a buffer may keep once it was replayed. */")
s=s[:a]+'''/** How to record one Component's value. */
export interface Encoder {
  readonly dense: number;
  readonly stride: number;
  readonly fields: readonly EncodedField[];
  readonly entities: readonly EncodedField[];
  /** Memory for a value whose fields' writers need more than the alignment of a word. */
  readonly aligned: Optional<Words>;
}
interface EncodedField {
  readonly name: string;
  readonly at: number;
  readonly field: Field<unknown>;
  /** How many f32 it is, if nothing else. */
  readonly floats: number;
  readonly mask: Optional<ArrayLike<number>>;
  readonly entity: boolean;
}
const encoders = new WeakMap<Info, Encoder>();
export const encoderOf = (info: Info): Encoder => {
  let found = encoders.get(info);
  if (!found) {
    const fields = info.fields.map(([name, at, field]) => ({
      name,
      at,
      field,
      floats: floatsOf(field),
      mask: field.mask,
      entity: isEntity(field),
    }));
    found = {
      dense: info.dense,
      stride: info.stride,
      fields,
      entities: fields.filter((f) => f.entity),
      aligned: fields.some((f) => f.floats === 0 && !f.entity && f.field.align > 4)
        ? wordsOf(info.stride)
        : undefined,
    };
    encoders.set(info, found);
  }
  return found;
};

/** A value as a row holds it, but for temporary Entities. */
export class Recorded {
  readonly words: Words;
  readonly at: number;
  readonly encoder: Encoder;
  constructor(words: Words, at: number, encoder: Encoder) {
    this.words = words;
    this.at = at;
    this.encoder = encoder;
  }
  field(name: string): unknown {
    const f = this.encoder.fields.find((f) => f.name === name);
    return f?.field.read(this.words, this.at + f.at);
  }
}

export const unknownTemporary = (e: unknown): Error =>
  new Error(`Entity ${e} is not a temporary Entity spawned by these Commands.`);
/** Whether it can be the number of a temporary Entity, recorded as a word. */
const countsAsTemporary = (e: unknown): boolean =>
  Number.isInteger(e) && (e as number) < 0 && (e as number) >= -TEMPORARY;

/** Writes a value's words, all of them; whether it has temporary Entities in it. */
function encode(words: Words, base: number, value: unknown, encoder: Encoder): boolean {
  const { stride, fields, aligned } = encoder;
  if (aligned && words !== aligned) {
    const temporaries = encode(aligned, 0, value, encoder);
    words.u32.set(aligned.u32, base);
    return temporaries;
  }
  const { u32, f32 } = words;
  let temporaries = false;
  for (let i = 0; i < stride; i++) u32[base + i] = 0;
  if (value === null) return false;
  for (let i = 0; i < fields.length; i++) {
    const f = fields[i] as EncodedField;
    const v = (value as Record<string, unknown>)[f.name];
    if (v === undefined) continue;
    const to = base + f.at;
    const { mask } = f;
    if (f.floats === 1) {
      f32[to] = v as number;
      if (!((v as number) <= Infinity)) u32[to] = 0x7fc00000;
    } else if (f.floats > 1) {
      for (let k = 0; k < f.floats; k++) {
        const x = (v as readonly number[])[k] as number;
        f32[to + k] = x;
        if (!(x <= Infinity)) u32[to + k] = 0x7fc00000;
      }
    } else {
      if (f.entity && typeof v === "number" && !(v >= 0)) {
        if (!countsAsTemporary(v)) throw unknownTemporary(v);
        u32[to] = (-v - 1) ^ (mask?.[0] ?? 0);
        u32[to + 1] = TEMPORARY ^ (mask?.[1] ?? 0);
        temporaries = true;
      } else f.field.write(words, to, v);
      continue;
    }
    if (mask) {
      for (let k = 0; k < f.floats; k++)
        u32[to + k] = (u32[to + k] as number) ^ (mask[k] as number);
    }
  }
  return temporaries;
}

'''+s[b:]
# class body
a=s.index("/** A Commands buffer that records words,"); b=s.index("const noWords = wordsOf(0);")
s=s[:a]+'''/** A Commands buffer that records words, which a Command is part of only once all of it is. */
class WordCommandsOf implements WordBuffer {
  words: Words;
  used: number;
  side: CommandRecord[];
  /** Temporary Entities in all, and since `mark`. */
  spawned: number;
  private since = 0;
  private marked = 0;
  /** Whether a value of the Command being recorded has temporary Entities in it. */
  private temporaries = false;
  private readonly world: WorldData;
  private readonly known = new Map<AnyComponent, Optional<Encoder>>();
  /** The Components last spawned with, by place in the list, as the next is often alike. */
  private readonly lastListed: AnyComponent[] = [];
  private readonly lastEncoders: Optional<Encoder>[] = [];
  constructor(world: WorldData, from?: WordBuffer) {
    this.world = world;
    this.words = from?.words ?? noWords;
    this.used = from?.used ?? 0;
    this.side = from ? [...from.side] : [];
    this.spawned = from?.spawned ?? 0;
  }
  /** What is recorded next is another Slice's: it has temporary Entities of its own. */
  mark(): void {
    this.since = 0;
    if (this.used === this.marked) return;
    this.room(this.used + 2);
    this.words.u32[this.used] = MARK;
    this.words.u32[this.used + 1] = 2;
    this.used += 2;
    this.marked = this.used;
  }
  private room(end: number): void {
    if (end <= this.words.u32.length) return;
    const grown = wordsOf(Math.max(256, end * 2));
    grown.u32.set(this.words.u32);
    this.words = grown;
  }
  private record(record: CommandRecord): void {
    this.room(this.used + 3);
    const { u32 } = this.words;
    u32[this.used] = RECORD;
    u32[this.used + 1] = 3;
    u32[this.used + 2] = this.side.length;
    this.used += 3;
    this.side.push(record);
  }
  /** How to record a Component; undefined for one there are no words for. */
  private encoder(c: AnyComponent): Optional<Encoder> {
    let found = this.known.get(c);
    if (!found && !this.known.has(c)) {
      const info = c.object ? undefined : this.world.infoFor(c);
      found = info && encoderOf(info);
      this.known.set(c, found);
    }
    return found;
  }
  /** The value as it is now, for a Command there are no words for. */
  private own([c, value]: Pair): Pair {
    const encoder = this.encoder(c);
    if (!encoder || value === undefined || encoder.stride === 0) return [c, value];
    const words = wordsOf(encoder.stride);
    encode(words, 0, value, encoder);
    return [c, new Recorded(words, 0, encoder)];
  }
  /** Records a Component and its value at word `at`; where the next would be. */
  private value(at: number, value: unknown, encoder: Encoder): number {
    const { dense, stride } = encoder;
    this.room(at + 1 + stride);
    const { words } = this;
    if (value === undefined || stride === 0) {
      words.u32[at] = dense;
      return at + 1;
    }
    words.u32[at] = dense + HAS;
    if (encode(words, at + 1, value, encoder)) this.temporaries = true;
    return at + 1 + stride;
  }
  /** Records a Command's operation and target. */
  private head(op: number, e: Entity, words: number): void {
    const at = this.used;
    this.room(at + words);
    const { u32 } = this.words;
    u32[at] = op;
    u32[at + 1] = words;
    u32[at + 2] = e < 0 ? -e - 1 : e >>> 0;
    u32[at + 3] = e < 0 ? TEMPORARY : Math.floor(e / 2 ** 32);
  }
  /** Whether there are words for it as a target. */
  private aims(e: Entity): boolean {
    return Number.isSafeInteger(e) && (e >= 0 || countsAsTemporary(e));
  }
  readonly spawn = (...inits: never[]): Entity => {
    const pairs = inits as unknown as Pair[];
    const from = this.used;
    let at = from + 2;
    this.temporaries = false;
    for (let i = 0; i < pairs.length; i++) {
      const pair = pairs[i] as Pair;
      if (this.lastListed[i] !== pair[0]) {
        this.lastListed[i] = pair[0];
        this.lastEncoders[i] = this.encoder(pair[0]);
      }
      const encoder = this.lastEncoders[i];
      if (!encoder) {
        this.record(["spawn", pairs.map((p) => this.own(p))]);
        this.spawned++;
        return -++this.since;
      }
      at = this.value(at, pair[1], encoder);
    }
    this.room(at);
    this.words.u32[from] = SPAWN + (this.temporaries ? TEMPORARIES : 0) + pairs.length * 256;
    this.words.u32[from + 1] = at - from;
    this.used = at;
    this.spawned++;
    return -++this.since;
  };
  readonly insert = (e: Entity, ...init: never[]): void => {
    const pair = init as unknown as Pair;
    const encoder = this.encoder(pair[0]);
    if (!encoder || !this.aims(e)) {
      this.record(["insert", e, this.own(pair)]);
      return;
    }
    this.temporaries = false;
    const end = this.value(this.used + 4, pair[1], encoder);
    this.head(INSERT + (this.temporaries ? TEMPORARIES : 0), e, end - this.used);
    this.used = end;
  };
  readonly remove = (e: Entity, c: AnyComponent): void => {
    const info = this.world.infoFor(c);
    if (!info || !this.aims(e)) {
      this.record(["remove", e, c]);
      return;
    }
    this.head(REMOVE, e, 5);
    this.words.u32[this.used + 4] = info.dense;
    this.used += 5;
  };
  readonly despawn = (e: Entity): void => {
    if (!this.aims(e)) {
      this.record(["despawn", e]);
      return;
    }
    this.head(DESPAWN, e, 4);
    this.used += 4;
  };
  /** Forgets every Command. */
  empty(): void {
    this.used = this.spawned = this.since = this.marked = 0;
    this.side = [];
    if (this.words.u32.length > KEPT) this.words = noWords;
  }
  replay(): void {
    if (this.used === 0) return;
    const { words, used, side, spawned } = this;
    this.words = noWords;
    this.empty();
    this.world.replay({ words, used, side, spawned });
    if (this.used === 0 && words.u32.length <= KEPT) this.words = words;
  }
}
'''+s[b:]
s=rep(s,"const KEPT = 2 ** 22;","const KEPT = 2 ** 20;")
s=rep(s,'''  /** Recorded and not yet replayed, in record order. */
  readonly records: readonly CommandRecord[];
''','')
s=rep(s,"import { DESPAWN, HAS, INSERT, MARK, RECORD, REMOVE, SPAWN, TEMPORARY } from","import { DESPAWN, HAS, INSERT, MARK, RECORD, REMOVE, SPAWN, TEMPORARIES, TEMPORARY } from")
s=rep(s,"/** A Component and its value, as Commands record it. */","/** A Component and its value, `Recorded` unless it is an Object Component's. */")
save("commands.ts",s)
# ================= world.ts
s=load("world.ts")
s=rep(s,"    const base = st[H.heap] as number;\n    const end = roundUp(64, base + bytes);\n    if (end > 2 ** 32) throw new RangeError(\"The World's Pages are over 4 GiB.\");\n    st[H.heap] = end;\n    const missing = end - memory.buffer.byteLength;\n    // Growing leaves the buffers handed out before as they are.\n    if (missing > 0) memory.grow(Math.ceil(missing / 65536));\n",'''    if (attached) throw new Error("Only the thread that made a World makes it larger.");
    const base = st[H.heap] as number;
    const end = roundUp(64, base + bytes);
    if (end >= 2 ** 32) throw new RangeError("The World's Pages are full: they are 4 GiB.");
    const missing = end - memory.buffer.byteLength;
    // Growing leaves the buffers handed out before as they are.
    if (missing > 0) memory.grow(Math.ceil(missing / 65536));
    st[H.heap] = end;
''')
s=rep(s,"    if (kernels) return chunkOf(kernels.addChunk(archetype.id) >>> 0);\n",'''    if (kernels) {
      const id = kernels.addChunk(archetype.id) >>> 0;
      if (id === 0) throw full();
      // Now, for those who go over the Archetype's Chunks meanwhile.
      return archetype.chunks.at(-1) as ChunkData;
    }
''')
s=rep(s,"      kernels.dropChunk(archetype.id);\n      return;","      kernels.dropChunk(archetype.id);\n      // Now, for those who go over the Archetype's Chunks meanwhile.\n      void archetype.chunks;\n      return;")
s=rep(s,"  const newChunk = (archetype: ArchetypeData): ChunkData => {","  const full = () => new RangeError(\"The World's Pages are full.\");\n  const newChunk = (archetype: ArchetypeData): ChunkData => {")
s=rep(s,"      if (id >= ARCHETYPES) throw new RangeError(`A World has at most ${ARCHETYPES} Archetypes.`);\n","")
s=rep(s,"    const id = archetypes.length;\n    const bytes","    const id = archetypes.length;\n    if (tables && id >= ARCHETYPES) {\n      throw new RangeError(`A World has at most ${ARCHETYPES} Archetypes.`);\n    }\n    const bytes")
# resources when attached
s=rep(s,"    else {\n      const [page, offset] = allocate(roundUp(16, Math.max(4, r.layout.size)));\n      podResources.push(r);","    else if (attached) podResources.push(r);\n    else {\n      const [page, offset] = allocate(roundUp(16, Math.max(4, r.layout.size)));\n      podResources.push(r);")
# recorded values
s=rep(s,"    for (let i = base; i < base + stride; i++) u32[i] = 0;\n    if (value === undefined || value === null) return;\n","    if (value instanceof Recorded) {\n      for (let i = 0; i < stride; i++) u32[base + i] = value.words.u32[value.at + i] as number;\n      return;\n    }\n    for (let i = base; i < base + stride; i++) u32[i] = 0;\n    if (value === undefined || value === null) return;\n")
s=rep(s,'''      const moves =
        c === ChildOf &&
        !(
          parentOf(e) === (value as Optional<{ parent?: Entity }>)?.parent &&
          listOf(e) !== undefined
        );
      if (moves) {
        const parent = (value as Optional<{ parent?: Entity }>)?.parent ?? 0;''','''      const named =
        c !== ChildOf
          ? undefined
          : value instanceof Recorded
            ? (value.field("parent") as Entity)
            : (value as Optional<{ parent?: Entity }>)?.parent;
      const moves = c === ChildOf && !(parentOf(e) === named && listOf(e) !== undefined);
      if (moves) {
        const parent = named ?? 0;''')
# replay
a=s.index("  /** Where Commands are while native/ecs.cpp replays them,"); b=s.index("  const locateReal = (e: Entity) => {")
s=s[:a]+'''  /** Where a run of Commands is while native/ecs.cpp replays it, and the real Entities of temporary ones. */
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
'''+s[b:]
s=rep(s,'import { type CommandRecord, type Pair, replayRecord, type WordBuffer } from "./commands.ts";','import {\n  type CommandRecord,\n  encoderOf,\n  type Pair,\n  Recorded,\n  replayRecord,\n  unknownTemporary,\n  type WordBuffer,\n} from "./commands.ts";')
s=rep(s,"  NEED_LIST,\n","  NEED_FREE,\n  NEED_LIST,\n")
s=rep(s,"  DONE,\n","  DONE,\n  FULL,\n")
s=rep(s,"  SPAWN,\n  TEMPORARY,\n","  SLOW,\n  SPAWN,\n  TEMPORARIES,\n  TEMPORARY,\n")
save("world.ts",s)
s=load("kernels.ts"); s=rep(s,"export const DONE = 0;","export const DONE = 0;\nexport const SLOW = 1;"); save("kernels.ts",s)
# ================= system.ts: words always
s=load("system.ts")
s=rep(s,'''  const shared =
    w.kernels && commandParams.length === 1 ? createWordCommands(w) : undefined;''','''  const shared = commandParams.length === 1 ? createWordCommands(w) : undefined;''') if "    w.kernels && commandParams.length === 1" in s else re.sub(r"const shared =\s*w\.kernels && commandParams\.length === 1 \? createWordCommands\(w\) : undefined;","const shared = commandParams.length === 1 ? createWordCommands(w) : undefined;",s)
s=s.replace("/** With kernels, the Slices of one thread record one after another. */","/** The Slices of one thread record one after another. */")
s=rep(s,"const buffer = w.kernels ? createWordCommands(w) : createCommandBuffer();","const buffer = createWordCommands(w);")
s=s.replace("  createCommandBuffer,\n","")
save("system.ts",s)
# ================= task-pool / worker
s=load("task-pool.ts")
s=s.replace("  createCommandBuffer,\n","")
s=rep(s,"    return value === undefined ? [c.id] : [c.id, value];","    if (value instanceof Recorded) {\n      const { words, at, encoder } = value;\n      return [c.id, [...words.u32.subarray(at, at + encoder.stride)]];\n    }\n    return value === undefined ? [c.id] : [c.id, value];")
a=s.index("      return [c, c.object ? c.serialize?.load(value as JsonValue) : value];")
s=s[:a]+'''      if (c.object) return [c, c.serialize?.load(value as JsonValue)];
      const info = (world as WorldData).infoFor(c);
      if (value === undefined || !info || !Array.isArray(value)) return [c, value];
      const u32 = Uint32Array.from(value as number[]);
      const words = {
        u32,
        f32: new Float32Array(u32.buffer),
        i32: new Int32Array(u32.buffer),
      };
      return [c, new Recorded(words, 0, encoderOf(info))];'''+s[a+len("      return [c, c.object ? c.serialize?.load(value as JsonValue) : value];"):]
a=s.index("      commands: slice.words\n"); b=s.index("      messages: slice.messages.map")
s=s[:a]+'''      commands: (slice.words ?? []).map(([used, spawned, side]) => {
        const u32 = tail.slice(tailAt, tailAt + used);
        tailAt += used;
        const words = {
          u32,
          f32: new Float32Array(u32.buffer),
          i32: new Int32Array(u32.buffer),
        };
        return createWordCommands(world as WorldData, {
          words,
          used,
          spawned,
          side: side.map(record),
        });
      }),
'''+s[b:]
s=rep(s,"/** What one slice recorded: each Commands buffer's records, Message writes in order,","/** What one slice recorded: Message writes in order,")
s=rep(s,"  readonly commands: readonly (readonly EncodedRecord[])[];\n","")
s=rep(s,"  createWordCommands,\n  type Pair,\n","  createWordCommands,\n  encoderOf,\n  type Pair,\n  Recorded,\n")
s=s.replace("  /** Commands buffers whose words follow the result: how many, temporary Entities, records without words. */","  /** Commands buffers of all the task's Slices, with the first: how many words follow the result, temporary Entities, records without words. */")
save("task-pool.ts",s)
s=load("task-worker.ts")
a=s.index("      const before = params.commands.length;\n"); s=s.replace("      const before = params.commands.length;\n","")
a=s.index("      const commands = s.world.kernels\n"); b=s.index("      const read = params.iterated();")
s=s[:a]+s[b:]
s=rep(s,"      const some = commands.length + written.length + read.length + logs.length > 0;\n      out.push(some ? { commands, messages: [...written], read, logs } : 0);","      const some = written.length + read.length + logs.length > 0;\n      out.push(some ? { messages: [...written], read, logs } : 0);")
a=s.index("    if (s.world.kernels) {\n      // All that the Slices"); b=s.index("    if (times && now) times[1] = now();")
s=s[:a]+'''    // All that the Slices recorded, in their order, goes with the first.
    const words: [number, number, EncodedRecord[]][] = [];
    for (const { used, spawned, side, words: own } of params.commands as WordCommands[]) {
      if (used === 0) continue;
      words.push([used, spawned, side.map(encodeRecord)]);
      tail.push(own.u32.subarray(0, used));
    }
    const none = { messages: [], read: [], logs: [] };
    if (words.length > 0) out[0] = { ...(out[0] || none), words };
'''+s[b:]
save("task-worker.ts",s)
# tests that used createCommandBuffer: none
