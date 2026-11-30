import type { Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import {
  type AssetContext,
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  asset,
  type DefinedAssetKind,
  defineAssetKind,
  endsIn,
} from "./asset.ts";
import { parseAssetRef } from "./asset-ref.ts";
import {
  array,
  type Component,
  ComponentKind,
  type ComponentOf,
  type ComponentValue,
  defineComponent,
  defineTag,
  type Entity,
  entity,
  enumOf,
  type Field,
  f32,
  type Tag,
  type Tuple,
  u32,
  type Words,
} from "./component.ts";
import { hash64 } from "./hash.ts";
import { ChildOf } from "./hierarchy.ts";
import { defineMethod } from "./inspection-method.ts";
import { defineMessage, type MessageOf } from "./message.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import {
  livePreview,
  type PreviewWrite,
  previewOf,
  previews,
  repose,
  restore,
  restoreInvalidPreview,
} from "./pose-preview-state.ts";
import { resolveEntity } from "./prepared-write.ts";
import {
  animationClipSuffix,
  IcicleError,
  type JsonObject,
  type PosePreviewState,
} from "./protocol-client.ts";
import { invalidParams } from "./protocol-error.ts";
import { parallelQuery, query, type RowLocation, read, write } from "./query.ts";
import type { Registry } from "./registry.ts";
import { instanceState, readyInstance, spawnSceneInstances } from "./scene-instance.ts";
import { First, PostUpdate } from "./schedule.ts";
import { schema } from "./schema.ts";
import {
  assetData,
  defineSystem,
  defineSystemSet,
  type PlacedSystem,
  res,
  world,
  writeMessages,
} from "./system.ts";
import { Time } from "./time.ts";
import { parseToml, tomlText } from "./toml.ts";
import { Transform, TransformPlugin } from "./transform.ts";
import { NO_ENTITY, shortestF32 } from "./value-codec.ts";
import type { Chunk, World } from "./world.ts";
import { entityRef } from "./world-methods.ts";

/** How a Channel's value changes between two keyframes, as glTF defines it. */
export type Interpolation = "step" | "linear" | "cubicSpline";

/** One Channel as given to `encodeAnimationClip`. */
export interface ChannelData {
  /** The Target Id of the Animation Targets it drives. */
  readonly target: number;
  /** `translation`, `rotation`, `scale`, `morphWeights`, or `<Component>.<field>` with an optional `[index]`. */
  readonly path: string;
  /** `linear` when omitted. */
  readonly interpolation?: Interpolation;
  /** Finite keyframe times in seconds, strictly increasing as f32 values. */
  readonly times: readonly number[];
  /** Each keyframe's value, one after another; a cubicSpline keyframe is in-tangent, value, out-tangent. */
  readonly values: readonly number[];
}

/** An Animation Clip as given to `encodeAnimationClip`. */
export interface AnimationClipData {
  /** Seconds; the last keyframe time of any Channel when omitted. */
  readonly duration?: number;
  readonly channels: readonly ChannelData[];
  /** Name path of each known Target Id. */
  readonly targetPaths?: Readonly<Record<number, string>>;
}

/** A Channel of a loaded Animation Clip, its Property Path resolved to a Component field. */
export interface Channel {
  readonly target: number;
  readonly path: string;
  readonly interpolation: Interpolation;
  readonly times: Float32Array;
  readonly values: Float32Array;
  /** The registered id of the Component it drives. */
  readonly component: string;
  readonly field: string;
  /** The first element of the field it drives, and how many. */
  readonly start: number;
  readonly stride: number;
  /** Whether it drives a rotation quaternion. */
  readonly rotation: boolean;
  /** Whether it drives integers or an enum, which take the value of the heaviest slot instead of a blend. */
  readonly integer: boolean;
}

/** The data of an `icicle.animationClip` Asset. */
export interface AnimationClip {
  readonly duration: number;
  /** Sorted by Target Id, then Property Path. */
  readonly channels: readonly Channel[];
  readonly targetPaths?: Readonly<Record<number, string>>;
}

/** The Target Id of an Animation Target's name path: FNV-1a 32 of its UTF-8 bytes. */
export function targetId(namePath: string): number {
  let h = 0x811c9dc5;
  for (const byte of new TextEncoder().encode(namePath)) h = Math.imul(h ^ byte, 0x01000193);
  return h >>> 0;
}

interface Header {
  readonly duration: number;
  readonly targetPaths?: Readonly<Record<number, string>>;
  readonly channels: readonly {
    target: number;
    path: string;
    interpolation: Interpolation;
    keys: number;
    values: number;
  }[];
}

/** The bytes of an `icicle.animationClip` Asset: a u32 header length, the JSON header, then f32 times and values. */
export function encodeAnimationClip(clip: AnimationClipData): Uint8Array {
  const duration = clip.duration ?? Math.max(0, ...clip.channels.map((c) => c.times.at(-1) ?? 0));
  const header: Header = {
    duration,
    ...(clip.targetPaths && { targetPaths: clip.targetPaths }),
    channels: clip.channels.map((c) => ({
      target: c.target,
      path: c.path,
      interpolation: c.interpolation ?? "linear",
      keys: c.times.length,
      values: c.values.length,
    })),
  };
  const json = new TextEncoder().encode(JSON.stringify(header));
  const headerWords = Math.ceil(json.length / 4);
  const floats = clip.channels.flatMap((c) => [...c.times, ...c.values]);
  const bytes = new Uint8Array(4 * (1 + headerWords + floats.length));
  new DataView(bytes.buffer).setUint32(0, json.length, true);
  bytes.set(json, 4);
  new Float32Array(bytes.buffer, 4 * (1 + headerWords)).set(floats);
  return bytes;
}

const ALIASES: ReadonlyMap<string, string> = new Map([
  ["translation", "icicle.Transform.translation"],
  ["rotation", "icicle.Transform.rotation"],
  ["scale", "icicle.Transform.scale"],
  ["morphWeights", "icicle.MorphWeights.weights"],
]);

/** Where a Property Path leads, for a Channel whose keyframes hold `width` numbers each. */
function resolvePath(
  registry: Registry,
  path: string,
  width: number,
  interpolation: Interpolation,
): Pick<Channel, "component" | "field" | "start" | "stride" | "rotation" | "integer"> {
  const fail = (why: string) => new Error(`Property Path "${path}" ${why}.`);
  const match = /^(.+)\.(\w+)(?:\[(\d+)\])?$/.exec(ALIASES.get(path) ?? path);
  if (!match) throw fail('is not "<Component>.<field>" with an optional "[index]"');
  const [, id = "", field = "", index] = match;
  const c = registry.entry(ComponentKind, id)?.value;
  if (!c) throw fail(`names no registered Component "${id}"`);
  const f = c.object || !Object.hasOwn(c.fields, field) ? undefined : c.fields[field];
  if (!f) throw fail(`names no field "${field}" of "${id}"`);
  if (!f.animate) throw fail("names a field that is not animatable");
  const item = (f.of ?? f).json;
  const integer = item.type === "integer" || item.enum !== undefined;
  const start = Number(index ?? 0);
  const length = f.of ? (f.json.minItems as number) : 1;
  if (f.animate === "rotation" && width !== 4) {
    throw fail(`drives a rotation, which takes 4 numbers per keyframe, not ${width}`);
  }
  if (!Number.isInteger(width) || width < 1 || start + width > length) {
    throw fail(`drives items ${start} to ${start + width - 1}, but its field has ${length}`);
  }
  if (integer && interpolation !== "step") {
    throw fail("drives integers, which only step interpolation can");
  }
  return {
    component: c.id,
    field,
    start,
    stride: width,
    rotation: f.animate === "rotation",
    integer,
  };
}

const utf8 = { encode: new TextEncoder(), decode: new TextDecoder() };

/** The clip a `.anim` document holds, its arrays checked so a broken file fails with why. */
function clipDocument(doc: unknown, path: string): AnimationClipData {
  const { channels } = (doc ?? {}) as { channels?: unknown };
  const arrays = (c: unknown) => {
    const { times, values } = (c ?? {}) as { times?: unknown; values?: unknown };
    return Array.isArray(times) && Array.isArray(values);
  };
  if (!Array.isArray(channels) || !channels.every(arrays)) {
    throw new Error(`"${path}" must hold channels, each with times and values arrays.`);
  }
  return doc as AnimationClipData;
}

/**
 * The Asset Kind `icicle.animationClip`: the bytes `encodeAnimationClip` makes, or a `.anim` file
 * holding an `AnimationClipData` as TOML.
 */
export const AnimationClipKind: DefinedAssetKind<AnimationClip> = defineAssetKind<AnimationClip>({
  id: "icicle.animationClip",
  extensions: [animationClipSuffix],
  look: { label: "Animation Clip", icon: "animation", hue: "animation" },
  author: (json) => utf8.encode.encode(tomlText(json as JsonObject)),
  decode(source: Uint8Array, ctx: AssetContext): AnimationClip {
    const bytes = endsIn(ctx.path, animationClipSuffix)
      ? encodeAnimationClip(clipDocument(parseToml(utf8.decode.decode(source)), ctx.path))
      : source;
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    const length = view.getUint32(0, true);
    const header = JSON.parse(new TextDecoder().decode(bytes.subarray(4, 4 + length))) as Header;
    const floats = new Float32Array(bytes.slice(4 + Math.ceil(length / 4) * 4).buffer);
    let at = 0;
    const channels = header.channels.map((c, channelIndex): Channel => {
      const times = floats.subarray(at, at + c.keys);
      const values = floats.subarray(at + c.keys, at + c.keys + c.values);
      at += c.keys + c.values;
      if (at > floats.length) throw new Error(`The clip ends before Channel "${c.path}" does.`);
      let previous = -Infinity;
      for (const time of times) {
        if (!Number.isFinite(time) || time <= previous) {
          throw new Error(
            `"${ctx.path}" Channel ${channelIndex} ("${c.path}") must have finite, strictly increasing keyframe times.`,
          );
        }
        previous = time;
      }
      const width = c.values / c.keys / (c.interpolation === "cubicSpline" ? 3 : 1);
      return {
        target: c.target,
        path: c.path,
        interpolation: c.interpolation,
        times,
        values,
        ...resolvePath(ctx.registry, c.path, width, c.interpolation),
      };
    });
    channels.sort((a, b) => a.target - b.target || (a.path < b.path ? -1 : 1));
    return {
      duration: Math.fround(header.duration),
      channels,
      ...(header.targetPaths && { targetPaths: header.targetPaths }),
    };
  },
  encode: ({ duration, channels, targetPaths }) =>
    encodeAnimationClip({
      duration,
      channels: channels.map(({ target, path, interpolation, times, values }) => ({
        target,
        path,
        interpolation,
        times: Array.from(times),
        values: Array.from(values),
      })),
      ...(targetPaths && { targetPaths }),
    }),
  describe: ({ duration, channels, targetPaths }) => ({
    duration,
    ...(targetPaths && { targetPaths }),
    channels: channels.map(({ target, path, interpolation, times }) => {
      const targetPath = targetPaths?.[target];
      return {
        target,
        path,
        interpolation,
        keys: times.length,
        ...(targetPath !== undefined ? { targetPath } : {}),
      };
    }),
  }),
});

/** Gives a group of Joints their indices; their pose goes to the GPU as one. */
export const Skeleton: Tag = defineTag("icicle.Skeleton");

export interface Joint {
  skeleton: Entity;
  index: number;
}

/** An Entity whose Transform poses a Skin: joint `index` of `skeleton`. */
export const Joint: ComponentOf<Joint> = defineComponent(
  "icicle.Joint",
  { skeleton: entity, index: u32 },
  { requires: [Transform] },
);

export interface SkinnedMesh {
  skeleton: Entity;
}

/** A Mesh Instance posed by the Joints of a Skeleton. */
export const SkinnedMesh: ComponentOf<SkinnedMesh> = defineComponent("icicle.SkinnedMesh", {
  skeleton: entity,
});

export interface AnimationTarget {
  player: Entity;
  id: number;
}

/**
 * An Entity Animation Clips drive: their Channels for Target Id `id`, played by `player`. With no
 * live Animation Player there, `icicle.animation.bind` sets the nearest one up the Hierarchy.
 */
export const AnimationTarget: ComponentOf<AnimationTarget> = defineComponent(
  "icicle.AnimationTarget",
  { player: entity.default(NO_ENTITY), id: u32 },
);

export interface MorphWeights {
  weights: Tuple<number, 128>;
}

/** The weights of a Mesh's Morph Targets, shared by all its Sections. */
export const MorphWeights: ComponentOf<MorphWeights> = defineComponent("icicle.MorphWeights", {
  weights: array(f32, 128).animatable(),
});

const SLOTS = 4;

export interface AnimationPlayer {
  clip: Tuple<AssetHandle, 4>;
  time: Tuple<number, 4>;
  speed: Tuple<number, 4>;
  weight: Tuple<number, 4>;
  weightRate: Tuple<number, 4>;
  mode: Tuple<"loop" | "once", 4>;
}

/**
 * Plays up to 4 Animation Clips at once, one per slot. Each slot has a clip, its time in seconds,
 * a speed, a weight in [0, 1] and how fast the weight changes per second; `once` stops at the end.
 */
export const AnimationPlayer: ComponentOf<AnimationPlayer> = defineComponent(
  "icicle.AnimationPlayer",
  {
    clip: array(asset(AnimationClipKind.id), SLOTS),
    time: array(f32, SLOTS),
    speed: array(f32, SLOTS).default([1, 1, 1, 1]),
    weight: array(f32, SLOTS),
    weightRate: array(f32, SLOTS),
    mode: array(enumOf("loop", "once"), SLOTS),
  },
);

export interface AnimationFinished {
  player: Entity;
  slot: number;
}

/** Written when a `once` slot reaches the end of its clip. */
export const AnimationFinished: MessageOf<AnimationFinished> = defineMessage(
  "icicle.AnimationFinished",
  { player: entity, slot: u32 },
);

const ANIMATION = "icicle.animation";
const AnimationSet = defineSystemSet(ANIMATION, { before: ["icicle.transform"] });

type PlayerValue = ComponentValue<typeof AnimationPlayer>;
type Slot = {
  clip: AssetHandle;
  time: number;
  speed: number;
  weight: number;
  weightRate: number;
  mode: "loop" | "once";
};
const EMPTY_SLOT: Slot = { clip: 0, time: 0, speed: 1, weight: 0, weightRate: 0, mode: "loop" };

const copySlots = (p: Readonly<PlayerValue>): PlayerValue => ({
  clip: [...p.clip],
  time: [...p.time],
  speed: [...p.speed],
  weight: [...p.weight],
  weightRate: [...p.weightRate],
  mode: [...p.mode],
});

function setSlot(p: PlayerValue, s: number, slot: Slot): void {
  for (const key of Object.keys(slot) as (keyof Slot)[]) {
    (p[key] as unknown[])[s] = slot[key];
  }
}

/** Sets an Animation Player to play only `clip`, from its start at full weight. */
function play(world: World, player: Entity, clip: string, mode: Slot["mode"] = "loop"): void {
  const p = copySlots(world.get(player, AnimationPlayer) ?? EMPTY_PLAYER);
  for (let s = 0; s < SLOTS; s++) setSlot(p, s, EMPTY_SLOT);
  setSlot(p, 0, { ...EMPTY_SLOT, clip: clipHandle(world, clip), weight: 1, mode });
  world.insert(player, AnimationPlayer, p);
}

/**
 * Fades every playing slot out and `clip` in from its start, over `duration` seconds: the new
 * clip takes a free slot, or else the one with the lowest weight.
 */
function crossfade(
  world: World,
  player: Entity,
  clip: string,
  duration: number,
  mode: Slot["mode"] = "loop",
): void {
  if (!(duration > 0)) {
    play(world, player, clip, mode);
    return;
  }
  const p = copySlots(world.get(player, AnimationPlayer) ?? EMPTY_PLAYER);
  const free = p.clip.indexOf(0);
  const slot = free >= 0 ? free : p.weight.indexOf(Math.min(...p.weight));
  for (let s = 0; s < SLOTS; s++) if (p.clip[s] !== 0) p.weightRate[s] = -1 / duration;
  setSlot(p, slot, {
    ...EMPTY_SLOT,
    clip: clipHandle(world, clip),
    weightRate: 1 / duration,
    mode,
  });
  world.insert(player, AnimationPlayer, p);
}

const EMPTY_PLAYER: PlayerValue = copySlots({
  clip: [0, 0, 0, 0],
  time: [0, 0, 0, 0],
  speed: [1, 1, 1, 1],
  weight: [0, 0, 0, 0],
  weightRate: [0, 0, 0, 0],
  mode: ["loop", "loop", "loop", "loop"],
});

const clipHandle = (world: World, ref: string): AssetHandle =>
  (world.resource(AssetsResource) as AssetStore).load(ref);

/** Helpers that only write Animation Player slots, and the Target Id rule. */
export const animation: {
  readonly play: typeof play;
  readonly crossfade: typeof crossfade;
  readonly targetId: typeof targetId;
} = { play, crossfade, targetId };

const bind = defineSystem({
  id: "icicle.animation.bind",
  on: PostUpdate,
  in: [AnimationSet],
  edit: "skip",
  params: {
    targets: parallelQuery([write(AnimationTarget)]),
    parents: query([read(ChildOf)]),
    players: query([read(AnimationPlayer)]),
  },
  run({ targets, parents, players }) {
    targets.forEach((target, e) => {
      if (players.get(target.player)) return;
      for (let a: Optional<Entity> = e; a !== undefined; a = parents.get(a)?.[0].parent) {
        if (players.get(a)) {
          target.player = a;
          return;
        }
      }
    });
  },
});

const advance = defineSystem({
  id: "icicle.animation.advance",
  on: PostUpdate,
  in: [AnimationSet],
  after: [bind],
  edit: "skip",
  params: {
    players: query([write(AnimationPlayer)]),
    time: res(Time),
    clips: assetData(AnimationClipKind),
    finished: writeMessages(AnimationFinished),
  },
  run({ players, time: { dt }, clips, finished }) {
    players.forEach((p, player) => {
      const slots = copySlots(p);
      const { clip, time, speed, weight, weightRate, mode } = slots;
      for (let s = 0; s < SLOTS; s++) {
        const h = clip[s] as AssetHandle;
        if (h === 0) continue;
        const rate = weightRate[s] as number;
        weight[s] = Math.min(Math.max((weight[s] as number) + rate * dt, 0), 1);
        if (weight[s] === 0 && rate <= 0) {
          setSlot(slots, s, EMPTY_SLOT);
          continue;
        }
        const data = clips.get(h);
        if (!data) continue;
        const { duration } = data;
        const before = time[s] as number;
        const t = before + (speed[s] as number) * dt;
        if (mode[s] === "loop") {
          // Kept wrapped, so the time never grows large enough to lose precision.
          const wrapped = duration > 0 ? t - Math.floor(t / duration) * duration : 0;
          time[s] = Math.fround(wrapped) < duration ? wrapped : 0;
          continue;
        }
        const end = (speed[s] as number) < 0 ? 0 : duration;
        time[s] = Math.min(Math.max(t, 0), duration);
        if (time[s] === end && before !== end) finished.write({ player, slot: s });
      }
      Object.assign(p, slots);
    });
  },
});

/**
 * Samples a Channel at `t` into `out`; returns the keyframe at or before `t`. `key` is where to
 * look first, any number: Channels with the same keyframe times share where they are.
 */
function sample(ch: Channel, t: number, key: number, out: Float64Array): number {
  const { times, values, stride } = ch;
  const last = times.length - 1;
  let k = key;
  if (k > last || !((times[k] as number) <= t && (k === last || (times[k + 1] as number) > t))) {
    // The last keyframe at or before t, or the first, by binary search.
    k = 0;
    let hi = last;
    while (k < hi) {
      const mid = (k + hi + 1) >>> 1;
      if ((times[mid] as number) <= t) k = mid;
      else hi = mid - 1;
    }
  }
  const cubic = ch.interpolation === "cubicSpline";
  // A cubicSpline keyframe holds in-tangent, value, out-tangent.
  const at = (cubic ? 3 * k + 1 : k) * stride;
  if (k === last || t <= (times[0] as number) || ch.interpolation === "step") {
    for (let e = 0; e < stride; e++) out[e] = values[at + e] as number;
    return k;
  }
  const t0 = times[k] as number;
  const gap = (times[k + 1] as number) - t0;
  const u = (t - t0) / gap;
  if (cubic) {
    const u2 = u * u;
    const u3 = u * u * u;
    const h00 = 2 * u3 - 3 * u2 + 1;
    const h10 = u3 - 2 * u2 + u;
    const h01 = 3 * u2 - 2 * u3;
    const h11 = u3 - u2;
    for (let e = 0; e < stride; e++) {
      const v = at + e;
      out[e] =
        h00 * (values[v] as number) +
        h10 * gap * (values[v + stride] as number) +
        h01 * (values[v + 3 * stride] as number) +
        h11 * gap * (values[v + 2 * stride] as number);
    }
    if (ch.rotation) normalize(out);
    return k;
  }
  if (ch.rotation) {
    slerp(values, at, u, out);
    return k;
  }
  for (let e = 0; e < stride; e++) {
    const v = values[at + e] as number;
    out[e] = v + ((values[at + stride + e] as number) - v) * u;
  }
  return k;
}

/** Spherical interpolation from the quaternion at `a` to the one after it, along the shorter arc. */
function slerp(values: Float32Array, a: number, u: number, out: Float64Array): void {
  let d = 0;
  for (let e = 0; e < 4; e++) d += (values[a + e] as number) * (values[a + 4 + e] as number);
  const sign = d < 0 ? -1 : 1;
  d = Math.abs(d);
  let wa = 1 - u;
  let wb = u;
  // Nearly the same rotation: sin θ is too small to divide by, and lerp is as good.
  if (d < 0.9995) {
    const theta = Math.acos(d);
    const sin = Math.sin(theta);
    wa = Math.sin(wa * theta) / sin;
    wb = Math.sin(wb * theta) / sin;
  }
  for (let e = 0; e < 4; e++) {
    out[e] = wa * (values[a + e] as number) + sign * wb * (values[a + 4 + e] as number);
  }
  normalize(out);
}

/** Makes the quaternion that `q` starts with unit length. */
function normalize(q: number[] | Float64Array): void {
  const n = Math.hypot(q[0] as number, q[1] as number, q[2] as number, q[3] as number);
  for (let e = 0; e < 4; e++) q[e] = (q[e] as number) / n;
}

/** A field Channels can drive, as a Blend holds it. */
interface DrivenField {
  readonly name: string;
  readonly field: Field<unknown>;
  /** Where its items start among those of all the Component's driven fields. */
  readonly first: number;
  /** The word offset of each item within a row. */
  readonly words: readonly number[];
  readonly rotation: boolean;
  readonly integer: boolean;
  /** Whether each of its items is an f32, or else 32 bits of an integer. */
  readonly float: boolean;
  driven: boolean;
}

/** A Channel of one Component: the field it drives, and the place in the Blend of its first item. */
interface Track {
  readonly channel: Channel;
  readonly to: DrivenField;
  readonly first: number;
}

/** Blends Channels that drive one Entity's fields of one Component by the weights of their slots. */
class Blend {
  readonly component: Component;
  /** Whether every driven item is one number in one word, so `writeRow` can write them. */
  readonly plain: boolean;
  private readonly fields: DrivenField[] = [];
  /** Each item's weighted sum and total weight; no weight, as every slot added has some, is not driven. */
  private readonly sum: Float64Array;
  private readonly total: Float64Array;
  private readonly sampled: Float64Array;
  private readonly keys = new Uint32Array(SLOTS);
  /** By clip, as a clip loaded anew is another object. */
  private readonly byClip = new WeakMap<AnimationClip, ReadonlyMap<number, readonly Track[]>>();

  constructor(component: Component) {
    this.component = component;
    let items = 0;
    let widest = 4;
    let plain = true;
    for (const [name, field] of Object.entries(component.fields)) {
      if (!field.animate) continue;
      const { of, itemAt = (i: number) => i } = field;
      const { type } = (of ?? field).json;
      const float = type === "number";
      const integer = type === "integer" || (of ?? field).json.enum !== undefined;
      const length = of ? (field.json.minItems as number) : 1;
      const at = (component.layout.offsets[name] as number) / 4;
      plain &&= (of ?? field).size === 4 && (float || type === "integer");
      this.fields.push({
        name,
        field,
        first: items,
        words: Array.from({ length }, (_, i) => at + itemAt(i)),
        rotation: field.animate === "rotation",
        integer,
        float,
        driven: false,
      });
      items += length;
      widest = Math.max(widest, length);
    }
    this.plain = plain;
    this.sum = new Float64Array(items);
    this.total = new Float64Array(items);
    this.sampled = new Float64Array(widest);
  }

  /** The clip's Channels that drive this Component, by Target Id. */
  tracks(clip: AnimationClip): ReadonlyMap<number, readonly Track[]> {
    const known = this.byClip.get(clip);
    if (known) return known;
    const tracks = new Map<number, Track[]>();
    for (const channel of clip.channels) {
      const to = this.fields.find((f) => f.name === channel.field);
      if (channel.component !== this.component.id || !to) continue;
      const track = { channel, to, first: to.first + channel.start };
      const own = tracks.get(channel.target);
      if (own) own.push(track);
      else tracks.set(channel.target, [track]);
    }
    this.byClip.set(clip, tracks);
    return tracks;
  }

  /** Adds one slot's Channels, sampled at `time`; `weight` is more than 0. */
  add(tracks: readonly Track[], time: number, weight: number, slot: number): void {
    const { sum, total, sampled, keys } = this;
    for (const { channel, to, first } of tracks) {
      keys[slot] = sample(channel, time, keys[slot] as number, sampled);
      to.driven = true;
      const { stride } = channel;
      let w = weight;
      if (to.rotation) {
        // q and -q are the same rotation; summing needs them in one hemisphere.
        let dot = 0;
        for (let e = 0; e < 4; e++) dot += (sampled[e] as number) * (sum[first + e] as number);
        if (dot < 0) w = -weight;
      }
      for (let e = 0; e < stride; e++) {
        const i = first + e;
        const was = total[i] as number;
        // An integer takes the heaviest slot's value, the earliest on a tie.
        if (to.integer && was >= weight) continue;
        sum[i] = (to.integer ? 0 : (sum[i] as number)) + w * (sampled[e] as number);
        total[i] = to.integer ? weight : was + weight;
      }
    }
  }

  /** Replaces the items of `f` that a slot drove, normalizes a rotation, and starts over. */
  private finish(f: DrivenField, items: number[] | Float64Array): void {
    const { sum, total } = this;
    const { first } = f;
    const end = first + f.words.length;
    for (let i = first; i < end; i++) {
      if (total[i] === 0) continue;
      const x = (sum[i] as number) / (total[i] as number);
      items[i - first] = f.integer ? Math.round(x) : x;
    }
    if (f.rotation) normalize(items);
    sum.fill(0, first, end);
    total.fill(0, first, end);
    f.driven = false;
  }

  /** Writes what was added since the last write into `value`; what no Channel drives stays as it was. */
  write(value: Record<string, unknown>): void {
    const written: Record<string, unknown> = {};
    for (const f of this.fields) {
      if (!f.driven) continue;
      const current = value[f.name];
      const items = Array.isArray(current) ? [...current] : [current];
      this.finish(f, items);
      const { enum: names } = (f.field.of ?? f.field).json as { enum?: readonly string[] };
      const values = names ? items.map((v) => (typeof v === "number" ? names[v] : v)) : items;
      written[f.name] = Array.isArray(current) ? values : values[0];
    }
    Object.assign(value, written);
  }

  /** Whether anything was added since the last write. */
  any(): boolean {
    for (const f of this.fields) if (f.driven) return true;
    return false;
  }

  /** `write` into the row `words` holds. */
  writeRow(words: Words): void {
    const { sampled } = this;
    for (const f of this.fields) {
      if (!f.driven) continue;
      const at = f.words;
      const view = f.float ? words.f32 : words.i32;
      for (let i = 0; i < at.length; i++) sampled[i] = view[at[i] as number] as number;
      this.finish(f, sampled);
      for (let i = 0; i < at.length; i++) view[at[i] as number] = sampled[i] as number;
    }
  }
}

/** The System that writes the sampled, blended Channels into one Component's fields. */
function applySystem(c: Component): PlacedSystem {
  const blend = new Blend(c);
  const at: RowLocation = { chunk: undefined, row: 0 };
  return defineSystem({
    id: `icicle.animation.apply.${c.id}`,
    on: PostUpdate,
    in: [AnimationSet],
    after: [advance],
    edit: "skip",
    params: {
      targets: parallelQuery([read(AnimationTarget), write(c)]),
      players: query([read(AnimationPlayer)]),
      data: assetData(AnimationClipKind),
    },
    run({ targets, players, data }) {
      const target = targets.row(AnimationTarget);
      const value = targets.row(c);
      const p = players.row(AnimationPlayer);
      // The playing slots of one Player, whose targets mostly come one after another.
      let player: Optional<Entity>;
      const playing: {
        tracks: ReadonlyMap<number, readonly Track[]>;
        time: number;
        weight: number;
      }[] = [];
      targets.forEachChunk((chunk, from, to) => {
        for (let row = from; row < to; row++) {
          target.load(chunk, row);
          const owner = entity.read(target, target.at.player);
          if (owner !== player) {
            player = owner;
            playing.length = 0;
            if (players.locate(owner, at) && p.load(at.chunk as Chunk, at.row)) {
              for (let s = 0; s < SLOTS; s++) {
                const weight = p.f32[p.at.weight + s] as number;
                const handle = p.u32[p.at.clip + s] as AssetHandle;
                const clip = handle === 0 || !(weight > 0) ? undefined : data.get(handle);
                if (!clip) continue;
                const time = p.f32[p.at.time + s] as number;
                playing.push({ tracks: blend.tracks(clip), time, weight });
              }
            }
          }
          const id = target.u32[target.at.id] as number;
          for (let s = 0; s < playing.length; s++) {
            const { tracks, time, weight } = playing[s] as (typeof playing)[number];
            const own = tracks.get(id);
            if (own) blend.add(own, time, weight, s);
          }
          if (!blend.any()) continue;
          if (blend.plain) {
            value.load(chunk, row);
            blend.writeRow(value);
            value.store(chunk, row);
          } else {
            const [, cursor] = targets.get(chunk.entities[row] as Entity) ?? [];
            blend.write(cursor as Record<string, unknown>);
          }
        }
      });
    },
  });
}

/** Each Entity under `root`, depth first. */
function* descendants(world: World, root: Entity): Iterable<Entity> {
  const pending: Entity[] = [];
  let entity = root;
  for (;;) {
    const children = world.children(entity);
    for (let i = children.length - 1; i >= 0; i--) pending.push(children[i] as Entity);
    const next = pending.pop();
    if (next === undefined) return;
    yield next;
    entity = next;
  }
}

const endInvalidPreview = defineSystem({
  id: "icicle.animation.endInvalidPreview",
  on: First,
  after: [spawnSceneInstances],
  params: { w: world() },
  run({ w }) {
    restoreInvalidPreview(w);
  },
});

function editOnly(app: App): void {
  if (app.mode !== "edit") {
    throw new IcicleError("icicle.bad_state", "Pose previews run only in Edit Mode.");
  }
}

/** The canonical reference and data of the Animation Clip `ref` names, requesting it if no one has; it must be ready. */
function readyClip(world: World, ref: string): [string, AnimationClip] {
  const store = world.resource(AssetsResource) as AssetStore;
  let handle: AssetHandle;
  try {
    const { kind } = parseAssetRef(ref);
    if (kind !== AnimationClipKind.id)
      throw new Error(`its Asset Kind is not ${AnimationClipKind.id}`);
    handle = store.load(ref);
  } catch (e) {
    throw invalidParams("clip", `is invalid: ${(e as Error).message}`);
  }
  const { state, error, ref: canonical } = store.info(handle);
  if (state !== "ready") {
    throw new IcicleError(
      "icicle.bad_state",
      `Animation Clip "${ref}" is ${state}${error === undefined ? "" : `: ${error}`}.`,
      {
        path: "clip",
        details: { state },
        ...(state === "loading" && { hint: "Step the App until it is ready, then call again." }),
      },
    );
  }
  return [canonical, store.get(handle) as AnimationClip];
}

const preview = defineMethod({
  id: "animation.preview",
  summary:
    "In Edit Mode, poses a Scene Instance's subtree as an Animation Clip does at a time in seconds, clamped to the clip: the Transforms and MorphWeights of its Animation Targets.",
  effect: "write",
  params: schema.object({ entity: entityRef, clip: schema.string(), time: schema.number() }),
  result: schema.object({ time: schema.number(), duration: schema.number() }),
  handle(params, app) {
    editOnly(app);
    const { world } = app;
    const root = resolveEntity(world, params.entity, "entity");
    readyInstance(world, root);
    const [ref, clip] = readyClip(world, params.clip);
    const time = Math.fround(Math.min(Math.max(params.time, 0), clip.duration));
    const posed: [Entity, Blend, number][] = [];
    const blends = [Transform, MorphWeights].map((c) => new Blend(c));
    for (const entity of descendants(world, root)) {
      const id = world.get(entity, AnimationTarget)?.id;
      if (id === undefined) continue;
      for (const b of blends) {
        if (b.tracks(clip).has(id) && world.get(entity, b.component)) posed.push([entity, b, id]);
      }
    }
    if (posed.length === 0) {
      throw invalidParams(
        "clip",
        `drives no Transform or MorphWeights of an Animation Target under Scene Instance ${root}`,
      );
    }
    const pose = {
      clip: ref,
      time,
      duration: clip.duration,
      apply(w: World, write: PreviewWrite) {
        for (const [entity, blend, id] of posed) {
          const value = w.get(entity, blend.component) as Record<string, unknown>;
          blend.add(blend.tracks(clip).get(id) ?? [], time, 1, 0);
          blend.write(value);
          write(entity, blend.component, value);
        }
      },
    };
    repose(world, root, pose, previewOf(world, root)?.expressions);
    return { time, duration: clip.duration };
  },
});

const clearPreview = defineMethod({
  id: "animation.clear_preview",
  summary:
    "Ends the pose preview: puts back each field item it wrote that nothing has written since.",
  effect: "write",
  params: schema.empty(),
  result: schema.null(),
  handle(_, app) {
    editOnly(app);
    restore(app.world);
    return null;
  },
});

const previewState = defineMethod({
  id: "animation.preview_state",
  summary:
    "Reads the pose preview and the state of the Scene Instance `entity` names; with the cursor of an earlier read, only when either changed. Subscribe to follow them.",
  effect: "read",
  params: schema.object({
    entity: schema.optional(entityRef),
    since: schema.optional(schema.string()),
  }),
  result: schema.object({
    cursor: schema.string(),
    updates: schema.array(
      schema.object({
        preview: schema.union(
          schema.object({
            entity: schema.integer(),
            clip: schema.string(),
            time: schema.number(),
            duration: schema.number(),
          }),
          schema.null(),
        ),
        instance: schema.union(
          schema.object({
            entity: schema.integer(),
            state: schema.enum("loading", "ready", "unavailable"),
            reason: schema.optional(schema.string()),
          }),
          schema.null(),
        ),
      }),
    ),
  }),
  handle({ entity, since }, app) {
    const { world } = app;
    const p = previews.get(world);
    const pose = p && livePreview(world, p) ? p.pose : undefined;
    const preview =
      p && pose
        ? { entity: p.entity, clip: pose.clip, time: pose.time, duration: pose.duration }
        : null;
    let root: Optional<Entity>;
    try {
      if (entity !== undefined) root = resolveEntity(world, entity, "entity");
    } catch {} // An Entity gone, as when its Scene was replaced, reads as no instance.
    const state: PosePreviewState = {
      preview,
      instance: root === undefined ? null : instanceState(world, root),
    };
    const cursor = hash64(JSON.stringify(state));
    return { cursor, updates: cursor === since ? [] : [state] };
  },
});

const clipKeys = defineMethod({
  id: "animation.clip_keys",
  summary:
    "Reads a ready Animation Clip's key times by Animation Target: the Property Paths its Channels drive and every key time of them, merged.",
  effect: "read",
  params: schema.object({ clip: schema.string() }),
  result: schema.object({
    clip: schema.string(),
    duration: schema.number(),
    targets: schema.array(
      schema.object({
        target: schema.integer(),
        targetPath: schema.optional(schema.string()),
        paths: schema.array(schema.string()),
        times: schema.array(schema.number()),
      }),
    ),
  }),
  handle(params, app) {
    const [ref, clip] = readyClip(app.world, params.clip);
    // Channels come sorted by Target Id, then Property Path, so the Map keeps both orders.
    const byTarget = new Map<number, { paths: Set<string>; times: Set<number> }>();
    for (const ch of clip.channels) {
      const keys = byTarget.get(ch.target) ?? { paths: new Set(), times: new Set() };
      byTarget.set(ch.target, keys);
      keys.paths.add(ch.path);
      for (const t of ch.times) keys.times.add(t);
    }
    const targets = [...byTarget].map(([target, { paths, times }]) => {
      const targetPath = clip.targetPaths?.[target];
      return {
        target,
        ...(targetPath !== undefined && { targetPath }),
        paths: [...paths],
        times: [...times].sort((a, b) => a - b),
      };
    });
    return { clip: ref, duration: clip.duration, targets };
  },
});

const clipChannels = defineMethod({
  id: "animation.clip_channels",
  summary:
    "Reads a ready Animation Clip's Channels, by Target Id then Property Path: each one's interpolation, key times in seconds and values one key after another, as a .anim file holds them; with at, also each one's value sampled at that second.",
  effect: "read",
  params: schema.object({ clip: schema.string(), at: schema.optional(schema.number()) }),
  result: schema.object({
    clip: schema.string(),
    duration: schema.number(),
    targetPaths: schema.optional(schema.record(schema.string())),
    channels: schema.array(
      schema.object({
        target: schema.integer(),
        path: schema.string(),
        interpolation: schema.enum("step", "linear", "cubicSpline"),
        times: schema.array(schema.number()),
        values: schema.array(schema.number()),
        value: schema.optional(schema.array(schema.number())),
      }),
    ),
  }),
  handle({ clip: given, at }, app) {
    const [ref, clip] = readyClip(app.world, given);
    const channels = clip.channels.map((ch) => {
      const value = new Float64Array(ch.stride);
      if (at !== undefined) sample(ch, at, 0, value);
      return {
        target: ch.target,
        path: ch.path,
        interpolation: ch.interpolation,
        times: Array.from(ch.times, shortestF32),
        values: Array.from(ch.values, shortestF32),
        ...(at !== undefined && { value: Array.from(value, shortestF32) }),
      };
    });
    return {
      clip: ref,
      duration: shortestF32(clip.duration),
      ...(clip.targetPaths && { targetPaths: { ...clip.targetPaths } }),
      channels,
    };
  },
});

/** Animation Clips, the Components they drive, and the `icicle.animation` System Set in postUpdate. */
export const AnimationPlugin: Plugin = definePlugin({
  name: "icicle.animation",
  requires: [TransformPlugin],
  register: [
    Skeleton,
    Joint,
    SkinnedMesh,
    AnimationTarget,
    AnimationPlayer,
    MorphWeights,
    AnimationFinished,
    AnimationClipKind,
    preview,
    clearPreview,
    previewState,
    clipKeys,
    clipChannels,
    AnimationSet,
    endInvalidPreview,
    bind,
    advance,
  ],
  finish(app) {
    const animated = app
      .added(ComponentKind)
      .filter((c): c is Component => !c.object && Object.values(c.fields).some((f) => f.animate));
    app.register(animated.map(applySystem));
  },
});
