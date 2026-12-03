import {
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  defineMethod,
  entityRef,
  IcicleError,
  invalidParams,
  type MethodOf,
  type Optional,
  parseAssetRef,
  resolveEntity,
  schema,
} from "@icicle-engine/core";
import type { AudioBusName, AudioBusStatus, AudioStatusResult } from "./protocol.ts";
import {
  AUDIO_BUSES,
  AudioBusMask,
  AudioMixer,
  AudioRuntime,
  AudioSource,
  AudioSourceFlags,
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
    return runtime.status(
      world,
      world.resource(AssetsResource) as AssetStore,
      world.resource(AudioMixer),
    );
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
    entity: schema.optional(entityRef),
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
      const e = resolveEntity(world, params.entity, "entity");
      const prev = world.get(e, AudioSource);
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
      return {
        voiceId: runtime.voiceIdForEntity(e),
        entity: e,
        clip: nextClip === 0 ? "" : store.info(nextClip).ref,
        state: "playing" as const,
      };
    }

    const played = runtime.playTransient({
      store,
      mixer,
      clipHandle: clipHandle as AssetHandle,
      bus: (params.bus as Optional<AudioBusName>) ?? "sfx",
      gain: params.gain ?? 1,
      pitch: Math.max(0.01, params.pitch ?? 1),
      loop: params.loop ?? false,
      offset: Math.max(0, params.offset ?? 0),
    });
    return {
      voiceId: played.voiceId,
      entity: null,
      clip: played.clipRef,
      state: "playing" as const,
    };
  },
});

export const audioPauseMethod: MethodOf<"audio.pause"> = defineMethod({
  id: "audio.pause",
  summary: "Pauses an Entity's AudioSource, preserving its playback position.",
  effect: "write",
  params: schema.object({ entity: entityRef }),
  result: schema.object({ entity: schema.integer(), state: schema.literal("paused") }),
  handle(params, app) {
    const { world } = app;
    const runtime = world.resource(AudioRuntime);
    if (!runtime) throw new IcicleError("icicle.bad_state", "AudioRuntime is not initialized.");
    const e = resolveEntity(world, params.entity, "entity");
    const prev = world.get(e, AudioSource);
    if (!prev) throw new IcicleError("icicle.unknown_name", `Entity ${e} has no AudioSource.`);
    world.insert(e, AudioSource, { ...prev, state: "paused" });
    runtime.pauseEntityVoice(e);
    return { entity: e, state: "paused" as const };
  },
});

export const audioResumeMethod: MethodOf<"audio.resume"> = defineMethod({
  id: "audio.resume",
  summary:
    "Resumes the Host audio backend and, when `entity` is given, resumes its paused AudioSource.",
  effect: "write",
  params: schema.object({ entity: schema.optional(entityRef) }),
  result: schema.object({
    state: schema.enum("headless", "suspended", "running", "closed"),
    entity: schema.optional(schema.integer()),
  }),
  async handle(params, app) {
    const { world } = app;
    const runtime = world.resource(AudioRuntime);
    if (!runtime) throw new IcicleError("icicle.bad_state", "AudioRuntime is not initialized.");
    const state = await runtime.resumeBackend();
    if (params.entity === undefined) return { state };
    const e = resolveEntity(world, params.entity, "entity");
    const prev = world.get(e, AudioSource);
    if (!prev) throw new IcicleError("icicle.unknown_name", `Entity ${e} has no AudioSource.`);
    if (prev.state === "paused") {
      world.insert(e, AudioSource, { ...prev, state: "playing" });
    }
    return { state, entity: e };
  },
});

export const audioStopMethod: MethodOf<"audio.stop"> = defineMethod({
  id: "audio.stop",
  summary: "Stops active Entity AudioSources and/or transient voices matching the filter.",
  effect: "write",
  params: schema.object({
    entity: schema.optional(entityRef),
    voiceId: schema.optional(schema.integer()),
    bus: schema.optional(busEnum),
  }),
  result: schema.raw<{ readonly stopped: number }>({ type: "object" }),
  handle(params, app) {
    const { world } = app;
    const runtime = world.resource(AudioRuntime);
    if (!runtime) throw new IcicleError("icicle.bad_state", "AudioRuntime is not initialized.");
    const entity =
      params.entity === undefined ? undefined : resolveEntity(world, params.entity, "entity");
    const stopped = runtime.stopMatching(world, {
      entity,
      voiceId: params.voiceId,
      bus: params.bus as Optional<AudioBusName>,
    });
    return { stopped };
  },
});
