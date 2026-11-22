import { expect, test } from "vitest";

const hardware = process.env.ICICLE_GPU === "hardware";

test(`navigator.gpu hands out ${hardware ? "a physical GPU" : "lavapipe"}`, async () => {
  const adapter = await navigator.gpu.requestAdapter();
  expect(adapter?.info.description.startsWith("llvmpipe")).toBe(!hardware);
});
