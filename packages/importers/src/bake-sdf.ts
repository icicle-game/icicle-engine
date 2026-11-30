import type { Nullable, Optional } from "@icicle-engine/core";
import type { BakedMeshSdf } from "@icicle-engine/render";

export interface MeshSdfBakeOptions {
  /** Max-axis voxel resolution (`"auto"`: one voxel per 10 cm within 16..48, `0` disables SDF baking). */
  readonly resolution?: Optional<number | "auto">;
}

const AUTO_VOXEL = 0.1;
const AUTO_MIN_RESOLUTION = 16;
const AUTO_MAX_RESOLUTION = 48;
const MIN_RESOLUTION = 4;
const MAX_RESOLUTION = 64;
const OPEN_EDGE_THRESHOLD = 0.2;
/** Thinner than this fraction of its longest axis, a closed Mesh has no inside worth telling apart. */
const FLAT_RATIO = 1e-3;
/** Half the thickness a surface without an inside is given, at most. */
const MAX_SHELL = 0.05;

function clamp(v: number, lo: number, hi: number): number {
  return Math.max(lo, Math.min(hi, v));
}

function encodeUv8(v: number): number {
  if (!Number.isFinite(v)) return 0;
  const wrapped = v >= 0 && v <= 1 ? v : ((v % 1) + 1) % 1;
  return Math.round(clamp(wrapped, 0, 1) * 255) & 0xff;
}

function packVoxel(signedDist: number, maxDist: number, u: number, v: number): number {
  const norm = maxDist > 0 ? clamp(signedDist / maxDist, -1, 1) : 0;
  const s16 = Math.round(norm * 32767) & 0xffff;
  const u8 = encodeUv8(u);
  const v8 = encodeUv8(v);
  return (s16 | (u8 << 16) | (v8 << 24)) >>> 0;
}

interface TriData {
  readonly count: number;
  /** 9 floats per triangle: ax, ay, az, bx, by, bz, cx, cy, cz. */
  readonly verts: Float32Array;
  /** 6 floats per triangle: u0, v0, u1, v1, u2, v2. */
  readonly uvs: Float32Array;
  /** 3 floats per triangle: unit face normal. */
  readonly normals: Float32Array;
  /** 6 floats per triangle: min xyz, max xyz. */
  readonly aabb: Float32Array;
  /** 3 floats per triangle: centroid xyz. */
  readonly centroid: Float32Array;
  /** 3 welded vertex indices per triangle. */
  readonly weldIds: Uint32Array;
  /** 3 edge indices (ab, bc, ca) per triangle. */
  readonly edgeIds: Uint32Array;
}

interface BvhNode {
  readonly minX: number;
  readonly minY: number;
  readonly minZ: number;
  readonly maxX: number;
  readonly maxY: number;
  readonly maxZ: number;
  /** Leaf: >= 0 index into `order` and `count > 0`; internal: `left`/`right` node indices. */
  readonly left: number;
  readonly right: number;
  readonly start: number;
  readonly count: number;
}

function buildBvh(tri: TriData): { nodes: BvhNode[]; order: Uint32Array } {
  const order = new Uint32Array(tri.count);
  for (let i = 0; i < tri.count; i++) order[i] = i;
  const nodes: BvhNode[] = [];

  function build(start: number, count: number): number {
    let minX = Infinity;
    let minY = Infinity;
    let minZ = Infinity;
    let maxX = -Infinity;
    let maxY = -Infinity;
    let maxZ = -Infinity;
    let cMinX = Infinity;
    let cMinY = Infinity;
    let cMinZ = Infinity;
    let cMaxX = -Infinity;
    let cMaxY = -Infinity;
    let cMaxZ = -Infinity;
    for (let i = start; i < start + count; i++) {
      const t = order[i] as number;
      const b = t * 6;
      const c = t * 3;
      const tMinX = tri.aabb[b] as number;
      const tMinY = tri.aabb[b + 1] as number;
      const tMinZ = tri.aabb[b + 2] as number;
      const tMaxX = tri.aabb[b + 3] as number;
      const tMaxY = tri.aabb[b + 4] as number;
      const tMaxZ = tri.aabb[b + 5] as number;
      if (tMinX < minX) minX = tMinX;
      if (tMinY < minY) minY = tMinY;
      if (tMinZ < minZ) minZ = tMinZ;
      if (tMaxX > maxX) maxX = tMaxX;
      if (tMaxY > maxY) maxY = tMaxY;
      if (tMaxZ > maxZ) maxZ = tMaxZ;
      const cx = tri.centroid[c] as number;
      const cy = tri.centroid[c + 1] as number;
      const cz = tri.centroid[c + 2] as number;
      if (cx < cMinX) cMinX = cx;
      if (cy < cMinY) cMinY = cy;
      if (cz < cMinZ) cMinZ = cz;
      if (cx > cMaxX) cMaxX = cx;
      if (cy > cMaxY) cMaxY = cy;
      if (cz > cMaxZ) cMaxZ = cz;
    }

    const nodeIdx = nodes.length;
    if (count <= 4) {
      nodes.push({ minX, minY, minZ, maxX, maxY, maxZ, left: -1, right: -1, start, count });
      return nodeIdx;
    }

    const ex = cMaxX - cMinX;
    const ey = cMaxY - cMinY;
    const ez = cMaxZ - cMinZ;
    const axis = ex >= ey && ex >= ez ? 0 : ey >= ez ? 1 : 2;
    const mid =
      axis === 0
        ? 0.5 * (cMinX + cMaxX)
        : axis === 1
          ? 0.5 * (cMinY + cMaxY)
          : 0.5 * (cMinZ + cMaxZ);

    let i = start;
    let j = start + count - 1;
    while (i <= j) {
      const ci = tri.centroid[(order[i] as number) * 3 + axis] as number;
      if (ci < mid) {
        i++;
      } else {
        const tmp = order[i] as number;
        order[i] = order[j] as number;
        order[j] = tmp;
        j--;
      }
    }
    let leftCount = i - start;
    if (leftCount === 0 || leftCount === count) {
      // Deterministic tie-break by sorting on (centroid[axis], triangleIndex).
      const slice = Array.from(order.subarray(start, start + count));
      slice.sort((a, b) => {
        const d = (tri.centroid[a * 3 + axis] as number) - (tri.centroid[b * 3 + axis] as number);
        return d !== 0 ? d : a - b;
      });
      for (let k = 0; k < count; k++) order[start + k] = slice[k] as number;
      leftCount = count >>> 1;
    }

    nodes.push({ minX, minY, minZ, maxX, maxY, maxZ, left: -1, right: -1, start: 0, count: 0 });
    const left = build(start, leftCount);
    const right = build(start + leftCount, count - leftCount);
    nodes[nodeIdx] = { minX, minY, minZ, maxX, maxY, maxZ, left, right, start: 0, count: 0 };
    return nodeIdx;
  }

  build(0, tri.count);
  return { nodes, order };
}

function aabbPointDistSq(px: number, py: number, pz: number, node: BvhNode): number {
  const dx = px < node.minX ? node.minX - px : px > node.maxX ? px - node.maxX : 0;
  const dy = py < node.minY ? node.minY - py : py > node.maxY ? py - node.maxY : 0;
  const dz = pz < node.minZ ? node.minZ - pz : pz > node.maxZ ? pz - node.maxZ : 0;
  return dx * dx + dy * dy + dz * dz;
}

interface ClosestHit {
  distSq: number;
  qx: number;
  qy: number;
  qz: number;
  w0: number;
  w1: number;
  w2: number;
  triIndex: number;
  /** 0=face, 1=edge ab, 2=edge bc, 3=edge ca, 4=vert a, 5=vert b, 6=vert c. */
  feature: number;
}

/** Exact closest point on triangle (a, b, c) to p with Voronoi region classification. */
function closestPointOnTriangle(
  px: number,
  py: number,
  pz: number,
  verts: Float32Array,
  t: number,
  out: ClosestHit,
): void {
  const o = t * 9;
  const ax = verts[o] as number;
  const ay = verts[o + 1] as number;
  const az = verts[o + 2] as number;
  const bx = verts[o + 3] as number;
  const by = verts[o + 4] as number;
  const bz = verts[o + 5] as number;
  const cx = verts[o + 6] as number;
  const cy = verts[o + 7] as number;
  const cz = verts[o + 8] as number;

  const abx = bx - ax;
  const aby = by - ay;
  const abz = bz - az;
  const acx = cx - ax;
  const acy = cy - ay;
  const acz = cz - az;
  const apx = px - ax;
  const apy = py - ay;
  const apz = pz - az;

  const d1 = abx * apx + aby * apy + abz * apz;
  const d2 = acx * apx + acy * apy + acz * apz;
  let qx: number;
  let qy: number;
  let qz: number;
  let w0: number;
  let w1: number;
  let w2: number;
  let feature: number;

  if (d1 <= 0 && d2 <= 0) {
    qx = ax;
    qy = ay;
    qz = az;
    w0 = 1;
    w1 = 0;
    w2 = 0;
    feature = 4;
  } else {
    const bpx = px - bx;
    const bpy = py - by;
    const bpz = pz - bz;
    const d3 = abx * bpx + aby * bpy + abz * bpz;
    const d4 = acx * bpx + acy * bpy + acz * bpz;
    if (d3 >= 0 && d4 <= d3) {
      qx = bx;
      qy = by;
      qz = bz;
      w0 = 0;
      w1 = 1;
      w2 = 0;
      feature = 5;
    } else {
      const vc = d1 * d4 - d3 * d2;
      if (vc <= 0 && d1 >= 0 && d3 <= 0) {
        const v = d1 / (d1 - d3);
        qx = ax + v * abx;
        qy = ay + v * aby;
        qz = az + v * abz;
        w0 = 1 - v;
        w1 = v;
        w2 = 0;
        feature = 1;
      } else {
        const cpx = px - cx;
        const cpy = py - cy;
        const cpz = pz - cz;
        const d5 = abx * cpx + aby * cpy + abz * cpz;
        const d6 = acx * cpx + acy * cpy + acz * cpz;
        if (d6 >= 0 && d5 <= d6) {
          qx = cx;
          qy = cy;
          qz = cz;
          w0 = 0;
          w1 = 0;
          w2 = 1;
          feature = 6;
        } else {
          const vb = d5 * d2 - d1 * d6;
          if (vb <= 0 && d2 >= 0 && d6 <= 0) {
            const w = d2 / (d2 - d6);
            qx = ax + w * acx;
            qy = ay + w * acy;
            qz = az + w * acz;
            w0 = 1 - w;
            w1 = 0;
            w2 = w;
            feature = 3;
          } else {
            const va = d3 * d6 - d5 * d4;
            if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) {
              const w = (d4 - d3) / (d4 - d3 + (d5 - d6));
              qx = bx + w * (cx - bx);
              qy = by + w * (cy - by);
              qz = bz + w * (cz - bz);
              w0 = 0;
              w1 = 1 - w;
              w2 = w;
              feature = 2;
            } else {
              const denom = 1 / (va + vb + vc);
              const v = vb * denom;
              const w = vc * denom;
              qx = ax + abx * v + acx * w;
              qy = ay + aby * v + acy * w;
              qz = az + abz * v + acz * w;
              w0 = 1 - v - w;
              w1 = v;
              w2 = w;
              feature = 0;
            }
          }
        }
      }
    }
  }

  const dx = px - qx;
  const dy = py - qy;
  const dz = pz - qz;
  const distSq = dx * dx + dy * dy + dz * dz;
  if (distSq < out.distSq || (distSq === out.distSq && t < out.triIndex)) {
    out.distSq = distSq;
    out.qx = qx;
    out.qy = qy;
    out.qz = qz;
    out.w0 = w0;
    out.w1 = w1;
    out.w2 = w2;
    out.triIndex = t;
    out.feature = feature;
  }
}

/** Exact generalized winding number at p via signed solid angle sum / (4*pi). */
function windingNumber(px: number, py: number, pz: number, tri: TriData): number {
  let solidAngle = 0;
  const v = tri.verts;
  for (let t = 0; t < tri.count; t++) {
    const o = t * 9;
    const ax = (v[o] as number) - px;
    const ay = (v[o + 1] as number) - py;
    const az = (v[o + 2] as number) - pz;
    const bx = (v[o + 3] as number) - px;
    const by = (v[o + 4] as number) - py;
    const bz = (v[o + 5] as number) - pz;
    const cx = (v[o + 6] as number) - px;
    const cy = (v[o + 7] as number) - py;
    const cz = (v[o + 8] as number) - pz;

    const la = Math.hypot(ax, ay, az);
    const lb = Math.hypot(bx, by, bz);
    const lc = Math.hypot(cx, cy, cz);
    if (la < 1e-12 || lb < 1e-12 || lc < 1e-12) continue;

    const num = ax * (by * cz - bz * cy) - ay * (bx * cz - bz * cx) + az * (bx * cy - by * cx);
    const den =
      la * lb * lc +
      (ax * bx + ay * by + az * bz) * lc +
      (bx * cx + by * cy + bz * cz) * la +
      (cx * ax + cy * ay + cz * az) * lb;
    solidAngle += 2 * Math.atan2(num, den);
  }
  return solidAngle / (4 * Math.PI);
}

/**
 * Deterministically bakes a local-space 3D signed distance field for one Mesh Section.
 * Returns null when `resolution === 0` or the section has no non-degenerate triangles.
 */
export function bakeMeshSdf(
  positions: Float32Array,
  indices: Uint32Array,
  uvs?: Float32Array,
  options: MeshSdfBakeOptions = {},
): Nullable<BakedMeshSdf> {
  const resOpt = options.resolution ?? "auto";
  if (resOpt === 0 || indices.length < 3) return null;
  // Tight AABB over referenced vertices.
  let minX = Infinity;
  let minY = Infinity;
  let minZ = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  let maxZ = -Infinity;
  for (let i = 0; i < indices.length; i++) {
    const vi = (indices[i] as number) * 3;
    const x = positions[vi] as number;
    const y = positions[vi + 1] as number;
    const z = positions[vi + 2] as number;
    if (x < minX) minX = x;
    if (y < minY) minY = y;
    if (z < minZ) minZ = z;
    if (x > maxX) maxX = x;
    if (y > maxY) maxY = y;
    if (z > maxZ) maxZ = z;
  }
  if (!Number.isFinite(minX)) return null;

  const ex = maxX - minX;
  const ey = maxY - minY;
  const ez = maxZ - minZ;
  const maxExt = Math.max(ex, ey, ez, 1e-4);
  const minExt = Math.min(ex, ey, ez);
  const targetRes =
    resOpt === "auto"
      ? clamp(Math.round(maxExt / AUTO_VOXEL), AUTO_MIN_RESOLUTION, AUTO_MAX_RESOLUTION)
      : clamp(Math.round(resOpt), MIN_RESOLUTION, MAX_RESOLUTION);

  // Weld vertices by quantized position so split-normal closed meshes preserve topological edges.
  const weldScale = 1e5 / maxExt;
  const weldMap = new Map<string, number>();
  const weldVertex = (x: number, y: number, z: number): number => {
    const key = `${Math.round(x * weldScale)},${Math.round(y * weldScale)},${Math.round(z * weldScale)}`;
    let id = weldMap.get(key);
    if (id === undefined) {
      id = weldMap.size;
      weldMap.set(key, id);
    }
    return id;
  };

  const edgeMap = new Map<string, number>();
  const edgeCounts: number[] = [];
  const edgeNormals: number[] = [];
  const vertexNormals: number[] = [];

  const getEdge = (u: number, v: number): number => {
    const a = Math.min(u, v);
    const b = Math.max(u, v);
    const key = `${a}:${b}`;
    let id = edgeMap.get(key);
    if (id === undefined) {
      id = edgeCounts.length;
      edgeMap.set(key, id);
      edgeCounts.push(0);
      edgeNormals.push(0, 0, 0);
    }
    return id;
  };

  const rawTriCount = Math.floor(indices.length / 3);
  const verts = new Float32Array(rawTriCount * 9);
  const triUvs = new Float32Array(rawTriCount * 6);
  const normals = new Float32Array(rawTriCount * 3);
  const aabb = new Float32Array(rawTriCount * 6);
  const centroid = new Float32Array(rawTriCount * 3);
  const weldIds = new Uint32Array(rawTriCount * 3);
  const edgeIds = new Uint32Array(rawTriCount * 3);

  let triCount = 0;
  for (let t = 0; t < rawTriCount; t++) {
    const i0 = indices[t * 3] as number;
    const i1 = indices[t * 3 + 1] as number;
    const i2 = indices[t * 3 + 2] as number;
    const ax = positions[i0 * 3] as number;
    const ay = positions[i0 * 3 + 1] as number;
    const az = positions[i0 * 3 + 2] as number;
    const bx = positions[i1 * 3] as number;
    const by = positions[i1 * 3 + 1] as number;
    const bz = positions[i1 * 3 + 2] as number;
    const cx = positions[i2 * 3] as number;
    const cy = positions[i2 * 3 + 1] as number;
    const cz = positions[i2 * 3 + 2] as number;

    const abx = bx - ax;
    const aby = by - ay;
    const abz = bz - az;
    const acx = cx - ax;
    const acy = cy - ay;
    const acz = cz - az;
    const nx = aby * acz - abz * acy;
    const ny = abz * acx - abx * acz;
    const nz = abx * acy - aby * acx;
    const nLen = Math.hypot(nx, ny, nz);
    if (nLen < 1e-12) continue;
    const fnx = nx / nLen;
    const fny = ny / nLen;
    const fnz = nz / nLen;

    const k = triCount++;
    verts.set([ax, ay, az, bx, by, bz, cx, cy, cz], k * 9);
    if (uvs && i0 * 2 + 1 < uvs.length && i1 * 2 + 1 < uvs.length && i2 * 2 + 1 < uvs.length) {
      triUvs.set(
        [
          uvs[i0 * 2] as number,
          uvs[i0 * 2 + 1] as number,
          uvs[i1 * 2] as number,
          uvs[i1 * 2 + 1] as number,
          uvs[i2 * 2] as number,
          uvs[i2 * 2 + 1] as number,
        ],
        k * 6,
      );
    }
    normals.set([fnx, fny, fnz], k * 3);
    aabb.set(
      [
        Math.min(ax, bx, cx),
        Math.min(ay, by, cy),
        Math.min(az, bz, cz),
        Math.max(ax, bx, cx),
        Math.max(ay, by, cy),
        Math.max(az, bz, cz),
      ],
      k * 6,
    );
    centroid.set([(ax + bx + cx) / 3, (ay + by + cy) / 3, (az + bz + cz) / 3], k * 3);

    const w0 = weldVertex(ax, ay, az);
    const w1 = weldVertex(bx, by, bz);
    const w2 = weldVertex(cx, cy, cz);
    weldIds.set([w0, w1, w2], k * 3);
    while (vertexNormals.length < weldMap.size * 3) vertexNormals.push(0, 0, 0);

    // Corner angles for angle-weighted vertex pseudo-normals.
    const l01 = Math.hypot(abx, aby, abz);
    const l02 = Math.hypot(acx, acy, acz);
    const bcx = cx - bx;
    const bcy = cy - by;
    const bcz = cz - bz;
    const l12 = Math.hypot(bcx, bcy, bcz);
    const ang0 = Math.acos(clamp((abx * acx + aby * acy + abz * acz) / (l01 * l02), -1, 1));
    const ang1 = Math.acos(clamp((-abx * bcx - aby * bcy - abz * bcz) / (l01 * l12), -1, 1));
    const ang2 = Math.max(0, Math.PI - ang0 - ang1);

    vertexNormals[w0 * 3] = (vertexNormals[w0 * 3] as number) + fnx * ang0;
    vertexNormals[w0 * 3 + 1] = (vertexNormals[w0 * 3 + 1] as number) + fny * ang0;
    vertexNormals[w0 * 3 + 2] = (vertexNormals[w0 * 3 + 2] as number) + fnz * ang0;
    vertexNormals[w1 * 3] = (vertexNormals[w1 * 3] as number) + fnx * ang1;
    vertexNormals[w1 * 3 + 1] = (vertexNormals[w1 * 3 + 1] as number) + fny * ang1;
    vertexNormals[w1 * 3 + 2] = (vertexNormals[w1 * 3 + 2] as number) + fnz * ang1;
    vertexNormals[w2 * 3] = (vertexNormals[w2 * 3] as number) + fnx * ang2;
    vertexNormals[w2 * 3 + 1] = (vertexNormals[w2 * 3 + 1] as number) + fny * ang2;
    vertexNormals[w2 * 3 + 2] = (vertexNormals[w2 * 3 + 2] as number) + fnz * ang2;

    const e0 = getEdge(w0, w1);
    const e1 = getEdge(w1, w2);
    const e2 = getEdge(w2, w0);
    edgeIds.set([e0, e1, e2], k * 3);
    for (const e of [e0, e1, e2]) {
      edgeCounts[e] = (edgeCounts[e] as number) + 1;
      edgeNormals[e * 3] = (edgeNormals[e * 3] as number) + fnx;
      edgeNormals[e * 3 + 1] = (edgeNormals[e * 3 + 1] as number) + fny;
      edgeNormals[e * 3 + 2] = (edgeNormals[e * 3 + 2] as number) + fnz;
    }
  }

  if (triCount === 0) return null;

  let openEdges = 0;
  for (const c of edgeCounts) if (c === 1) openEdges++;
  const openEdgeRatio = edgeCounts.length > 0 ? openEdges / edgeCounts.length : 1;

  const baseVoxel = maxExt / targetRes;
  const singleSided = minExt < FLAT_RATIO * maxExt || openEdgeRatio > OPEN_EDGE_THRESHOLD;
  const minAxisRes = Math.min(8, targetRes);
  const dx = clamp(Math.round((ex / maxExt) * targetRes), minAxisRes, targetRes);
  const dy = clamp(Math.round((ey / maxExt) * targetRes), minAxisRes, targetRes);
  const dz = clamp(Math.round((ez / maxExt) * targetRes), minAxisRes, targetRes);

  const shellThickness = Math.min(0.5 * baseVoxel, MAX_SHELL);
  // Two voxels beyond each face, per axis, so a thin axis keeps voxels inside the Mesh.
  const margin = (extent: number, dim: number) =>
    Math.max((2 * extent) / Math.max(dim - 4, 1), singleSided ? 2 * shellThickness : 0, 1e-3);
  const [mx, my, mz] = [margin(ex, dx), margin(ey, dy), margin(ez, dz)];
  const pMin: [number, number, number] = [minX - mx, minY - my, minZ - mz];
  const pMax: [number, number, number] = [maxX + mx, maxY + my, maxZ + mz];
  const sx = pMax[0] - pMin[0];
  const sy = pMax[1] - pMin[1];
  const sz = pMax[2] - pMin[2];
  const maxDist = Math.hypot(sx, sy, sz);

  const triData: TriData = {
    count: triCount,
    verts,
    uvs: triUvs,
    normals,
    aabb,
    centroid,
    weldIds,
    edgeIds,
  };
  const { nodes, order } = buildBvh(triData);
  const stack = new Int32Array(64);
  const voxels = new Uint32Array(dx * dy * dz);
  const hit: ClosestHit = {
    distSq: Infinity,
    qx: 0,
    qy: 0,
    qz: 0,
    w0: 0,
    w1: 0,
    w2: 0,
    triIndex: 0,
    feature: 0,
  };

  for (let iz = 0; iz < dz; iz++) {
    const pz = pMin[2] + ((iz + 0.5) / dz) * sz;
    for (let iy = 0; iy < dy; iy++) {
      const py = pMin[1] + ((iy + 0.5) / dy) * sy;
      for (let ix = 0; ix < dx; ix++) {
        const px = pMin[0] + ((ix + 0.5) / dx) * sx;
        hit.distSq = Infinity;
        hit.triIndex = 0x7fffffff;

        let sp = 0;
        stack[sp++] = 0;
        while (sp > 0) {
          const node = nodes[stack[--sp] as number] as BvhNode;
          if (aabbPointDistSq(px, py, pz, node) > hit.distSq) continue;
          if (node.count > 0) {
            const end = node.start + node.count;
            for (let k = node.start; k < end; k++) {
              closestPointOnTriangle(px, py, pz, verts, order[k] as number, hit);
            }
          } else {
            const dL = aabbPointDistSq(px, py, pz, nodes[node.left] as BvhNode);
            const dR = aabbPointDistSq(px, py, pz, nodes[node.right] as BvhNode);
            if (dL < dR) {
              if (dR <= hit.distSq) stack[sp++] = node.right;
              if (dL <= hit.distSq) stack[sp++] = node.left;
            } else {
              if (dL <= hit.distSq) stack[sp++] = node.left;
              if (dR <= hit.distSq) stack[sp++] = node.right;
            }
          }
        }

        const dist = Math.sqrt(hit.distSq);
        let signedDist: number;
        if (singleSided) {
          signedDist = dist - shellThickness;
        } else {
          const t = hit.triIndex;
          let pnx: number;
          let pny: number;
          let pnz: number;
          if (hit.feature === 0) {
            pnx = normals[t * 3] as number;
            pny = normals[t * 3 + 1] as number;
            pnz = normals[t * 3 + 2] as number;
          } else if (hit.feature <= 3) {
            const e = edgeIds[t * 3 + (hit.feature - 1)] as number;
            pnx = edgeNormals[e * 3] as number;
            pny = edgeNormals[e * 3 + 1] as number;
            pnz = edgeNormals[e * 3 + 2] as number;
          } else {
            const w = weldIds[t * 3 + (hit.feature - 4)] as number;
            pnx = vertexNormals[w * 3] as number;
            pny = vertexNormals[w * 3 + 1] as number;
            pnz = vertexNormals[w * 3 + 2] as number;
          }
          const side = (px - hit.qx) * pnx + (py - hit.qy) * pny + (pz - hit.qz) * pnz;
          const pLen = Math.hypot(pnx, pny, pnz);
          if (triCount <= 512 && (openEdgeRatio > 0 || Math.abs(side) <= 1e-6 * dist * pLen)) {
            signedDist = windingNumber(px, py, pz, triData) > 0.5 ? -dist : dist;
          } else {
            signedDist = side < 0 ? -dist : dist;
          }
        }

        const uvBase = hit.triIndex * 6;
        const u =
          hit.w0 * (triUvs[uvBase] as number) +
          hit.w1 * (triUvs[uvBase + 2] as number) +
          hit.w2 * (triUvs[uvBase + 4] as number);
        const v =
          hit.w0 * (triUvs[uvBase + 1] as number) +
          hit.w1 * (triUvs[uvBase + 3] as number) +
          hit.w2 * (triUvs[uvBase + 5] as number);

        voxels[(iz * dy + iy) * dx + ix] = packVoxel(signedDist, maxDist, u, v);
      }
    }
  }

  return {
    min: pMin,
    max: pMax,
    dims: [dx, dy, dz],
    maxDist,
    flags: singleSided ? 1 : 0,
    voxels,
  };
}
