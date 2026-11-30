// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.
import { encodeOctahedral } from "@icicle-engine/render";
import { rowFloat, rowIds } from "./row-ids.ts";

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
  const rows = Float32Array.from(positions, rowFloat);
  const { ids: weld, first } = rowIds(new Int32Array(rows.buffer), 3);

  const sums = new Float64Array(first.length * 3);
  const p = (v: number, k: number): number => positions[v * 3 + k]!;
  for (const indices of triangleLists) {
    for (let i = 0; i < indices.length; i += 3) {
      const a = indices[i]!;
      const b = indices[i + 1]!;
      const c = indices[i + 2]!;
      const e1x = p(b, 0) - p(a, 0);
      const e1y = p(b, 1) - p(a, 1);
      const e1z = p(b, 2) - p(a, 2);
      const e2x = p(c, 0) - p(a, 0);
      const e2y = p(c, 1) - p(a, 1);
      const e2z = p(c, 2) - p(a, 2);
      // The unnormalized cross product weighs each face by its area.
      const x = e1y * e2z - e1z * e2y;
      const y = e1z * e2x - e1x * e2z;
      const z = e1x * e2y - e1y * e2x;
      for (let k = i; k < i + 3; k++) {
        const w = weld[indices[k]!]! * 3;
        sums[w] = sums[w]! + x;
        sums[w + 1] = sums[w + 1]! + y;
        sums[w + 2] = sums[w + 2]! + z;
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
