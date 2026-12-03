import {
  type AssetHandle,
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
  type HostAudio,
  i32,
  type MessageOf,
  type ObjectResource,
  type Optional,
  type ResourceOf,
  Transform,
  u32,
} from "@icicle-engine/core";
import type { AudioClip } from "./assets.ts";
import { createNullAudioBackend } from "./null-backend.ts";
import type { AudioBusName } from "./protocol.ts";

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

export interface EntityVoiceRecord {
  readonly voiceId: number;
  clipHandle: AssetHandle;
  playingOnBackend: boolean;
}

export interface TransientVoiceRecord {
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

/** Non-state runtime state holding the Host audio backend and active voice mappings. */
export class AudioRuntimeStore {
  backend: HostAudio;
  nextVoiceId: number = 1;
  readonly uploadedClips: Map<AssetHandle, { generation: number }> = new Map();
  readonly entityVoices: Map<number, EntityVoiceRecord> = new Map();
  readonly transientVoices: Map<number, TransientVoiceRecord> = new Map();

  constructor(backend: HostAudio = createNullAudioBackend()) {
    this.backend = backend;
  }

  ensureEntityVoice(e: number): EntityVoiceRecord {
    let rec = this.entityVoices.get(e);
    if (!rec) {
      rec = { voiceId: this.nextVoiceId++, clipHandle: 0 as AssetHandle, playingOnBackend: false };
      this.entityVoices.set(e, rec);
    }
    return rec;
  }

  uploadClip(handle: AssetHandle, clip: AudioClip, generation = 1): void {
    const existing = this.uploadedClips.get(handle);
    if (existing && existing.generation === generation) return;
    this.backend.loadClip(handle, clip.bytes, clip.format);
    this.uploadedClips.set(handle, { generation });
  }

  unloadClip(handle: AssetHandle): void {
    if (!this.uploadedClips.delete(handle)) return;
    this.backend.unloadClip(handle);
  }

  dispose(): void {
    for (const v of this.entityVoices.values()) {
      if (v.playingOnBackend) this.backend.stopVoice(v.voiceId);
    }
    for (const v of this.transientVoices.values()) {
      if (v.startedOnBackend) this.backend.stopVoice(v.voiceId);
    }
    this.entityVoices.clear();
    this.transientVoices.clear();
    this.uploadedClips.clear();
    this.backend.dispose();
  }
}

export const AudioRuntime: ObjectResource<AudioRuntimeStore> =
  defineObjectResource<AudioRuntimeStore>("icicle.AudioRuntime", { state: false });

export type OptionalVec3 = Optional<readonly [number, number, number]>;
