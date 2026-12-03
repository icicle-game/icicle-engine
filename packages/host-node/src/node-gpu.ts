import { IcicleError } from "@icicle-engine/core";
import {
  loadWebGpu,
  type NativeCanvasContext,
  type NativeGpu,
  type NativeGpuCommandEncoder,
  type NativeGpuDevice,
  type NativeGpuTexture,
  type NativeGpuTextureView,
  type NativeVulkanHandles,
} from "@icicle-engine/webgpu-node";

export interface NodeGpuOptions {
  /** `software` is lavapipe, so every machine rasterizes the same pixels; `hardware` picks the physical GPU. */
  adapter: "software" | "hardware";
}

// One instance per adapter for the process's lifetime, so every Node Host shares it.
const gpus = new Map<string, NativeGpu>();

/**
 * Returns the process's WebGPU `GPU` for the adapter, backed by wgpu-native on Vulkan, and defines
 * the WebGPU globals (`GPUBufferUsage`, ...) that browsers provide. Throws an `icicle.gpu`
 * IcicleError when the WebGPU addon cannot load.
 */
export function createNodeGpu({ adapter }: NodeGpuOptions): NativeGpu {
  const existing = gpus.get(adapter);
  if (existing) return existing;
  // Loaded here rather than imported, so a missing Vulkan loader or a foreign platform is an error
  // of the run that needs a GPU instead of a crash of every importer.
  let webgpu: ReturnType<typeof loadWebGpu>;
  try {
    webgpu = loadWebGpu();
  } catch (e) {
    throw new IcicleError("icicle.gpu", `The WebGPU addon failed to load: ${(e as Error).message}`);
  }
  // Host-agnostic GPU code reads these constants as globals, exactly as in a browser.
  Object.assign(globalThis, webgpu.globals);
  const gpu = webgpu.create(adapter === "software" ? ["fallback=1"] : []);
  gpus.set(adapter, gpu);
  return gpu;
}

export type {
  NativeCanvasContext,
  NativeGpu,
  NativeGpuCommandEncoder,
  NativeGpuDevice,
  NativeGpuTexture,
  NativeGpuTextureView,
  NativeVulkanHandles,
};
