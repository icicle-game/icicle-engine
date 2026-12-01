import { type AnyComponent, type Entity, isEntity, type Words } from "./component.ts";
import { DESPAWN, HAS, INSERT, RECORD, REMOVE, SPAWN, TEMPORARY } from "./kernels.ts";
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

/** A Component and its value, as Commands record it. */
export type Pair = readonly [AnyComponent, unknown?];

/** One recorded command; its Entities may be temporary. */
export type CommandRecord =
  | readonly ["spawn", readonly Pair[]]
  | readonly ["insert", Entity, Pair]
  | readonly ["remove", Entity, AnyComponent]
  | readonly ["despawn", Entity];

/** Commands in record order, which a Sync Point replays onto the World. */
export interface CommandBuffer extends Commands {
  /** Recorded and not yet replayed, in record order. */
  readonly records: readonly CommandRecord[];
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

/** The buffer's own copy of a value, so later changes by the caller do not leak in. */
const own = ([c, value]: Pair): Pair =>
  c.object || value === undefined ? [c, value] : [c, { ...value }];

/** The names of each Component's `entity` fields. */
const entityFields = new WeakMap<AnyComponent, readonly string[]>();
function entityFieldsOf(c: AnyComponent): readonly string[] {
  let found = entityFields.get(c);
  if (!found) {
    // shortcut: only plain `entity` fields are resolved, not arrays of them; resolve those when a Component needs it.
    found = Object.entries(c.object ? {} : c.fields).flatMap(([name, field]) =>
      isEntity(field) ? [name] : [],
    );
    entityFields.set(c, found);
  }
  return found;
}

/** Makes temporary Entities in the copy's `entity` fields real. */
function resolve([c, value]: Pair, real: (e: Entity) => Entity): void {
  if (value === undefined) return;
  const fields = value as Record<string, unknown>;
  for (const name of entityFieldsOf(c)) {
    if (typeof fields[name] === "number") fields[name] = real(fields[name]);
  }
}

/** Empty, or holding records that another buffer recorded and no one else uses. */
export function createCommandBuffer(recorded: CommandRecord[] = []): CommandBuffer {
  let records = recorded;
  let spawned = 0;
  const buffer = {
    get records() {
      return records;
    },
    spawn(...inits: Pair[]) {
      records.push(["spawn", inits.map(own)]);
      return -++spawned;
    },
    insert(e: Entity, ...init: Pair) {
      records.push(["insert", e, own(init)]);
    },
    remove(e: Entity, c: AnyComponent) {
      records.push(["remove", e, c]);
    },
    despawn(e: Entity) {
      records.push(["despawn", e]);
    },
    replay(world: World) {
      const pending = records;
      records = [];
      spawned = 0;
      /** Real Entities by temporary Entity. */
      const reals: Entity[] = [];
      const real = (e: Entity): Entity => {
        if (e >= 0) return e;
        const found = reals[-e - 1];
        if (found === undefined) {
          throw new Error(`Entity ${e} is not a temporary Entity spawned by these Commands.`);
        }
        return found;
      };
      for (const record of pending) replayRecord(record, world, real, (e) => reals.push(e));
    },
  };
  return buffer as unknown as CommandBuffer;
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

/** Commands as words, for native/ecs.cpp; those it has no words for are in `side`. */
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

/** A Commands buffer that records words; `taken` hands them over and empties it. */
class WordCommandsOf implements WordBuffer {
  words: Words;
  used: number;
  side: CommandRecord[];
  spawned: number;
  private readonly world: WorldData;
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
  private room(n: number): void {
    if (this.used + n <= this.words.u32.length) return;
    const spare = this.used === 0 ? spareWords.pop() : undefined;
    const grown =
      spare && spare.u32.length >= n ? spare : wordsOf(Math.max(64, (this.used + n) * 2));
    grown.u32.set(this.words.u32.subarray(0, this.used));
    this.words = grown;
  }
  private record(record: CommandRecord): void {
    this.room(3);
    this.words.u32[this.used++] = RECORD;
    this.words.u32[this.used++] = 3;
    this.words.u32[this.used++] = this.side.length;
    this.side.push(record);
  }
  /** Whether there are words for the value. */
  private plain([c, value]: Pair): boolean {
    if (c.object || !this.world.infoFor(c)) return false;
    if (value === undefined) return true;
    if (value === null) return false;
    for (const name of entityFieldsOf(c)) {
      const e = (value as Record<string, unknown>)[name];
      if (e !== undefined && !((e as number) >= 0)) return false;
    }
    return true;
  }
  private value([c, value]: Pair): void {
    const { dense, stride, fields } = this.world.infoFor(c) as Info;
    this.room(1 + stride);
    const { words } = this;
    if (value === undefined || stride === 0) {
      words.u32[this.used++] = dense;
      return;
    }
    words.u32[this.used++] = dense + HAS;
    const base = this.used;
    for (let i = 0; i < stride; i++) words.u32[base + i] = 0;
    for (let i = 0; i < fields.length; i++) {
      const [name, at, field] = fields[i] as (typeof fields)[number];
      const v = (value as Record<string, unknown>)[name];
      if (v !== undefined) field.write(words, base + at, v);
    }
    this.used += stride;
  }
  private target(e: Entity): boolean {
    if (!Number.isSafeInteger(e)) return false;
    this.words.u32[this.used++] = e < 0 ? -e - 1 : e >>> 0;
    this.words.u32[this.used++] = e < 0 ? TEMPORARY : Math.floor(e / 2 ** 32);
    return true;
  }
  spawn(...inits: never[]): Entity {
    const pairs = inits as unknown as Pair[];
    if (!pairs.every((p) => this.plain(p))) {
      this.record(["spawn", pairs.map(own)]);
      return -++this.spawned;
    }
    const from = this.used;
    this.room(2);
    this.words.u32[this.used++] = SPAWN + pairs.length * 256;
    this.used++;
    for (const pair of pairs) this.value(pair);
    this.words.u32[from + 1] = this.used - from;
    return -++this.spawned;
  }
  insert(e: Entity, ...init: never[]): void {
    const pair = init as unknown as Pair;
    if (!this.plain(pair) || !Number.isSafeInteger(e)) {
      this.record(["insert", e, own(pair)]);
      return;
    }
    const from = this.used;
    this.room(4);
    this.words.u32[this.used++] = INSERT;
    this.used++;
    this.target(e);
    this.value(pair);
    this.words.u32[from + 1] = this.used - from;
  }
  remove(e: Entity, c: AnyComponent): void {
    const info = this.world.infoFor(c);
    if (!info || !Number.isSafeInteger(e)) {
      this.record(["remove", e, c]);
      return;
    }
    this.room(5);
    this.words.u32[this.used++] = REMOVE;
    this.words.u32[this.used++] = 5;
    this.target(e);
    this.words.u32[this.used++] = info.dense;
  }
  despawn(e: Entity): void {
    if (!Number.isSafeInteger(e)) {
      this.record(["despawn", e]);
      return;
    }
    this.room(4);
    this.words.u32[this.used++] = DESPAWN;
    this.words.u32[this.used++] = 4;
    this.target(e);
  }
  replay(): void {
    if (this.used === 0) return;
    const { words, used, side, spawned } = this;
    this.used = this.spawned = 0;
    this.side = [];
    this.words = noWords;
    this.world.replay({ words, used, side, spawned });
    spareWordsTake(words);
  }
}
const noWords = wordsOf(0);
/** The memory of buffers that were replayed, for the next: each Slice has one. */
const spareWords: Words[] = [];
export const spareWordsTake = (words: Words): void => {
  if (spareWords.length < 1024 && words.u32.length <= 4096) spareWords.push(words);
};

export type WordCommands = CommandBuffer & WordBuffer;
export const createWordCommands = (world: WorldData, from?: WordBuffer): WordCommands =>
  new WordCommandsOf(world, from) as unknown as WordCommands;
