import type { Optional } from "@icicle-engine/types";
import { createPipelineCache, type PipelineCache } from "./pipeline-cache.ts";

export type CapabilityTier = "T0" | "T1" | "T2";

const tiers: readonly CapabilityTier[] = ["T0", "T1", "T2"];

// Dawn reports multi-draw without a prefix; Chrome still prefixes it.
const multiDrawNames = ["multi-draw-indirect", "chromium-experimental-multi-draw-indirect"];
const resourceTable = "chromium-experimental-sampling-resource-table";
// The features each tier adds; every other adapter feature is an Optional Feature.
const tierFeatures: Record<CapabilityTier, readonly string[]> = {
  T0: [],
  T1: ["indirect-first-instance"],
  T2: [...multiDrawNames, resourceTable],
};

// Multi-draw is not in the WebGPU spec yet, so its encoder method is missing from the types.
interface MultiDrawPass extends GPURenderPassEncoder {
  multiDrawIndirect(indirectBuffer: GPUBuffer, offset: number, maxDrawCount: number): void;
}

export interface GpuSessionOptions {
  /** Forces a lower tier than the adapter supports, so lower tiers' paths run on capable hardware. */
  readonly tier?: CapabilityTier;
  /** Which of the App's GPU Sessions this is; 1 by default. */
  readonly generation?: number;
  /** What `readBuffer` and `readTexture` fail with when the device is lost before they are done. */
  readonly lostError?: () => Error;
}

export interface ResourceStats {
  readonly buffers: number;
  readonly bufferBytes: number;
  readonly textures: number;
}

export interface GpuSession {
  readonly device: GPUDevice;
  readonly tier: CapabilityTier;
  /** 1 for the App's first GPU Session, one more for each that replaces a lost one. */
  readonly generation: number;
  /** Async pipeline creation shared by every Pass; dropped with the session. */
  readonly pipelines: PipelineCache;
  /** Creates a labeled buffer that `stats` counts until it is destroyed. */
  createBuffer(descriptor: GPUBufferDescriptor & { label: string }): GPUBuffer;
  /** Creates a labeled texture that `stats` counts until it is destroyed. */
  createTexture(descriptor: GPUTextureDescriptor & { label: string }): GPUTexture;
  /** The live buffers and textures this session created. */
  stats(): ResourceStats;
  /**
   * The bytes of `size` from `offset` in a buffer, all of it by default, once the GPU has done the
   * work submitted so far; a device lost meanwhile fails it with the session's `lostError`.
   */
  readBuffer(source: GPUBuffer, offset?: number, size?: number): Promise<ArrayBuffer>;
  /**
   * The texels of an uncompressed color texture's `[x, y, width, height]`, all of it by default,
   * top row first without padding between rows; as `readBuffer` otherwise.
   */
  readTexture(
    source: GPUTexture,
    region?: readonly [number, number, number, number],
  ): Promise<Uint8Array<ArrayBuffer>>;
  /** Destroys the device, or on a borrowed one only the buffers and textures this session created. */
  dispose(): void;
  /** Issues `drawCount` consecutive non-indexed indirect draws, each 16 bytes, starting at `offset`. */
  multiDrawIndirect(
    pass: GPURenderPassEncoder,
    indirectBuffer: GPUBuffer,
    offset: number,
    drawCount: number,
  ): void;
}

/** Bytes of one texel of an uncompressed color format; undefined for any other. */
function texelSize(format: GPUTextureFormat): Optional<number> {
  const [, channels, bits] = /^(r|rg|rgba|bgra)(8|16|32)[a-z]+(?:-srgb)?$/.exec(format) ?? [];
  return channels === undefined ? undefined : (channels.length * Number(bits)) / 8;
}

/**
 * Creates a device from the Host's GPU entry, fixing its Capability Tier for the session's lifetime,
 * or borrows the device the Host lends, whose features fix the tier and which the session never destroys.
 */
export async function createGpuSession(
  gpu: GPU | GPUDevice,
  options: GpuSessionOptions = {},
): Promise<GpuSession> {
  const borrowed = !("requestAdapter" in gpu);
  const adapter = borrowed ? undefined : await gpu.requestAdapter();
  if (!borrowed && !adapter) throw new Error("No WebGPU adapter is available");
  const features = (adapter ?? (gpu as GPUDevice)).features;
  const has = (name: string): boolean => features.has(name);
  const supported: CapabilityTier = !has("indirect-first-instance")
    ? "T0"
    : multiDrawNames.some(has) && has(resourceTable)
      ? "T2"
      : "T1";
  const tier = options.tier ?? supported;
  if (borrowed && tier !== supported) {
    throw new Error(
      `A borrowed device's tier is the Host's to choose, so ${tier} cannot be forced`,
    );
  }
  if (tiers.indexOf(tier) > tiers.indexOf(supported)) {
    throw new Error(`The adapter supports at most ${supported}, so ${tier} cannot be forced`);
  }
  // A forced tier leaves the higher tiers' features off the device, so it behaves like real lower-tier hardware.
  const above = new Set(tiers.slice(tiers.indexOf(tier) + 1).flatMap((t) => tierFeatures[t]));
  const device = adapter
    ? await adapter.requestDevice({
        requiredFeatures: [...features].filter((f) => !above.has(f)) as GPUFeatureName[],
      })
    : (gpu as GPUDevice);
  const buffers = new Set<GPUBuffer>();
  const textures = new Set<GPUTexture>();
  function track<T extends GPUBuffer | GPUTexture>(resource: T, live: Set<T>): T {
    live.add(resource);
    const destroy = resource.destroy.bind(resource);
    resource.destroy = () => {
      live.delete(resource);
      destroy();
    };
    return resource;
  }
  /** The bytes `copy` puts into a buffer of `size`. */
  async function readBack(
    label: string,
    size: number,
    copy: (encoder: GPUCommandEncoder, into: GPUBuffer) => void,
  ): Promise<ArrayBuffer> {
    const staging = track(
      device.createBuffer({
        label: `${label} readback`,
        size,
        usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
      }),
      buffers,
    );
    try {
      const encoder = device.createCommandEncoder({ label: staging.label });
      copy(encoder, staging);
      device.queue.submit([encoder.finish()]);
      await staging.mapAsync(GPUMapMode.READ);
      return staging.getMappedRange().slice(0);
    } catch (e) {
      // The buffer is nobody else's, so only losing the device, or disposing the session, aborts its map.
      if ((e as Error).name === "AbortError" && options.lostError) throw options.lostError();
      throw e;
    } finally {
      staging.destroy();
    }
  }
  return {
    device,
    tier,
    generation: options.generation ?? 1,
    pipelines: createPipelineCache(device),
    createBuffer: (descriptor) => track(device.createBuffer(descriptor), buffers),
    createTexture: (descriptor) => track(device.createTexture(descriptor), textures),
    stats: () => ({
      buffers: buffers.size,
      bufferBytes: [...buffers].reduce((sum, b) => sum + b.size, 0),
      textures: textures.size,
    }),
    readBuffer: (source, offset = 0, size = source.size - offset) =>
      readBack(source.label, size, (encoder, into) =>
        encoder.copyBufferToBuffer(source, offset, into, 0, size),
      ),
    async readTexture(source, [x, y, width, height] = [0, 0, source.width, source.height]) {
      const texel = texelSize(source.format);
      if (texel === undefined) {
        throw new Error(
          `Texture "${source.label}" cannot be read back: no texel size is known for format ${source.format}.`,
        );
      }
      const row = width * texel;
      const bytesPerRow = Math.ceil(row / 256) * 256;
      const padded = new Uint8Array(
        await readBack(source.label, bytesPerRow * height, (encoder, buffer) =>
          encoder.copyTextureToBuffer(
            { texture: source, origin: [x, y] },
            { buffer, bytesPerRow },
            [width, height],
          ),
        ),
      );
      const texels = new Uint8Array(row * height);
      for (let i = 0; i < height; i++) {
        texels.set(padded.subarray(i * bytesPerRow, i * bytesPerRow + row), i * row);
      }
      return texels;
    },
    dispose() {
      if (!borrowed) return device.destroy();
      for (const resource of [...buffers, ...textures]) resource.destroy();
    },
    multiDrawIndirect(pass, indirectBuffer, offset, drawCount) {
      if (tier === "T2") {
        (pass as MultiDrawPass).multiDrawIndirect(indirectBuffer, offset, drawCount);
        return;
      }
      for (let i = 0; i < drawCount; i++) pass.drawIndirect(indirectBuffer, offset + i * 16);
    },
  };
}
