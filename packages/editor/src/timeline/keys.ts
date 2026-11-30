import type { InspectionMethods, Optional } from "@icicle-engine/core/protocol-client";
import { snap } from "./time.ts";

/** An Animation Clip as `animation.clip_channels` reads it and a `.anim.toml` file holds it. */
export interface ClipData {
  readonly duration: number;
  readonly targetPaths?: Optional<Readonly<Record<string, string>>>;
  readonly channels: readonly ClipChannel[];
}

export type ClipChannel = Omit<
  InspectionMethods["animation.clip_channels"]["result"]["channels"][number],
  "value"
>;

/** A key: its channel's index in the clip and its own in the channel. */
export interface KeyRef {
  readonly channel: number;
  readonly index: number;
}

/** Seconds apart two key times count as the same. */
const SAME = 1e-6;

interface Key {
  readonly time: number;
  readonly values: readonly number[];
  readonly moved: boolean;
}

/** The numbers of one key: its value, or in-tangent, value and out-tangent for cubicSpline. */
const keyWidth = (c: ClipChannel) => c.values.length / Math.max(1, c.times.length);

const keysOf = (c: ClipChannel, moved: ReadonlySet<number> = new Set()): Key[] => {
  const width = keyWidth(c);
  return c.times.map((time, i) => ({
    time,
    values: c.values.slice(i * width, (i + 1) * width),
    moved: moved.has(i),
  }));
};

const withKeys = (c: ClipChannel, keys: readonly Key[]): ClipChannel => ({
  ...c,
  times: keys.map((k) => k.time),
  values: keys.flatMap((k) => k.values),
});

/** The clip with `channels`, at least as long as its last key. */
const lengthened = (clip: ClipData, channels: readonly ClipChannel[]): ClipData => ({
  ...clip,
  duration: Math.max(clip.duration, ...channels.map((c) => c.times.at(-1) ?? 0)),
  channels,
});

/** Which keys of each channel `keys` names. */
function byChannel(keys: readonly KeyRef[]): Map<number, Set<number>> {
  const map = new Map<number, Set<number>>();
  for (const { channel, index } of keys) {
    const set = map.get(channel) ?? new Set();
    set.add(index);
    map.set(channel, set);
  }
  return map;
}

/**
 * Moves `keys` by `dt` seconds, each onto the nearest frame and never before 0; a key moved onto
 * another one replaces it. Answers the clip and where the moved keys are in it.
 */
export function moveKeys(
  clip: ClipData,
  keys: readonly KeyRef[],
  dt: number,
): { readonly clip: ClipData; readonly keys: readonly KeyRef[] } {
  const moving = byChannel(keys);
  const at: KeyRef[] = [];
  const channels = clip.channels.map((c, channel) => {
    const chosen = moving.get(channel);
    if (!chosen) return c;
    const shifted = keysOf(c, chosen).map((k) => (k.moved ? { ...k, time: snap(k.time + dt) } : k));
    // A moved key wins over any other at its time; between moved keys the last one does.
    const beats = (o: Key, j: number, k: Key, i: number) =>
      o.moved && (!k.moved || j > i) && Math.abs(o.time - k.time) < SAME;
    const kept = shifted.filter((k, i) => !shifted.some((o, j) => j !== i && beats(o, j, k, i)));
    kept.sort((a, b) => a.time - b.time);
    kept.forEach((k, index) => {
      if (k.moved) at.push({ channel, index });
    });
    return withKeys(c, kept);
  });
  return { clip: lengthened(clip, channels), keys: at };
}

/** Removes `keys`; a channel left without keys goes. */
export function deleteKeys(clip: ClipData, keys: readonly KeyRef[]): ClipData {
  const doomed = byChannel(keys);
  const channels = clip.channels.flatMap((c, channel) => {
    const gone = doomed.get(channel);
    if (!gone) return [c];
    const kept = keysOf(c).filter((_, i) => !gone.has(i));
    return kept.length === 0 ? [] : [withKeys(c, kept)];
  });
  return { ...clip, channels };
}

/**
 * Keys each of `channels` at `time` with its value in `values`, replacing a key already there; a
 * cubicSpline key gets flat tangents.
 */
export function insertKeys(
  clip: ClipData,
  channels: readonly number[],
  time: number,
  values: readonly (readonly number[])[],
): ClipData {
  const next = clip.channels.map((c, channel) => {
    const which = channels.indexOf(channel);
    if (which < 0) return c;
    const value = values[which] ?? [];
    const flat = value.map(() => 0);
    const key: Key = {
      time,
      values: c.interpolation === "cubicSpline" ? [...flat, ...value, ...flat] : [...value],
      moved: true,
    };
    const keys = [...keysOf(c).filter((k) => Math.abs(k.time - time) >= SAME), key];
    keys.sort((a, b) => a.time - b.time);
    return withKeys(c, keys);
  });
  return lengthened(clip, next);
}
