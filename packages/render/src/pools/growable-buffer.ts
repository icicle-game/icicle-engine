import type { Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";

/** Records what brings the contents of `from` over to the bigger `to`. */
export type MoveContents = (encoder: GPUCommandEncoder, from: GPUBuffer, to: GPUBuffer) => void;

/** Keeps the contents where they are. */
export const keepContents: MoveContents = (encoder, from, to) =>
  encoder.copyBufferToBuffer(from, 0, to, 0, from.size);

/** A buffer that is made again when what it holds outgrows it; empty at first. */
export class GrowableBuffer {
  readonly #session: GpuSession;
  readonly #label: string;
  readonly #usage: GPUBufferUsageFlags;
  #buffer: Optional<GPUBuffer>;

  constructor(session: GpuSession, label: string, usage: GPUBufferUsageFlags) {
    this.#session = session;
    this.#label = label;
    this.#usage = usage;
  }

  /** Replaced whenever it grows; there is none before that. */
  get buffer(): GPUBuffer {
    return this.#buffer as GPUBuffer;
  }

  /** Bytes it holds. */
  get size(): number {
    return this.#buffer?.size ?? 0;
  }

  /** Grows to `bytes`, the contents moved by `move`, or lost without it; returns the new buffer. */
  grow(bytes: number, move?: MoveContents): GPUBuffer {
    const old = this.#buffer;
    const buffer = this.#session.createBuffer({
      label: this.#label,
      size: bytes,
      usage: this.#usage,
    });
    if (old && move) {
      const { device } = this.#session;
      const encoder = device.createCommandEncoder({ label: `${this.#label}.grow` });
      move(encoder, old, buffer);
      device.queue.submit([encoder.finish()]);
    }
    old?.destroy();
    this.#buffer = buffer;
    return buffer;
  }

  destroy(): void {
    this.#buffer?.destroy();
  }
}

/**
 * Why `name` may not have storage buffers of `sizes` bytes: one is past what the device allows, or
 * together they are past the Residency Budget. Undefined when it may.
 */
export function storageRefusal(
  { device: { limits } }: GpuSession,
  name: string,
  sizes: readonly number[],
  budget?: Optional<number>,
): Optional<string> {
  const most = Math.min(limits.maxStorageBufferBindingSize, limits.maxBufferSize);
  const biggest = Math.max(...sizes);
  if (biggest > most) {
    return `${name} needs ${biggest} bytes, more than the ${most} the device allows a storage buffer.`;
  }
  const total = sizes.reduce((a, b) => a + b, 0);
  if (budget !== undefined && total > budget) {
    return `${name} needs ${total} bytes, more than its Residency Budget of ${budget}.`;
  }
  return undefined;
}

/**
 * The capacities that hold `need`: those short of it doubled, or just what is needed when `refusal`
 * gives a reason against that. Undefined when nothing has to grow; throws a RangeError with the
 * reason when what is needed is refused too.
 */
export function grownCapacity<K extends string>(
  capacity: Readonly<Record<K, number>>,
  need: Readonly<Record<K, number>>,
  refusal: (capacity: Readonly<Record<K, number>>) => Optional<string>,
): Optional<Record<K, number>> {
  const short = (Object.keys(need) as K[]).filter((k) => need[k] > capacity[k]);
  if (short.length === 0) return undefined;
  const exact: Record<K, number> = { ...capacity };
  const doubled: Record<K, number> = { ...capacity };
  for (const k of short) {
    exact[k] = need[k];
    doubled[k] = Math.max(2 * capacity[k], need[k]);
  }
  if (refusal(doubled) === undefined) return doubled;
  const reason = refusal(exact);
  if (reason !== undefined) throw new RangeError(reason);
  return exact;
}
