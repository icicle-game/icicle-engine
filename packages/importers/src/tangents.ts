// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.

export type GenerateTangents = (
  positions: Float32Array,
  normals: Float32Array,
  uvs: Float32Array,
) => Float32Array;

/** Positions past this can be further apart than a float tells, which MikkTSpace traps on. */
const farthest = 2 ** 126;

function finite(array: Float32Array, start: number, end: number): boolean {
  for (let i = start; i < end; i++) if (!Number.isFinite(array[i])) return false;
  return true;
}

/** Writes the unit tangent at right angles to a normal that is nearest to one of the axes. */
function writeAnyTangent(n: Float32Array, at: number, out: Float32Array, to: number): void {
  const [x, y, z] = [n[at]!, n[at + 1]!, n[at + 2]!];
  const squared = x * x + y * y + z * z;
  const [a, b, c] = [Math.abs(x), Math.abs(y), Math.abs(z)];
  const axis = a <= b && a <= c ? 0 : b <= c ? 1 : 2;
  const tangent = [0, 0, 0];
  if (squared > 0 && squared < Number.POSITIVE_INFINITY) {
    const along = n[at + axis]! / squared;
    for (let k = 0; k < 3; k++) tangent[k] = (k === axis ? 1 : 0) - n[at + k]! * along;
    const length = Math.sqrt(tangent.reduce((sum, v) => sum + v * v, 0));
    for (let k = 0; k < 3; k++) tangent[k]! /= length;
  } else {
    tangent[0] = 1;
  }
  out.set(tangent, to);
  out[to + 3] = 1;
}

/**
 * The MikkTSpace tangents of a triangle list's corners, whose positions are finite, with glTF's v
 * axis. A corner that has none, as its triangle has no area or its normal or uv is not finite, gets a
 * unit tangent at right angles to its normal. What MikkTSpace traps on is kept from it, so it never
 * fails.
 */
export function cornerTangents(
  generate: GenerateTangents,
  positions: Float32Array,
  normals: Float32Array,
  uvs: Float32Array,
): Float32Array {
  const corners = positions.length / 3;
  const triangles: number[] = [];
  let someArea = false;
  for (let t = 0; t < corners; t += 3) {
    if (!(finite(normals, t * 3, t * 3 + 9) && finite(uvs, t * 2, t * 2 + 6))) continue;
    triangles.push(t);
    const same = (a: number, b: number) =>
      [0, 1, 2].every((k) => positions[(t + a) * 3 + k] === positions[(t + b) * 3 + k]);
    someArea ||= !(same(0, 1) || same(1, 2) || same(2, 0));
  }
  const out = new Float32Array(corners * 4);
  if (someArea) {
    const whole = triangles.length * 3 === corners;
    const of = (array: Float32Array, size: number) => {
      if (whole) return array;
      const picked = new Float32Array(triangles.length * 3 * size);
      for (const [i, t] of triangles.entries())
        picked.set(array.subarray(t * size, (t + 3) * size), i * 3 * size);
      return picked;
    };
    const isFar = positions.some((v) => Math.abs(v) > farthest);
    // A quarter of the size, the tangents are the same.
    const near = isFar ? positions.map((v) => v / 4) : positions;
    const tangents = generate(of(near, 3), of(normals, 3), of(uvs, 2));
    if (whole) out.set(tangents);
    else {
      for (const [i, t] of triangles.entries())
        out.set(tangents.subarray(i * 12, i * 12 + 12), t * 4);
    }
  }
  for (let c = 0, at = 0; c < corners; c++, at += 4) {
    const [x, y, z] = [out[at]!, out[at + 1]!, out[at + 2]!];
    const unit = Math.abs(x * x + y * y + z * z - 1) < 1e-3;
    // MikkTSpace leaves a corner of no tangent the x axis; a tangent it made would be off it.
    const left = x === 1 && y === 0 && z === 0 && Math.abs(normals[c * 3]!) > 1e-6;
    if (!unit || left) writeAnyTangent(normals, c * 3, out, at);
    // MikkTSpace's v axis points up, glTF's down.
    else out[at + 3] = -out[at + 3]!;
  }
  return out;
}
