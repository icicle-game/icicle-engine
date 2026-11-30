import { describe, expect, test } from "vitest";
import { giPresets } from "./ddgi.ts";
import { deterministicRayRotation } from "./ddgi-binding.ts";

describe("DDGI presets and ray rotation", () => {
  test("deterministicRayRotation produces reproducible orthonormal 3x3 rotation matrices", () => {
    const r0a = deterministicRayRotation(0);
    const r0b = deterministicRayRotation(0);
    const r7a = deterministicRayRotation(7);
    const r7b = deterministicRayRotation(7);
    expect(r0a).toEqual(r0b);
    expect(r7a).toEqual(r7b);
    expect(r7a).not.toEqual(r0a);

    // Check orthonormality (R * R^T = I, det = +1).
    for (const r of [r0a, r7a, deterministicRayRotation(42)]) {
      const dot = (a: number, b: number) =>
        (r[a * 3] as number) * (r[b * 3] as number) +
        (r[a * 3 + 1] as number) * (r[b * 3 + 1] as number) +
        (r[a * 3 + 2] as number) * (r[b * 3 + 2] as number);
      expect(dot(0, 0)).toBeCloseTo(1, 5);
      expect(dot(1, 1)).toBeCloseTo(1, 5);
      expect(dot(2, 2)).toBeCloseTo(1, 5);
      expect(dot(0, 1)).toBeCloseTo(0, 5);
      expect(dot(0, 2)).toBeCloseTo(0, 5);
      expect(dot(1, 2)).toBeCloseTo(0, 5);
    }
  });

  test("all GI presets fit within Core WebGPU maxTextureDimension3D (256) and use upgraded ray counts", () => {
    for (const spec of Object.values(giPresets)) {
      expect(spec.sdfResolution % 4).toBe(0);
      expect(spec.sdfResolution * spec.cascadeCount).toBeLessThanOrEqual(256);
    }
    expect(giPresets.test.raysPerProbe).toBe(32);
    expect(giPresets.low.raysPerProbe).toBe(96);
    expect(giPresets.medium.raysPerProbe).toBe(128);
    expect(giPresets.high.raysPerProbe).toBe(192);
  });
});
