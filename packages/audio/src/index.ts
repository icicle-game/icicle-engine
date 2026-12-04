import {
  AssetEvent,
  type AssetStore,
  AssetsResource,
  added,
  definePlugin,
  defineSystem,
  defineSystemSet,
  GlobalTransform,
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
  Volume,
  VolumePlugin,
  write,
  writeMessages,
} from "@icicle-engine/core";
import { AudioAssetKind, audioImporter } from "./assets.ts";
import {
  audioPauseMethod,
  audioPlayMethod,
  audioResumeMethod,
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
} from "./runtime.ts";
import { AudioVolume, evaluateAudioVolumeEntries } from "./volumes.ts";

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
  type AudioStepInputs,
  type AudioStopFilter,
  busGainOf,
  type TransientPlayOptions,
} from "./runtime.ts";
export { AudioVolume, evaluateAudioVolumeMultipliers } from "./volumes.ts";

export const AudioSet: SystemSet = defineSystemSet("icicle.audio");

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
    audioVolumes: query([read(AudioVolume), read(Volume), read(GlobalTransform)]),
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
    audioVolumes,
    finished,
  }) {
    runtime?.syncStep({
      dt: time.dt,
      mixer,
      store: assets as AssetStore,
      assetEvents,
      addedSources,
      removedSources,
      forEachListener: (visit) => listeners.forEach(visit),
      forEachSourceTransform: (visit) =>
        sourceTransforms.forEach((_src, gt, e) => {
          visit(gt, e);
        }),
      forEachSource: (visit) => sources.forEach(visit),
      onFinished: (value) => finished.write(value),
      resolveBusMultipliers: (pos) =>
        evaluateAudioVolumeEntries(pos, (visit) => audioVolumes.forEach(visit)),
    });
  },
});

export const AudioPlugin: Plugin = definePlugin({
  name: "icicle.audio",
  requires: [TransformPlugin, VolumePlugin],
  register: [
    AudioAssetKind,
    audioImporter,
    AudioSource,
    AudioListener,
    AudioVolume,
    AudioMixer,
    AudioRuntime,
    AudioFinished,
    AudioSet,
    audioStep,
    audioStatusMethod,
    audioSetBusMethod,
    audioPlayMethod,
    audioPauseMethod,
    audioResumeMethod,
    audioStopMethod,
  ],
  start({ world: w, host }) {
    w.insertResource(AudioRuntime, new AudioRuntimeStore(host.audio ?? createNullAudioBackend()));
  },
  dispose({ world: w }) {
    w.resource(AudioRuntime)?.dispose();
  },
});
