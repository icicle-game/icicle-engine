import type { Optional } from "@icicle-engine/types";
import {
  type AnyComponent,
  type Entity,
  type Field,
  floatsOf,
  isEntity,
  type Words,
} from "./component.ts";
import { DESPAWN, HAS, INSERT, MARK, RECORD, REMOVE, SPAWN, TEMPORARY } from "./kernels.ts";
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

/** How to record one Component's value. */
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
  private value(at: number, value: unknown, encoder: Optional<Encoder>): number {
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
        for (let k = 0; k < f.floats; k++)
          u32[to + k] = (u32[to + k] as number) ^ (mask[k] as number);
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
      if (this.lastListed[i] !== pair[0]) {
        this.lastListed[i] = pair[0];
        this.lastEncoders[i] = this.encoder(pair[0]);
      }
      at = this.value(at, pair[1], this.lastEncoders[i]);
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
    const end = Number.isSafeInteger(e)
      ? this.value(this.used + 4, pair[1], this.encoder(pair[0]))
      : 0;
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

export type WordCommands = CommandBuffer & WordBuffer & Pick<WordCommandsOf, "mark" | "empty">;
export const createWordCommands = (world: WorldData, from?: WordBuffer): WordCommands =>
  new WordCommandsOf(world, from) as unknown as WordCommands;
