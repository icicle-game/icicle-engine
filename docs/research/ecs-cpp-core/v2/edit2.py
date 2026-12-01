import os
B=os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/")
def load(f): return open(B+f).read()
def save(f,s): open(B+f,"w").write(s)
def rep(s,a,b):
    assert s.count(a)==1,(s.count(a),a[:90]); return s.replace(a,b)
# ---- component.ts: which writers write plain floats
s=load("component.ts")
s=rep(s,'''  const masks = wordsOf(n);
  this.write(masks, 0, fallback);
  const scratch = wordsOf(n);
  return createField({
    ...this,''','''  const masks = wordsOf(n);
  this.write(masks, 0, fallback);
  const scratch = wordsOf(n);
  const made = createField<V>({
    ...this,''')
s=rep(s,'''      return this.read(scratch, 0);
    },
  });
}
''','''      return this.read(scratch, 0);
    },
  });
  // A field's `mask` is what the writer XORs with, those of the defaults below it included.
  if (floatsOf(this) > 0) floatWriters.set(made.write, floatsOf(this));
  return made;
}

/** The writers that store `n` floats, and then XOR them with the field's `mask`. */
const floatWriters = new WeakMap<object, number>();
/** How many f32 a field is, one word after another; 0 for any other. */
export const floatsOf = (f: Field<unknown>): number => floatWriters.get(f.write) ?? 0;
''')
s=rep(s,'''const vec = <V>(item: Field<number>, n: number): Field<V> =>
  fixed(item, n, n === 2 ? 8 : 16, n * 4, (i) => i);
''','''const vec = <V>(item: Field<number>, n: number): Field<V> => {
  const made = fixed<V>(item, n, n === 2 ? 8 : 16, n * 4, (i) => i);
  if (item === f32) floatWriters.set(made.write, n);
  return made;
};
''')
s=rep(s,'''    if (!(value <= Infinity)) words.u32[at] = 0x7fc00000;
  },
});
''','''    if (!(value <= Infinity)) words.u32[at] = 0x7fc00000;
  },
});
floatWriters.set(f32.write, 1);
''')
save("component.ts",s)
# ---- commands.ts
s=load("commands.ts")
a=s.index("/** A Commands buffer that records words;"); b=s.index("export type WordCommands =")
s=s[:a]+'''/** How to record one Component's value. */
interface Encoder {
  readonly dense: number;
  readonly stride: number;
  readonly fields: readonly {
    readonly name: string;
    readonly at: number;
    readonly field: Field<unknown>;
    /** How many f32 it is, if nothing else. */
    readonly floats: number;
    readonly mask: Optional<ArrayLike<number>>;
    readonly entity: boolean;
  }[];
}
const encoders = new WeakMap<Info, Encoder>();
const encoderOf = (info: Info): Encoder => {
  let found = encoders.get(info);
  if (!found) {
    found = {
      dense: info.dense,
      stride: info.stride,
      fields: info.fields.map(([name, at, field]) => ({
        name,
        at,
        field,
        floats: floatsOf(field),
        mask: field.mask,
        entity: isEntity(field),
      })),
    };
    encoders.set(info, found);
  }
  return found;
};
/** Words a buffer may keep once it was replayed. */
const KEPT = 2 ** 22;

/** A Commands buffer that records words, which a Command is part of only once all of it is. */
class WordCommandsOf implements WordBuffer {
  words: Words;
  used: number;
  side: CommandRecord[];
  /** Temporary Entities in all, and since `mark`. */
  spawned: number;
  private since = 0;
  private marked = 0;
  private readonly world: WorldData;
  private readonly known = new Map<AnyComponent, Optional<Encoder>>();
  constructor(world: WorldData, from?: WordBuffer) {
    this.world = world;
    this.words = from?.words ?? noWords;
    this.used = from?.used ?? 0;
    this.side = from ? [...from.side] : [];
    this.spawned = from?.spawned ?? 0;
  }
  get records(): readonly CommandRecord[] {
    return this.side;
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
  /** Records a Component and its value at word `at`; where the next would be, or 0 without words for it. */
  private value(at: number, c: AnyComponent, value: unknown): number {
    const encoder = this.encoder(c);
    if (!encoder || value === null) return 0;
    const { dense, stride, fields } = encoder;
    this.room(at + 1 + stride);
    const { words } = this;
    const { u32, f32 } = words;
    if (value === undefined || stride === 0) {
      u32[at] = dense;
      return at + 1;
    }
    u32[at] = dense + HAS;
    const base = at + 1;
    for (let i = 0; i < stride; i++) u32[base + i] = 0;
    for (let i = 0; i < fields.length; i++) {
      const f = fields[i] as Encoder["fields"][number];
      const v = (value as Record<string, unknown>)[f.name];
      if (v === undefined) continue;
      const to = base + f.at;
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
        if (f.entity && !((v as number) >= 0)) return 0;
        f.field.write(words, to, v);
        continue;
      }
      const { mask } = f;
      if (mask) {
        for (let k = 0; k < f.floats; k++) u32[to + k] = (u32[to + k] as number) ^ (mask[k] as number);
      }
    }
    return base + stride;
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
  spawn(...inits: never[]): Entity {
    const pairs = inits as unknown as Pair[];
    const from = this.used;
    let at = from + 2;
    for (let i = 0; i < pairs.length; i++) {
      const pair = pairs[i] as Pair;
      at = this.value(at, pair[0], pair[1]);
      if (at === 0) {
        this.record(["spawn", pairs.map(own)]);
        this.spawned++;
        return -++this.since;
      }
    }
    this.room(at);
    this.words.u32[from] = SPAWN + pairs.length * 256;
    this.words.u32[from + 1] = at - from;
    this.used = at;
    this.spawned++;
    return -++this.since;
  }
  insert(e: Entity, ...init: never[]): void {
    const pair = init as unknown as Pair;
    const end = Number.isSafeInteger(e) ? this.value(this.used + 4, pair[0], pair[1]) : 0;
    if (end === 0) {
      this.record(["insert", e, own(pair)]);
      return;
    }
    this.head(INSERT, e, end - this.used);
    this.used = end;
  }
  remove(e: Entity, c: AnyComponent): void {
    const info = this.world.infoFor(c);
    if (!info || !Number.isSafeInteger(e)) {
      this.record(["remove", e, c]);
      return;
    }
    this.head(REMOVE, e, 5);
    this.words.u32[this.used + 4] = info.dense;
    this.used += 5;
  }
  despawn(e: Entity): void {
    if (!Number.isSafeInteger(e)) {
      this.record(["despawn", e]);
      return;
    }
    this.head(DESPAWN, e, 4);
    this.used += 4;
  }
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
    if (words.u32.length <= KEPT) this.words = words;
  }
}
const noWords = wordsOf(0);

'''+s[b:]
s=rep(s,"export type WordCommands = CommandBuffer & WordBuffer;","export type WordCommands = CommandBuffer & WordBuffer & Pick<WordCommandsOf, \"mark\" | \"empty\">;")
s=rep(s,'import { type AnyComponent, type Entity, isEntity, type Words } from "./component.ts";','import type { Optional } from "@icicle-engine/types";\nimport {\n  type AnyComponent,\n  type Entity,\n  type Field,\n  floatsOf,\n  isEntity,\n  type Words,\n} from "./component.ts";')
s=rep(s,"import { DESPAWN, HAS, INSERT, RECORD,","import { DESPAWN, HAS, INSERT, MARK, RECORD,")
save("commands.ts",s)
# ---- kernels.ts
s=load("kernels.ts")
s=rep(s,"export const RECORD = 5;","export const RECORD = 5;\nexport const MARK = 6;")
s=rep(s,'    | "chunkLimit"\n','    | "chunkLimit"\n    | "realBase"\n')
s=rep(s,"  chunkLimit: 32,\n","  chunkLimit: 32,\n  realBase: 34,\n")
save("kernels.ts",s)
# ---- ecs.cpp
p=os.path.expanduser("~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/native/ecs.cpp"); s=open(p).read()
s=rep(s,"  u32 chunkCount, chunkLimit, stamps;\n};","  u32 chunkCount, chunkLimit, stamps;\n  u32 realBase;  // the first of the Slice's whose Commands are replayed\n};")
s=rep(s,"enum { SPAWN = 1, DESPAWN, INSERT, REMOVE };","enum { SPAWN = 1, DESPAWN, INSERT, REMOVE, RECORD, MARK };")
s=rep(s,"    if (op < DESPAWN || op > REMOVE) return SLOW;\n","    if (op == MARK) {\n      h.realBase = h.realCount;\n      pos += 2;\n      continue;\n    }\n    if (op < DESPAWN || op > REMOVE) return SLOW;\n")
s=rep(s,"    if (generation == 0xffffffffu) {\n      if (index >= h.realCount) return SLOW;","    if (generation == 0xffffffffu) {\n      index += h.realBase;\n      if (index >= h.realCount) return SLOW;")
open(p,"w").write(s)
# ---- world.ts
s=load("world.ts")
s=rep(s,"    st[H.realCount] = 0;\n    st[H.position] = 0;","    st[H.realCount] = st[H.realBase] = 0;\n    st[H.position] = 0;")
s=rep(s,"      const i = -e - 1;\n      if (i >=","      const i = -e - 1 + (st[H.realBase] as number);\n      if (i >=")
s=rep(s,"      if (op === RECORD) return side","      if (op === MARK) return [\"mark\"];\n      if (op === RECORD) return side") if False else s
save("world.ts",s)
# ---- system.ts
s=load("system.ts")
s=rep(s,'''    commands.length = logs.length = 0;
    return sliced''','''    commands.length = logs.length = 0;
    shared?.empty();
    return sliced''')
s=rep(s,'''  const slices = (): readonly Slice[] => {''','''  /** With kernels, the Slices of one thread record one after another. */
  const shared =
    w.kernels && commandParams.length === 1 ? createWordCommands(w) : undefined;
  const slices = (): readonly Slice[] => {''')
s=rep(s,'''      for (const name of commandParams) {
        const buffer''','''      if (shared) {
        if (commands[0] === shared) shared.mark();
        else {
          commands.unshift(shared);
          values[commandParams[0] as string] = shared;
        }
      } else for (const name of commandParams) {
        const buffer''')
s=s.replace("import { type CommandBuffer, createCommandBuffer, createWordCommands }","import { type CommandBuffer, createCommandBuffer, createWordCommands }")
save("system.ts",s)
# ---- task-worker.ts
s=load("task-worker.ts")
a=s.index("      const recorded = params.commands.slice(before);"); b=s.index("      const read = params.iterated();")
s=s[:a]+'''      const commands = s.world.kernels
        ? []
        : params.commands
            .slice(before)
            .flatMap(({ records }) => (records.length > 0 ? [records.map(encodeRecord)] : []));
'''+s[b:]
a=s.index("      const some = commands.length + words.length"); b=s.index("    };\n    const { now } = s;")
s=s[:a]+'''      const some = commands.length + written.length + read.length + logs.length > 0;
      out.push(some ? { commands, messages: [...written], read, logs } : 0);
'''+s[b:]
s=rep(s,'''    for (let i = m.from; i < m.to; i++) runOne(slices[i]);
''','''    for (let i = m.from; i < m.to; i++) runOne(slices[i]);
    if (s.world.kernels) {
      // All that the Slices recorded, in their order, goes with the first.
      const words: [number, number, EncodedRecord[]][] = [];
      for (const { used, spawned, side, words: own } of params.commands as WordCommands[]) {
        if (used === 0) continue;
        words.push([used, spawned, side.map(encodeRecord)]);
        tail.push(own.u32.subarray(0, used));
      }
      const none = { commands: [], messages: [], read: [], logs: [] };
      if (words.length > 0) out[0] = { ...(out[0] || none), words };
    }
''')
save("task-worker.ts",s)
