import type { AudioBackendState, EntityRef, Nullable, Optional } from "@icicle-engine/core";

export type AudioBusName = "master" | "music" | "sfx" | "voice" | "ui";

export interface AudioBusStatus {
  readonly bus: AudioBusName;
  readonly gain: number;
  readonly muted: boolean;
  readonly effectiveGain: number;
}

export interface AudioVoiceInfo {
  readonly voiceId: number;
  readonly entity: Nullable<number>;
  readonly clip: string;
  readonly bus: AudioBusName;
  readonly state: "playing" | "paused";
  readonly time: number;
  readonly gain: number;
  readonly pitch: number;
  readonly loop: boolean;
  readonly spatial: boolean;
}

export interface AudioStatusResult {
  readonly backend: string;
  readonly state: AudioBackendState;
  readonly sampleRate: number;
  readonly buses: readonly AudioBusStatus[];
  readonly listener: Nullable<{
    readonly entity: number;
    readonly position: readonly [number, number, number];
    readonly forward: readonly [number, number, number];
    readonly up: readonly [number, number, number];
    readonly priority: number;
    readonly gain: number;
  }>;
  readonly activeVoices: readonly AudioVoiceInfo[];
  readonly loadedClips: number;
}

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "audio.status": {
      readonly params: Record<string, never>;
      readonly result: AudioStatusResult;
    };
    "audio.set_bus": {
      readonly params: {
        readonly bus: AudioBusName;
        readonly gain?: Optional<number>;
        readonly muted?: Optional<boolean>;
      };
      readonly result: AudioBusStatus;
    };
    "audio.play": {
      readonly params: {
        readonly entity?: Optional<EntityRef>;
        readonly clip?: Optional<string>;
        readonly bus?: Optional<AudioBusName>;
        readonly gain?: Optional<number>;
        readonly pitch?: Optional<number>;
        readonly loop?: Optional<boolean>;
        readonly offset?: Optional<number>;
      };
      readonly result: {
        readonly voiceId: number;
        readonly entity: Nullable<number>;
        readonly clip: string;
        readonly state: "playing";
      };
    };
    "audio.pause": {
      readonly params: {
        readonly entity: EntityRef;
      };
      readonly result: {
        readonly entity: number;
        readonly state: "paused";
      };
    };
    "audio.resume": {
      readonly params: {
        readonly entity?: Optional<EntityRef>;
      };
      readonly result: {
        readonly state: AudioBackendState;
        readonly entity?: Optional<number>;
      };
    };
    "audio.stop": {
      readonly params: {
        readonly entity?: Optional<EntityRef>;
        readonly voiceId?: Optional<number>;
        readonly bus?: Optional<AudioBusName>;
      };
      readonly result: {
        readonly stopped: number;
      };
    };
  }
}
