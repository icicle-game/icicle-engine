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
}

export interface GpuSession {
  readonly device: GPUDevice;
  readonly tier: CapabilityTier;
  /** Issues `drawCount` consecutive non-indexed indirect draws, each 16 bytes, starting at `offset`. */
  multiDrawIndirect(
    pass: GPURenderPassEncoder,
    indirectBuffer: GPUBuffer,
    offset: number,
    drawCount: number,
  ): void;
}

/** Creates a device from the Host's GPU entry, fixing its Capability Tier for the session's lifetime. */
export async function createGpuSession(
  gpu: GPU,
  options: GpuSessionOptions = {},
): Promise<GpuSession> {
  const adapter = await gpu.requestAdapter();
  if (!adapter) throw new Error("No WebGPU adapter is available");
  const has = (name: string): boolean => adapter.features.has(name);
  const supported: CapabilityTier = !has("indirect-first-instance")
    ? "T0"
    : multiDrawNames.some(has) && has(resourceTable)
      ? "T2"
      : "T1";
  const tier = options.tier ?? supported;
  if (tiers.indexOf(tier) > tiers.indexOf(supported)) {
    throw new Error(`The adapter supports at most ${supported}, so ${tier} cannot be forced`);
  }
  // A forced tier leaves the higher tiers' features off the device, so it behaves like real lower-tier hardware.
  const above = new Set(tiers.slice(tiers.indexOf(tier) + 1).flatMap((t) => tierFeatures[t]));
  const device = await adapter.requestDevice({
    requiredFeatures: [...adapter.features].filter((f) => !above.has(f)) as GPUFeatureName[],
  });
  return {
    device,
    tier,
    multiDrawIndirect(pass, indirectBuffer, offset, drawCount) {
      if (tier === "T2") {
        (pass as MultiDrawPass).multiDrawIndirect(indirectBuffer, offset, drawCount);
        return;
      }
      for (let i = 0; i < drawCount; i++) pass.drawIndirect(indirectBuffer, offset + i * 16);
    },
  };
}
