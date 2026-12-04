import type { Optional } from "@icicle-engine/types";
import type { GpuSession } from "./gpu-session.ts";

/** Frame Stats: the Window frames of the last second, measured on the machine, so never in a World Hash. */
export interface FrameStats {
  /** Milliseconds the rates and the mean cover: the last second, or less right after the GPU Session started. */
  sampleMs: number;
  /** Frames whose GPU work completed per second, by onSubmittedWorkDone; not when the compositor shows them. */
  completedFps: number;
  /** Real-time Driver frames per second, stepped or held back; absent when none came in the sample. */
  requestedFps?: number;
  /** Frames submitted whose GPU work has not completed. */
  inFlight: number;
  /** Mean GPU time of the frames timed in the sample, in ms, from the frame's first command to its last. */
  gpuFrameMs?: number;
  /** How many frames gpuFrameMs averages. */
  gpuSamples: number;
  /** Present exactly when gpuFrameMs is absent: the device lacks timestamp-query, or no frame in the sample was timed. */
  gpuUnavailable?: "unsupported" | "no_samples";
}

/** One window frame's GPU times, as `render.gpu_profiles` keeps them; later than the Step's own profile. */
export interface GpuFrameProfile {
  /** The Step number of the Step that rendered the frame. */
  step: number;
  /** From the frame's first command to its last, in ms. */
  ms: number;
  /** Present when the device rounds timestamps to 65.536 µs, so short passes read 0 or 0.0655 ms. */
  quantized?: true;
  /** Each raster and compute pass that ran, in order; only while pass timing is on. Copy passes are never timed. */
  passes?: GpuPassTime[];
}

export interface GpuPassTime {
  id: string;
  feature: string;
  view: string;
  /** From the frame's first command to the pass's start, in ms. */
  startMs: number;
  ms: number;
}

export interface FrameStatsCollector {
  /** A real-time Driver frame asks: counts it, and answers whether fewer than 2 frames are in flight. */
  ready(): boolean;
  read(): FrameStats;
}

const sampleMs = 1000;
const slotCount = 3;
const maxQueries = 4096;
// resolveQuerySet writes only at multiples of 256 bytes.
const bytes = (queries: number) => Math.ceil((8 * queries) / 256) * 256;

/** Pure in-memory 1-second sliding window for Frame Stats and Frame Pacing, with no WebGPU dependency. */
export interface FrameWindow {
  /** Records a submitted frame; call the returned callback once its GPU work finishes. */
  submitted(): (completed: boolean) => void;
  /** Records a measured GPU frame time in ms; returns whether it was kept (0 <= ms <= 1000). */
  recordGpuTime(ms: number): boolean;
  /** A real-time Driver frame asks: counts it, and answers whether fewer than 2 frames are in flight. */
  ready(): boolean;
  read(): FrameStats;
}

/** Package-internal pure sliding window for Frame Stats and Frame Pacing on the clock `now` in ms. */
export function createFrameWindow(now: () => number, timestampsSupported = true): FrameWindow {
  const started = now();
  /** When each frame's GPU work completed. */
  const completions: number[] = [];
  /** When each real-time Driver frame asked whether it may step. */
  const requests: number[] = [];
  const samples: { at: number; ms: number }[] = [];
  /** When each frame still on the GPU was submitted. */
  const pending = new Set<{ at: number }>();

  const prune = (at: number) => {
    const cutoff = at - sampleMs;
    let ci = 0;
    while (ci < completions.length && (completions[ci] as number) <= cutoff) ci++;
    if (ci > 0) completions.splice(0, ci);
    let ri = 0;
    while (ri < requests.length && (requests[ri] as number) <= cutoff) ri++;
    if (ri > 0) requests.splice(0, ri);
    let si = 0;
    while (si < samples.length && (samples[si] as { at: number }).at <= cutoff) si++;
    if (si > 0) samples.splice(0, si);
  };
  // A frame stuck past the sample stops counting, so a lost frame is not in flight for good.
  const inFlight = (at: number) => {
    let count = 0;
    for (const f of pending) if (at - f.at <= sampleMs) count++;
    return count;
  };

  return {
    submitted() {
      const frame = { at: now() };
      pending.add(frame);
      return (completed: boolean) => {
        if (!pending.delete(frame) || !completed) return;
        const at = now();
        completions.push(at);
        prune(at);
      };
    },
    recordGpuTime(ms: number) {
      if (!(ms >= 0 && ms <= sampleMs)) return false;
      const at = now();
      samples.push({ at, ms });
      prune(at);
      return true;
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
      const span = Math.min(sampleMs, at - started);
      const rate = (n: number) => (span > 0 ? (n * 1000) / span : 0);
      const stats: FrameStats = {
        sampleMs: span,
        completedFps: rate(completions.length),
        inFlight: inFlight(at),
        gpuSamples: samples.length,
      };
      if (requests.length > 0) stats.requestedFps = rate(requests.length);
      if (samples.length > 0) {
        stats.gpuFrameMs = samples.reduce((sum, s) => sum + s.ms, 0) / samples.length;
      } else {
        stats.gpuUnavailable = timestampsSupported ? "no_samples" : "unsupported";
      }
      return stats;
    },
  };
}

/** Pass identity recorded for GPU pass timing inside the gpu package. */
export interface TimedPassInfo {
  readonly id: string;
  readonly feature: string;
  readonly view: string;
}

type FrameRecorder = (
  encoder: GPUCommandEncoder,
  passes: number,
  step: Optional<number>,
  encode: (
    timestampWrites: (info: TimedPassInfo) => Optional<GPURenderPassTimestampWrites>,
  ) => GPUCommandEncoder,
  submit: () => void,
) => void;

const recorders = new WeakMap<FrameStatsCollector, FrameRecorder>();

/**
 * Package-internal seam used by `RenderGraph.render` to bracket one frame's command encoding with
 * GPU timestamps, submit it, and release its timestamp slot on error.
 */
export function recordFrame(
  stats: FrameStatsCollector,
  encoder: GPUCommandEncoder,
  passes: number,
  step: Optional<number>,
  encode: (
    timestampWrites: (info: TimedPassInfo) => Optional<GPURenderPassTimestampWrites>,
  ) => GPUCommandEncoder,
  submit: () => void,
): void {
  const record = recorders.get(stats);
  if (!record) {
    throw new Error("FrameStatsCollector must be created by createFrameStats");
  }
  record(encoder, passes, step, encode, submit);
}

/** Where one frame in flight writes and reads its timestamps: 0 and 1 the frame, 2 + 2k and 3 + 2k its pass k. */
interface Slot {
  readonly index: number;
  count: number;
  querySet: GPUQuerySet;
  resolve: GPUBuffer;
  readback: GPUBuffer;
  busy: boolean;
}

/**
 * Collects Frame Stats for the frames of one GPU Session, on the Host clock `now` in ms; `profiles`
 * keeps each timed frame's GpuFrameProfile and says whether to time passes.
 */
export function createFrameStats(
  session: GpuSession,
  now: () => number,
  profiles: { passTiming(): boolean; keep(profile: GpuFrameProfile): void },
): FrameStatsCollector {
  const { device } = session;
  const supported = device.features.has("timestamp-query");
  const window = createFrameWindow(now, supported);
  // Nanoseconds per timestamp tick, which only a queue whose timestamps are not in ns reports.
  const { timestampPeriod = 1 } = device.queue as { timestampPeriod?: Optional<number> };
  const toMs = (ticks: bigint) => (Number(ticks) * timestampPeriod) / 1e6;
  let slots: Optional<Slot[]>;

  /** Makes the slot's query set and buffers hold `count` timestamps. */
  const allocate = (index: number, count: number) => ({
    count,
    querySet: device.createQuerySet({ label: `frame timing ${index}`, type: "timestamp", count }),
    resolve: session.createBuffer({
      label: `frame timing resolve ${index}`,
      size: bytes(count),
      usage: GPUBufferUsage.QUERY_RESOLVE | GPUBufferUsage.COPY_SRC,
    }),
    readback: session.createBuffer({
      label: `frame timing readback ${index}`,
      size: bytes(count),
      usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
    }),
  });

  const acquireSlot = (passes: number, wantPasses: boolean): Optional<Slot> => {
    if (!supported) return undefined;
    slots ??= Array.from({ length: slotCount }, (_, index) => ({
      index,
      busy: false,
      ...allocate(index, 2),
    }));
    const slot = slots.find((s) => !s.busy);
    if (!slot) return undefined;
    const needed = Math.min(maxQueries, 2 + 2 * passes);
    if (wantPasses && slot.count < needed) {
      slot.querySet.destroy();
      slot.resolve.destroy();
      slot.readback.destroy();
      Object.assign(slot, allocate(slot.index, 2 ** Math.ceil(Math.log2(needed))));
    }
    slot.busy = true;
    return slot;
  };

  const record: FrameRecorder = (encoder, passes, step, encode, submit) => {
    const wantPasses = step !== undefined && profiles.passTiming();
    const slot = acquireSlot(passes, wantPasses);
    const timedPasses: Optional<TimedPassInfo[]> = slot && wantPasses ? [] : undefined;
    let readbackStarted = false;
    try {
      if (slot) {
        encoder
          .beginComputePass({
            label: "frame timing begin",
            timestampWrites: { querySet: slot.querySet, beginningOfPassWriteIndex: 0 },
          })
          .end();
      }
      const finalEncoder = encode((info) => {
        if (!slot || !timedPasses) return undefined;
        const k = timedPasses.length;
        if (4 + 2 * k > slot.count) return undefined;
        timedPasses.push(info);
        return {
          querySet: slot.querySet,
          beginningOfPassWriteIndex: 2 + 2 * k,
          endOfPassWriteIndex: 3 + 2 * k,
        };
      });
      if (slot) {
        const used = 2 + 2 * (timedPasses?.length ?? 0);
        finalEncoder
          .beginComputePass({
            label: "frame timing end",
            timestampWrites: { querySet: slot.querySet, endOfPassWriteIndex: 1 },
          })
          .end();
        finalEncoder.resolveQuerySet(slot.querySet, 0, used, slot.resolve, 0);
        finalEncoder.copyBufferToBuffer(slot.resolve, 0, slot.readback, 0, 8 * used);
      }
      submit();
      const settle = window.submitted();
      device.queue.onSubmittedWorkDone().then(
        () => settle(true),
        () => settle(false),
      );
      if (slot) {
        const { readback } = slot;
        const used = 2 + 2 * (timedPasses?.length ?? 0);
        const mapped = readback.mapAsync(GPUMapMode.READ, 0, 8 * used);
        readbackStarted = true;
        mapped.then(
          () => {
            let stamps: bigint[];
            try {
              stamps = [...new BigUint64Array(readback.getMappedRange(0, 8 * used))];
            } finally {
              readback.unmap();
              slot.busy = false;
            }
            const [begin = 0n, end = 0n] = stamps;
            const ms = toMs(end - begin);
            // Timestamps may reset or jump; a quantized short frame reads 0, which stays.
            if (end < begin || !window.recordGpuTime(ms)) return;
            if (step === undefined) return;
            const profile: GpuFrameProfile = { step, ms };
            const stamped = stamps.filter((t) => t !== 0n);
            // A device that does not round has all low 16 bits zero once in 65536 timestamps. Raw ticks
            // suffice: only browsers round, and their ticks are ns.
            if (stamped.length > 0 && stamped.every((t) => (t & 0xffffn) === 0n)) {
              profile.quantized = true;
            }
            if (timedPasses) {
              profile.passes = timedPasses.flatMap((p, k) => {
                const from = stamps[2 + 2 * k] ?? 0n;
                const to = stamps[3 + 2 * k] ?? 0n;
                if (to < from) return [];
                return [{ ...p, startMs: toMs(from - begin), ms: toMs(to - from) }];
              });
            }
            profiles.keep(profile);
          },
          () => {
            slot.busy = false;
          },
        );
      }
    } finally {
      if (slot && !readbackStarted) slot.busy = false;
    }
  };

  const collector: FrameStatsCollector = {
    ready: () => window.ready(),
    read: () => window.read(),
  };
  recorders.set(collector, record);
  return collector;
}
