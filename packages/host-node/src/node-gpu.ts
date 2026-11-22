import { create, globals } from "webgpu";

export interface NodeGpuOptions {
  /** `software` is lavapipe, so every machine rasterizes the same pixels; `hardware` lets Dawn pick the physical GPU. */
  adapter: "software" | "hardware";
}

/** Returns a WebGPU `GPU` backed by Dawn, and defines the WebGPU globals (`GPUBufferUsage`, ...) that browsers provide. */
export function createNodeGpu({ adapter }: NodeGpuOptions): GPU {
  // Host-agnostic GPU code reads these constants as globals, exactly as in a browser.
  Object.assign(globalThis, globals);
  return create(adapter === "software" ? ["adapter=llvmpipe"] : []);
}
