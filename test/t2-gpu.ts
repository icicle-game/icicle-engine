import { createGpuSession } from "@icicle-engine/gpu";
import type { TestContext } from "vitest";

/** Skips the test, saying why, unless the test adapter reaches T2. */
export async function needT2(context: TestContext): Promise<void> {
  const probe = await createGpuSession(navigator.gpu);
  const top = probe.tier;
  probe.device.destroy();
  context.skip(top !== "T2", `the adapter reaches only ${top}, so T2 cannot run`);
}
