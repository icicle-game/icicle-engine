export type CapabilityTier = "T0" | "T1" | "T2";

// Dawn reports multi-draw without a prefix; Chrome still prefixes it.
const multiDrawNames = ["multi-draw-indirect", "chromium-experimental-multi-draw-indirect"];
const resourceTable = "chromium-experimental-sampling-resource-table";

export interface GpuSession {
  readonly device: GPUDevice;
  readonly tier: CapabilityTier;
}

/** Creates a device from the Host's GPU entry, fixing its Capability Tier for the session's lifetime. */
export async function createGpuSession(gpu: GPU): Promise<GpuSession> {
  const adapter = await gpu.requestAdapter();
  if (!adapter) throw new Error("No WebGPU adapter is available");
  const has = (name: string): boolean => adapter.features.has(name);
  const tier: CapabilityTier = !has("indirect-first-instance")
    ? "T0"
    : multiDrawNames.some(has) && has(resourceTable)
      ? "T2"
      : "T1";
  const device = await adapter.requestDevice({
    requiredFeatures: [...adapter.features] as GPUFeatureName[],
  });
  return { device, tier };
}
