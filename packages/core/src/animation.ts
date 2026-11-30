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
  parseAssetRef,
} from "./asset.ts";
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
import { IcicleError, type JsonObject, type PosePreviewState } from "./protocol-client.ts";
import { parallelQuery, query, read, write } from "./query.ts";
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
import { parseDocument, tomlText } from "./toml.ts";
import { Transform, TransformPlugin } from "./transform.ts";
import { NO_ENTITY } from "./value-codec.ts";
import type { World } from "./world.ts";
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

/** The clip a `.ianim` document holds, its arrays checked so a broken file fails with why. */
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
 * The Asset Kind `icicle.animationClip`: the bytes `encodeAnimationClip` makes, or a `.ianim` file
 * holding an `AnimationClipData` as TOML or JSON text.
 */
export const AnimationClipKind: DefinedAssetKind<AnimationClip> = defineAssetKind<AnimationClip>({
  id: "icicle.animationClip",
  extensions: [".ianim"],
  author: (json) => utf8.encode.encode(tomlText(json as JsonObject)),
  decode(source: Uint8Array, ctx: AssetContext): AnimationClip {
    const bytes = ctx.path.split("#", 1)[0]?.endsWith(".ianim")
      ? encodeAnimationClip(clipDocument(parseDocument(utf8.decode.decode(source)), ctx.path))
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

/** Samples a Channel at `t` into `out`. */
function sample(ch: Channel, t: number, out: number[]): void {
  const { times, values, stride } = ch;
  const last = times.length - 1;
  const cubic = ch.interpolation === "cubicSpline";
  // A cubicSpline keyframe holds in-tangent, value, out-tangent; `part` picks one of them.
  const at = (k: number, part: number) => (cubic ? 3 * k + part : k) * stride;
  const value = (k: number, e: number) => values[at(k, 1) + e] as number;
  // The last keyframe at or before t, or the first, by binary search.
  let [k, hi] = [0, last];
  while (k < hi) {
    const mid = (k + hi + 1) >>> 1;
    if ((times[mid] as number) <= t) k = mid;
    else hi = mid - 1;
  }
  if (k === last || t <= (times[0] as number) || ch.interpolation === "step") {
    for (let e = 0; e < stride; e++) out[e] = value(k, e);
    return;
  }
  const t0 = times[k] as number;
  const gap = (times[k + 1] as number) - t0;
  const u = (t - t0) / gap;
  if (cubic) {
    const [u2, u3] = [u * u, u * u * u];
    const [h00, h10, h01, h11] = [2 * u3 - 3 * u2 + 1, u3 - 2 * u2 + u, 3 * u2 - 2 * u3, u3 - u2];
    for (let e = 0; e < stride; e++) {
      const outTangent = values[at(k, 2) + e] as number;
      const inTangent = values[at(k + 1, 0) + e] as number;
      out[e] =
        h00 * value(k, e) + h10 * gap * outTangent + h01 * value(k + 1, e) + h11 * gap * inTangent;
    }
    if (ch.rotation) normalize(out);
    return;
  }
  if (ch.rotation) {
    slerp(values.subarray(k * 4, k * 4 + 4), values.subarray(k * 4 + 4, k * 4 + 8), u, out);
    return;
  }
  for (let e = 0; e < stride; e++) out[e] = value(k, e) + (value(k + 1, e) - value(k, e)) * u;
}

/** Spherical interpolation from `a` to `b`, along the shorter arc. */
function slerp(a: Float32Array, b: Float32Array, u: number, out: number[]): void {
  let d = 0;
  for (let e = 0; e < 4; e++) d += (a[e] as number) * (b[e] as number);
  const sign = d < 0 ? -1 : 1;
  d = Math.abs(d);
  let wa = 1 - u;
  let wb = u;
  // Nearly the same rotation: sin θ is too small to divide by, and lerp is as good.
  if (d < 0.9995) {
    const theta = Math.acos(d);
    wa = Math.sin(wa * theta) / Math.sin(theta);
    wb = Math.sin(wb * theta) / Math.sin(theta);
  }
  for (let e = 0; e < 4; e++) out[e] = wa * (a[e] as number) + sign * wb * (b[e] as number);
  normalize(out);
}

function normalize(q: number[]): void {
  const n = Math.hypot(...q);
  for (let e = 0; e < q.length; e++) q[e] = (q[e] as number) / n;
}

/** The index of the first Channel for Target Id `id` or after it, by binary search. */
function firstChannel(channels: readonly Channel[], id: number): number {
  let [lo, hi] = [0, channels.length];
  while (lo < hi) {
    const mid = (lo + hi) >>> 1;
    if ((channels[mid] as Channel).target < id) lo = mid + 1;
    else hi = mid;
  }
  return lo;
}

/**
 * Writes into `value` the Channels of Target Id `id` that drive `c`, each clip sampled at its time
 * and blended by its weight; what no clip drives stays as it was.
 */
function blend(
  c: Component,
  id: number,
  clips: readonly Optional<AnimationClip>[],
  time: readonly number[],
  weight: readonly number[],
  value: Record<string, unknown>,
): void {
  // Per field: each element's weighted sum and total weight.
  const blends = new Map<string, { sum: number[]; total: number[]; ch: Channel }>();
  const out: number[] = [];
  for (let s = 0; s < clips.length; s++) {
    const clip = clips[s];
    if (!clip) continue;
    const w = weight[s] as number;
    const { channels } = clip;
    for (let i = firstChannel(channels, id); channels[i]?.target === id; i++) {
      const ch = channels[i] as Channel;
      if (ch.component !== c.id) continue;
      sample(ch, time[s] as number, out);
      let blend = blends.get(ch.field);
      if (!blend) {
        blend = { sum: [], total: [], ch };
        blends.set(ch.field, blend);
      }
      const { sum, total } = blend;
      // q and -q are the same rotation; summing needs them in one hemisphere.
      const dot = ch.rotation ? out.reduce((d, v, e) => d + v * (sum[e] ?? 0), 0) : 0;
      const sign = dot < 0 ? -1 : 1;
      for (let e = 0; e < ch.stride; e++) {
        const i = ch.start + e;
        const was = total[i] ?? 0;
        // An integer takes the heaviest slot's value, the earliest on a tie.
        if (ch.integer && was >= w) continue;
        sum[i] = (ch.integer ? 0 : (sum[i] ?? 0)) + sign * w * (out[e] as number);
        total[i] = ch.integer ? w : was + w;
      }
    }
  }
  for (const [name, { sum, total, ch }] of blends) {
    const f = c.fields[name] as Field<unknown>;
    const names = (f.of ?? f).json.enum as Optional<string[]>;
    const current = value[name];
    const items = Array.isArray(current) ? [...current] : [current];
    sum.forEach((v, i) => {
      const x = v / (total[i] as number);
      items[i] = names ? names[Math.round(x)] : ch.integer ? Math.round(x) : x;
    });
    if (ch.rotation) normalize(items as number[]);
    value[name] = Array.isArray(current) ? items : items[0];
  }
}

/** The System that writes the sampled, blended Channels into one Component's fields. */
function applySystem(c: Component): PlacedSystem {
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
      targets.forEach((target, value) => {
        const player = players.get(target.player)?.[0];
        if (!player) return;
        // Each read of an array field copies it, so read each once.
        const { clip: handles, weight, time } = player;
        const clips = handles.map((h, s) =>
          h === 0 || !((weight[s] as number) > 0) ? undefined : data.get(h),
        );
        blend(c, target.id, clips, time, weight, value as unknown as Record<string, unknown>);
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

const invalid = (path: string, message: string): IcicleError =>
  new IcicleError("icicle.invalid_params", `Invalid params: "${path}" ${message}.`, { path });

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
    throw invalid("clip", `is invalid: ${(e as Error).message.replace(/\.$/, "")}`);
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
    const posed: [Entity, Component, number][] = [];
    for (const entity of descendants(world, root)) {
      const id = world.get(entity, AnimationTarget)?.id;
      if (id === undefined) continue;
      for (const c of [Transform, MorphWeights] as Component[]) {
        const drives = clip.channels.some((ch) => ch.target === id && ch.component === c.id);
        if (drives && world.get(entity, c)) posed.push([entity, c, id]);
      }
    }
    if (posed.length === 0) {
      throw invalid(
        "clip",
        `drives no Transform or MorphWeights of an Animation Target under Scene Instance ${root}`,
      );
    }
    const pose = {
      clip: ref,
      time,
      duration: clip.duration,
      apply(w: World, write: PreviewWrite) {
        for (const [entity, component, id] of posed) {
          const value = w.get(entity, component) as Record<string, unknown>;
          blend(component, id, [clip], [time], [1], value);
          write(entity, component, value);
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

const clearPreviewFor = defineMethod({
  id: "animation.clear_preview_for",
  summary:
    "Clears the preview if it belongs to this live Entity in the given App Instance Id, or in the current App when no Instance Id is given.",
  effect: "write",
  params: schema.object({ entity: schema.integer(), instance: schema.optional(schema.string()) }),
  result: schema.null(),
  handle({ entity, instance }, app) {
    editOnly(app);
    const { world } = app;
    const p = previews.get(world);
    if (
      (instance === undefined || instance === app.instance) &&
      p?.entity === entity &&
      livePreview(world, p)
    )
      restore(world);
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
    "Reads a ready Animation Clip's Channels, by Target Id then Property Path: each one's interpolation, key times in seconds and values one key after another, as a .ianim file holds them; with at, also each one's value sampled at that second.",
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
      const value: number[] = [];
      if (at !== undefined) sample(ch, at, value);
      return {
        target: ch.target,
        path: ch.path,
        interpolation: ch.interpolation,
        times: Array.from(ch.times),
        values: Array.from(ch.values),
        ...(at !== undefined && { value }),
      };
    });
    return {
      clip: ref,
      duration: clip.duration,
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
    clearPreviewFor,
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
