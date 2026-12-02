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

test("an adapter without indirect-first-instance is T0", async () => {
  const session = await createGpuSession(fakeGpu(["shader-f16"]));
  expect(session.tier).toBe("T0");
});

test.each(["multi-draw-indirect", "chromium-experimental-multi-draw-indirect"])(
  "indirect-first-instance and %s make T2",
  async (multiDraw) => {
    const session = await createGpuSession(
      fakeGpu(["indirect-first-instance", multiDraw, "subgroups"]),
    );
    expect(session.tier).toBe("T2");
    expect([...session.device.features].sort()).toEqual(
      ["indirect-first-instance", multiDraw, "subgroups"].sort(),
    );
  },
);

test("indirect-first-instance without multi-draw is T1, and a resource table is an Optional Feature", async () => {
  const table = "chromium-experimental-sampling-resource-table";
  const session = await createGpuSession(fakeGpu(["indirect-first-instance", table]));
  expect(session.tier).toBe("T1");
  expect([...session.device.features].sort()).toEqual([table, "indirect-first-instance"].sort());
});

const t2 = ["indirect-first-instance", "multi-draw-indirect", "subgroups"];

test.each([
  ["T1", ["indirect-first-instance", "subgroups"]],
  ["T0", ["subgroups"]],
] as const)("forcing %s leaves the features above it off the device", async (tier, features) => {
  const session = await createGpuSession(fakeGpu(t2), { tier });
  expect(session.tier).toBe(tier);
  expect([...session.device.features].sort()).toEqual(features);
});

test("on T2 the multi-draw helper issues one multiDrawIndirect", async () => {
  const session = await createGpuSession(fakeGpu(t2));
  const calls: unknown[][] = [];
  const pass = {
    multiDrawIndirect: (...args: unknown[]) => calls.push(["multiDrawIndirect", ...args]),
    drawIndirect: (...args: unknown[]) => calls.push(["drawIndirect", ...args]),
  } as unknown as GPURenderPassEncoder;
  const indirect = {} as GPUBuffer;
  session.multiDrawIndirect(pass, indirect, 32, 3);
  expect(calls).toEqual([["multiDrawIndirect", indirect, 32, 3]]);
});

test("forcing a tier above what the adapter supports fails", async () => {
  await expect(
    createGpuSession(fakeGpu(["indirect-first-instance"]), { tier: "T2" }),
  ).rejects.toThrow("The adapter supports at most T1, so T2 cannot be forced");
});

/** A device the Host lends, recording what gets destroyed. */
function fakeDevice(features: string[]) {
  const destroyed: string[] = [];
  const device = {
    features: new Set(features),
    createTexture: ({ label }: GPUTextureDescriptor) => ({
      label,
      destroy: () => destroyed.push(label as string),
    }),
    destroy: () => destroyed.push("device"),
  } as unknown as GPUDevice;
  return { device, destroyed };
}

test("a session on a borrowed device takes its tier from the device's features", async () => {
  const { device } = fakeDevice(["indirect-first-instance", "subgroups"]);
  const session = await createGpuSession(device);
  expect(session.device).toBe(device);
  expect(session.tier).toBe("T1");
});

test("disposing a session on a borrowed device destroys what the session created but not the device", async () => {
  const { device, destroyed } = fakeDevice([]);
  const session = await createGpuSession(device);
  const texture: GPUTextureDescriptor = { size: [1, 1], format: "rgba8unorm", usage: 0 };
  session.createTexture({ label: "a", ...texture });
  session.createTexture({ label: "b", ...texture }).destroy();
  session.dispose();
  expect(destroyed).toEqual(["b", "a"]);
  expect(session.stats().textures).toBe(0);
});

test("disposing a session on its own device destroys the device", async () => {
  const session = await createGpuSession(fakeGpu(t2));
  let destroyed = false;
  Object.assign(session.device, {
    destroy: () => {
      destroyed = true;
    },
  });
  session.dispose();
  expect(destroyed).toBe(true);
});

test("a borrowed device's tier cannot be forced", async () => {
  const { device } = fakeDevice(t2);
  await expect(createGpuSession(device, { tier: "T1" })).rejects.toThrow(
    "A borrowed device's tier is the Host's to choose, so T1 cannot be forced",
  );
});
