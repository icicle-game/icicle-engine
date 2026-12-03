import type { Optional } from "@icicle-engine/types";

export type AudioFormat = "wav" | "ogg" | "mp3";
export type AudioBackendState = "headless" | "suspended" | "running" | "closed";

/**
 * World-space listener pose delivered to the Host audio backend.
 * `gain` is the master listener attenuation applied once by the Host backend to the final mix.
 */
export interface AudioListenerPose {
  readonly position: readonly [number, number, number];
  readonly forward: readonly [number, number, number];
  readonly up: readonly [number, number, number];
  readonly gain: number;
}

/**
 * Parameters to start a voice on the Host audio backend.
 * `gain` is `sourceGain * busGain` (or `0` when muted) and must not be pre-multiplied by listener gain.
 */
export interface AudioVoiceParams {
  readonly clipId: number;
  readonly gain: number;
  readonly pitch: number;
  readonly loop: boolean;
  readonly offset: number;
  readonly spatial: boolean;
  readonly position?: Optional<readonly [number, number, number]>;
  readonly refDistance?: Optional<number>;
  readonly maxDistance?: Optional<number>;
  readonly rolloff?: Optional<number>;
}

/** Mutable parameters updated while a voice is playing. */
export type AudioVoiceUpdate = Omit<AudioVoiceParams, "clipId" | "offset">;

/**
 * Host-provided audio playback backend (Web Audio in Browser Host, native miniaudio in Desktop
 * Host, or null/headless when omitted). All playback calls are synchronous fire-and-forget using
 * dense integer IDs so App Steps never block on OS audio threads.
 */
export interface HostAudio {
  readonly backend: string;
  readonly state: AudioBackendState;
  readonly sampleRate: number;
  loadClip(clipId: number, bytes: Uint8Array, format: AudioFormat): void;
  unloadClip(clipId: number): void;
  playVoice(voiceId: number, params: AudioVoiceParams): void;
  updateVoice(voiceId: number, params: AudioVoiceUpdate): void;
  stopVoice(voiceId: number): void;
  setListener(pose: AudioListenerPose): void;
  resume?(): void;
  dispose(): void;
}
