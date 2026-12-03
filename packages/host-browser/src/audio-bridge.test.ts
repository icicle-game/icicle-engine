import { describe, expect, it } from "vitest";
import {
  attachAudioBridge,
  type WebAudioContextLike,
  type WebAudioGainLike,
  type WebAudioPannerLike,
  type WebAudioSourceLike,
} from "./audio-bridge.ts";
import type { WorkerMessageScope } from "./files.ts";
import type { BridgeWorker } from "./page-bridge.ts";
import { workerAudio } from "./worker-audio.ts";
import type { PageToWorker, WorkerToPage } from "./worker-protocol.ts";

function makeFakeChannel(): { pageWorker: BridgeWorker; workerScope: WorkerMessageScope } {
  const pageListeners = new Set<(e: MessageEvent<WorkerToPage>) => void>();
  const workerListeners = new Set<(e: MessageEvent<PageToWorker>) => void>();
  const pageWorker: BridgeWorker = {
    postMessage(msg) {
      for (const l of workerListeners) l({ data: msg } as MessageEvent<PageToWorker>);
    },
    addEventListener(type, l) {
      if (type === "message") pageListeners.add(l as (e: MessageEvent<WorkerToPage>) => void);
    },
    removeEventListener(type, l) {
      if (type === "message") pageListeners.delete(l as (e: MessageEvent<WorkerToPage>) => void);
    },
    terminate() {},
  };
  const workerScope: WorkerMessageScope = {
    postMessage(msg) {
      for (const l of pageListeners) l({ data: msg as WorkerToPage } as MessageEvent<WorkerToPage>);
    },
    addEventListener(type, l) {
      if (type === "message") workerListeners.add(l as (e: MessageEvent<PageToWorker>) => void);
    },
    removeEventListener(type, l) {
      if (type === "message") workerListeners.delete(l as (e: MessageEvent<PageToWorker>) => void);
    },
  };
  return { pageWorker, workerScope };
}

function makeFakeAudioContext() {
  const sources: Array<WebAudioSourceLike & { started: boolean; stopped: boolean }> = [];
  const gains: WebAudioGainLike[] = [];
  const panners: WebAudioPannerLike[] = [];
  let state: "suspended" | "running" | "closed" = "suspended";
  const listener = {
    positionX: { value: 0 },
    positionY: { value: 0 },
    positionZ: { value: 0 },
    forwardX: { value: 0 },
    forwardY: { value: 0 },
    forwardZ: { value: -1 },
    upX: { value: 0 },
    upY: { value: 1 },
    upZ: { value: 0 },
  };
  const ctx: WebAudioContextLike = {
    get state() {
      return state;
    },
    sampleRate: 44100,
    destination: { connect() {}, disconnect() {} },
    listener,
    async decodeAudioData(buf) {
      return { byteLength: buf.byteLength };
    },
    createBufferSource() {
      const s = {
        buffer: undefined as unknown,
        loop: false,
        playbackRate: { value: 1 },
        started: false,
        stopped: false,
        connect() {},
        disconnect() {},
        start() {
          s.started = true;
        },
        stop() {
          s.stopped = true;
        },
      };
      sources.push(s);
      return s;
    },
    createGain() {
      const g: WebAudioGainLike = { gain: { value: 1 }, connect() {}, disconnect() {} };
      gains.push(g);
      return g;
    },
    createPanner() {
      const p: WebAudioPannerLike = {
        panningModel: "equalpower",
        distanceModel: "inverse",
        refDistance: 1,
        maxDistance: 100,
        rolloffFactor: 1,
        positionX: { value: 0 },
        positionY: { value: 0 },
        positionZ: { value: 0 },
        connect() {},
        disconnect() {},
      };
      panners.push(p);
      return p;
    },
    async resume() {
      state = "running";
    },
    async close() {
      state = "closed";
    },
  };
  return { ctx, sources, gains, panners, listener };
}

describe("browser Web Audio bridge", () => {
  it("decodes clips, starts spatial voices once decoded, updates listener, and disposes", async () => {
    const { pageWorker, workerScope } = makeFakeChannel();
    const fake = makeFakeAudioContext();
    const disposeBridge = attachAudioBridge(pageWorker, () => fake.ctx);
    const audio = workerAudio(workerScope);

    audio.loadClip(1, new Uint8Array([1, 2, 3, 4]), "wav");
    // Play before decode finishes — bridge queues and starts once decoded.
    audio.playVoice(7, {
      clipId: 1,
      gain: 0.8,
      pitch: 1.1,
      loop: true,
      offset: 0.2,
      spatial: true,
      position: [2, 3, 4],
      refDistance: 2,
      maxDistance: 80,
      rolloff: 1.5,
    });
    await Promise.resolve();
    await Promise.resolve();

    expect(audio.sampleRate).toBe(44100);
    expect(fake.sources).toHaveLength(1);
    expect(fake.sources[0]?.started).toBe(true);
    expect(fake.sources[0]?.loop).toBe(true);
    expect(fake.panners).toHaveLength(1);
    expect(fake.panners[0]?.positionX.value).toBe(2);

    audio.updateVoice(7, {
      gain: 0.4,
      pitch: 0.9,
      loop: false,
      spatial: true,
      position: [9, 8, 7],
    });
    expect(fake.panners[0]?.positionX.value).toBe(9);
    expect(fake.sources[0]?.loop).toBe(false);

    audio.setListener({
      position: [1, 2, 3],
      forward: [0, 0, -1],
      up: [0, 1, 0],
      gain: 0.6,
    });
    expect(fake.listener.positionX.value).toBe(1);
    expect(fake.gains[0]?.gain.value).toBe(0.6);

    audio.resume?.();
    await Promise.resolve();
    expect(audio.state).toBe("running");

    audio.stopVoice(7);
    expect(fake.sources[0]?.stopped).toBe(true);

    audio.dispose();
    expect(audio.state).toBe("closed");
    disposeBridge();
  });
});
