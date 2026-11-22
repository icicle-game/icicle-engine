/** A 64-bit Sort Key as two u32 words; the lower key draws first. */
export interface SortKey {
  hi: number;
  lo: number;
}

const f32 = new Float32Array(1);
const bits = new Uint32Array(f32.buffer);

const clamp = (v: number, min: number, max: number): number =>
  Math.min(max, Math.max(min, Math.trunc(v) || 0));

/**
 * Packs, from high bits to low: the Sorting Layer index (8 bits), the order within the layer
 * (i16), the position's projection on the layer's Sort Axis (f32), and the order within the
 * Sort Group (8 bits). Out-of-range integers are clamped.
 */
export function sortKey(layer: number, order: number, projection: number, groupOrder = 0): SortKey {
  // -0 and NaN read as 0, so equal positions give equal keys.
  f32[0] = projection || 0;
  const b = bits[0] as number;
  // Flipping the sign bit, or every bit of a negative, makes the f32 order an unsigned order.
  const p = (b & 0x80000000 ? ~b : b | 0x80000000) >>> 0;
  return {
    hi:
      ((clamp(layer, 0, 255) << 24) |
        ((clamp(order, -0x8000, 0x7fff) + 0x8000) << 8) |
        (p >>> 24)) >>>
      0,
    lo: ((p << 8) | clamp(groupOrder, 0, 255)) >>> 0,
  };
}
