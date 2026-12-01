import type { Optional } from "@icicle-engine/types";
import {
  type AnyComponent,
  type Entity,
  type Field,
  floatsOf,
  isEntity,
  type Words,
} from "./component.ts";
import {
  DESPAWN,
  HAS,
  INSERT,
  MARK,
  RECORD,
  REMOVE,
  SPAWN,
  TEMPORARIES,
  TEMPORARY,
} from "./kernels.ts";
import type { Info, Init, World, WorldData } from "./world.ts";

/**
 * Structural changes a System records; they apply at the next Sync Point.
 * `spawn` returns a temporary (negative) Entity that the same Commands may use as a target or
 * in `entity` fields; replay swaps it for the real Entity.
 */
export interface Commands {
  spawn<const T extends readonly AnyComponent[]>(
    ...components: { [K in keyof T]: Init<T[K]> }
  ): Entity;
  insert<C extends AnyComponent>(e: Entity, ...init: Init<C>): void;
  remove(e: Entity, c: AnyComponent): void;
  /** Despawns its descendants too. */
  despawn(e: Entity): void;
}

/** A Component and its value, `Recorded` unless it is an Object Component's. */
export type Pair = readonly [AnyComponent, unknown?];

/** One recorded command; its Entities may be temporary. */
export type CommandRecord =
  | readonly ["spawn", readonly Pair[]]
  | readonly ["insert", Entity, Pair]
  | readonly ["remove", Entity, AnyComponent]
  | readonly ["despawn", Entity];

/** Commands in record order, which a Sync Point replays onto the World. */
export interface CommandBuffer extends Commands {
  /** Applies and forgets every record; a record whose target is no longer alive is skipped. */
  replay(world: World): void;
}

/** The World as replay calls it, without the typed Component values. */
interface Target {
  spawn(...inits: Pair[]): Entity;
  insert(e: Entity, ...init: Pair): void;
  remove(e: Entity, c: AnyComponent): void;
  despawn(e: Entity): void;
  alive(e: Entity): boolean;
}

/** Makes temporary Entities in what was recorded real. */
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

/** Applies one record, whose values no one else uses; a spawn's Entity goes to `took`. */
export function replayRecord(
  record: CommandRecord,
  world: World,
  real: (e: Entity) => Entity,
  took: (e: Entity) => void,
): void {
  const target = world as unknown as Target;
  if (record[0] === "spawn") {
    for (const init of record[1]) resolve(init, real);
    took(target.spawn(...record[1]));
    return;
  }
  const e = real(record[1]);
  if (!target.alive(e)) return;
  if (record[0] === "insert") {
    resolve(record[2], real);
    target.insert(e, ...record[2]);
  } else if (record[0] === "remove") target.remove(e, record[2]);
  else target.despawn(e);
}

/** Commands as words; those there are no words for are in `side`. */
export interface WordBuffer {
  readonly words: Words;
  readonly used: number;
  readonly side: readonly CommandRecord[];
  readonly spawned: number;
}

const wordsOf = (n: number): Words => {
  const buffer = new ArrayBuffer(n * 4);
  return {
    f32: new Float32Array(buffer),
    u32: new Uint32Array(buffer),
    i32: new Int32Array(buffer),
  };
};

/** How to record one Component's value. */
export interface Encoder {
  readonly dense: number;
  readonly stride: number;
  readonly fields: readonly EncodedField[];
  readonly entities: readonly EncodedField[];
  /** Whether its fields' writers need more than the alignment of a word. */
  readonly aligned: boolean;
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
      aligned: fields.some((f) => f.floats === 0 && !f.entity && f.field.align > 4),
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
  if (aligned && base !== 0) {
    const own = wordsOf(stride);
    const temporaries = encode(own, 0, value, encoder);
    words.u32.set(own.u32, base);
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
  /** Whether a value of the Command being recorded has temporary Entities in it. */
  private temporaries = false;
  private readonly world: WorldData;
  private readonly known = new Map<AnyComponent, Optional<Encoder>>();
  /** The Components last spawned with, by place in the list, as the next is often alike. */
  private lastListed: AnyComponent[] = [];
  private lastEncoders: Optional<Encoder>[] = [];
  /** Whether a value is being recorded, and the Commands that its getters recorded. */
  private busy = false;
  private before: Uint32Array[] = [];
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
  /** Has a Command that a value's getter records come before the one with that value. */
  private nested<T>(record: () => T): T {
    const { words, used, temporaries, lastListed, lastEncoders, before } = this;
    this.words = noWords;
    this.used = 0;
    this.lastListed = [];
    this.lastEncoders = [];
    this.before = [];
    this.busy = false;
    try {
      return record();
    } finally {
      if (this.used > 0) before.push(this.words.u32.subarray(0, this.used));
      Object.assign(this, { words, used, temporaries, lastListed, lastEncoders, before });
      this.busy = true;
    }
  }
  /** Puts them before the words from `used` to `end`; how many words they are. */
  private putBefore(end: number): number {
    const { before } = this;
    this.before = [];
    const n = before.reduce((n, b) => n + b.length, 0);
    this.room(end + n);
    const { u32 } = this.words;
    u32.copyWithin(this.used + n, this.used, end);
    for (const b of before) {
      u32.set(b, this.used);
      this.used += b.length;
    }
    return n;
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
    if (this.busy) return this.nested(() => this.spawn(...inits));
    const pairs = inits as unknown as Pair[];
    const { lastListed, lastEncoders } = this;
    for (let i = 0; i < pairs.length; i++) {
      const [c] = pairs[i] as Pair;
      if (lastListed[i] !== c) {
        lastListed[i] = c;
        lastEncoders[i] = this.encoder(c);
      }
      if (!lastEncoders[i]) {
        this.record(["spawn", pairs.map((p) => this.own(p))]);
        this.spawned++;
        return -++this.since;
      }
    }
    let at = this.used + 2;
    this.temporaries = false;
    this.busy = true;
    try {
      for (let i = 0; i < pairs.length; i++)
        at = this.value(at, (pairs[i] as Pair)[1], lastEncoders[i] as Encoder);
    } catch (error) {
      this.busy = false;
      if (this.before.length > 0) this.putBefore(this.used);
      throw error;
    }
    this.busy = false;
    if (this.before.length > 0) at += this.putBefore(at);
    this.room(at);
    const { u32 } = this.words;
    u32[this.used] = SPAWN + (this.temporaries ? TEMPORARIES : 0) + pairs.length * 256;
    u32[this.used + 1] = at - this.used;
    this.used = at;
    this.spawned++;
    return -++this.since;
  };
  readonly insert = (e: Entity, ...init: never[]): void => {
    if (this.busy) {
      this.nested(() => this.insert(e, ...init));
      return;
    }
    const pair = init as unknown as Pair;
    const encoder = this.encoder(pair[0]);
    if (!encoder || !this.aims(e)) {
      this.record(["insert", e, this.own(pair)]);
      return;
    }
    this.temporaries = false;
    this.busy = true;
    let end: number;
    try {
      end = this.value(this.used + 4, pair[1], encoder);
    } catch (error) {
      this.busy = false;
      if (this.before.length > 0) this.putBefore(this.used);
      throw error;
    }
    this.busy = false;
    if (this.before.length > 0) end += this.putBefore(end);
    this.head(INSERT + (this.temporaries ? TEMPORARIES : 0), e, end - this.used);
    this.used = end;
  };
  readonly remove = (e: Entity, c: AnyComponent): void => {
    if (this.busy) {
      this.nested(() => this.remove(e, c));
      return;
    }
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
    if (this.busy) {
      this.nested(() => this.despawn(e));
      return;
    }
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
const noWords = wordsOf(0);

export type WordCommands = CommandBuffer & WordBuffer & Pick<WordCommandsOf, "mark" | "empty">;
export const createWordCommands = (world: WorldData, from?: WordBuffer): WordCommands =>
  new WordCommandsOf(world, from) as unknown as WordCommands;
