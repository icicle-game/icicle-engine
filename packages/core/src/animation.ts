import type { App } from "./app.ts";
import {
  type AssetContext,
  type AssetHandle,
  type AssetKind,
  AssetKindKind,
  type AssetStore,
  AssetsResource,
  asset,
  parseAssetRef,
} from "./asset.ts";
import {
  animatable,
  array,
  type Component,
  ComponentKind,
  type ComponentValue,
  component,
  type Entity,
  entity,
  enumOf,
  type Field,
  f32,
  type Tuple,
  tag,
  u32,
  zeroReadsAs,
} from "./component.ts";
import { hash64 } from "./hash.ts";
import { ChildOf } from "./hierarchy.ts";
import { type InspectionMethod, InspectionMethodKind } from "./inspection-method.ts";
import { type Message, MessageKind, message } from "./message.ts";
import { definePlugin, type Plugin } from "./plugin.ts";
import {
  livePreview,
  previews,
  restore,
  restoreInvalidPreview,
  type Written,
} from "./pose-preview-state.ts";
import { IcicleError, type InspectionMethods, type PosePreviewState } from "./protocol-client.ts";
import { query, read, write } from "./query.ts";
import type { Registry } from "./registry.ts";
import { NO_ENTITY } from "./scene.ts";
import { SceneInstance, SpawnedScene, spawnSceneInstances } from "./scene-instance.ts";
import { First, PostUpdate } from "./schedule.ts";
import { schema } from "./schema.ts";
import {
  assetData,
  res,
  type System,
  SystemSetKind,
  system,
  world,
  writeMessages,
} from "./system.ts";
import { Time } from "./time.ts";
import { Transform, TransformPlugin } from "./transform.ts";
import type { World } from "./world.ts";
import { entityRef, resolveEntity } from "./world-methods.ts";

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

const ALIASES: Readonly<Record<string, string>> = {
  translation: "icicle.Transform.translation",
  rotation: "icicle.Transform.rotation",
  scale: "icicle.Transform.scale",
  morphWeights: "icicle.MorphWeights.weights",
};

/** Where a Property Path leads, for a Channel whose keyframes hold `width` numbers each. */
function resolvePath(
  registry: Registry,
  path: string,
  width: number,
  interpolation: Interpolation,
): Pick<Channel, "component" | "field" | "start" | "stride" | "rotation" | "integer"> {
  const fail = (why: string) => new Error(`Property Path "${path}" ${why}.`);
  const match = /^(.+)\.(\w+)(?:\[(\d+)\])?$/.exec(ALIASES[path] ?? path);
  if (!match) throw fail('is not "<Component>.<field>" with an optional "[index]"');
  const [, id = "", field = "", index] = match;
  const c = registry.entries(ComponentKind).find((e) => e.id === id)?.value;
  if (!c) throw fail(`names no registered Component "${id}"`);
  const f = c.object ? undefined : c.fields[field];
  if (!f) throw fail(`names no field "${field}" of "${id}"`);
  if (!f.animatable) throw fail("names a field that is not animatable");
  const item = (f.of ?? f).json;
  const integer = item.type === "integer" || item.enum !== undefined;
  const start = Number(index ?? 0);
  const length = f.of ? (f.json.minItems as number) : 1;
  if (f.animatable === "rotation" && width !== 4) {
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
    rotation: f.animatable === "rotation",
    integer,
  };
}

export const AnimationClipKind: AssetKind<AnimationClip> = {
  id: "icicle.animationClip",
  decode(bytes: Uint8Array, ctx: AssetContext): AnimationClip {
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
};

/** Gives a group of Joints their indices; their pose goes to the GPU as one. */
export const Skeleton: Component<Record<never, never>> = tag("icicle.Skeleton");

/** An Entity whose Transform poses a Skin: joint `index` of `skeleton`. */
export const Joint: Component<{ readonly skeleton: Field<Entity>; readonly index: Field<number> }> =
  component("icicle.Joint", 1, { skeleton: entity, index: u32 }, { requires: [Transform] });

/** A Mesh Instance posed by the Joints of a Skeleton. */
export const SkinnedMesh: Component<{ readonly skeleton: Field<Entity> }> = component(
  "icicle.SkinnedMesh",
  1,
  { skeleton: entity },
);

/**
 * An Entity Animation Clips drive: their Channels for Target Id `id`, played by `player`. With no
 * live Animation Player there, `icicle.animation.bind` sets the nearest one up the Hierarchy.
 */
export const AnimationTarget: Component<{
  readonly player: Field<Entity>;
  readonly id: Field<number>;
}> = component("icicle.AnimationTarget", 1, { player: zeroReadsAs(entity, NO_ENTITY), id: u32 });

/** The weights of a Mesh's Morph Targets, shared by all its Sections. */
export const MorphWeights: Component<{ readonly weights: Field<Tuple<number, 128>> }> = component(
  "icicle.MorphWeights",
  1,
  { weights: animatable(array(f32, 128)) },
);

const SLOTS = 4;
type Slots<V> = Field<Tuple<V, 4>>;

/**
 * Plays up to 4 Animation Clips at once, one per slot. Each slot has a clip, its time in seconds,
 * a speed, a weight in [0, 1] and how fast the weight changes per second; `once` stops at the end.
 */
export const AnimationPlayer: Component<{
  readonly clip: Slots<AssetHandle>;
  readonly time: Slots<number>;
  readonly speed: Slots<number>;
  readonly weight: Slots<number>;
  readonly weightRate: Slots<number>;
  readonly mode: Slots<"loop" | "once">;
}> = component("icicle.AnimationPlayer", 1, {
  clip: array(asset(AnimationClipKind.id), SLOTS),
  time: array(f32, SLOTS),
  speed: zeroReadsAs(array(f32, SLOTS), [1, 1, 1, 1]),
  weight: array(f32, SLOTS),
  weightRate: array(f32, SLOTS),
  mode: array(enumOf("loop", "once"), SLOTS),
});

/** Written when a `once` slot reaches the end of its clip. */
export const AnimationFinished: Message<{
  readonly player: Field<Entity>;
  readonly slot: Field<number>;
}> = message("icicle.AnimationFinished", { player: entity, slot: u32 });

const ANIMATION = "icicle.animation";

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

const bind: System = system(
  "icicle.animation.bind",
  {
    targets: query([write(AnimationTarget)]),
    parents: query([read(ChildOf)]),
    players: query([read(AnimationPlayer)]),
  },
  ({ targets, parents, players }) => {
    targets.forEach((target, e) => {
      if (players.get(target.player)) return;
      for (let a: Entity | undefined = e; a !== undefined; a = parents.get(a)?.[0].parent) {
        if (players.get(a)) {
          target.player = a;
          return;
        }
      }
    });
  },
  { parallel: "targets", edit: "skip" },
);

const advance: System = system(
  "icicle.animation.advance",
  {
    players: query([write(AnimationPlayer)]),
    time: res(Time),
    clips: assetData(AnimationClipKind),
    finished: writeMessages(AnimationFinished),
  },
  ({ players, time: { dt }, clips, finished }) => {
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
  { edit: "skip" },
);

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
  clips: readonly (AnimationClip | undefined)[],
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
    const names = (f.of ?? f).json.enum as string[] | undefined;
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
function applySystem(c: Component): System {
  return system(
    `icicle.animation.apply.${c.id}`,
    {
      targets: query([read(AnimationTarget), write(c)]),
      players: query([read(AnimationPlayer)]),
      data: assetData(AnimationClipKind),
    },
    ({ targets, players, data }) => {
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
    { parallel: "targets", edit: "skip" },
  );
}

type Method<M extends keyof InspectionMethods> = InspectionMethod<
  InspectionMethods[M]["params"],
  InspectionMethods[M]["result"]
>;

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

const endInvalidPreview = system("icicle.animation.endInvalidPreview", { w: world() }, ({ w }) =>
  restoreInvalidPreview(w),
);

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

const preview: Method<"animation.preview"> = {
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
    const instance = instanceState(world, root);
    if (!instance) throw invalid("entity", `is Entity ${root}, which is not a Scene Instance`);
    if (instance.state !== "ready") {
      throw new IcicleError(
        "icicle.bad_state",
        instance.reason ?? `Scene Instance ${root} has not spawned its Scene.`,
        { path: "entity", hint: "Step the App until its Scene is ready, then call again." },
      );
    }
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
    restore(world);
    const written: Written[] = [];
    for (const [entity, component, id] of posed) {
      const value = world.get(entity, component) as Record<string, unknown[]>;
      const was = structuredClone(value);
      blend(component, id, [clip], [time], [1], value);
      world.insert(entity, component, value);
      const stored = world.get(entity, component) as Record<string, unknown[]>;
      for (const [field, items] of Object.entries(stored)) {
        items.forEach((after, index) => {
          const before = was[field]?.[index];
          if (after !== before) written.push({ entity, component, field, index, before, after });
        });
      }
    }
    previews.set(world, {
      entity: root,
      spawn: world.get(root, SpawnedScene)?.spawn as number,
      targets: [...new Set(posed.map(([entity]) => entity))],
      clip: ref,
      time,
      duration: clip.duration,
      written,
    });
    return { time, duration: clip.duration };
  },
};

const clearPreview: Method<"animation.clear_preview"> = {
  id: "animation.clear_preview",
  summary:
    "Ends the pose preview: puts back each field item it wrote that nothing has written since.",
  effect: "write",
  params: schema.object({}),
  result: schema.literal(null),
  handle(_, app) {
    editOnly(app);
    restore(app.world);
    return null;
  },
};

const clearPreviewFor: Method<"animation.clear_preview_for"> = {
  id: "animation.clear_preview_for",
  summary:
    "Clears the preview if it belongs to this live Entity in the given App Instance Id, or in the current App when no Instance Id is given.",
  effect: "write",
  params: schema.object({ entity: schema.integer(), instance: schema.optional(schema.string()) }),
  result: schema.literal(null),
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
};

/** The state of the Scene Instance `e`, or null when it is not one. */
function ownInstanceState(world: World, e: Entity): PosePreviewState["instance"] {
  const scene = world.get(e, SceneInstance)?.scene;
  if (scene === undefined) return null;
  const unavailable = (reason: string) => ({ entity: e, state: "unavailable" as const, reason });
  if (scene === 0) return unavailable(`Scene Instance ${e} has no Scene.`);
  const spawned = world.get(e, SpawnedScene);
  // A failed reload or a Release keeps the subtree spawned from the Scene.
  if (spawned?.scene === scene && spawned.spawn !== 0) return { entity: e, state: "ready" };
  const { ref, state, pending, error } = (world.resource(AssetsResource) as AssetStore).info(scene);
  if (state === "failed" && !pending) return unavailable(`Scene ${ref} failed: ${error}`);
  if (state === "released" && !pending) return unavailable(`Scene ${ref} is released.`);
  if (spawned?.scene === scene && !pending) {
    return unavailable(`Spawning Scene ${ref} failed; the log says why.`);
  }
  return { entity: e, state: "loading" };
}

function instanceState(world: World, root: Entity): PosePreviewState["instance"] {
  let state = ownInstanceState(world, root);
  if (state?.state !== "ready") return state;
  for (const child of descendants(world, root)) {
    const nested = ownInstanceState(world, child);
    if (nested?.state === "unavailable") return { ...nested, entity: root };
    if (nested?.state === "loading") state = { entity: root, state: "loading" };
  }
  return state;
}

const previewState: Method<"animation.preview_state"> = {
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
          schema.literal(null),
        ),
        instance: schema.union(
          schema.object({
            entity: schema.integer(),
            state: schema.enum("loading", "ready", "unavailable"),
            reason: schema.optional(schema.string()),
          }),
          schema.literal(null),
        ),
      }),
    ),
  }),
  handle({ entity, since }, app) {
    const { world } = app;
    const p = previews.get(world);
    const preview =
      p && livePreview(world, p)
        ? { entity: p.entity, clip: p.clip, time: p.time, duration: p.duration }
        : null;
    let root: Entity | undefined;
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
};

const clipKeys: Method<"animation.clip_keys"> = {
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
};

/** Animation Clips, the Components they drive, and the `icicle.animation` System Set in postUpdate. */
export const AnimationPlugin: Plugin = definePlugin({
  name: "icicle.animation",
  requires: [TransformPlugin],
  build(app) {
    app
      .add(ComponentKind, Skeleton)
      .add(ComponentKind, Joint)
      .add(ComponentKind, SkinnedMesh)
      .add(ComponentKind, AnimationTarget)
      .add(ComponentKind, AnimationPlayer)
      .add(ComponentKind, MorphWeights)
      .add(MessageKind, AnimationFinished)
      .add(AssetKindKind, AnimationClipKind as AssetKind)
      .add(InspectionMethodKind, preview)
      .add(InspectionMethodKind, clearPreview)
      .add(InspectionMethodKind, clearPreviewFor)
      .add(InspectionMethodKind, previewState)
      .add(InspectionMethodKind, clipKeys)
      .add(SystemSetKind, { id: ANIMATION })
      .order(SystemSetKind, ANIMATION, { before: ["icicle.transform"] })
      .addSystems(First, [endInvalidPreview], { after: [spawnSceneInstances.id] })
      .addSystems(PostUpdate, [bind], { in: [ANIMATION] })
      .addSystems(PostUpdate, [advance], { in: [ANIMATION], after: [bind.id] });
  },
  finish(app) {
    const animated = app
      .added(ComponentKind)
      .filter(
        (c): c is Component => !c.object && Object.values(c.fields).some((f) => f.animatable),
      );
    app.addSystems(PostUpdate, animated.map(applySystem), { in: [ANIMATION], after: [advance.id] });
  },
});
