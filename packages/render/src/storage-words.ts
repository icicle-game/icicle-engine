import type { Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";

/** Writes `words` to a storage buffer, replacing `buffer` with a bigger one when they no longer fit. */
export function uploadWords(
  session: GpuSession,
  label: string,
  buffer: Optional<GPUBuffer>,
  words: Uint32Array,
): GPUBuffer {
  let target = buffer;
  if (!target || target.size < words.byteLength) {
    target?.destroy();
    target = session.createBuffer({
      label,
      // Twice the need, so a growing table reallocates only now and then.
      size: Math.max(16, 2 * words.byteLength),
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
    });
  }
  session.device.queue.writeBuffer(target, 0, words);
  return target;
}
