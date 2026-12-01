// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.
import { rowFloat, rowIds } from "./row-ids.ts";

export type GenerateTangents = (
  positions: Float32Array,
  normals: Float32Array,
  uvs: Float32Array,
) => Float32Array;

interface Corners {
  readonly positions: Float32Array;
  readonly normals: Float32Array;
  readonly uvs: Float32Array;
}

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

/** Numbers the corners by position alone, or by normal and uv as well, as MikkTSpace tells vertices apart. */
function vertexIds({ positions, normals, uvs }: Corners, width: 3 | 8) {
  const corners = positions.length / 3;
  const rows = new Int32Array(corners * width);
  const floats = new Float32Array(rows.buffer);
  for (let c = 0, at = 0; c < corners; c++, at += width) {
    for (let k = 0; k < 3; k++) floats[at + k] = rowFloat(positions[c * 3 + k]!);
    if (width === 3) continue;
    for (let k = 0; k < 3; k++) floats[at + 3 + k] = rowFloat(normals[c * 3 + k]!);
    for (let k = 0; k < 2; k++) floats[at + 6 + k] = rowFloat(uvs[c * 2 + k]!);
  }
  return rowIds(rows, width);
}

/**
 * MikkTSpace takes 50 to 400 ns for the square of how many corners share a vertex. It may take this many,
 * and so many more per corner: those of one vertex of 4096 triangles, or of 32 at every vertex.
 */
const squares = 2 ** 24;
const squaresPerCorner = 32;
/** It tells two corners of one position apart in this fraction of the time. */
const comparison = 1 / 8;
/** It looks for a vertex of a triangle of fewer than three places at every corner, each in this fraction. */
const look = 1 / 20;

/** The sum of the squares of how many corners share a position, or more. */
function mostSquares(positions: Float32Array): number {
  const bits = new Int32Array(positions.buffer, positions.byteOffset, positions.length);
  let size = 16;
  while (size < positions.length / 3) size *= 2;
  const counts = new Uint32Array(size);
  let sum = 0;
  for (let at = 0; at < bits.length; at += 3) {
    let hash = 0;
    for (let k = 0; k < 3; k++) {
      const value = bits[at + k]!;
      // -0 is 0.
      hash = Math.imul(hash ^ (value === -0x80000000 ? 0 : value), 0x9e3779b1);
      hash ^= hash >>> 15;
    }
    sum += 2 * counts[hash & (size - 1)]!++ + 1;
  }
  return sum;
}

/** Whether MikkTSpace takes little more time than for other Meshes of as many corners, of which some are `collapsed`. */
function isQuick(corners: Corners, collapsed: number): boolean {
  const count = corners.positions.length / 3;
  const most = squares + squaresPerCorner * count;
  if (collapsed * count * look > most) return false;
  if (mostSquares(corners.positions) <= most) return true;
  const { ids, first } = vertexIds(corners, 8);
  const places = vertexIds(corners, 3);
  const cornersOf = new Uint32Array(first.length);
  for (const id of ids) cornersOf[id]!++;
  const verticesAt = new Uint32Array(places.first.length);
  for (const corner of first) verticesAt[places.ids[corner]!]!++;
  let sum = 0;
  for (let c = 0; c < ids.length; c++)
    sum += cornersOf[ids[c]!]! + verticesAt[places.ids[c]!]! * comparison;
  return sum <= most;
}

type Vector = Float64Array;
const vector = (): Vector => new Float64Array(3);
const dot = (a: Vector, b: Vector) => a[0]! * b[0]! + a[1]! * b[1]! + a[2]! * b[2]!;

/** Makes a vector a unit one at right angles to a normal; false when there is none. */
function flatten(v: Vector, normal: Vector): boolean {
  const squared = dot(normal, normal);
  const along = squared > 0 ? dot(v, normal) / squared : 0;
  for (let k = 0; k < 3; k++) v[k]! -= normal[k]! * along;
  const length = Math.sqrt(dot(v, v));
  for (let k = 0; k < 3; k++) v[k]! /= length;
  return length > 0;
}

/**
 * What MikkTSpace makes of triangles that are all connected around their vertices, in time that grows
 * with their count: the sum of their tangents by the angle of each, apart for mirrored uvs.
 */
function summedTangents(corners: Corners): Float32Array {
  const { positions, normals, uvs } = corners;
  const { ids, first } = vertexIds(corners, 8);
  // Each vertex's x, y and z of mirrored uvs and then of others.
  const sums = new Float64Array(first.length * 6);
  const count = positions.length / 3;
  /** Mirrored, not, or of no area. */
  const sides = new Uint8Array(count / 3);
  const [normal, face, tangent, ab, ac] = [vector(), vector(), vector(), vector(), vector()];
  const edge = (from: number, to: number, out: Vector) => {
    for (let k = 0; k < 3; k++) out[k] = positions[to * 3 + k]! - positions[from * 3 + k]!;
  };
  for (let t = 0; t < count; t += 3) {
    const [u, v] = [uvs[t * 2]!, uvs[t * 2 + 1]!];
    const [u1, v1] = [uvs[t * 2 + 2]! - u, uvs[t * 2 + 3]! - v];
    const [u2, v2] = [uvs[t * 2 + 4]! - u, uvs[t * 2 + 5]! - v];
    const area = u1 * v2 - v1 * u2;
    const side = area < 0 ? 0 : area > 0 ? 1 : 2;
    sides[t / 3] = side;
    if (side === 2) continue;
    edge(t, t + 1, ab);
    edge(t, t + 2, ac);
    for (let k = 0; k < 3; k++) face[k] = Math.sign(area) * (ab[k]! * v2 - ac[k]! * v1);
    for (let c = t; c < t + 3; c++) {
      for (let k = 0; k < 3; k++) normal[k] = normals[c * 3 + k]!;
      tangent.set(face);
      edge(c, t + ((c - t + 1) % 3), ab);
      edge(c, t + ((c - t + 2) % 3), ac);
      if (!(flatten(tangent, normal) && flatten(ab, normal) && flatten(ac, normal))) continue;
      const angle = Math.acos(Math.min(1, Math.max(-1, dot(ab, ac))));
      for (let k = 0; k < 3; k++) sums[ids[c]! * 6 + side * 3 + k]! += angle * tangent[k]!;
    }
  }
  const out = new Float32Array(count * 4);
  for (let c = 0; c < count; c++) {
    for (let k = 0; k < 3; k++) normal[k] = normals[c * 3 + k]!;
    const own = sides[Math.floor(c / 3)]!;
    for (const side of own === 2 ? [1, 0] : [own]) {
      for (let k = 0; k < 3; k++) tangent[k] = sums[ids[c]! * 6 + side * 3 + k]!;
      if (!flatten(tangent, normal)) continue;
      out.set(tangent, c * 4);
      out[c * 4 + 3] = side ? 1 : -1;
      break;
    }
  }
  return out;
}

/** The corners of the triangles that start at `starts`. */
function pick(corners: Corners, starts: readonly number[]): Corners {
  const of = (array: Float32Array, size: number) => {
    const picked = new Float32Array(starts.length * 3 * size);
    for (const [i, t] of starts.entries())
      picked.set(array.subarray(t * size, (t + 3) * size), i * 3 * size);
    return picked;
  };
  const { positions, normals, uvs } = corners;
  return { positions: of(positions, 3), normals: of(normals, 3), uvs: of(uvs, 2) };
}

/**
 * The MikkTSpace tangents of a triangle list's corners, whose positions are finite, with glTF's v
 * axis. A corner that has none, as its triangle has no area or its normal or uv is not finite, gets a
 * unit tangent at right angles to its normal. What MikkTSpace traps on, or takes the square of its
 * size for, is kept from it, so it never fails.
 */
export function cornerTangents(
  generate: GenerateTangents,
  positions: Float32Array,
  normals: Float32Array,
  uvs: Float32Array,
): Float32Array {
  const corners = positions.length / 3;
  const isFar = positions.some((v) => Math.abs(v) > farthest);
  // A quarter of the size, the tangents are the same.
  const near = isFar ? positions.map((v) => v / 4) : positions;
  const same = (a: number, b: number) =>
    near[a * 3] === near[b * 3] &&
    near[a * 3 + 1] === near[b * 3 + 1] &&
    near[a * 3 + 2] === near[b * 3 + 2];
  /** Where triangles of finite numbers start, and which of those have three places and which fewer. */
  const starts: number[] = [];
  const triangles: number[] = [];
  const collapsed: number[] = [];
  for (let t = 0; t < corners; t += 3) {
    if (!(finite(normals, t * 3, t * 3 + 9) && finite(uvs, t * 2, t * 2 + 6))) continue;
    starts.push(t);
    const isCollapsed = same(t, t + 1) || same(t + 1, t + 2) || same(t + 2, t);
    (isCollapsed ? collapsed : triangles).push(t);
  }
  const out = new Float32Array(corners * 4);
  if (triangles.length > 0) {
    const all = { positions: near, normals, uvs };
    let used = starts;
    let some = starts.length * 3 === corners ? all : pick(all, starts);
    let quick = isQuick(some, collapsed.length * 3);
    if (!quick && collapsed.length > 0) {
      used = triangles;
      some = pick(all, triangles);
      quick = isQuick(some, 0);
    }
    const tangents = quick
      ? generate(some.positions, some.normals, some.uvs)
      : summedTangents(some);
    const write = (from: number, to: number, count: number) =>
      out.set(tangents.subarray(from * 4, (from + count) * 4), to * 4);
    if (some === all) out.set(tangents);
    else for (const [i, t] of used.entries()) write(i * 3, t, 3);
    if (used === triangles) {
      // As MikkTSpace does: a corner of those left out has what the first one at the same vertex has.
      const { ids, first } = vertexIds(pick(all, [...triangles, ...collapsed]), 8);
      for (let c = triangles.length * 3; c < ids.length; c++) {
        const from = first[ids[c]!]!;
        const t = collapsed[Math.floor(c / 3) - triangles.length]!;
        if (from < triangles.length * 3) write(from, t + (c % 3), 1);
      }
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
