import type {
  AudioBackendState,
  AudioFormat,
  AudioListenerPose,
  AudioVoiceParams,
  AudioVoiceUpdate,
  HostAudio,
} from "@icicle-engine/core";
import type { WorkerMessageScope } from "./files.ts";
import type { AudioCommand, PageToWorker, WorkerToPage } from "./worker-protocol.ts";

/**
 * The App Worker's HostAudio, forwarding fire-and-forget commands to the page main thread's
 * Web Audio bridge (`attachAudioBridge`).
 */
export function workerAudio(scope: WorkerMessageScope): HostAudio {
  let state: AudioBackendState = "suspended";
  let sampleRate = 48000;
  let disposed = false;

  scope.addEventListener("message", ({ data }: MessageEvent<PageToWorker>) => {
    if (data?.kind === "audio-state") {
      state = data.state;
      sampleRate = data.sampleRate;
    }
  });

  const send = (command: AudioCommand, transfer?: Transferable[]) => {
    if (disposed) return;
    const msg: WorkerToPage = { kind: "audio", command };
    scope.postMessage(msg, transfer);
  };

  return {
    backend: "webaudio",
    get state(): AudioBackendState {
      return disposed ? "closed" : state;
    },
    get sampleRate(): number {
      return disposed ? 0 : sampleRate;
    },
    loadClip(clipId: number, bytes: Uint8Array, format: AudioFormat): void {
      const copy = bytes.slice();
      send({ op: "load-clip", clipId, bytes: copy, format }, [copy.buffer]);
    },
    unloadClip(clipId: number): void {
      send({ op: "unload-clip", clipId });
    },
    playVoice(voiceId: number, params: AudioVoiceParams): void {
      send({ op: "play", voiceId, params });
    },
    updateVoice(voiceId: number, params: AudioVoiceUpdate): void {
      send({ op: "update", voiceId, params });
    },
    stopVoice(voiceId: number): void {
      send({ op: "stop", voiceId });
    },
    setListener(pose: AudioListenerPose): void {
      send({ op: "listener", pose });
    },
    resume(): void {
      send({ op: "resume" });
    },
    dispose(): void {
      if (disposed) return;
      send({ op: "dispose" });
      disposed = true;
      state = "closed";
    },
  };
}
