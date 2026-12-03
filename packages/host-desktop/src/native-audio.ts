import type {
  AudioBackendState,
  AudioFormat,
  AudioListenerPose,
  AudioVoiceParams,
  AudioVoiceUpdate,
  HostAudio,
  Optional,
} from "@icicle-engine/core";
import type { DesktopNativeAddon } from "./native-addon.ts";

export interface NativeAudioOptions {
  /** Use miniaudio's headless/null mode without opening an OS playback device. */
  readonly headlessNull?: Optional<boolean>;
}

function decodeState(code: number): AudioBackendState {
  if (code === 2) return "running";
  if (code === 1) return "headless";
  return "closed";
}

/**
 * Native miniaudio HostAudio backed by `libicicle_desktop`. Returns `undefined` when the addon
 * lacks audio exports or fails to initialize.
 */
export function createNativeAudio(
  addon: DesktopNativeAddon,
  options: NativeAudioOptions = {},
): Optional<HostAudio> {
  if (!addon.audioCreate || !addon.audioDestroy) return undefined;
  const handle = addon.audioCreate(options.headlessNull === true);
  if (handle === 0n) return undefined;

  let disposed = false;

  return {
    backend: "miniaudio",
    get state(): AudioBackendState {
      if (disposed) return "closed";
      return decodeState(addon.audioGetState?.(handle) ?? 0);
    },
    get sampleRate(): number {
      if (disposed) return 0;
      return addon.audioGetSampleRate?.(handle) ?? 48000;
    },
    loadClip(clipId: number, bytes: Uint8Array, _format: AudioFormat): void {
      if (disposed) return;
      addon.audioLoadClip?.(handle, clipId, bytes);
    },
    unloadClip(clipId: number): void {
      if (disposed) return;
      addon.audioUnloadClip?.(handle, clipId);
    },
    playVoice(voiceId: number, params: AudioVoiceParams): void {
      if (disposed) return;
      const [px, py, pz] = params.position ?? [0, 0, 0];
      addon.audioPlayVoice?.(
        handle,
        voiceId,
        params.clipId,
        params.gain,
        params.pitch,
        params.loop,
        params.offset,
        params.spatial,
        px,
        py,
        pz,
        params.refDistance ?? 1,
        params.maxDistance ?? 100,
        params.rolloff ?? 1,
      );
    },
    updateVoice(voiceId: number, params: AudioVoiceUpdate): void {
      if (disposed) return;
      const [px, py, pz] = params.position ?? [0, 0, 0];
      addon.audioUpdateVoice?.(
        handle,
        voiceId,
        params.gain,
        params.pitch,
        params.loop,
        params.spatial,
        px,
        py,
        pz,
        params.refDistance ?? 1,
        params.maxDistance ?? 100,
        params.rolloff ?? 1,
      );
    },
    stopVoice(voiceId: number): void {
      if (disposed) return;
      addon.audioStopVoice?.(handle, voiceId);
    },
    setListener(pose: AudioListenerPose): void {
      if (disposed) return;
      const [px, py, pz] = pose.position;
      const [fx, fy, fz] = pose.forward;
      const [ux, uy, uz] = pose.up;
      addon.audioSetListener?.(handle, px, py, pz, fx, fy, fz, ux, uy, uz, pose.gain);
    },
    dispose(): void {
      if (disposed) return;
      disposed = true;
      addon.audioDestroy?.(handle);
    },
  };
}
