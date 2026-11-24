import type { GpuSession } from "./gpu-session.ts";

/** Frame Stats: the window frames of the last second, measured on the machine, so never in a World Hash. */
export interface FrameStats {
  /** Milliseconds the rates and the mean cover: the last second, or less right after the GPU Session started. */
  windowMs: number;
  /** Frames whose GPU work completed per second, by onSubmittedWorkDone; not when the compositor shows them. */
  completedFps: number;
  /** Real-time Driver frames per second, stepped or held back; absent when none came in the window. */
  requestedFps?: number;
  /** Frames submitted whose GPU work has not completed. */
  inFlight: number;
  /** Mean GPU time of the frames timed in the window, in ms, from the frame's first command to its last. */
  gpuFrameMs?: number;
  /** How many frames gpuFrameMs averages. */
  gpuSamples: number;
  /** Present exactly when gpuFrameMs is absent: the device lacks timestamp-query, or no frame in the window was timed. */
  gpuUnavailable?: "unsupported" | "no_samples";
}

/** What a frame's command encoder does around its passes, so a frame can be timed. */
export interface FrameTiming {
  /** Right after the encoder is made: an empty pass stamps the frame's start when a slot is free. */
  begin(encoder: GPUCommandEncoder): void;
  /** Right before the encoder finishes: an empty pass stamps the end, copied out for reading. */
  end(encoder: GPUCommandEncoder): void;
  /** Right after the submit: reads the timestamps back and waits for the frame's GPU work. */
  submitted(): void;
}

export interface FrameStatsCollector extends FrameTiming {
  /** A real-time Driver frame asks: counts it, and answers whether fewer than 2 frames are in flight. */
  ready(): boolean;
  read(): FrameStats;
}

const windowMs = 1000;
const slotCount = 3;
// resolveQuerySet writes only at multiples of 256 bytes.
const slotBytes = 256;

interface Slot {
  readonly index: number;
  readonly readback: GPUBuffer;
  busy: boolean;
}

/** Collects Frame Stats for the frames of one GPU Session, on the Host clock `now` in ms. */
export function createFrameStats(session: GpuSession, now: () => number): FrameStatsCollector {
  const { device } = session;
  const supported = device.features.has("timestamp-query");
  const started = now();
  /** When each frame's GPU work completed. */
  let completions: number[] = [];
  /** When each real-time Driver frame asked whether it may step. */
  let requests: number[] = [];
  let samples: { at: number; ms: number }[] = [];
  /** When each frame still on the GPU was submitted. */
  const pending = new Set<{ at: number }>();
  let timer: { querySet: GPUQuerySet; resolve: GPUBuffer; slots: Slot[] } | undefined;
  let current: Slot | undefined;

  const prune = (at: number) => {
    completions = completions.filter((t) => t > at - windowMs);
    requests = requests.filter((t) => t > at - windowMs);
    samples = samples.filter((s) => s.at > at - windowMs);
  };
  // A frame stuck past the window stops counting, so a lost frame is not in flight for good.
  const inFlight = (at: number) => [...pending].filter((f) => at - f.at <= windowMs).length;

  return {
    begin(encoder) {
      // A frame that failed before its submit never reads its slot.
      if (current) current.busy = false;
      current = undefined;
      if (!supported) return;
      timer ??= {
        querySet: device.createQuerySet({
          label: "frame timing",
          type: "timestamp",
          count: 2 * slotCount,
        }),
        resolve: session.createBuffer({
          label: "frame timing resolve",
          size: slotCount * slotBytes,
          usage: GPUBufferUsage.QUERY_RESOLVE | GPUBufferUsage.COPY_SRC,
        }),
        slots: Array.from({ length: slotCount }, (_, index) => ({
          index,
          busy: false,
          readback: session.createBuffer({
            label: `frame timing readback ${index}`,
            size: 16,
            usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
          }),
        })),
      };
      current = timer.slots.find((s) => !s.busy);
      if (!current) return;
      current.busy = true;
      const { querySet } = timer;
      encoder
        .beginComputePass({
          label: "frame timing begin",
          timestampWrites: { querySet, beginningOfPassWriteIndex: 2 * current.index },
        })
        .end();
    },
    end(encoder) {
      if (!(current && timer)) return;
      const { querySet, resolve } = timer;
      const { index, readback } = current;
      encoder
        .beginComputePass({
          label: "frame timing end",
          timestampWrites: { querySet, endOfPassWriteIndex: 2 * index + 1 },
        })
        .end();
      encoder.resolveQuerySet(querySet, 2 * index, 2, resolve, index * slotBytes);
      encoder.copyBufferToBuffer(resolve, index * slotBytes, readback, 0, 16);
    },
    submitted() {
      const frame = { at: now() };
      pending.add(frame);
      const settled = () => pending.delete(frame);
      device.queue.onSubmittedWorkDone().then(() => {
        settled();
        const at = now();
        completions.push(at);
        prune(at);
      }, settled);
      const slot = current;
      current = undefined;
      if (!slot) return;
      slot.readback.mapAsync(GPUMapMode.READ).then(
        () => {
          const [begin = 0n, end = 0n] = new BigUint64Array(slot.readback.getMappedRange(0, 16));
          slot.readback.unmap();
          slot.busy = false;
          const ms = Number(end - begin) / 1e6;
          // Timestamps may reset or jump; a quantized short frame reads 0, which stays.
          if (end < begin || ms > windowMs) return;
          const at = now();
          samples.push({ at, ms });
          prune(at);
        },
        () => {
          slot.busy = false;
        },
      );
    },
    ready() {
      const at = now();
      requests.push(at);
      prune(at);
      return inFlight(at) < 2;
    },
    read() {
      const at = now();
      prune(at);
      const span = Math.min(windowMs, at - started);
      const rate = (n: number) => (span > 0 ? (n * 1000) / span : 0);
      const stats: FrameStats = {
        windowMs: span,
        completedFps: rate(completions.length),
        inFlight: inFlight(at),
        gpuSamples: samples.length,
      };
      if (requests.length > 0) stats.requestedFps = rate(requests.length);
      if (samples.length > 0) {
        stats.gpuFrameMs = samples.reduce((sum, s) => sum + s.ms, 0) / samples.length;
      } else {
        stats.gpuUnavailable = supported ? "no_samples" : "unsupported";
      }
      return stats;
    },
  };
}
