import {
  type AssetStore,
  AssetsResource,
  type AudioListenerPose,
  type AudioVoiceParams,
  type AudioVoiceUpdate,
  createApp,
  createInspectionClient,
  definePlugin,
  defineSystem,
  type HostAudio,
  InspectionPlugin,
  memoryAssetSource,
  PostUpdate,
  readMessages,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import {
  AudioFinished,
  AudioListener,
  AudioMixer,
  AudioPlugin,
  AudioSource,
  AudioSourceFlags,
} from "./index.ts";
import { makeWav } from "./parse-audio.test.ts";

function fakeAudioBackend() {
  const clips = new Map<number, { byteLength: number; format: string }>();
  const played: { voiceId: number; params: AudioVoiceParams }[] = [];
  const updated: { voiceId: number; params: AudioVoiceUpdate }[] = [];
  const stopped: number[] = [];
  const listeners: AudioListenerPose[] = [];
  let disposed = false;

  const backend: HostAudio = {
    backend: "fake",
    state: "running",
    sampleRate: 48_000,
    loadClip(clipId, bytes, format) {
      clips.set(clipId, { byteLength: bytes.byteLength, format });
    },
    unloadClip(clipId) {
      clips.delete(clipId);
    },
    playVoice(voiceId, params) {
      played.push({ voiceId, params });
    },
    updateVoice(voiceId, params) {
      updated.push({ voiceId, params });
    },
    stopVoice(voiceId) {
      stopped.push(voiceId);
    },
    setListener(pose) {
      listeners.push(pose);
    },
    dispose() {
      disposed = true;
    },
  };
  return { backend, clips, played, updated, stopped, listeners, isDisposed: () => disposed };
}

test("AudioSource advances deterministically, emits AudioFinished, syncs spatial listener & mixer, and produces identical World Hash across headless and live HostAudio", async () => {
  const wav = makeWav(48_000, 1, 24_000); // 0.5 s clip
  const runOnce = async (hostAudio?: HostAudio) => {
    const finishedClips: number[] = [];
    const app = createApp({
      plugins: [
        InspectionPlugin,
        definePlugin({
          name: "test.audioFiles",
          register: [
            memoryAssetSource("test.mem", { "sfx/ping.wav": wav }),
            defineSystem({
              id: "test.captureFinished",
              on: PostUpdate,
              after: ["icicle.audio"],
              params: { msgs: readMessages(AudioFinished) },
              run({ msgs }) {
                for (const m of msgs) finishedClips.push(m.entity);
              },
            }),
          ],
        }),
        AudioPlugin,
      ],
      host: {
        sharedMemory: false,
        threads: false,
        canBlock: true,
        coreBudget: 1,
        ...(hostAudio && { audio: hostAudio }),
      },
    });
    await app.start();
    const store = app.world.resource(AssetsResource) as AssetStore;
    const clip = store.load("icicle.audio:sfx/ping.wav");

    const listener = app.world.spawn();
    app.world.insert(listener, AudioListener, { gain: 0.8, active: "active", priority: 1 });
    app.world.insert(listener, Transform, {
      translation: [1, 2, 3],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });

    const emitter = app.world.spawn();
    app.world.insert(emitter, Transform, {
      translation: [4, 2, 3],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    app.world.insert(emitter, AudioSource, {
      clip,
      bus: "sfx",
      state: "stopped",
      time: 0,
      gain: 0.5,
      pitch: 1,
      flags: AudioSourceFlags.autoplay | AudioSourceFlags.spatial,
      refDistance: 1,
      maxDistance: 20,
      rolloff: 1,
    });

    // Wait for asset import/decode to settle on Step 1.
    await new Promise((r) => setTimeout(r, 20));
    app.step(0.25);
    const midState = app.world.get(emitter, AudioSource);
    expect(midState?.state).toBe("playing");
    expect(midState?.time).toBeCloseTo(0.25, 4);

    // Step past 0.5 s duration: stops and emits AudioFinished.
    app.step(0.3);
    const endState = app.world.get(emitter, AudioSource);
    expect(endState?.state).toBe("stopped");
    expect(endState?.time).toBe(0);
    expect(finishedClips).toEqual([emitter]);

    const hash = worldHash(app.world);
    await app.dispose();
    return hash;
  };

  const fake = fakeAudioBackend();
  const headlessHash = await runOnce(undefined);
  const liveHash = await runOnce(fake.backend);

  expect(liveHash).toEqual(headlessHash);
  expect(fake.clips.size).toBe(1);
  expect(fake.played).toHaveLength(1);
  expect(fake.played[0]?.params).toMatchObject({
    spatial: true,
    position: [4, 2, 3],
  });
  // Voice gain carries source * bus only (listener.gain is applied once by HostAudio.setListener).
  expect(fake.played[0]?.params.gain).toBeCloseTo(0.5, 5);
  expect(fake.listeners.at(-1)?.position).toEqual([1, 2, 3]);
  expect(fake.listeners.at(-1)?.gain).toBeCloseTo(0.8, 5);
  expect(fake.stopped).toHaveLength(1);
  expect(fake.isDisposed()).toBe(true);
});

test("audio Inspection Protocol methods inspect status, adjust mixer buses, play and stop voices", async () => {
  const wav = makeWav(48_000, 1, 48_000); // 1.0 s clip
  const fake = fakeAudioBackend();
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "test.audioFiles",
        register: [memoryAssetSource("test.mem", { "bgm/theme.wav": wav })],
      }),
      AudioPlugin,
    ],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: true,
      coreBudget: 1,
      audio: fake.backend,
    },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));

  const bus = await client.call("audio.set_bus", { bus: "music", gain: 0.5, muted: false });
  expect(bus).toEqual({ bus: "music", gain: 0.5, muted: false, effectiveGain: 0.5 });
  expect(app.world.resource(AudioMixer).music).toBeCloseTo(0.5, 5);

  const play = await client.call("audio.play", { clip: "bgm/theme.wav", bus: "music", loop: true });
  expect(play.state).toBe("playing");
  await new Promise((r) => setTimeout(r, 20));
  app.step(0.1);

  const status = await client.call("audio.status", {});
  expect(status.backend).toBe("fake");
  expect(status.activeVoices).toHaveLength(1);
  expect(status.activeVoices[0]).toMatchObject({ bus: "music", loop: true });

  const stop = await client.call("audio.stop", { bus: "music" });
  expect(stop.stopped).toBe(1);
  expect((await client.call("audio.status", {})).activeVoices).toHaveLength(0);

  await app.dispose();
});

test("deterministic listener selection calls setListener once per Step and audio.stop({ entity: 0 }) spares transient voices", async () => {
  const wav = makeWav(48_000, 1, 48_000);
  const fake = fakeAudioBackend();
  const app = createApp({
    plugins: [
      InspectionPlugin,
      definePlugin({
        name: "test.audioFiles",
        register: [memoryAssetSource("test.mem", { "sfx/hit.wav": wav })],
      }),
      AudioPlugin,
    ],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: true,
      coreBudget: 1,
      audio: fake.backend,
    },
  });
  await app.start();
  const store = app.world.resource(AssetsResource) as AssetStore;
  const clip = store.load("icicle.audio:sfx/hit.wav");
  const client = createInspectionClient(serveInspection(app));

  // Spawn Entity 0 with an AudioSource so entity === 0 is a real Entity.
  const entityZero = app.world.spawn();
  expect(entityZero).toBe(0);
  app.world.insert(entityZero, AudioSource, {
    clip,
    bus: "sfx",
    state: "playing",
    time: 0,
    gain: 1,
    pitch: 1,
    flags: AudioSourceFlags.loop,
    refDistance: 1,
    maxDistance: 50,
    rolloff: 1,
  });

  // Two equal-priority listeners and one higher-priority listener: lowest Entity id wins ties,
  // and backend.setListener is invoked at most once per Step.
  const lLow = app.world.spawn();
  app.world.insert(lLow, AudioListener, { gain: 0.6, active: "active", priority: 5 });
  app.world.insert(lLow, Transform, {
    translation: [10, 0, 0],
    rotation: [0, 0, 0, 1],
    scale: [1, 1, 1],
  });
  const lTie = app.world.spawn();
  app.world.insert(lTie, AudioListener, { gain: 0.3, active: "active", priority: 5 });
  app.world.insert(lTie, Transform, {
    translation: [20, 0, 0],
    rotation: [0, 0, 0, 1],
    scale: [1, 1, 1],
  });

  await new Promise((r) => setTimeout(r, 20));
  await client.call("audio.play", { clip: "sfx/hit.wav", bus: "sfx", gain: 0.7, loop: true });
  fake.listeners.length = 0;

  app.step(0.1);
  expect(fake.listeners).toHaveLength(1);
  expect(fake.listeners[0]?.position).toEqual([10, 0, 0]);
  expect(fake.listeners[0]?.gain).toBeCloseTo(0.6, 5);
  expect((await client.call("audio.status", {})).listener?.entity).toBe(lLow);

  // Transient voice gain stays consistent across playVoice (Step 1) and updateVoice (Step 2).
  app.step(0.1);
  expect(fake.played.at(-1)?.params.gain).toBeCloseTo(0.7, 5);
  expect(fake.updated.at(-1)?.params.gain).toBeCloseTo(0.7, 5);

  // Stopping entity 0 stops ONLY entity 0, leaving the transient voice alive!
  const stoppedZero = await client.call("audio.stop", { entity: 0 });
  expect(stoppedZero.stopped).toBe(1);
  const remaining = (await client.call("audio.status", {})).activeVoices;
  expect(remaining).toHaveLength(1);
  expect(remaining[0]?.entity).toBeNull();

  await app.dispose();
});
