import { expect, test } from "vitest";
import { createGpuSession } from "./gpu-session.ts";

test("lavapipe and the default Dawn adapter are T1 and keep their other features as Optional Features", async () => {
  const session = await createGpuSession(navigator.gpu);
  expect(session.tier).toBe("T1");
  expect(session.device.features.has("indirect-first-instance")).toBe(true);
  expect(session.device.features.has("timestamp-query")).toBe(true);
  session.device.destroy();
});
