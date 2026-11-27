import { expect, test } from "vitest";
import { decodeOctahedral, encodeOctahedral } from "../index.ts";

test("octahedral encoding packs two snorm16 values, x in the low half, as unpack2x16snorm reads them", () => {
  expect(encodeOctahedral(1, 0, 0)).toBe(0x0000_7fff);
  expect(encodeOctahedral(0, 1, 0)).toBe(0x7fff_0000);
  expect(encodeOctahedral(-1, 0, 0)).toBe(0x0000_8001);
  expect(encodeOctahedral(0, 0, -1)).toBe(0x7fff_7fff);
});

test("octahedral decoding returns the encoded unit direction within 1e-4 radians", () => {
  const directions: [number, number, number][] = [];
  for (let i = 0; i < 500; i++) {
    // Fibonacci sphere: covers both hemispheres, including the folded lower one.
    const z = 1 - (2 * (i + 0.5)) / 500;
    const r = Math.sqrt(1 - z * z);
    const a = i * 2.399963229728653;
    directions.push([r * Math.cos(a), r * Math.sin(a), z]);
  }
  directions.push([0, 0, 1], [0, 0, -1], [1, 0, 0], [0, -1, 0], [-0.6, 0.8, 0]);

  for (const [x, y, z] of directions) {
    const packed = encodeOctahedral(x, y, z);
    // Neither axis quantizes to -32768, so no direction collides with the absent-normal sentinel.
    expect(packed).not.toBe(0x8000_8000);
    const [dx, dy, dz] = decodeOctahedral(packed);
    expect(Math.hypot(dx, dy, dz)).toBeCloseTo(1, 12);
    expect(Math.acos(Math.min(1, dx * x + dy * y + dz * z))).toBeLessThan(1e-4);
  }
});

test("octahedral encoding is invariant to positive direction scale", () => {
  expect(encodeOctahedral(3, -4, 5)).toBe(encodeOctahedral(0.3, -0.4, 0.5));
  expect(encodeOctahedral(-2, 1, -3)).toBe(encodeOctahedral(-20, 10, -30));
});
