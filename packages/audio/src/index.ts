import {
  AssetEvent,
  type AssetStore,
  AssetsResource,
  added,
  definePlugin,
  defineSystem,
  defineSystemSet,
  GlobalTransform,
  type Optional,
  type Plugin,
  PostUpdate,
  query,
  read,
  readMessages,
  removed,
  res,
  type SystemSet,
  Time,
  TransformPlugin,
  write,
  writeMessages,
} from "@icicle-engine/core";
import { AudioAssetKind, type AudioClip, audioImporter } from "./assets.ts";
import {
  audioPlayMethod,
  audioSetBusMethod,
  audioStatusMethod,
  audioStopMethod,
} from "./methods.ts";
import { createNullAudioBackend } from "./null-backend.ts";
import {
  AudioFinished,
  AudioListener,
  AudioMixer,
  AudioRuntime,
  AudioRuntimeStore,
  AudioSource,
  AudioSourceFlags,
  busGainOf,
} from "./runtime.ts";

export { AudioAssetKind, type AudioClip, audioImporter, parseAudioClip } from "./assets.ts";
export { createNullAudioBackend } from "./null-backend.ts";
export { type AudioClipHeader, parseAudioHeader } from "./parse-audio.ts";
export type {
  AudioBusName,
  AudioBusStatus,
  AudioStatusResult,
  AudioVoiceInfo,
} from "./protocol.ts";
export {
  AUDIO_BUSES,
  AudioBusMask,
  AudioFinished,
  AudioListener,
  AudioMixer,
  type AudioMixerValue,
  AudioRuntime,
  AudioRuntimeStore,
  AudioSource,
  AudioSourceFlags,
  busGainOf,
} from "./runtime.ts";

export const AudioSet: SystemSet = defineSystemSet("icicle.audio");

const normalize3 = (
  x: number,
  y: number,
  z: number,
  fallback: readonly [number, number, number],
) => {
  const len = Math.hypot(x, y, z);
  return len > 1e-6 ? ([x / len, y / len, z / len] as const) : fallback;
};

const audioStep = defineSystem({
  id: "icicle.audio.step",
  on: PostUpdate,
  in: [AudioSet],
  after: ["icicle.transform"],
  edit: "skip",
  pinned: true,
  params: {
    time: res(Time),
    mixer: res(AudioMixer),
    runtime: res(AudioRuntime),
    assets: res(AssetsResource),
    assetEvents: readMessages(AssetEvent),
    addedSources: readMessages(added(AudioSource)),
    removedSources: readMessages(removed(AudioSource)),
    sources: query([write(AudioSource)]),
    sourceTransforms: query([read(AudioSource), read(GlobalTransform)]),
    listeners: query([read(AudioListener), read(GlobalTransform)]),
    finished: writeMessages(AudioFinished),
  },
  run({
    time,
    mixer,
    runtime,
    assets,
    assetEvents,
    addedSources,
    removedSources,
    sources,
    sourceTransforms,
    listeners,
    finished,
  }) {
    if (!runtime) return;
    const store = assets as AssetStore;
    const dt = time.dt;

    for (const ev of assetEvents) {
      if (ev.event === "released") {
        runtime.unloadClip(ev.asset);
      } else if (ev.event === "reloaded") {
        const clip = store.get(ev.asset) as Optional<AudioClip>;
        if (clip) runtime.uploadClip(ev.asset, clip, store.info(ev.asset).generation);
      }
    }

    for (const { entity: e } of removedSources) {
      const voice = runtime.entityVoices.get(e);
      if (voice) {
        if (voice.playingOnBackend) runtime.backend.stopVoice(voice.voiceId);
        runtime.entityVoices.delete(e);
      }
    }

    const newlyAdded = new Set<number>();
    for (const { entity: e } of addedSources) newlyAdded.add(e);

    // Resolve active listener (highest priority wins, deterministic ascending entity order).
    let listenerGain = 1;
    let bestPriority = Number.NEGATIVE_INFINITY;
    let foundListener = false;
    listeners.forEach((listener, gt) => {
      if (listener.active !== "active") return;
      if (!foundListener || listener.priority > bestPriority) {
        foundListener = true;
        bestPriority = listener.priority;
        listenerGain = listener.gain;
        const m = gt.matrix;
        runtime.backend.setListener({
          position: [m[3] ?? 0, m[7] ?? 0, m[11] ?? 0],
          forward: normalize3(-(m[2] ?? 0), -(m[6] ?? 0), -(m[10] ?? 1), [0, 0, -1]),
          up: normalize3(m[1] ?? 0, m[5] ?? 1, m[9] ?? 0, [0, 1, 0]),
          gain: listener.gain,
        });
      }
    });

    const positions = new Map<number, readonly [number, number, number]>();
    sourceTransforms.forEach((_src, gt, e) => {
      positions.set(e, [gt.matrix[3] ?? 0, gt.matrix[7] ?? 0, gt.matrix[11] ?? 0]);
    });

    // Advance Entity AudioSources deterministically.
    sources.forEach((src, e) => {
      if (
        newlyAdded.has(e) &&
        (src.flags & AudioSourceFlags.autoplay) !== 0 &&
        src.state === "stopped" &&
        src.clip !== 0
      ) {
        src.state = "playing";
      }

      const voice = runtime.entityVoices.get(e);
      if (src.state !== "playing" || src.clip === 0) {
        if (voice?.playingOnBackend) {
          runtime.backend.stopVoice(voice.voiceId);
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
          finished.write({ entity: e, clip: src.clip });
          if (voice?.playingOnBackend) {
            runtime.backend.stopVoice(voice.voiceId);
            voice.playingOnBackend = false;
          }
          return;
        }
      }

      if (!clip) return;
      runtime.uploadClip(src.clip, clip, store.info(src.clip).generation);
      const effectiveGain = muted ? 0 : src.gain * busGainOf(mixer, src.bus) * listenerGain;
      const pos = spatial ? positions.get(e) : undefined;

      const rec = runtime.ensureEntityVoice(e);
      if (!rec.playingOnBackend || rec.clipHandle !== src.clip) {
        if (rec.playingOnBackend) runtime.backend.stopVoice(rec.voiceId);
        rec.clipHandle = src.clip;
        rec.playingOnBackend = true;
        runtime.backend.playVoice(rec.voiceId, {
          clipId: src.clip,
          gain: effectiveGain,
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
        runtime.backend.updateVoice(rec.voiceId, {
          gain: effectiveGain,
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

    // Advance transient one-shot audition voices.
    for (const [id, v] of [...runtime.transientVoices]) {
      const clip = store.get(v.clipHandle) as Optional<AudioClip>;
      v.time += dt * v.pitch;
      if (clip) {
        runtime.uploadClip(v.clipHandle, clip, store.info(v.clipHandle).generation);
        const effectiveGain = v.gain * busGainOf(mixer, v.bus) * listenerGain;
        if (!v.startedOnBackend) {
          v.startedOnBackend = true;
          runtime.backend.playVoice(id, {
            clipId: v.clipHandle,
            gain: effectiveGain,
            pitch: v.pitch,
            loop: v.loop,
            offset: Math.max(0, v.time - dt * v.pitch),
            spatial: false,
          });
        } else {
          runtime.backend.updateVoice(id, {
            gain: effectiveGain,
            pitch: v.pitch,
            loop: v.loop,
            spatial: false,
          });
        }
        if (clip.duration > 0) {
          if (v.loop) {
            v.time = v.time % clip.duration;
          } else if (v.time >= clip.duration) {
            runtime.backend.stopVoice(id);
            runtime.transientVoices.delete(id);
          }
        }
      }
    }
  },
});

export const AudioPlugin: Plugin = definePlugin({
  name: "icicle.audio",
  requires: [TransformPlugin],
  register: [
    AudioAssetKind,
    audioImporter,
    AudioSource,
    AudioListener,
    AudioMixer,
    AudioRuntime,
    AudioFinished,
    AudioSet,
    audioStep,
    audioStatusMethod,
    audioSetBusMethod,
    audioPlayMethod,
    audioStopMethod,
  ],
  start({ world: w, host }) {
    w.insertResource(AudioRuntime, new AudioRuntimeStore(host.audio ?? createNullAudioBackend()));
  },
  dispose({ world: w }) {
    w.resource(AudioRuntime)?.dispose();
  },
});
