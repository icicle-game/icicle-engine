import {
  type ComponentOf,
  defineComponent,
  type Entity,
  evaluateVolumeWeight,
  f32,
  isVolumeEnabled,
  Volume,
  volumeMatrixOf,
  type World,
} from "@icicle-engine/core";
import type { AudioBusName } from "./protocol.ts";

/** Per-bus runtime gain multipliers applied non-destructively when the active `AudioListener` overlaps. */
export interface AudioVolume {
  master: number;
  music: number;
  sfx: number;
  voice: number;
  ui: number;
}

export const AudioVolume: ComponentOf<AudioVolume> = defineComponent(
  "icicle.AudioVolume",
  {
    master: f32.default(1).bounds({ min: 0, max: 4 }),
    music: f32.default(1).bounds({ min: 0, max: 4 }),
    sfx: f32.default(1).bounds({ min: 0, max: 4 }),
    voice: f32.default(1).bounds({ min: 0, max: 4 }),
    ui: f32.default(1).bounds({ min: 0, max: 4 }),
  },
  { requires: [Volume] },
);

const lerp = (a: number, b: number, t: number): number => a + (b - a) * t;

/** Evaluates blended per-bus runtime gain multipliers from an iterator of `(AudioVolume, Volume, GlobalTransform, Entity)`. */
export function evaluateAudioVolumeEntries(
  listenerPosition: readonly [number, number, number],
  forEach: (
    visit: (
      av: AudioVolume,
      vol: Volume,
      gt: { readonly matrix: readonly number[] },
      e: Entity,
    ) => void,
  ) => void,
): Record<AudioBusName, number> {
  const out: Record<AudioBusName, number> = { master: 1, music: 1, sfx: 1, voice: 1, ui: 1 };
  const active: Array<{
    readonly entity: Entity;
    readonly priority: number;
    readonly weight: number;
    readonly audio: AudioVolume;
  }> = [];

  forEach((av, vol, gt, e) => {
    if (!isVolumeEnabled(vol)) return;
    const weight = evaluateVolumeWeight(listenerPosition, gt.matrix, vol);
    if (weight > 0) {
      active.push({
        entity: e,
        priority: vol.priority,
        weight,
        audio: {
          master: av.master,
          music: av.music,
          sfx: av.sfx,
          voice: av.voice,
          ui: av.ui,
        },
      });
    }
  });

  active.sort((a, b) => a.priority - b.priority || a.entity - b.entity);
  for (const item of active) {
    out.master = lerp(out.master, Math.max(0, item.audio.master), item.weight);
    out.music = lerp(out.music, Math.max(0, item.audio.music), item.weight);
    out.sfx = lerp(out.sfx, Math.max(0, item.audio.sfx), item.weight);
    out.voice = lerp(out.voice, Math.max(0, item.audio.voice), item.weight);
    out.ui = lerp(out.ui, Math.max(0, item.audio.ui), item.weight);
  }
  return out;
}

/**
 * Evaluates blended per-bus runtime gain multipliers at `listenerPosition` in ascending
 * `(priority, entity)` order without mutating `AudioMixer`.
 */
export function evaluateAudioVolumeMultipliers(
  w: World,
  listenerPosition: readonly [number, number, number],
): Record<AudioBusName, number> {
  return evaluateAudioVolumeEntries(listenerPosition, (visit) => {
    for (const arch of w.archetypes) {
      if (!arch.has(AudioVolume) || !arch.has(Volume)) continue;
      for (const chunk of arch.chunks) {
        for (let i = 0; i < chunk.length; i++) {
          const e = chunk.entities[i] as Entity;
          const vol = w.get(e, Volume);
          const av = w.get(e, AudioVolume);
          if (!vol || !av) continue;
          visit(av, vol, { matrix: volumeMatrixOf(w, e) }, e);
        }
      }
    }
  });
}
