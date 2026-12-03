import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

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

const nativeDir = join(dirname(fileURLToPath(import.meta.url)), "../native");
const addonPath = join(nativeDir, "build/icicle-webgpu.node");

/** Loads the WebGPU addon (wgpu-native behind dawn.node's bindings). Throws when it cannot load. */
export function loadWebGpu(): Addon {
  return createRequire(import.meta.url)(addonPath) as Addon;
}
