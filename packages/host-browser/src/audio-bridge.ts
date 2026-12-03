import type { AudioBackendState, AudioVoiceParams, Optional } from "@icicle-engine/core";
import type { BridgeWorker } from "./page-bridge.ts";
import type { AudioCommand, WorkerToPage } from "./worker-protocol.ts";

/** Minimal Web Audio subset used by the Page Bridge so tests can supply a mock. */
export interface WebAudioParamLike {
  value: number;
}

export interface WebAudioNodeLike {
  connect(destination: WebAudioNodeLike): void;
  disconnect(): void;
}

export interface WebAudioGainLike extends WebAudioNodeLike {
  readonly gain: WebAudioParamLike;
}

export interface WebAudioPannerLike extends WebAudioNodeLike {
  panningModel: string;
  distanceModel: string;
  refDistance: number;
  maxDistance: number;
  rolloffFactor: number;
  readonly positionX: WebAudioParamLike;
  readonly positionY: WebAudioParamLike;
  readonly positionZ: WebAudioParamLike;
}

export interface WebAudioSourceLike extends WebAudioNodeLike {
  buffer: unknown;
  loop: boolean;
  readonly playbackRate: WebAudioParamLike;
  start(when?: number, offset?: number): void;
  stop(when?: number): void;
}

export interface WebAudioListenerLike {
  readonly positionX?: WebAudioParamLike;
  readonly positionY?: WebAudioParamLike;
  readonly positionZ?: WebAudioParamLike;
  readonly forwardX?: WebAudioParamLike;
  readonly forwardY?: WebAudioParamLike;
  readonly forwardZ?: WebAudioParamLike;
  readonly upX?: WebAudioParamLike;
  readonly upY?: WebAudioParamLike;
  readonly upZ?: WebAudioParamLike;
}

export interface WebAudioContextLike {
  readonly state: "suspended" | "running" | "closed";
  readonly sampleRate: number;
  readonly destination: WebAudioNodeLike;
  readonly listener: WebAudioListenerLike;
  decodeAudioData(audioData: ArrayBuffer): Promise<unknown>;
  createBufferSource(): WebAudioSourceLike;
  createGain(): WebAudioGainLike;
  createPanner(): WebAudioPannerLike;
  resume(): Promise<void>;
  close(): Promise<void>;
}

interface ActiveVoice {
  readonly source: WebAudioSourceLike;
  readonly gain: WebAudioGainLike;
  readonly panner?: Optional<WebAudioPannerLike>;
}

/**
 * Serves an App Worker's `audio` commands on the page main thread using Web Audio.
 * Returns a cleanup callback to call when the Worker stops.
 */
export function attachAudioBridge(
  worker: BridgeWorker,
  createContext?: () => Optional<WebAudioContextLike>,
): () => void {
  const factory =
    createContext ??
    (() => {
      const Ctor = (globalThis as { AudioContext?: new () => WebAudioContextLike }).AudioContext;
      if (!Ctor) return undefined;
      try {
        return new Ctor();
      } catch {
        return undefined;
      }
    });

  let ctx: Optional<WebAudioContextLike>;
  let masterGain: Optional<WebAudioGainLike>;
  let closed = false;
  const decodedClips = new Map<number, unknown>();
  const decodingClips = new Map<number, Promise<void>>();
  const voices = new Map<number, ActiveVoice>();
  const pendingPlays = new Map<number, AudioVoiceParams>();

  function reportState(): void {
    const state: AudioBackendState = closed
      ? "closed"
      : !ctx
        ? "headless"
        : ctx.state === "running"
          ? "running"
          : ctx.state === "closed"
            ? "closed"
            : "suspended";
    worker.postMessage({
      kind: "audio-state",
      state,
      sampleRate: ctx?.sampleRate ?? 48000,
    });
  }

  function ensureContext(): Optional<WebAudioContextLike> {
    if (closed) return undefined;
    if (!ctx) {
      ctx = factory();
      if (ctx) {
        masterGain = ctx.createGain();
        masterGain.gain.value = 1;
        masterGain.connect(ctx.destination);
      }
      reportState();
    }
    return ctx;
  }

  function stopVoice(voiceId: number): void {
    pendingPlays.delete(voiceId);
    const active = voices.get(voiceId);
    if (!active) return;
    voices.delete(voiceId);
    try {
      active.source.stop();
    } catch {
      // Already stopped.
    }
    try {
      active.source.disconnect();
      active.gain.disconnect();
      active.panner?.disconnect();
    } catch {
      // Ignore disconnect errors.
    }
  }

  function startVoiceNow(voiceId: number, params: AudioVoiceParams, buffer: unknown): void {
    const audio = ensureContext();
    if (!audio || !masterGain) return;
    stopVoice(voiceId);
    const source = audio.createBufferSource();
    source.buffer = buffer;
    source.loop = params.loop;
    source.playbackRate.value = Math.max(0.05, params.pitch);
    const gain = audio.createGain();
    gain.gain.value = Math.max(0, params.gain);
    source.connect(gain);
    let panner: Optional<WebAudioPannerLike>;
    if (params.spatial) {
      panner = audio.createPanner();
      panner.panningModel = "HRTF";
      panner.distanceModel = "inverse";
      panner.refDistance = Math.max(0.001, params.refDistance ?? 1);
      panner.maxDistance = Math.max(panner.refDistance, params.maxDistance ?? 100);
      panner.rolloffFactor = Math.max(0, params.rolloff ?? 1);
      const [x, y, z] = params.position ?? [0, 0, 0];
      panner.positionX.value = x;
      panner.positionY.value = y;
      panner.positionZ.value = z;
      gain.connect(panner);
      panner.connect(masterGain);
    } else {
      gain.connect(masterGain);
    }
    voices.set(voiceId, { source, gain, panner });
    source.start(0, Math.max(0, params.offset));
  }

  function handleCommand(cmd: AudioCommand): void {
    if (closed) return;
    switch (cmd.op) {
      case "load-clip": {
        const audio = ensureContext();
        if (!audio) return;
        const copy = cmd.bytes.slice().buffer;
        const task = audio
          .decodeAudioData(copy)
          .then((decoded) => {
            if (closed) return;
            decodedClips.set(cmd.clipId, decoded);
            decodingClips.delete(cmd.clipId);
            for (const [vid, pending] of [...pendingPlays]) {
              if (pending.clipId === cmd.clipId) {
                pendingPlays.delete(vid);
                startVoiceNow(vid, pending, decoded);
              }
            }
          })
          .catch(() => {
            decodingClips.delete(cmd.clipId);
          });
        decodingClips.set(cmd.clipId, task);
        break;
      }
      case "unload-clip":
        decodedClips.delete(cmd.clipId);
        decodingClips.delete(cmd.clipId);
        break;
      case "play": {
        const buffer = decodedClips.get(cmd.params.clipId);
        if (buffer !== undefined) {
          startVoiceNow(cmd.voiceId, cmd.params, buffer);
        } else if (decodingClips.has(cmd.params.clipId)) {
          pendingPlays.set(cmd.voiceId, cmd.params);
        }
        break;
      }
      case "update": {
        const active = voices.get(cmd.voiceId);
        if (active) {
          active.gain.gain.value = Math.max(0, cmd.params.gain);
          active.source.playbackRate.value = Math.max(0.05, cmd.params.pitch);
          active.source.loop = cmd.params.loop;
          if (active.panner) {
            active.panner.refDistance = Math.max(0.001, cmd.params.refDistance ?? 1);
            active.panner.maxDistance = Math.max(
              active.panner.refDistance,
              cmd.params.maxDistance ?? 100,
            );
            active.panner.rolloffFactor = Math.max(0, cmd.params.rolloff ?? 1);
            if (cmd.params.position) {
              active.panner.positionX.value = cmd.params.position[0];
              active.panner.positionY.value = cmd.params.position[1];
              active.panner.positionZ.value = cmd.params.position[2];
            }
          }
        } else {
          const pending = pendingPlays.get(cmd.voiceId);
          if (pending) pendingPlays.set(cmd.voiceId, { ...pending, ...cmd.params });
        }
        break;
      }
      case "stop":
        stopVoice(cmd.voiceId);
        break;
      case "listener": {
        const audio = ensureContext();
        if (!audio || !masterGain) return;
        masterGain.gain.value = Math.max(0, cmd.pose.gain);
        const l = audio.listener;
        if (l.positionX) l.positionX.value = cmd.pose.position[0];
        if (l.positionY) l.positionY.value = cmd.pose.position[1];
        if (l.positionZ) l.positionZ.value = cmd.pose.position[2];
        if (l.forwardX) l.forwardX.value = cmd.pose.forward[0];
        if (l.forwardY) l.forwardY.value = cmd.pose.forward[1];
        if (l.forwardZ) l.forwardZ.value = cmd.pose.forward[2];
        if (l.upX) l.upX.value = cmd.pose.up[0];
        if (l.upY) l.upY.value = cmd.pose.up[1];
        if (l.upZ) l.upZ.value = cmd.pose.up[2];
        break;
      }
      case "resume": {
        const audio = ensureContext();
        if (audio && audio.state === "suspended") {
          void audio
            .resume()
            .then(reportState)
            .catch(() => {});
        }
        break;
      }
      case "dispose":
        cleanup();
        break;
    }
  }

  const onMessage = ({ data }: MessageEvent<WorkerToPage>) => {
    if (data?.kind === "audio") handleCommand(data.command);
  };

  // Unlock autoplay on the first user gesture when running in a browser window.
  const unlock = () => {
    if (ctx && ctx.state === "suspended") {
      void ctx
        .resume()
        .then(reportState)
        .catch(() => {});
    }
  };
  const win = typeof globalThis.addEventListener === "function" ? globalThis : undefined;
  win?.addEventListener("pointerdown", unlock, { passive: true });
  win?.addEventListener("keydown", unlock, { passive: true });
  worker.addEventListener("message", onMessage);

  function cleanup(): void {
    if (closed) return;
    closed = true;
    worker.removeEventListener("message", onMessage);
    win?.removeEventListener("pointerdown", unlock);
    win?.removeEventListener("keydown", unlock);
    for (const vid of [...voices.keys()]) stopVoice(vid);
    decodedClips.clear();
    decodingClips.clear();
    pendingPlays.clear();
    if (ctx) {
      const closing = ctx;
      ctx = undefined;
      masterGain = undefined;
      void closing.close().catch(() => {});
    }
  }

  return cleanup;
}
