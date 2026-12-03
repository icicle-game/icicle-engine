import {
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  defineMethod,
  GlobalTransform,
  IcicleError,
  invalidParams,
  type MethodOf,
  type Optional,
  parseAssetRef,
  query,
  read,
  schema,
} from "@icicle-engine/core";
import type { AudioClip } from "./assets.ts";
import type {
  AudioBusName,
  AudioBusStatus,
  AudioStatusResult,
  AudioVoiceInfo,
} from "./protocol.ts";
import {
  AUDIO_BUSES,
  AudioBusMask,
  AudioListener,
  AudioMixer,
  AudioRuntime,
  AudioSource,
  AudioSourceFlags,
  type AudioSourceValue,
  busGainOf,
} from "./runtime.ts";
import "./protocol.ts";

const busEnum = schema.enum(...AUDIO_BUSES);

function loadAudioHandle(store: AssetStore, refOrPath: string): AssetHandle {
  try {
    const ref = refOrPath.includes(":") ? refOrPath : `icicle.audio:${refOrPath}`;
    const { kind } = parseAssetRef(ref);
    if (kind !== "icicle.audio") throw new Error(`expected icicle.audio, got ${kind}`);
    return store.load(ref);
  } catch (e) {
    throw invalidParams("clip", `is invalid: ${(e as Error).message}`);
  }
}

export const audioStatusMethod: MethodOf<"audio.status"> = defineMethod({
  id: "audio.status",
  summary:
    "Returns the Host audio backend status, mixer bus gains, active listener and active voices.",
  effect: "read",
  params: schema.object({}),
  result: schema.raw<AudioStatusResult>({ type: "object" }),
  handle(_params, app): AudioStatusResult {
    const { world } = app;
    const runtime = world.resource(AudioRuntime);
    if (!runtime) throw new IcicleError("icicle.bad_state", "AudioRuntime is not initialized.");
    const mixer = world.resource(AudioMixer);
    const store = world.resource(AssetsResource) as AssetStore;
    const buses: AudioBusStatus[] = AUDIO_BUSES.map((bus) => {
      const gain = mixer[bus];
      const muted = (mixer.muted & AudioBusMask[bus]) !== 0;
      return { bus, gain, muted, effectiveGain: busGainOf(mixer, bus) };
    });
    let listener: AudioStatusResult["listener"] = null;
    let bestPriority = Number.NEGATIVE_INFINITY;
    world.query(query([read(AudioListener), read(GlobalTransform)])).forEach((l, gt, e) => {
      if (l.active !== "active") return;
      if (listener === null || l.priority > bestPriority) {
        bestPriority = l.priority;
        const m = gt.matrix;
        listener = { entity: e, position: [m[3] ?? 0, m[7] ?? 0, m[11] ?? 0], gain: l.gain };
      }
    });
    const activeVoices: AudioVoiceInfo[] = [];
    world.query(query([read(AudioSource)])).forEach((src, e) => {
      if (src.state === "stopped") return;
      const voice = runtime.entityVoices.get(e);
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
    for (const v of runtime.transientVoices.values()) {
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
      backend: runtime.backend.backend,
      state: runtime.backend.state,
      sampleRate: runtime.backend.sampleRate,
      buses,
      listener,
      activeVoices,
      loadedClips: runtime.uploadedClips.size,
    };
  },
});

export const audioSetBusMethod: MethodOf<"audio.set_bus"> = defineMethod({
  id: "audio.set_bus",
  summary: "Sets the gain or mute state of an AudioMixer bus.",
  effect: "write",
  params: schema.object({
    bus: busEnum,
    gain: schema.optional(schema.number()),
    muted: schema.optional(schema.boolean()),
  }),
  result: schema.raw<AudioBusStatus>({ type: "object" }),
  handle(params, app): AudioBusStatus {
    const { world } = app;
    const bus = params.bus as AudioBusName;
    if (params.gain !== undefined && (params.gain < 0 || !Number.isFinite(params.gain))) {
      throw invalidParams("gain", "must be a finite non-negative number");
    }
    const mixer = world.resource(AudioMixer);
    const nextGain = params.gain ?? mixer[bus];
    const bit = AudioBusMask[bus];
    const nextMuted =
      params.muted === undefined
        ? mixer.muted
        : params.muted
          ? mixer.muted | bit
          : mixer.muted & ~bit;
    world.insertResource(AudioMixer, { ...mixer, [bus]: nextGain, muted: nextMuted });
    const updated = world.resource(AudioMixer);
    return {
      bus,
      gain: updated[bus],
      muted: (updated.muted & bit) !== 0,
      effectiveGain: busGainOf(updated, bus),
    };
  },
});

export const audioPlayMethod: MethodOf<"audio.play"> = defineMethod({
  id: "audio.play",
  summary: "Plays an Entity's AudioSource or auditions a clip as a transient one-shot voice.",
  effect: "write",
  params: schema.object({
    entity: schema.optional(schema.integer()),
    clip: schema.optional(schema.string()),
    bus: schema.optional(busEnum),
    gain: schema.optional(schema.number()),
    pitch: schema.optional(schema.number()),
    loop: schema.optional(schema.boolean()),
    offset: schema.optional(schema.number()),
  }),
  result: schema.raw<{
    readonly voiceId: number;
    readonly entity: number | null;
    readonly clip: string;
    readonly state: "playing";
  }>({ type: "object" }),
  handle(params, app) {
    const { world } = app;
    const runtime = world.resource(AudioRuntime);
    if (!runtime) throw new IcicleError("icicle.bad_state", "AudioRuntime is not initialized.");
    const store = world.resource(AssetsResource) as AssetStore;
    const mixer = world.resource(AudioMixer);
    if (params.entity === undefined && params.clip === undefined) {
      throw invalidParams("entity", "provide at least one of entity or clip");
    }
    const clipHandle = params.clip === undefined ? undefined : loadAudioHandle(store, params.clip);
    if (params.entity !== undefined) {
      const e = params.entity;
      const prev = world.alive(e) ? world.get(e, AudioSource) : undefined;
      if (!prev) {
        throw new IcicleError("icicle.unknown_name", `Entity ${e} has no AudioSource.`);
      }
      let flags = prev.flags;
      if (params.loop !== undefined) {
        flags = params.loop ? flags | AudioSourceFlags.loop : flags & ~AudioSourceFlags.loop;
      }
      const nextClip = clipHandle ?? prev.clip;
      world.insert(e, AudioSource, {
        ...prev,
        clip: nextClip,
        bus: (params.bus as Optional<AudioBusName>) ?? prev.bus,
        state: "playing",
        time: Math.max(0, params.offset ?? 0),
        gain: params.gain ?? prev.gain,
        pitch: params.pitch ?? prev.pitch,
        flags,
      });
      const voice = runtime.ensureEntityVoice(e);
      return {
        voiceId: voice.voiceId,
        entity: e,
        clip: nextClip === 0 ? "" : store.info(nextClip).ref,
        state: "playing" as const,
      };
    }

    const handle = clipHandle as AssetHandle;
    const bus = (params.bus as Optional<AudioBusName>) ?? "sfx";
    const gain = params.gain ?? 1;
    const pitch = Math.max(0.01, params.pitch ?? 1);
    const loop = params.loop ?? false;
    const offset = Math.max(0, params.offset ?? 0);
    const voiceId = runtime.nextVoiceId++;
    const clipRef = store.info(handle).ref;
    const clipData = store.get(handle) as Optional<AudioClip>;
    if (clipData) {
      runtime.uploadClip(handle, clipData, store.info(handle).generation);
      runtime.backend.playVoice(voiceId, {
        clipId: handle,
        gain: gain * busGainOf(mixer, bus),
        pitch,
        loop,
        offset,
        spatial: false,
      });
    }
    runtime.transientVoices.set(voiceId, {
      voiceId,
      clipHandle: handle,
      clipRef,
      bus,
      gain,
      pitch,
      loop,
      time: offset,
      startedOnBackend: clipData !== undefined,
    });
    return { voiceId, entity: null, clip: clipRef, state: "playing" as const };
  },
});

export const audioStopMethod: MethodOf<"audio.stop"> = defineMethod({
  id: "audio.stop",
  summary: "Stops active Entity AudioSources and/or transient voices matching the filter.",
  effect: "write",
  params: schema.object({
    entity: schema.optional(schema.integer()),
    voiceId: schema.optional(schema.integer()),
    bus: schema.optional(busEnum),
  }),
  result: schema.raw<{ readonly stopped: number }>({ type: "object" }),
  handle(params, app) {
    const { world } = app;
    const runtime = world.resource(AudioRuntime);
    if (!runtime) throw new IcicleError("icicle.bad_state", "AudioRuntime is not initialized.");
    let stopped = 0;
    const busFilter = params.bus as Optional<AudioBusName>;

    const toStop: { e: number; src: AudioSourceValue }[] = [];
    world.query(query([read(AudioSource)])).forEach((src, e) => {
      if (src.state === "stopped") return;
      if (params.entity !== undefined && e !== params.entity) return;
      const existing = runtime.entityVoices.get(e);
      if (params.voiceId !== undefined && existing?.voiceId !== params.voiceId) return;
      if (busFilter !== undefined && src.bus !== busFilter) return;
      toStop.push({ e, src: { ...src } });
    });
    for (const { e, src } of toStop) {
      world.insert(e, AudioSource, { ...src, state: "stopped", time: 0 });
      const existing = runtime.entityVoices.get(e);
      if (existing) {
        runtime.backend.stopVoice(existing.voiceId);
        runtime.entityVoices.delete(e);
      }
      stopped++;
    }

    if (params.entity === undefined || params.entity === 0) {
      for (const [id, v] of [...runtime.transientVoices]) {
        if (params.voiceId !== undefined && id !== params.voiceId) continue;
        if (busFilter !== undefined && v.bus !== busFilter) continue;
        if (v.startedOnBackend) runtime.backend.stopVoice(id);
        runtime.transientVoices.delete(id);
        stopped++;
      }
    }
    return { stopped };
  },
});
