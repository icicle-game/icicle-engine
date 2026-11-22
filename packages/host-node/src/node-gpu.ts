import { createRequire } from "node:module";
import { IcicleError } from "@icicle-engine/core";

const require = createRequire(import.meta.url);

export interface NodeGpuOptions {
  /** `software` is lavapipe, so every machine rasterizes the same pixels; `hardware` lets Dawn pick the physical GPU. */
  adapter: "software" | "hardware";
}

// dawn.node crashes or deadlocks when the GC collects a Dawn instance while another one works, so
// each adapter's instance lives as long as the process.
const gpus: Partial<Record<NodeGpuOptions["adapter"], GPU>> = {};

/**
 * Returns the process's WebGPU `GPU` for the adapter, backed by Dawn, and defines the WebGPU globals
 * (`GPUBufferUsage`, ...) that browsers provide. Throws an `icicle.gpu` IcicleError when Dawn cannot
 * load.
 */
export function createNodeGpu({ adapter }: NodeGpuOptions): GPU {
  const existing = gpus[adapter];
  if (existing) return existing;
  // Loaded here rather than imported, so a missing Vulkan loader or a foreign platform is an error
  // of the run that needs a GPU instead of a crash of every importer.
  let webgpu: typeof import("webgpu");
  try {
    webgpu = require("webgpu");
  } catch (e) {
    throw new IcicleError("icicle.gpu", `Dawn failed to load: ${(e as Error).message}`);
  }
  // Host-agnostic GPU code reads these constants as globals, exactly as in a browser.
  Object.assign(globalThis, webgpu.globals);
  const gpu = webgpu.create(adapter === "software" ? ["adapter=llvmpipe"] : []);
  gpus[adapter] = gpu;
  return gpu;
}
