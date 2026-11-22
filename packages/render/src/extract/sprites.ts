import {
  added,
  type Component,
  ComponentKind,
  type ComponentValue,
  component,
  definePlugin,
  type Entity,
  Extract,
  type Field,
  type Fields,
  GlobalTransform,
  i32,
  layoutOf,
  mat3x4f,
  type ObjectResource,
  objectResource,
  type Plugin,
  PostUpdate,
  query,
  ResourceKind,
  read,
  readMessages,
  removed,
  res,
  type System,
  system,
  Transform,
  TransformPlugin,
  type Tuple,
  u32,
  vec2f,
  vec4f,
  type Words,
  write,
  zeroReadsAs,
} from "@icicle-engine/core";
import { sortKey } from "../sprites/sort-key.ts";
import { SortedSprites } from "../sprites/sorted-sprites.ts";

/** The Sort Key of the Entity's Sorting and position; derived each Step. */
export const SortKey: Component<{ readonly hi: Field<number>; readonly lo: Field<number> }> =
  component("icicle.SortKey", 1, { hi: u32, lo: u32 }, { derived: true });
export type SortKey = ComponentValue<typeof SortKey>;

/** Where the Entity draws in 2D: its Sorting Layer, by index into SortingLayers, and its order within it. */
export const Sorting: Component<{ readonly layer: Field<number>; readonly order: Field<number> }> =
  component("icicle.Sorting", 1, { layer: u32, order: i32 }, { requires: [SortKey] });

/**
 * A rectangle drawn with a Texture Handle region. `rect` is the UV rectangle `[x, y, width,
 * height]` within that region; `color` tints it; `size` is in meters, zero meaning the Texture's
 * own size; `anchor` is the pivot within the rectangle, `[0.5, 0.5]` being its center. `flags`
 * bit 0 flips it horizontally and bit 1 vertically. `material` 0 is the default `icicle.unlit`.
 */
export const Sprite: Component<{
  readonly texture: Field<number>;
  readonly rect: Field<Tuple<number, 4>>;
  readonly color: Field<Tuple<number, 4>>;
  readonly size: Field<Tuple<number, 2>>;
  readonly anchor: Field<Tuple<number, 2>>;
  readonly flags: Field<number>;
  readonly material: Field<number>;
}> = component(
  "icicle.Sprite",
  1,
  {
    texture: u32,
    rect: zeroReadsAs(vec4f, [0, 0, 1, 1]),
    color: zeroReadsAs(vec4f, [1, 1, 1, 1]),
    size: vec2f,
    anchor: zeroReadsAs(vec2f, [0.5, 0.5]),
    flags: u32,
    material: u32,
  },
  { track: true, requires: [Transform, Sorting] },
);
export type Sprite = ComponentValue<typeof Sprite>;

/** A named Sorting Layer and its Sort Axis: the direction along which positions draw later. */
export interface SortingLayer {
  readonly name: string;
  readonly axis: readonly [number, number, number];
}

/** The Sorting Layers in draw order; `Sorting.layer` indexes into it. One `default` layer sorts along +z. */
export const SortingLayers: ObjectResource<readonly SortingLayer[]> = objectResource<
  readonly SortingLayer[]
>("icicle.SortingLayers", 1, {
  serialize: {
    save: (layers) => layers.map(({ name, axis }) => ({ name, axis: [...axis] })),
    load: (json) => json as unknown as readonly SortingLayer[],
  },
});

const keys: System = system(
  "icicle.sort2d.keys",
  {
    sprites: query([read(Sorting), read(GlobalTransform), write(SortKey)]),
    layers: res(SortingLayers),
  },
  ({ sprites, layers }) => {
    sprites.forEach((sorting, global, key) => {
      const [x, y, z] = layers?.[sorting.layer]?.axis ?? [0, 0, 1];
      const m = global.matrix;
      const { hi, lo } = sortKey(
        sorting.layer,
        sorting.order,
        (m[3] as number) * x + (m[7] as number) * y + (m[11] as number) * z,
      );
      key.hi = hi;
      key.lo = lo;
    });
  },
);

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
const wordsOf = (buffer: ArrayBuffer): Words => ({
  f32: new Float32Array(buffer),
  u32: new Uint32Array(buffer),
  i32: new Int32Array(buffer),
});

/** The Sprite Pool on the CPU: one record per slot, and the slots in draw order. */
export interface SpritePool {
  /** One `spriteRecord` per slot, by slot; a free slot's record is zero. */
  readonly records: Uint32Array;
  readonly sorted: SortedSprites;
  /** The Draw Bucket of a Sprite's Material, which decides where segments cut. */
  drawBucket: (material: number) => number;
  slotOf(e: Entity): number | undefined;
  entityOf(slot: number): Entity | undefined;
}

class Pool implements SpritePool {
  readonly sorted: SortedSprites = new SortedSprites();
  drawBucket: (material: number) => number = () => 0;
  readonly #slots = new Map<Entity, number>();
  readonly #entities: (Entity | undefined)[] = [];
  readonly #free: number[] = [];
  #words: Words = wordsOf(new ArrayBuffer(0));

  get records(): Uint32Array {
    return this.#words.u32.subarray(0, this.#entities.length * recordWords);
  }

  slotOf(e: Entity): number | undefined {
    return this.#slots.get(e);
  }

  entityOf(slot: number): Entity | undefined {
    return this.#entities[slot];
  }

  allocate(e: Entity): void {
    if (this.#slots.has(e)) return;
    const slot = this.#free.pop() ?? this.#entities.length;
    this.#slots.set(e, slot);
    this.#entities[slot] = e;
    const used = this.#entities.length * recordWords;
    if (used > this.#words.u32.length) {
      const grown = wordsOf(new ArrayBuffer(4 * Math.max(used, 2 * this.#words.u32.length)));
      grown.u32.set(this.#words.u32);
      this.#words = grown;
    }
  }

  free(e: Entity): void {
    const slot = this.#slots.get(e);
    if (slot === undefined) return;
    this.#slots.delete(e);
    this.#entities[slot] = undefined;
    this.#free.push(slot);
    this.records.fill(0, slot * recordWords, (slot + 1) * recordWords);
    this.sorted.delete(slot);
  }

  write(e: Entity, sprite: Sprite, transform: readonly number[], key: SortKey): void {
    const slot = this.#slots.get(e);
    if (slot === undefined) return;
    const at = slot * recordWords;
    for (const [name, field] of Object.entries(spriteRecord)) {
      const value = name === "transform" ? transform : sprite[name as keyof Sprite];
      field.write(this.#words, at + (offsets[name] as number) / 4, value);
    }
    this.sorted.set(slot, key, this.drawBucket(sprite.material));
  }
}

export const SpritePool: ObjectResource<SpritePool> = objectResource<SpritePool>(
  "icicle.SpritePool",
  1,
  { state: false },
);

const extract: System = system(
  "icicle.sprite.extract",
  {
    sprites: query([read(Sprite), read(GlobalTransform), read(SortKey)]),
    alive: query([read(Sprite)]),
    added: readMessages(added(Sprite)),
    removed: readMessages(removed(Sprite)),
    pool: res(SpritePool),
  },
  ({ sprites, alive, added, removed, pool }) => {
    const p = pool as Pool;
    // Checking the Entity still has a Sprite makes the result independent of message order.
    for (const { entity } of added) if (alive.get(entity)) p.allocate(entity);
    for (const { entity } of removed) if (!alive.get(entity)) p.free(entity);
    sprites.forEach((sprite, global, key, e) => {
      p.write(e, sprite, global.matrix, key);
    });
    p.sorted.update();
  },
);

/** Sprites and their Sort Keys, and the Sprite Pool that Extract keeps in step with them. */
export const SpritePlugin: Plugin = definePlugin({
  name: "icicle.sprite",
  requires: [TransformPlugin],
  build(app) {
    app
      .add(ComponentKind, SortKey)
      .add(ComponentKind, Sorting)
      .add(ComponentKind, Sprite)
      .add(ResourceKind, SortingLayers)
      .add(ResourceKind, SpritePool)
      .addSystems(PostUpdate, [keys], { after: ["icicle.transform"] })
      .addSystems(Extract, [extract]);
  },
  start({ world }) {
    world.insertResource(SortingLayers, [{ name: "default", axis: [0, 0, 1] }]);
    world.insertResource(SpritePool, new Pool());
  },
});
