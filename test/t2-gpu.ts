import { createGpuSession } from "@icicle-engine/gpu";
import { createNodeGpu } from "@icicle-engine/host-node";
import type { TestContext } from "vitest";

/** The test adapter with Dawn's unsafe APIs on, which reaches T2 where it has multi-draw and a resource table. */
export const unsafeGpu: GPU = createNodeGpu({
  adapter: process.env.ICICLE_GPU === "hardware" ? "hardware" : "software",
  unsafeApis: true,
});

/** Skips the test, saying why, unless the unsafe test adapter reaches T2. */
export async function needT2(context: TestContext): Promise<void> {
  const probe = await createGpuSession(unsafeGpu);
  const top = probe.tier;
  probe.device.destroy();
  context.skip(top !== "T2", `the adapter reaches only ${top}, so T2 cannot run`);
}
