import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

/** A native window to present to, as the Desktop Host's addon reports it. */
export interface NativeWindow {
  kind: string;
  displayHandle?: string;
  windowHandle: string;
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
}

export interface NativeGpu extends GPU {
  createCanvasContext(window: NativeWindow): NativeCanvasContext;
}

interface Addon {
  create(flags: string[]): NativeGpu;
  globals: Record<string, unknown>;
}

const nativeDir = join(dirname(fileURLToPath(import.meta.url)), "../native");
const addonPath = process.env.ICICLE_WEBGPU_ADDON ?? join(nativeDir, "build/icicle-webgpu.node");

/** Loads the WebGPU addon (wgpu-native behind dawn.node's bindings). Throws when it cannot load. */
export function loadWebGpu(): Addon {
  return createRequire(import.meta.url)(addonPath) as Addon;
}
