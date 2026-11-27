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

/** What a frame's command encoder does around its passes, so a frame can be timed. */
export interface FrameTiming {
  /**
   * Right after the encoder is made, with how many raster and compute passes will run: an empty
   * pass stamps the frame's start when a slot is free.
   */
  begin(encoder: GPUCommandEncoder, passes: number): void;
  /** Per raster or compute pass, in order: where it writes its timestamps, or undefined when it is not timed. */
  pass(info: { id: string; feature: string; view: string }): Optional<GPURenderPassTimestampWrites>;
  /** Right before the encoder finishes: an empty pass stamps the end, copied out for reading. */
  end(encoder: GPUCommandEncoder): void;
  /** Right after the submit: reads the timestamps back and waits for the frame's GPU work. */
  submitted(): void;
}

export interface FrameStatsCollector {
  /** The timing of the frame the Step numbered `step` renders. */
  frame(step: number): FrameTiming;
  /** A real-time Driver frame asks: counts it, and answers whether fewer than 2 frames are in flight. */
  ready(): boolean;
  read(): FrameStats;
}

const sampleMs = 1000;
const slotCount = 3;
const maxQueries = 4096;
// resolveQuerySet writes only at multiples of 256 bytes.
const bytes = (queries: number) => Math.ceil((8 * queries) / 256) * 256;

/** Where one frame in flight writes and reads its timestamps: 0 and 1 the frame, 2 + 2k and 3 + 2k its pass k. */
interface Slot {
  readonly index: number;
  count: number;
  querySet: GPUQuerySet;
  resolve: GPUBuffer;
  readback: GPUBuffer;
  busy: boolean;
  step: number;
  /** The passes timed in the frame, while pass timing is on. */
  passes: Optional<{ id: string; feature: string; view: string }[]>;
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
  const started = now();
  /** When each frame's GPU work completed. */
  let completions: number[] = [];
  /** When each real-time Driver frame asked whether it may step. */
  let requests: number[] = [];
  let samples: { at: number; ms: number }[] = [];
  /** When each frame still on the GPU was submitted. */
  const pending = new Set<{ at: number }>();
  let slots: Optional<Slot[]>;
  let current: Optional<Slot>;
  let step = -1;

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

  const prune = (at: number) => {
    completions = completions.filter((t) => t > at - sampleMs);
    requests = requests.filter((t) => t > at - sampleMs);
    samples = samples.filter((s) => s.at > at - sampleMs);
  };
  // A frame stuck past the sample stops counting, so a lost frame is not in flight for good.
  const inFlight = (at: number) => [...pending].filter((f) => at - f.at <= sampleMs).length;

  const timing: FrameTiming = {
    begin(encoder, passes) {
      // A frame that failed before its submit never reads its slot.
      if (current) current.busy = false;
      current = undefined;
      if (!supported) return;
      slots ??= Array.from({ length: slotCount }, (_, index) => ({
        index,
        busy: false,
        step: -1,
        passes: undefined,
        ...allocate(index, 2),
      }));
      current = slots.find((s) => !s.busy);
      if (!current) return;
      current.busy = true;
      current.step = step;
      current.passes = profiles.passTiming() ? [] : undefined;
      const needed = Math.min(maxQueries, 2 + 2 * passes);
      if (current.passes && current.count < needed) {
        current.querySet.destroy();
        current.resolve.destroy();
        current.readback.destroy();
        Object.assign(current, allocate(current.index, 2 ** Math.ceil(Math.log2(needed))));
      }
      encoder
        .beginComputePass({
          label: "frame timing begin",
          timestampWrites: { querySet: current.querySet, beginningOfPassWriteIndex: 0 },
        })
        .end();
    },
    pass(info) {
      const k = current?.passes?.length;
      if (!current || k === undefined || 4 + 2 * k > current.count) return undefined;
      current.passes?.push(info);
      return {
        querySet: current.querySet,
        beginningOfPassWriteIndex: 2 + 2 * k,
        endOfPassWriteIndex: 3 + 2 * k,
      };
    },
    end(encoder) {
      if (!current) return;
      const { querySet, resolve, readback } = current;
      const used = 2 + 2 * (current.passes?.length ?? 0);
      encoder
        .beginComputePass({
          label: "frame timing end",
          timestampWrites: { querySet, endOfPassWriteIndex: 1 },
        })
        .end();
      encoder.resolveQuerySet(querySet, 0, used, resolve, 0);
      encoder.copyBufferToBuffer(resolve, 0, readback, 0, 8 * used);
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
      const { readback, step, passes } = slot;
      const used = 2 + 2 * (passes?.length ?? 0);
      readback.mapAsync(GPUMapMode.READ, 0, 8 * used).then(
        () => {
          const stamps = [...new BigUint64Array(readback.getMappedRange(0, 8 * used))];
          readback.unmap();
          slot.busy = false;
          const [begin = 0n, end = 0n] = stamps;
          const ms = Number(end - begin) / 1e6;
          // Timestamps may reset or jump; a quantized short frame reads 0, which stays.
          if (end < begin || ms > sampleMs) return;
          const at = now();
          samples.push({ at, ms });
          prune(at);
          const profile: GpuFrameProfile = { step, ms };
          const stamped = stamps.filter((t) => t !== 0n);
          // A device that does not round has all low 16 bits zero once in 65536 timestamps.
          if (stamped.length > 0 && stamped.every((t) => (t & 0xffffn) === 0n)) {
            profile.quantized = true;
          }
          if (passes) {
            profile.passes = passes.flatMap((p, k) => {
              const from = stamps[2 + 2 * k] ?? 0n;
              const to = stamps[3 + 2 * k] ?? 0n;
              if (to < from) return [];
              return [{ ...p, startMs: Number(from - begin) / 1e6, ms: Number(to - from) / 1e6 }];
            });
          }
          profiles.keep(profile);
        },
        () => {
          slot.busy = false;
        },
      );
    },
  };

  return {
    frame(next) {
      step = next;
      return timing;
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
        stats.gpuUnavailable = supported ? "no_samples" : "unsupported";
      }
      return stats;
    },
  };
}
