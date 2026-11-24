import { createRequire } from "node:module";
import { IcicleError } from "@icicle-engine/core";

const require = createRequire(import.meta.url);

export interface NodeGpuOptions {
  /** `software` is lavapipe, so every machine rasterizes the same pixels; `hardware` lets Dawn pick the physical GPU. */
  adapter: "software" | "hardware";
  /**
   * Turns on Dawn's unsafe APIs, which offer experimental features such as multi-draw-indirect and
   * the sampling resource table, so an adapter that has them reaches T2.
   */
  unsafeApis?: boolean;
}

// dawn.node crashes or deadlocks when the GC collects a Dawn instance while another one works, so
// each instance lives as long as the process.
const gpus = new Map<string, GPU>();

/**
 * Returns the process's WebGPU `GPU` for the adapter, backed by Dawn, and defines the WebGPU globals
 * (`GPUBufferUsage`, ...) that browsers provide. Throws an `icicle.gpu` IcicleError when Dawn cannot
 * load.
 */
export function createNodeGpu({ adapter, unsafeApis = false }: NodeGpuOptions): GPU {
  const key = `${adapter}/${unsafeApis}`;
  const existing = gpus.get(key);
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
  const gpu = webgpu.create([
    // Pass timing needs whole-nanosecond timestamps; Dawn in Node runs no web content, so coarse timers protect nothing.
    "disable-dawn-features=timestamp_quantization",
    ...(adapter === "software" ? ["adapter=llvmpipe"] : []),
    ...(unsafeApis ? ["enable-dawn-features=allow_unsafe_apis"] : []),
  ]);
  gpus.set(key, gpu);
  return gpu;
}
