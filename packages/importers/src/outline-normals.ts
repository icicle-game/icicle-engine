// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.
const signNotZero = (v: number): number => (v >= 0 ? 1 : -1);
const snorm16 = (v: number): number => Math.round(Math.max(-1, Math.min(1, v)) * 32767) & 0xffff;

/**
 * Welds vertices by exact position and gives each the area-weighted average of the face normals
 * around that position, octahedral-encoded. Only IEEE-exact arithmetic, so every JS engine agrees.
 * Indices must be in range.
 */
export function bakeOutlineNormals(
  positions: Float32Array,
  triangleLists: readonly Uint32Array[],
): Uint32Array {
  const vertexCount = positions.length / 3;
  const welded = new Map<string, number>();
  const weld = new Uint32Array(vertexCount);
  for (let v = 0; v < vertexCount; v++) {
    // join prints -0 as "0", so 0 and -0 weld together.
    const key = positions.subarray(v * 3, v * 3 + 3).join(",");
    weld[v] = welded.get(key) ?? welded.set(key, welded.size).size - 1;
  }

  const sums = new Float64Array(welded.size * 3);
  const p = (v: number, k: number): number => positions[v * 3 + k]!;
  for (const indices of triangleLists) {
    for (let i = 0; i < indices.length; i += 3) {
      const a = indices[i]!;
      const b = indices[i + 1]!;
      const c = indices[i + 2]!;
      const e1 = [p(b, 0) - p(a, 0), p(b, 1) - p(a, 1), p(b, 2) - p(a, 2)] as const;
      const e2 = [p(c, 0) - p(a, 0), p(c, 1) - p(a, 1), p(c, 2) - p(a, 2)] as const;
      // The unnormalized cross product weighs each face by its area.
      const n = [
        e1[1] * e2[2] - e1[2] * e2[1],
        e1[2] * e2[0] - e1[0] * e2[2],
        e1[0] * e2[1] - e1[1] * e2[0],
      ] as const;
      for (const v of [a, b, c]) {
        const w = weld[v]! * 3;
        sums[w] = sums[w]! + n[0];
        sums[w + 1] = sums[w + 1]! + n[1];
        sums[w + 2] = sums[w + 2]! + n[2];
      }
    }
  }

  const out = new Uint32Array(vertexCount);
  for (let v = 0; v < vertexCount; v++) {
    const w = weld[v]! * 3;
    out[v] = encodeOctahedral(sums[w]!, sums[w + 1]!, sums[w + 2]!);
  }
  return out;
}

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
