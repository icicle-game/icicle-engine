import { createGpuSession } from "@icicle-engine/gpu";
import type { TestContext } from "vitest";

/** Skips the test, saying why, unless the test adapter reaches T2. */
export async function needT2(context?: Partial<TestContext>): Promise<boolean> {
  const probe = await createGpuSession(navigator.gpu);
  const top = probe.tier;
  probe.device.destroy();
  if (top !== "T2") {
    context?.skip?.(true, `the adapter reaches only ${top}, so T2 cannot run`);
    return false;
  }
  return true;
}
