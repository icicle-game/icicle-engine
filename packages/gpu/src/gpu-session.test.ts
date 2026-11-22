import { expect, test } from "vitest";
import { createGpuSession } from "./gpu-session.ts";

/** A GPU entry whose adapter offers `features` and whose device enables exactly the requested ones. */
function fakeGpu(features: string[]): GPU {
  const adapter = {
    features: new Set(features),
    requestDevice: async (descriptor?: GPUDeviceDescriptor) => ({
      features: new Set(descriptor?.requiredFeatures ?? []),
    }),
  };
  return { requestAdapter: async () => adapter } as unknown as GPU;
}

const table = "chromium-experimental-sampling-resource-table";

test("an adapter without indirect-first-instance is T0", async () => {
  const session = await createGpuSession(fakeGpu(["shader-f16"]));
  expect(session.tier).toBe("T0");
});

test.each([
  "multi-draw-indirect",
  "chromium-experimental-multi-draw-indirect",
])("indirect-first-instance, %s and a resource table make T2", async (multiDraw) => {
  const session = await createGpuSession(
    fakeGpu(["indirect-first-instance", multiDraw, table, "subgroups"]),
  );
  expect(session.tier).toBe("T2");
  expect([...session.device.features].sort()).toEqual(
    [table, "indirect-first-instance", multiDraw, "subgroups"].sort(),
  );
});

test("multi-draw without a resource table stays T1", async () => {
  const session = await createGpuSession(
    fakeGpu(["indirect-first-instance", "multi-draw-indirect"]),
  );
  expect(session.tier).toBe("T1");
});
