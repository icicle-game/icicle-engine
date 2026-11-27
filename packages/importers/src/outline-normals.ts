// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.
import { encodeOctahedral } from "@icicle-engine/render";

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
