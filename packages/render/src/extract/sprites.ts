import {
  added,
  asset,
  type Component,
  type ComponentValue,
  defineComponent,
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  Extract,
  enumOf,
  type Field,
  type Fields,
  GlobalTransform,
  i32,
  layoutOf,
  mat3x4f,
  type ObjectResource,
  type Optional,
  PerfCounterKind,
  type Plugin,
  PostUpdate,
  query,
  type RowWords,
  read,
  readMessages,
  removed,
  res,
  Transform,
  TransformPlugin,
  type Tuple,
  u32,
  vec2f,
  vec4f,
  type Words,
  write,
} from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import { GrowableBuffer, grownCapacity, storageRefusal } from "../pools/growable-buffer.ts";
import { sortKey } from "../sprites/sort-key.ts";
import { SortedSprites } from "../sprites/sorted-sprites.ts";
import { uploadWords } from "../storage-words.ts";
import { RenderAssetsPlugin } from "./asset-kinds.ts";
import { drawn, InheritedVisibility, RenderHidden, VisibilityPlugin } from "./visibility.ts";

/** The Sort Key of the Entity's Sorting and position; derived each Step. */
export const SortKey: Component<{ readonly hi: Field<number>; readonly lo: Field<number> }> =
  defineComponent("icicle.SortKey", { hi: u32, lo: u32 }, { derived: true });
export type SortKey = ComponentValue<typeof SortKey>;

/** Where the Entity draws in 2D: its Sorting Layer, by index into SortingLayers, and its order within it. */
export const Sorting: Component<{ readonly layer: Field<number>; readonly order: Field<number> }> =
  defineComponent("icicle.Sorting", { layer: u32, order: i32 }, { requires: [SortKey] });
export type Sorting = ComponentValue<typeof Sorting>;

/**
 * A rectangle drawn with a Texture's region. `rect` is the UV rectangle `[x, y, width, height]`
 * within that region; `color` tints it; `size` is in meters, zero meaning the Texture's own size;
 * `anchor` is the pivot within the rectangle, `[0.5, 0.5]` being its center. `flags` bit 0 flips
 * it horizontally and bit 1 vertically. `material` 0 is the default `icicle.unlit`. With `source`
 * `image` it samples the image Cameras render as image number `image` instead of `texture`, and
 * needs a `size` of its own.
 */
export const Sprite: Component<{
  readonly source: Field<"texture" | "image">;
  readonly texture: Field<number>;
  readonly image: Field<number>;
  readonly rect: Field<Tuple<number, 4>>;
  readonly color: Field<Tuple<number, 4>>;
  readonly size: Field<Tuple<number, 2>>;
  readonly anchor: Field<Tuple<number, 2>>;
  readonly flags: Field<number>;
  readonly material: Field<number>;
}> = defineComponent(
  "icicle.Sprite",
  {
    source: enumOf("texture", "image"),
    texture: asset("icicle.texture"),
    image: u32,
    rect: vec4f.default([0, 0, 1, 1]),
    color: vec4f.default([1, 1, 1, 1]).color(),
    size: vec2f,
    anchor: vec2f.default([0.5, 0.5]),
    flags: u32,
    material: asset("icicle.material"),
  },
  { track: true, requires: [Transform, Sorting, InheritedVisibility] },
);
export type Sprite = ComponentValue<typeof Sprite>;

/** A named Sorting Layer and its Sort Axis: the direction along which positions draw later. */
export interface SortingLayer {
  readonly name: string;
  readonly axis: readonly [number, number, number];
}

/** The Sorting Layers in draw order; `Sorting.layer` indexes into it. One `default` layer sorts along +z. */
export const SortingLayers: ObjectResource<readonly SortingLayer[]> = defineObjectResource<
  readonly SortingLayer[]
>("icicle.SortingLayers", {
  serialize: {
    save: (layers) => layers.map(({ name, axis }) => ({ name, axis: [...axis] })),
    load: (json) => json as unknown as readonly SortingLayer[],
  },
});

const defaultAxis: SortingLayer["axis"] = [0, 0, 1];

export function spriteSortKey(
  layer: number,
  order: number,
  matrix: ArrayLike<number>,
  layers: Optional<readonly SortingLayer[]>,
): SortKey {
  const axis = layers?.[layer]?.axis ?? defaultAxis;
  return sortKey(
    layer,
    order,
    (matrix[3] as number) * axis[0] +
      (matrix[7] as number) * axis[1] +
      (matrix[11] as number) * axis[2],
  );
}

const keys = defineSystem({
  id: "icicle.sort2d.keys",
  on: PostUpdate,
  after: ["icicle.transform"],
  params: {
    sprites: query([read(Sorting), read(GlobalTransform)], { with: [SortKey] }),
    // Only `store` uses this write Query, so a still sprite does not count as changed.
    keys: query([write(SortKey)]),
    layers: res(SortingLayers),
  },
  run({ sprites, keys, layers }) {
    const sorting = sprites.row(Sorting);
    const global = sprites.row(GlobalTransform);
    const key = keys.row(SortKey);
    sprites.forEachChunk((chunk, from, to) => {
      for (let row = from; row < to; row++) {
        sorting.load(chunk, row);
        global.load(chunk, row);
        key.load(chunk, row);
        const { hi, lo } = spriteSortKey(
          sorting.u32[sorting.at.layer] as number,
          sorting.i32[sorting.at.order] as number,
          global.f32,
          layers,
        );
        if (key.u32[key.at.hi] === hi && key.u32[key.at.lo] === lo) continue;
        key.u32[key.at.hi] = hi;
        key.u32[key.at.lo] = lo;
        key.store(chunk, row);
      }
    });
  },
});

/** One Sprite Pool record as the GPU reads it; `transform` is the GlobalTransform's rows. */
export const spriteRecord: Fields = {
  transform: mat3x4f,
  color: vec4f,
  rect: vec4f,
  size: vec2f,
  anchor: vec2f,
  texture: u32,
  material: u32,
  flags: u32,
};
const { size: recordBytes, offsets } = layoutOf(spriteRecord);
const recordWords = recordBytes / 4;
const wordOf = (name: string): number => (offsets[name] as number) / 4;
const [TRANSFORM, COLOR, RECT, SIZE, ANCHOR, TEXTURE, MATERIAL, FLAGS] = [
  "transform",
  "color",
  "rect",
  "size",
  "anchor",
  "texture",
  "material",
  "flags",
].map(wordOf) as [number, number, number, number, number, number, number, number];
const wordsOf = (buffer: ArrayBuffer): Words => ({
  f32: new Float32Array(buffer),
  u32: new Uint32Array(buffer),
  i32: new Int32Array(buffer),
});

/** The Sprite Pool's GPU buffers; an upload may replace any of them. */
export interface SpritePoolBuffers {
  /** `spriteRecord`s by slot. */
  readonly records: GPUBuffer;
  /** The sorted slots, one u32 each. */
  readonly sorted: GPUBuffer;
  /** The segments, two u32 each: the first sorted index and the count. */
  readonly segments: GPUBuffer;
}

/** The Sprite Pool on the CPU: one record per slot, and the slots in draw order. */
export interface SpritePool {
  /** One `spriteRecord` per slot, by slot; a free slot's record is zero. */
  readonly records: Uint32Array;
  readonly sorted: SortedSprites;
  /** The Texture Handle a Sprite's texture Asset samples through; the Asset Handle itself by default. */
  textureHandle: (texture: number) => number;
  /** The Texture Handle of an image Cameras render to, by image number; white (0) by default. */
  imageHandle: (image: number) => number;
  /** The Material Table slot of a Sprite's Material Asset; the Asset Handle itself by default. */
  materialSlot: (material: number) => number;
  /** The Draw Bucket of a Material Table slot, which decides where segments cut. */
  drawBucket: (material: number) => number;
  /** A Sprite's texture Asset's region size in meters, its pixels over Pixels Per Unit; sizes zero-sized Sprites. */
  textureSize: (texture: number) => readonly [number, number];
  slotOf(e: Entity): Optional<number>;
  entityOf(slot: number): Optional<Entity>;
  /** Sends the records changed since the last upload, and the sorted slots and segments if they changed. */
  upload(session: GpuSession): SpritePoolBuffers;
}

const noSize = [0, 0] as const;
/** The index of "image" in `Sprite.source`. */
const IMAGE = 1;

/** A Sprite's size in meters: its own, or when that is zero its Texture region's times `rect`. */
export function spriteSize(
  { size: [w, h], texture, rect }: Sprite,
  textureSize: SpritePool["textureSize"],
): [number, number] {
  const [tw, th] = w === 0 && h === 0 ? textureSize(texture) : [0, 0];
  return [w || tw * rect[2], h || th * rect[3]];
}

/** The Sprite Pool SpritePlugin inserts; the Thumbnail studio keeps one of its own. */
export class Pool implements SpritePool {
  readonly sorted: SortedSprites = new SortedSprites();
  textureHandle: (texture: number) => number = (texture) => texture;
  imageHandle: (image: number) => number = () => 0;
  materialSlot: (material: number) => number = (material) => material;
  drawBucket: (material: number) => number = () => 0;
  textureSize: (texture: number) => readonly [number, number] = () => [0, 0];
  readonly #slots = new Map<Entity, number>();
  readonly #entities: Optional<Entity>[] = [];
  readonly #free: number[] = [];
  #words: Words = wordsOf(new ArrayBuffer(0));
  readonly #dirty = new Set<number>();
  /** The record being written. */
  readonly #next: Words = wordsOf(new ArrayBuffer(recordBytes));
  #reordered = true;
  #records: Optional<GrowableBuffer>;
  #order: { sorted?: GPUBuffer; segments?: GPUBuffer } = {};
  /** The GPU Session the buffers live in. */
  #session: Optional<GpuSession>;

  get records(): Uint32Array {
    return this.#words.u32.subarray(0, this.#entities.length * recordWords);
  }

  slotOf(e: Entity): Optional<number> {
    return this.#slots.get(e);
  }

  entityOf(slot: number): Optional<Entity> {
    return this.#entities[slot];
  }

  allocate(e: Entity): number {
    const held = this.#slots.get(e);
    if (held !== undefined) return held;
    const slot = this.#free.pop() ?? this.#entities.length;
    this.#slots.set(e, slot);
    this.#entities[slot] = e;
    const used = this.#entities.length * recordWords;
    if (used > this.#words.u32.length) {
      const grown = wordsOf(new ArrayBuffer(4 * Math.max(used, 2 * this.#words.u32.length)));
      grown.u32.set(this.#words.u32);
      this.#words = grown;
    }
    return slot;
  }

  free(e: Entity): void {
    const slot = this.#slots.get(e);
    if (slot === undefined) return;
    this.#slots.delete(e);
    this.#entities[slot] = undefined;
    this.#free.push(slot);
    this.records.fill(0, slot * recordWords, (slot + 1) * recordWords);
    this.#dirty.add(slot);
    this.sorted.delete(slot);
  }

  write(e: Entity, sprite: Sprite, transform: readonly number[], key: SortKey): void {
    const material = this.materialSlot(sprite.material);
    const resolved: Record<string, unknown> = {
      transform,
      size: spriteSize(sprite, this.textureSize),
      texture:
        sprite.source === "image"
          ? this.imageHandle(sprite.image)
          : this.textureHandle(sprite.texture),
      material,
    };
    for (const [name, field] of Object.entries(spriteRecord)) {
      const value = name in resolved ? resolved[name] : sprite[name as keyof Sprite];
      field.write(this.#next, wordOf(name), value);
    }
    this.#put(e, material, key);
  }

  /** `write` from rows; `transform` is the GlobalTransform's. */
  writeRow(
    e: Entity,
    sprite: RowWords<typeof Sprite>,
    transform: RowWords<typeof GlobalTransform>,
    key: SortKey,
  ): void {
    const { u32, f32, at } = sprite;
    const next = this.#next.u32;
    for (let i = 0; i < 12; i++) next[TRANSFORM + i] = transform.u32[i] as number;
    for (let i = 0; i < 4; i++) next[COLOR + i] = u32[at.color + i] as number;
    for (let i = 0; i < 4; i++) next[RECT + i] = u32[at.rect + i] as number;
    for (let i = 0; i < 2; i++) next[ANCHOR + i] = u32[at.anchor + i] as number;
    next[FLAGS] = u32[at.flags] as number;
    const texture = u32[at.texture] as number;
    const [w, h] = [f32[at.size] as number, f32[at.size + 1] as number];
    const natural = w === 0 && h === 0 ? this.textureSize(texture) : noSize;
    this.#next.f32[SIZE] = w || natural[0] * (f32[at.rect + 2] as number);
    this.#next.f32[SIZE + 1] = h || natural[1] * (f32[at.rect + 3] as number);
    next[TEXTURE] =
      u32[at.source] === IMAGE
        ? this.imageHandle(u32[at.image] as number)
        : this.textureHandle(texture);
    const material = this.materialSlot(u32[at.material] as number);
    next[MATERIAL] = material;
    this.#put(e, material, key);
  }

  #put(e: Entity, material: number, key: SortKey): void {
    const slot = this.allocate(e);
    const next = this.#next.u32;
    const words = this.#words.u32;
    const at = slot * recordWords;
    let changed = 0;
    for (let i = 0; i < recordWords; i++) {
      const word = next[i] as number;
      changed |= (words[at + i] as number) ^ word;
      words[at + i] = word;
    }
    if (changed !== 0) this.#dirty.add(slot);
    this.sorted.set(slot, key, this.drawBucket(material));
  }

  sort(): void {
    if (this.sorted.update()) this.#reordered = true;
  }

  upload(session: GpuSession): SpritePoolBuffers {
    // A new GPU Session after a device loss gets every record again.
    if (session !== this.#session) {
      const usage = GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST;
      this.#records = new GrowableBuffer(session, "icicle.spritePool", usage);
      this.#order = {};
      this.#session = session;
      this.#reordered = true;
    }
    const storage = this.#records as GrowableBuffer;
    const records = this.records;
    const grown = grownCapacity(
      { bytes: storage.size },
      { bytes: Math.max(recordBytes, records.byteLength) },
      (c) => storageRefusal(session, "The Sprite Pool", [c.bytes]),
    );
    if (grown) {
      storage.grow(grown.bytes);
      for (let slot = 0; slot < this.#entities.length; slot++) this.#dirty.add(slot);
    }
    const dirty = [...this.#dirty].sort((a, b) => a - b);
    for (let i = 0; i < dirty.length; ) {
      const first = dirty[i] as number;
      let end = first + 1;
      while (dirty[++i] === end) end++;
      const run = records.subarray(first * recordWords, end * recordWords);
      session.device.queue.writeBuffer(storage.buffer, first * recordWords * 4, run);
    }
    this.#dirty.clear();
    const order = this.#order;
    if (this.#reordered || !order.sorted || !order.segments) {
      const { slots, segments } = this.sorted;
      order.sorted = uploadWords(
        session,
        "icicle.sortedSprites",
        order.sorted,
        new Uint32Array(slots),
      );
      const table = new Uint32Array(segments.flatMap((s) => [s.first, s.count]));
      order.segments = uploadWords(session, "icicle.spriteSegments", order.segments, table);
      this.#reordered = false;
    }
    return { records: storage.buffer, sorted: order.sorted, segments: order.segments };
  }
}

export const SpritePool: ObjectResource<SpritePool> = defineObjectResource<SpritePool>(
  "icicle.SpritePool",
  { state: false },
);

const extract = defineSystem({
  id: "icicle.sprite.extract",
  on: Extract,
  params: {
    sprites: query([read(Sprite), read(GlobalTransform), read(SortKey), read(InheritedVisibility)]),
    alive: query([read(Sprite)]),
    added: readMessages(added(Sprite)),
    removed: readMessages(removed(Sprite)),
    pool: res(SpritePool),
    hidden: res(RenderHidden),
  },
  run({ sprites, alive, added, removed, pool, hidden }) {
    const p = pool as Pool;
    // Checking the Entity still has a Sprite makes the result independent of message order.
    for (const { entity } of added) if (alive.get(entity)) p.allocate(entity);
    for (const { entity } of removed) if (!alive.get(entity)) p.free(entity);
    const sprite = sprites.row(Sprite);
    const global = sprites.row(GlobalTransform);
    const key = sprites.row(SortKey);
    const inherited = sprites.row(InheritedVisibility);
    sprites.forEachChunk((chunk, from, to) => {
      for (let row = from; row < to; row++) {
        const e = chunk.entities[row] as Entity;
        inherited.load(chunk, row);
        const state = InheritedVisibility.fields.state.read(inherited, inherited.at.state);
        if (!drawn({ state }, hidden, e)) {
          p.free(e);
          continue;
        }
        sprite.load(chunk, row);
        global.load(chunk, row);
        key.load(chunk, row);
        const [hi, lo] = [key.u32[key.at.hi] as number, key.u32[key.at.lo] as number];
        p.writeRow(e, sprite, global, { hi, lo });
      }
    });
    p.sort();
  },
});

/** Sprites and their Sort Keys, and the Sprite Pool that Extract keeps in step with them. */
export const SpritePlugin: Plugin = definePlugin({
  name: "icicle.sprite",
  requires: [TransformPlugin, RenderAssetsPlugin, VisibilityPlugin],
  register: [
    SortKey,
    Sorting,
    Sprite,
    SortingLayers,
    SpritePool,
    PerfCounterKind.define({
      id: "icicle.render.sprites",
      // Before GPU culling: every drawn Sprite, those in the Sprite Pool.
      read: (app) => app.world.resource(SpritePool)?.sorted.slots.length ?? 0,
    }),
    keys,
    extract,
  ],
  start({ world }) {
    world.insertResource(SortingLayers, [{ name: "default", axis: [0, 0, 1] }]);
    world.insertResource(SpritePool, new Pool());
  },
});
