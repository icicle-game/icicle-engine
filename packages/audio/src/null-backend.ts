import type { HostAudio } from "@icicle-engine/core";

/** No-op deterministic audio backend used on headless Hosts or when no audio device exists. */
export function createNullAudioBackend(): HostAudio {
  return {
    backend: "null",
    state: "headless",
    sampleRate: 0,
    loadClip() {},
    unloadClip() {},
    playVoice() {},
    updateVoice() {},
    stopVoice() {},
    setListener() {},
    dispose() {},
  };
}
