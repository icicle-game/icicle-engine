import type { Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";

/** Writes `words` to a storage buffer, replacing `buffer` with a bigger one when they no longer fit. */
export function uploadWords(
  session: GpuSession,
  label: string,
  buffer: Optional<GPUBuffer>,
  words: Uint32Array | Float32Array,
): GPUBuffer {
  let target = buffer;
  if (!target || target.size < words.byteLength) {
    target?.destroy();
    const most = session.device.limits.maxStorageBufferBindingSize;
    target = session.createBuffer({
      label,
      // Twice the need where the device allows, so a growing table reallocates only now and then.
      size: Math.max(16, words.byteLength, Math.min(2 * words.byteLength, most)),
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
    });
  }
  session.device.queue.writeBuffer(target, 0, words);
  return target;
}
