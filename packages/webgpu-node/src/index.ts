import { loadWebGpuSymbols } from "./ffi.ts";
import { createNativeGpu, webGpuGlobals } from "./webgpu-classes.ts";

export {
  type NativeArtifactFile,
  type WebGpuNativeArtifacts,
  webGpuNativeArtifacts,
} from "./ffi.ts";

/** A native window to present to, as the Desktop Host's addon reports it. */
export interface NativeWindow {
  kind: string;
  displayHandle?: string;
  windowHandle: string;
}

/** Raw Vulkan handles borrowed from a wgpu-native device for zero-copy native compute interop. */
export interface NativeVulkanHandles {
  readonly instance: string;
  readonly physicalDevice: string;
  readonly device: string;
  readonly queue: string;
  readonly queueFamilyIndex: number;
  readonly getInstanceProcAddr: string;
  readonly getDeviceProcAddr: string;
}

export interface NativeGpuDevice extends GPUDevice {
  getNativeVulkanHandles(): NativeVulkanHandles | null;
  /** Runs one non-blocking device poll across all pending async ops; returns whether any settled. */
  poll(): boolean;
}

export interface NativeGpuTexture extends GPUTexture {
  getNativeVulkanImage(): string;
}

export interface NativeGpuTextureView extends GPUTextureView {
  getNativeVulkanImageView(): string;
}

export interface NativeGpuCommandEncoder extends GPUCommandEncoder {
  transitionTextures(
    readTextures: readonly GPUTexture[],
    writeTextures: readonly GPUTexture[],
  ): undefined;
}

/** A canvas context on a native window; the caller presents each frame after submitting it. */
export interface NativeCanvasContext extends GPUCanvasContext {
  configure(
    configuration: GPUCanvasConfiguration & {
      width: number;
      height: number;
      presentMode?: "fifo" | "fifo-relaxed" | "immediate" | "mailbox";
    },
  ): undefined;
  present(): undefined;
  destroy(): undefined;
}

export interface NativeGpu extends GPU {
  createCanvasContext(window: NativeWindow): NativeCanvasContext;
}

interface Addon {
  create(flags: string[]): NativeGpu;
  globals: Record<string, unknown>;
}

/** Loads the native WebGPU FFI library (wgpu-native via bun:ffi). Throws when it cannot load. */
export function loadWebGpu(): Addon {
  const syms = loadWebGpuSymbols();
  return {
    create: (flags: string[]) => createNativeGpu(syms, flags),
    globals: webGpuGlobals,
  };
}
