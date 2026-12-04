import {
  type AssetHandle,
  type AssetStore,
  asset,
  type ComponentOf,
  defineComponent,
  defineMessage,
  defineObjectResource,
  defineResource,
  type Entity,
  entity,
  enumOf,
  f32,
  GlobalTransform,
  type HostAudio,
  i32,
  type MessageOf,
  type ObjectResource,
  type Optional,
  query,
  type ResourceOf,
  read,
  Transform,
  u32,
  type World,
} from "@icicle-engine/core";
import type { AudioClip } from "./assets.ts";
import { createNullAudioBackend } from "./null-backend.ts";
import type {
  AudioBusName,
  AudioBusStatus,
  AudioStatusResult,
  AudioVoiceInfo,
} from "./protocol.ts";

export const AUDIO_BUSES: readonly AudioBusName[] = [
  "master",
  "music",
  "sfx",
  "voice",
  "ui",
] as const;
export type { AudioBusName } from "./protocol.ts";

export const AudioSourceFlags = {
  loop: 1,
  spatial: 2,
  autoplay: 4,
  muted: 8,
} as const;

export const AudioBusMask: Readonly<Record<AudioBusName, number>> = {
  master: 1,
  music: 2,
  sfx: 4,
  voice: 8,
  ui: 16,
};

export interface AudioSourceValue {
  clip: AssetHandle;
  bus: AudioBusName;
  state: "stopped" | "playing" | "paused";
  time: number;
  gain: number;
  pitch: number;
  flags: number;
  refDistance: number;
  maxDistance: number;
  rolloff: number;
}

export const AudioSource: ComponentOf<AudioSourceValue> = defineComponent(
  "icicle.AudioSource",
  {
    clip: asset("icicle.audio"),
    bus: enumOf("master", "music", "sfx", "voice", "ui").default("sfx"),
    state: enumOf("stopped", "playing", "paused"),
    time: f32.bounds({ min: 0 }).unit("s"),
    gain: f32.default(1).bounds({ min: 0 }).slider({ min: 0, max: 2 }).animatable(),
    pitch: f32.default(1).bounds({ min: 0.01, max: 16 }).slider({ min: 0.25, max: 4 }).animatable(),
    flags: u32,
    refDistance: f32.default(1).bounds({ min: 0.001 }).unit("m"),
    maxDistance: f32.default(50).bounds({ min: 0.001 }).unit("m"),
    rolloff: f32.default(1).bounds({ min: 0 }).slider({ min: 0, max: 4 }),
  },
  { track: true },
);

export interface AudioListenerValue {
  gain: number;
  active: "inactive" | "active";
  priority: number;
}

export const AudioListener: ComponentOf<AudioListenerValue> = defineComponent(
  "icicle.AudioListener",
  {
    gain: f32.default(1).bounds({ min: 0 }).slider({ min: 0, max: 2 }),
    active: enumOf("inactive", "active").default("active"),
    priority: i32,
  },
  { requires: [Transform] },
);

export interface AudioMixerValue {
  master: number;
  music: number;
  sfx: number;
  voice: number;
  ui: number;
  muted: number;
}

export const AudioMixer: ResourceOf<AudioMixerValue> = defineResource("icicle.AudioMixer", {
  master: f32.default(1).bounds({ min: 0 }).slider({ min: 0, max: 2 }),
  music: f32.default(1).bounds({ min: 0 }).slider({ min: 0, max: 2 }),
  sfx: f32.default(1).bounds({ min: 0 }).slider({ min: 0, max: 2 }),
  voice: f32.default(1).bounds({ min: 0 }).slider({ min: 0, max: 2 }),
  ui: f32.default(1).bounds({ min: 0 }).slider({ min: 0, max: 2 }),
  muted: u32,
});

/** Effective gain for a bus, accounting for both bus mute and master gain/mute. */
export function busGainOf(mixer: Readonly<AudioMixerValue>, bus: AudioBusName): number {
  if ((mixer.muted & AudioBusMask.master) !== 0) return 0;
  if ((mixer.muted & AudioBusMask[bus]) !== 0) return 0;
  return bus === "master" ? mixer.master : mixer.master * mixer[bus];
}

export interface AudioFinishedValue {
  readonly entity: Entity;
  readonly clip: AssetHandle;
}

export const AudioFinished: MessageOf<AudioFinishedValue> = defineMessage("icicle.AudioFinished", {
  entity: entity,
  clip: asset("icicle.audio"),
});

interface EntityVoiceRecord {
  readonly voiceId: number;
  clipHandle: AssetHandle;
  playingOnBackend: boolean;
}

interface TransientVoiceRecord {
  readonly voiceId: number;
  readonly clipHandle: AssetHandle;
  readonly clipRef: string;
  readonly bus: AudioBusName;
  readonly gain: number;
  readonly pitch: number;
  readonly loop: boolean;
  time: number;
  startedOnBackend: boolean;
}

interface ListenerCandidate {
  readonly entity: Entity;
  readonly priority: number;
  readonly gain: number;
  readonly matrix: readonly number[];
}

const normalize3 = (
  x: number,
  y: number,
  z: number,
  fallback: readonly [number, number, number],
): readonly [number, number, number] => {
  const len = Math.hypot(x, y, z);
  return len > 1e-6 ? ([x / len, y / len, z / len] as const) : fallback;
};

/** Highest priority wins; equal priorities deterministically tie-break by lowest Entity id. */
function pickActiveListener(
  iter: (
    visit: (
      listener: AudioListenerValue,
      gt: { readonly matrix: readonly number[] },
      e: Entity,
    ) => void,
  ) => void,
): Optional<ListenerCandidate> {
  let best: Optional<ListenerCandidate>;
  iter((listener, gt, e) => {
    if (listener.active !== "active") return;
    if (
      !best ||
      listener.priority > best.priority ||
      (listener.priority === best.priority && e < best.entity)
    ) {
      best = {
        entity: e,
        priority: listener.priority,
        gain: listener.gain,
        matrix: gt.matrix,
      };
    }
  });
  return best;
}

export interface AudioStepInputs {
  readonly dt: number;
  readonly mixer: Readonly<AudioMixerValue>;
  readonly store: AssetStore;
  readonly assetEvents: Iterable<{ readonly event: string; readonly asset: AssetHandle }>;
  readonly addedSources: Iterable<{ readonly entity: Entity }>;
  readonly removedSources: Iterable<{ readonly entity: Entity }>;
  readonly forEachListener: (
    visit: (
      listener: AudioListenerValue,
      gt: { readonly matrix: readonly number[] },
      e: Entity,
    ) => void,
  ) => void;
  readonly forEachSourceTransform: (
    visit: (gt: { readonly matrix: readonly number[] }, e: Entity) => void,
  ) => void;
  readonly forEachSource: (visit: (src: AudioSourceValue, e: Entity) => void) => void;
  readonly onFinished: (value: AudioFinishedValue) => void;
  /** Optional runtime per-bus multipliers (for example from active `AudioVolume` Entities). */
  readonly resolveBusMultipliers?: Optional<
    (listenerPosition: readonly [number, number, number]) => Readonly<Record<AudioBusName, number>>
  >;
}

export interface TransientPlayOptions {
  readonly store: AssetStore;
  readonly mixer: Readonly<AudioMixerValue>;
  readonly clipHandle: AssetHandle;
  readonly bus: AudioBusName;
  readonly gain: number;
  readonly pitch: number;
  readonly loop: boolean;
  readonly offset: number;
}

export interface AudioStopFilter {
  readonly entity?: Optional<number>;
  readonly voiceId?: Optional<number>;
  readonly bus?: Optional<AudioBusName>;
}

/**
 * Deep audio runtime encapsulating HostAudio clip residency, voice lifecycle, deterministic
 * listener selection, and single-application gain mixing.
 */
export class AudioRuntimeStore {
  readonly #backend: HostAudio;
  #nextVoiceId = 1;
  #hadListener = false;
  readonly #uploadedClips: Map<AssetHandle, { generation: number }> = new Map();
  readonly #entityVoices: Map<number, EntityVoiceRecord> = new Map();
  readonly #transientVoices: Map<number, TransientVoiceRecord> = new Map();

  constructor(backend: HostAudio = createNullAudioBackend()) {
    this.#backend = backend;
  }

  #ensureEntityVoice(e: number): EntityVoiceRecord {
    let rec = this.#entityVoices.get(e);
    if (!rec) {
      rec = { voiceId: this.#nextVoiceId++, clipHandle: 0 as AssetHandle, playingOnBackend: false };
      this.#entityVoices.set(e, rec);
    }
    return rec;
  }

  #uploadClip(handle: AssetHandle, clip: AudioClip, generation = 1): void {
    const existing = this.#uploadedClips.get(handle);
    if (existing && existing.generation === generation) return;
    this.#backend.loadClip(handle, clip.bytes, clip.format);
    this.#uploadedClips.set(handle, { generation });
  }

  #unloadClip(handle: AssetHandle): void {
    if (!this.#uploadedClips.delete(handle)) return;
    this.#backend.unloadClip(handle);
  }

  /** Allocates (or returns) the backend voice id associated with Entity `e`. */
  voiceIdForEntity(e: number): number {
    return this.#ensureEntityVoice(e).voiceId;
  }

  /** Advances clip residency, active listener pose, Entity AudioSources, and transient voices by one Step. */
  syncStep(inputs: AudioStepInputs): void {
    const { dt, mixer, store } = inputs;

    for (const ev of inputs.assetEvents) {
      if (ev.event === "released") {
        this.#unloadClip(ev.asset);
      } else if (ev.event === "reloaded") {
        const clip = store.get(ev.asset) as Optional<AudioClip>;
        if (clip) this.#uploadClip(ev.asset, clip, store.info(ev.asset).generation);
      }
    }

    for (const { entity: e } of inputs.removedSources) {
      const voice = this.#entityVoices.get(e);
      if (voice) {
        if (voice.playingOnBackend) this.#backend.stopVoice(voice.voiceId);
        this.#entityVoices.delete(e);
      }
    }

    const newlyAdded = new Set<number>();
    for (const { entity: e } of inputs.addedSources) newlyAdded.add(e);

    // Deterministic listener selection; HostAudio applies listener.gain once at master level.
    const listener = pickActiveListener(inputs.forEachListener);
    if (listener) {
      this.#hadListener = true;
      const m = listener.matrix;
      this.#backend.setListener({
        position: [m[3] ?? 0, m[7] ?? 0, m[11] ?? 0],
        forward: normalize3(-(m[2] ?? 0), -(m[6] ?? 0), -(m[10] ?? 1), [0, 0, -1]),
        up: normalize3(m[1] ?? 0, m[5] ?? 1, m[9] ?? 0, [0, 1, 0]),
        gain: listener.gain,
      });
    } else if (this.#hadListener) {
      this.#hadListener = false;
      this.#backend.setListener({
        position: [0, 0, 0],
        forward: [0, 0, -1],
        up: [0, 1, 0],
        gain: 1,
      });
    }

    const listenerPos: readonly [number, number, number] = listener
      ? [listener.matrix[3] ?? 0, listener.matrix[7] ?? 0, listener.matrix[11] ?? 0]
      : [0, 0, 0];
    const busMult = inputs.resolveBusMultipliers?.(listenerPos);
    const effectiveBusGain = (bus: AudioBusName): number => {
      const base = busGainOf(mixer, bus);
      if (!busMult) return base;
      return base * busMult.master * (bus === "master" ? 1 : busMult[bus]);
    };

    const positions = new Map<number, readonly [number, number, number]>();
    inputs.forEachSourceTransform((gt, e) => {
      positions.set(e, [gt.matrix[3] ?? 0, gt.matrix[7] ?? 0, gt.matrix[11] ?? 0]);
    });

    inputs.forEachSource((src, e) => {
      if (
        newlyAdded.has(e) &&
        (src.flags & AudioSourceFlags.autoplay) !== 0 &&
        src.state === "stopped" &&
        src.clip !== 0
      ) {
        src.state = "playing";
      }

      const voice = this.#entityVoices.get(e);
      if (src.state !== "playing" || src.clip === 0) {
        if (voice?.playingOnBackend) {
          this.#backend.stopVoice(voice.voiceId);
          voice.playingOnBackend = false;
        }
        return;
      }

      const clip = store.get(src.clip) as Optional<AudioClip>;
      const pitch = Math.max(0.01, src.pitch);
      const loop = (src.flags & AudioSourceFlags.loop) !== 0;
      const spatial = (src.flags & AudioSourceFlags.spatial) !== 0;
      const muted = (src.flags & AudioSourceFlags.muted) !== 0;

      src.time += dt * pitch;
      if (clip && clip.duration > 0) {
        if (loop) {
          src.time = src.time % clip.duration;
        } else if (src.time >= clip.duration) {
          src.state = "stopped";
          src.time = 0;
          inputs.onFinished({ entity: e, clip: src.clip });
          if (voice?.playingOnBackend) {
            this.#backend.stopVoice(voice.voiceId);
            voice.playingOnBackend = false;
          }
          return;
        }
      }

      if (!clip) return;
      this.#uploadClip(src.clip, clip, store.info(src.clip).generation);
      const voiceGain = muted ? 0 : src.gain * effectiveBusGain(src.bus);
      const pos = spatial ? positions.get(e) : undefined;

      const rec = this.#ensureEntityVoice(e);
      if (!rec.playingOnBackend || rec.clipHandle !== src.clip) {
        if (rec.playingOnBackend) this.#backend.stopVoice(rec.voiceId);
        rec.clipHandle = src.clip;
        rec.playingOnBackend = true;
        this.#backend.playVoice(rec.voiceId, {
          clipId: src.clip,
          gain: voiceGain,
          pitch,
          loop,
          offset: Math.max(0, src.time - dt * pitch),
          spatial,
          position: pos,
          refDistance: src.refDistance,
          maxDistance: src.maxDistance,
          rolloff: src.rolloff,
        });
      } else {
        this.#backend.updateVoice(rec.voiceId, {
          gain: voiceGain,
          pitch,
          loop,
          spatial,
          position: pos,
          refDistance: src.refDistance,
          maxDistance: src.maxDistance,
          rolloff: src.rolloff,
        });
      }
    });

    for (const [id, v] of [...this.#transientVoices]) {
      const clip = store.get(v.clipHandle) as Optional<AudioClip>;
      v.time += dt * v.pitch;
      if (clip) {
        this.#uploadClip(v.clipHandle, clip, store.info(v.clipHandle).generation);
        const voiceGain = v.gain * effectiveBusGain(v.bus);
        if (!v.startedOnBackend) {
          v.startedOnBackend = true;
          this.#backend.playVoice(id, {
            clipId: v.clipHandle,
            gain: voiceGain,
            pitch: v.pitch,
            loop: v.loop,
            offset: Math.max(0, v.time - dt * v.pitch),
            spatial: false,
          });
        } else {
          this.#backend.updateVoice(id, {
            gain: voiceGain,
            pitch: v.pitch,
            loop: v.loop,
            spatial: false,
          });
        }
        if (clip.duration > 0) {
          if (v.loop) {
            v.time = v.time % clip.duration;
          } else if (v.time >= clip.duration) {
            this.#backend.stopVoice(id);
            this.#transientVoices.delete(id);
          }
        }
      }
    }
  }

  /** Starts a transient one-shot audition voice on the Host backend. */
  playTransient(options: TransientPlayOptions): {
    readonly voiceId: number;
    readonly clipRef: string;
  } {
    const { store, mixer, clipHandle, bus, gain, pitch, loop, offset } = options;
    const voiceId = this.#nextVoiceId++;
    const clipRef = store.info(clipHandle).ref;
    const clipData = store.get(clipHandle) as Optional<AudioClip>;
    if (clipData) {
      this.#uploadClip(clipHandle, clipData, store.info(clipHandle).generation);
      this.#backend.playVoice(voiceId, {
        clipId: clipHandle,
        gain: gain * busGainOf(mixer, bus),
        pitch,
        loop,
        offset,
        spatial: false,
      });
    }
    this.#transientVoices.set(voiceId, {
      voiceId,
      clipHandle,
      clipRef,
      bus,
      gain,
      pitch,
      loop,
      time: offset,
      startedOnBackend: clipData !== undefined,
    });
    return { voiceId, clipRef };
  }

  /** Stops Entity AudioSources and/or transient voices matching `filter` (Entity `0` does not match transients). */
  stopMatching(world: World, filter: AudioStopFilter): number {
    let stopped = 0;
    const toStop: { e: Entity; src: AudioSourceValue }[] = [];
    world.query(query([read(AudioSource)])).forEach((src, e) => {
      if (src.state === "stopped") return;
      if (filter.entity !== undefined && e !== filter.entity) return;
      const existing = this.#entityVoices.get(e);
      if (filter.voiceId !== undefined && existing?.voiceId !== filter.voiceId) return;
      if (filter.bus !== undefined && src.bus !== filter.bus) return;
      toStop.push({ e, src: { ...src } });
    });
    for (const { e, src } of toStop) {
      world.insert(e, AudioSource, { ...src, state: "stopped", time: 0 });
      const existing = this.#entityVoices.get(e);
      if (existing) {
        if (existing.playingOnBackend) this.#backend.stopVoice(existing.voiceId);
        this.#entityVoices.delete(e);
      }
      stopped++;
    }

    if (filter.entity === undefined) {
      for (const [id, v] of [...this.#transientVoices]) {
        if (filter.voiceId !== undefined && id !== filter.voiceId) continue;
        if (filter.bus !== undefined && v.bus !== filter.bus) continue;
        if (v.startedOnBackend) this.#backend.stopVoice(id);
        this.#transientVoices.delete(id);
        stopped++;
      }
    }
    return stopped;
  }

  /** Resumes the underlying Host audio backend (e.g. suspended Web Audio context) and returns its state. */
  async resumeBackend(): Promise<AudioStatusResult["state"]> {
    await this.#backend.resume?.();
    return this.#backend.state;
  }

  /** Stops the backend voice for `entity` immediately when paused via Inspection Protocol. */
  pauseEntityVoice(entity: Entity): void {
    const existing = this.#entityVoices.get(entity);
    if (existing?.playingOnBackend) {
      this.#backend.stopVoice(existing.voiceId);
      existing.playingOnBackend = false;
    }
  }

  /** Produces the deterministic `audio.status` snapshot for Inspection Protocol clients. */
  status(world: World, store: AssetStore, mixer: Readonly<AudioMixerValue>): AudioStatusResult {
    const buses: AudioBusStatus[] = AUDIO_BUSES.map((bus) => {
      const gain = mixer[bus];
      const muted = (mixer.muted & AudioBusMask[bus]) !== 0;
      return { bus, gain, muted, effectiveGain: busGainOf(mixer, bus) };
    });
    const picked = pickActiveListener((visit) => {
      world.query(query([read(AudioListener), read(GlobalTransform)])).forEach(visit);
    });
    const listener: AudioStatusResult["listener"] = picked
      ? {
          entity: picked.entity,
          position: [picked.matrix[3] ?? 0, picked.matrix[7] ?? 0, picked.matrix[11] ?? 0],
          forward: normalize3(
            -(picked.matrix[2] ?? 0),
            -(picked.matrix[6] ?? 0),
            -(picked.matrix[10] ?? -1),
            [0, 0, -1],
          ),
          up: normalize3(
            picked.matrix[1] ?? 0,
            picked.matrix[5] ?? 1,
            picked.matrix[9] ?? 0,
            [0, 1, 0],
          ),
          priority: picked.priority,
          gain: picked.gain,
        }
      : null;

    const activeVoices: AudioVoiceInfo[] = [];
    world.query(query([read(AudioSource)])).forEach((src, e) => {
      if (src.state === "stopped") return;
      const voice = this.#entityVoices.get(e);
      const clipRef = src.clip === 0 ? "" : store.info(src.clip).ref;
      activeVoices.push({
        voiceId: voice?.voiceId ?? 0,
        entity: e,
        clip: clipRef,
        bus: src.bus,
        state: src.state,
        time: src.time,
        gain: src.gain,
        pitch: src.pitch,
        loop: (src.flags & AudioSourceFlags.loop) !== 0,
        spatial: (src.flags & AudioSourceFlags.spatial) !== 0,
      });
    });
    for (const v of this.#transientVoices.values()) {
      activeVoices.push({
        voiceId: v.voiceId,
        entity: null,
        clip: v.clipRef,
        bus: v.bus,
        state: "playing",
        time: v.time,
        gain: v.gain,
        pitch: v.pitch,
        loop: v.loop,
        spatial: false,
      });
    }
    return {
      backend: this.#backend.backend,
      state: this.#backend.state,
      sampleRate: this.#backend.sampleRate,
      buses,
      listener,
      activeVoices,
      loadedClips: this.#uploadedClips.size,
    };
  }

  dispose(): void {
    for (const v of this.#entityVoices.values()) {
      if (v.playingOnBackend) this.#backend.stopVoice(v.voiceId);
    }
    for (const v of this.#transientVoices.values()) {
      if (v.startedOnBackend) this.#backend.stopVoice(v.voiceId);
    }
    this.#entityVoices.clear();
    this.#transientVoices.clear();
    this.#uploadedClips.clear();
    this.#backend.dispose();
  }
}

export const AudioRuntime: ObjectResource<AudioRuntimeStore> =
  defineObjectResource<AudioRuntimeStore>("icicle.AudioRuntime", { state: false });

export type OptionalVec3 = Optional<readonly [number, number, number]>;
