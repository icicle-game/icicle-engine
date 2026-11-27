const signNotZero = (v: number): number => (v >= 0 ? 1 : -1);
const snorm16 = (v: number): number => Math.round(Math.max(-1, Math.min(1, v)) * 32767) & 0xffff;

/** Packs a nonzero direction as octahedral snorm16x2: x in the low 16 bits, y in the high. */
export function encodeOctahedral(x: number, y: number, z: number): number {
  const l1 = Math.abs(x) + Math.abs(y) + Math.abs(z);
  let u = x / l1;
  let v = y / l1;
  if (z < 0) [u, v] = [(1 - Math.abs(v)) * signNotZero(u), (1 - Math.abs(u)) * signNotZero(v)];
  return (snorm16(u) | (snorm16(v) << 16)) >>> 0;
}

/** Unpacks an octahedral snorm16x2 direction to a unit vector. */
export function decodeOctahedral(packed: number): [number, number, number] {
  let u = Math.max(-1, ((packed << 16) >> 16) / 32767);
  let v = Math.max(-1, (packed >> 16) / 32767);
  const z = 1 - Math.abs(u) - Math.abs(v);
  if (z < 0) [u, v] = [(1 - Math.abs(v)) * signNotZero(u), (1 - Math.abs(u)) * signNotZero(v)];
  const length = Math.hypot(u, v, z);
  return [u / length, v / length, z / length];
}
