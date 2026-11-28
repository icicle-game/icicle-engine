import { describe, expect, test } from "vitest";
import { giPresets } from "./ddgi.ts";
import {
  deterministicRayRotation,
  octBorderSource,
  octDecode,
  octEncode,
  slotToGrid,
  toroidalSlot,
} from "./ddgi-binding.ts";

describe("DDGI octahedral and toroidal math", () => {
  test("octEncode and octDecode round-trip unit directions across all octants", () => {
    const dirs: readonly [number, number, number][] = [
      [1, 0, 0],
      [-1, 0, 0],
      [0, 1, 0],
      [0, -1, 0],
      [0, 0, 1],
      [0, 0, -1],
      [0.57735, 0.57735, 0.57735],
      [-0.57735, 0.57735, -0.57735],
      [0.3, -0.8, -0.519615],
    ];
    for (const [x, y, z] of dirs) {
      const len = Math.hypot(x, y, z);
      const [ux, uy, uz] = [x / len, y / len, z / len];
      const [eu, ev] = octEncode(ux, uy, uz);
      const [dx, dy, dz] = octDecode(eu, ev);
      expect(dx).toBeCloseTo(ux, 4);
      expect(dy).toBeCloseTo(uy, 4);
      expect(dz).toBeCloseTo(uz, 4);
    }
  });

  test("octBorderSource maps 4 corners to opposite inner corners and 4 edges to mirrored inner edges", () => {
    for (const size of [8, 16]) {
      const m = size - 1;
      const innerMax = size - 2;
      // 4 corners -> opposite inner corners
      expect(octBorderSource(0, 0, size)).toEqual([innerMax, innerMax]);
      expect(octBorderSource(m, 0, size)).toEqual([1, innerMax]);
      expect(octBorderSource(0, m, size)).toEqual([innerMax, 1]);
      expect(octBorderSource(m, m, size)).toEqual([1, 1]);
      // Top & bottom edges -> mirrored x on opposite inner row
      expect(octBorderSource(2, 0, size)).toEqual([m - 2, 1]);
      expect(octBorderSource(2, m, size)).toEqual([m - 2, innerMax]);
      // Left & right edges -> mirrored y on opposite inner col
      expect(octBorderSource(0, 3, size)).toEqual([1, m - 3]);
      expect(octBorderSource(m, 3, size)).toEqual([innerMax, m - 3]);
    }
  });

  test("toroidalSlot and slotToGrid round-trip across positive and negative scrolled origins", () => {
    const dims: [number, number, number] = [8, 4, 8];
    for (const origin of [
      [0, 0, 0],
      [3, -2, 5],
      [-17, -9, -11],
      [25, 13, -6],
    ] as const) {
      const minGrid: [number, number, number] = [
        origin[0] - dims[0] / 2,
        origin[1] - dims[1] / 2,
        origin[2] - dims[2] / 2,
      ];
      for (let z = 0; z < dims[2]; z++) {
        for (let y = 0; y < dims[1]; y++) {
          for (let x = 0; x < dims[0]; x++) {
            const gx = minGrid[0] + x;
            const gy = minGrid[1] + y;
            const gz = minGrid[2] + z;
            const slot = toroidalSlot(gx, gy, gz, dims);
            expect(slot[0]).toBeGreaterThanOrEqual(0);
            expect(slot[0]).toBeLessThan(dims[0]);
            expect(slot[1]).toBeGreaterThanOrEqual(0);
            expect(slot[1]).toBeLessThan(dims[1]);
            expect(slot[2]).toBeGreaterThanOrEqual(0);
            expect(slot[2]).toBeLessThan(dims[2]);
            expect(slotToGrid(slot, minGrid, dims)).toEqual([gx, gy, gz]);
          }
        }
      }
    }
  });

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
