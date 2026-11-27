// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.
import type { Nullable } from "@icicle-engine/core";
import { type Bounds, MeshoptClusterizer } from "meshoptimizer/clusterizer";
import { MeshoptSimplifier, type SimplifierFlags } from "meshoptimizer/simplifier";
import type { MeshSource, MeshSourceSection } from "./bake-mesh.ts";

/** Words per Cluster in Stream 10 (`clusterLod`): lodSphere(4f), parentSphere(4f), lodError(f), parentError(f), packedMeta(u32), reserved(u32). */
export const CLUSTER_LOD_WORDS = 12;

export const CLUSTER_LOD_IS_LEAF = 0x100;
export const CLUSTER_LOD_IS_ROOT = 0x200;

export interface DagSection {
  readonly material: string;
  readonly firstCluster: number;
  readonly clusterCount: number;
  readonly leafClusterCount: number;
}

export interface ClusterDagResult {
  readonly sections: readonly DagSection[];
  /** Per Cluster: vertexOffset, triangleOffset (in bytes), vertexCount, triangleCount. */
  readonly clusters: Uint32Array;
  /** Per Cluster: bounding sphere center xyz and radius, normal cone axis xyz and cutoff. */
  readonly clusterBounds: Float32Array;
  /** Per Cluster (12 words = 48 B): lodSphere, parentSphere, lodError, parentError, packedMeta, reserved. */
  readonly clusterLod: Uint32Array;
  /** Cluster-local vertex slots, each an index into the Mesh's vertex streams. */
  readonly clusterVertices: Uint32Array;
  /** Three Cluster-local vertex slots per triangle. */
  readonly clusterTriangles: Uint8Array;
}

interface DagCluster {
  readonly vertices: Uint32Array;
  readonly triangles: Uint8Array;
  readonly cullSphere: readonly [number, number, number, number];
  readonly cone: readonly [number, number, number, number];
  lodSphere: [number, number, number, number];
  parentSphere: [number, number, number, number];
  lodError: number;
  parentError: number;
  readonly lodLevel: number;
  readonly isLeaf: boolean;
  isRoot: boolean;
  readonly groupId: number;
}

const MAX_CLUSTER_VERTICES = 128;
const MIN_CLUSTER_TRIANGLES = 64;
const MAX_CLUSTER_TRIANGLES = 128;
const CONE_WEIGHT = 0.25;
const SPLIT_FACTOR = 2.0;
const TARGET_GROUP_SIZE = 4;
const SIMPLIFY_RATIO = 0.5;
const STALL_RATIO = 0.85;
const MAX_LEVELS = 12;

const EMPTY_ATTRS = new Float32Array(0);
const EMPTY_WEIGHTS: number[] = [];
const SIMPLIFY_FLAGS: SimplifierFlags[] = ["Sparse", "ErrorAbsolute", "LockBorder", "Regularize"];

function expandBits10(v: number): number {
  let x = v & 0x3ff;
  x = (x | (x << 16)) & 0x030000ff;
  x = (x | (x << 8)) & 0x0300f00f;
  x = (x | (x << 4)) & 0x030c30c3;
  x = (x | (x << 2)) & 0x09249249;
  return x;
}

function morton30(nx: number, ny: number, nz: number): number {
  const qx = Math.min(1023, Math.max(0, Math.floor(nx * 1023)));
  const qy = Math.min(1023, Math.max(0, Math.floor(ny * 1023)));
  const qz = Math.min(1023, Math.max(0, Math.floor(nz * 1023)));
  return (expandBits10(qx) << 2) | (expandBits10(qy) << 1) | expandBits10(qz);
}

function sphereDist(a: readonly number[], b: readonly number[]): number {
  return Math.hypot(a[0]! - b[0]!, a[1]! - b[1]!, a[2]! - b[2]!);
}

/** Extracts global triangle indices of a cluster into `out`. */
function appendClusterIndices(cluster: DagCluster, out: number[]): void {
  const { vertices, triangles } = cluster;
  for (let i = 0; i < triangles.length; i++) {
    out.push(vertices[triangles[i]!]!);
  }
}

/**
 * Deterministic adjacency + Morton spatial partitioning into groups of ~`TARGET_GROUP_SIZE` clusters.
 */
function partitionClusters(
  frontier: readonly DagCluster[],
  posRemap: Uint32Array,
  vertexCount: number,
): number[][] {
  const n = frontier.length;
  if (n <= TARGET_GROUP_SIZE) return [Array.from({ length: n }, (_, i) => i)];

  // 1. Build undirected cluster adjacency weighted by shared canonical position edges.
  const stride = Math.max(vertexCount, 1);
  const edgeOwners = new Map<number, number[]>();
  for (let fi = 0; fi < n; fi++) {
    const { vertices, triangles } = frontier[fi]!;
    const seenEdges = new Set<number>();
    for (let t = 0; t < triangles.length; t += 3) {
      const p0 = posRemap[vertices[triangles[t]!]!]!;
      const p1 = posRemap[vertices[triangles[t + 1]!]!]!;
      const p2 = posRemap[vertices[triangles[t + 2]!]!]!;
      const pairs: readonly [number, number][] = [
        [p0, p1],
        [p1, p2],
        [p2, p0],
      ];
      for (const [a, b] of pairs) {
        if (a === b) continue;
        const key = a < b ? a * stride + b : b * stride + a;
        if (seenEdges.has(key)) continue;
        seenEdges.add(key);
        let owners = edgeOwners.get(key);
        if (!owners) {
          owners = [];
          edgeOwners.set(key, owners);
        }
        owners.push(fi);
      }
    }
  }

  const adj: Map<number, number>[] = Array.from({ length: n }, () => new Map<number, number>());
  for (const owners of edgeOwners.values()) {
    if (owners.length < 2) continue;
    for (let i = 0; i < owners.length; i++) {
      const u = owners[i]!;
      const adjU = adj[u]!;
      for (let j = i + 1; j < owners.length; j++) {
        const v = owners[j]!;
        adjU.set(v, (adjU.get(v) ?? 0) + 1);
        const adjV = adj[v]!;
        adjV.set(u, (adjV.get(u) ?? 0) + 1);
      }
    }
  }

  // 2. Deterministic Morton ordering of frontier centers.
  let minX = Infinity;
  let minY = Infinity;
  let minZ = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  let maxZ = -Infinity;
  for (const c of frontier) {
    const [x, y, z] = c.cullSphere;
    if (x < minX) minX = x;
    if (y < minY) minY = y;
    if (z < minZ) minZ = z;
    if (x > maxX) maxX = x;
    if (y > maxY) maxY = y;
    if (z > maxZ) maxZ = z;
  }
  const extX = Math.max(maxX - minX, 1e-6);
  const extY = Math.max(maxY - minY, 1e-6);
  const extZ = Math.max(maxZ - minZ, 1e-6);
  const aabbDiag = Math.max(Math.hypot(maxX - minX, maxY - minY, maxZ - minZ), 1e-6);

  const morton = new Uint32Array(n);
  for (let i = 0; i < n; i++) {
    const [x, y, z] = frontier[i]!.cullSphere;
    morton[i] = morton30((x - minX) / extX, (y - minY) / extY, (z - minZ) / extZ);
  }
  const order = Array.from({ length: n }, (_, i) => i).sort(
    (a, b) => morton[a]! - morton[b]! || a - b,
  );
  const rank = new Int32Array(n);
  for (let i = 0; i < n; i++) rank[order[i]!] = i;

  // 3. Greedy region growing starting from lowest unassigned degree (tie-break by Morton rank).
  const assigned = new Uint8Array(n);
  const remainingDeg = new Int32Array(n);
  for (let i = 0; i < n; i++) remainingDeg[i] = adj[i]!.size;

  const groups: number[][] = [];
  let remaining = n;
  while (remaining > 0) {
    let seed = -1;
    let bestDeg = Infinity;
    for (let oi = 0; oi < n; oi++) {
      const idx = order[oi]!;
      if (assigned[idx]) continue;
      const deg = remainingDeg[idx]!;
      if (deg < bestDeg) {
        bestDeg = deg;
        seed = idx;
        if (deg <= 1) break;
      }
    }
    const group = [seed];
    assigned[seed] = 1;
    remaining--;
    for (const nb of adj[seed]!.keys()) remainingDeg[nb]!--;

    let sumX = frontier[seed]!.cullSphere[0];
    let sumY = frontier[seed]!.cullSphere[1];
    let sumZ = frontier[seed]!.cullSphere[2];

    while (group.length < TARGET_GROUP_SIZE && remaining > 0) {
      const cx = sumX / group.length;
      const cy = sumY / group.length;
      const cz = sumZ / group.length;

      // Candidate set: unassigned neighbors of any cluster already in `group`.
      const candidateShared = new Map<number, number>();
      for (const u of group) {
        for (const [nb, w] of adj[u]!) {
          if (!assigned[nb]) {
            candidateShared.set(nb, (candidateShared.get(nb) ?? 0) + w);
          }
        }
      }

      let best = -1;
      if (candidateShared.size > 0) {
        let bestScore = -Infinity;
        for (const [cand, shared] of candidateShared) {
          const [px, py, pz] = frontier[cand]!.cullSphere;
          const score = 1000 * shared - Math.hypot(px - cx, py - cy, pz - cz) / aabbDiag;
          if (score > bestScore || (score === bestScore && cand < best)) {
            bestScore = score;
            best = cand;
          }
        }
      } else {
        // Disconnected island fallback: nearest unassigned cluster, tie-break by Morton rank.
        let bestDist = Infinity;
        for (let oi = 0; oi < n; oi++) {
          const cand = order[oi]!;
          if (assigned[cand]) continue;
          const [px, py, pz] = frontier[cand]!.cullSphere;
          const d = Math.hypot(px - cx, py - cy, pz - cz);
          if (d < bestDist || (d === bestDist && rank[cand]! < rank[best]!)) {
            bestDist = d;
            best = cand;
          }
        }
      }

      group.push(best);
      assigned[best] = 1;
      remaining--;
      for (const nb of adj[best]!.keys()) remainingDeg[nb]!--;
      sumX += frontier[best]!.cullSphere[0];
      sumY += frontier[best]!.cullSphere[1];
      sumZ += frontier[best]!.cullSphere[2];
    }
    groups.push(group);
  }

  // 4. Absorb singleton groups into their best neighboring group to prevent over-locked borders.
  if (groups.length > 1) {
    const merged: number[][] = [];
    const singletons: number[] = [];
    for (const g of groups) {
      if (g.length === 1) singletons.push(g[0]!);
      else merged.push(g);
    }
    if (merged.length > 0 && singletons.length > 0) {
      for (const s of singletons) {
        let bestG = 0;
        let bestShared = -1;
        let bestDist = Infinity;
        const sCenter = frontier[s]!.cullSphere;
        for (let gi = 0; gi < merged.length; gi++) {
          const g = merged[gi]!;
          let shared = 0;
          let gx = 0;
          let gy = 0;
          let gz = 0;
          for (const u of g) {
            shared += adj[s]!.get(u) ?? 0;
            const c = frontier[u]!.cullSphere;
            gx += c[0];
            gy += c[1];
            gz += c[2];
          }
          const d = Math.hypot(
            sCenter[0] - gx / g.length,
            sCenter[1] - gy / g.length,
            sCenter[2] - gz / g.length,
          );
          if (shared > bestShared || (shared === bestShared && d < bestDist)) {
            bestShared = shared;
            bestDist = d;
            bestG = gi;
          }
        }
        merged[bestG]!.push(s);
      }
      return merged;
    }
  }

  return groups;
}

function buildSectionClusters(
  indices: Uint32Array,
  positions: Float32Array,
  lodLevel: number,
  isLeaf: boolean,
  lodSphere: Nullable<[number, number, number, number]>,
  lodError: number,
  groupId: number,
): DagCluster[] {
  if (indices.length === 0) return [];
  const buffers = MeshoptClusterizer.buildMeshletsFlex(
    indices,
    positions,
    3,
    MAX_CLUSTER_VERTICES,
    MIN_CLUSTER_TRIANGLES,
    MAX_CLUSTER_TRIANGLES,
    CONE_WEIGHT,
    SPLIT_FACTOR,
  );
  const boundsList: Bounds[] = MeshoptClusterizer.computeMeshletBounds(buffers, positions, 3);
  const out: DagCluster[] = [];
  for (let i = 0; i < buffers.meshletCount; i++) {
    const vOff = buffers.meshlets[i * 4]!;
    const tOff = buffers.meshlets[i * 4 + 1]!;
    const vCount = buffers.meshlets[i * 4 + 2]!;
    const tCount = buffers.meshlets[i * 4 + 3]!;
    const b = boundsList[i]!;
    const cullSphere: [number, number, number, number] = [
      Math.fround(b.centerX),
      Math.fround(b.centerY),
      Math.fround(b.centerZ),
      Math.fround(b.radius),
    ];
    const sphere: [number, number, number, number] = lodSphere
      ? [lodSphere[0], lodSphere[1], lodSphere[2], lodSphere[3]]
      : [cullSphere[0], cullSphere[1], cullSphere[2], cullSphere[3]];
    out.push({
      vertices: buffers.vertices.slice(vOff, vOff + vCount),
      triangles: buffers.triangles.slice(tOff, tOff + tCount * 3),
      cullSphere,
      cone: [b.coneAxisX, b.coneAxisY, b.coneAxisZ, b.coneCutoff],
      lodSphere: sphere,
      parentSphere: [sphere[0], sphere[1], sphere[2], sphere[3]],
      lodError,
      parentError: -1,
      lodLevel,
      isLeaf,
      isRoot: true,
      groupId,
    });
  }
  return out;
}

/**
 * Merges children's `lodSphere`s into a single bounding sphere guaranteed to contain every child
 * `lodSphere` even after float32 rounding.
 */
function mergeLodSpheres(children: readonly DagCluster[]): [number, number, number, number] {
  const centers = new Float32Array(children.length * 3);
  const radii = new Float32Array(children.length);
  for (let i = 0; i < children.length; i++) {
    const s = children[i]!.lodSphere;
    centers[i * 3] = s[0];
    centers[i * 3 + 1] = s[1];
    centers[i * 3 + 2] = s[2];
    radii[i] = s[3];
  }
  const merged = MeshoptClusterizer.computeSphereBounds(centers, 3, radii, 1);
  const cx = Math.fround(merged.centerX);
  const cy = Math.fround(merged.centerY);
  const cz = Math.fround(merged.centerZ);
  let r = Math.fround(merged.radius);
  for (const child of children) {
    const needed = sphereDist(child.lodSphere, [cx, cy, cz]) + child.lodSphere[3];
    if (needed > r) r = Math.fround(needed * (1 + 1e-6) + 1e-6);
  }
  return [cx, cy, cz, r];
}

function buildSectionDag(
  section: MeshSourceSection,
  positions: Float32Array,
  posRemap: Uint32Array,
  crossSectionPos: Uint8Array,
  vertexCount: number,
): { readonly clusters: DagCluster[]; readonly leafClusterCount: number } {
  const leaves = buildSectionClusters(section.indices, positions, 0, true, null, 0, 0);
  const leafClusterCount = leaves.length;
  if (leafClusterCount <= 1) {
    return { clusters: leaves, leafClusterCount };
  }

  const allClusters: DagCluster[] = [...leaves];
  let frontier: DagCluster[] = leaves;
  const vertexLock = new Uint8Array(vertexCount);
  const posGroupCount = new Int32Array(vertexCount);
  let nextGroupId = 1;

  for (let level = 0; level < MAX_LEVELS && frontier.length > 1; level++) {
    const groups = partitionClusters(frontier, posRemap, vertexCount);

    // Count how many groups reference each canonical position id so inter-group borders stay locked.
    const touchedPos: number[] = [];
    for (const g of groups) {
      const seenInGroup = new Set<number>();
      for (const fi of g) {
        const { vertices } = frontier[fi]!;
        for (let i = 0; i < vertices.length; i++) {
          const pid = posRemap[vertices[i]!]!;
          if (seenInGroup.has(pid)) continue;
          seenInGroup.add(pid);
          if (posGroupCount[pid] === 0) touchedPos.push(pid);
          posGroupCount[pid]!++;
        }
      }
    }

    const nextFrontier: DagCluster[] = [];
    for (const g of groups) {
      const children = g.map((fi) => frontier[fi]!);
      const groupIndicesList: number[] = [];
      for (const child of children) appendClusterIndices(child, groupIndicesList);
      if (groupIndicesList.length === 0) continue;

      const groupIndices = new Uint32Array(groupIndicesList);
      const lockedVerts: number[] = [];
      for (let i = 0; i < groupIndices.length; i++) {
        const v = groupIndices[i]!;
        if (vertexLock[v]) continue;
        const pid = posRemap[v]!;
        if (posGroupCount[pid]! > 1 || crossSectionPos[pid] === 1) {
          vertexLock[v] = 1;
          lockedVerts.push(v);
        }
      }

      const targetIndices = Math.max(3, Math.floor((groupIndices.length / 3) * SIMPLIFY_RATIO) * 3);
      const [simplified, rawError] = MeshoptSimplifier.simplifyWithAttributes(
        groupIndices,
        positions,
        3,
        EMPTY_ATTRS,
        0,
        EMPTY_WEIGHTS,
        vertexLock,
        targetIndices,
        1e30,
        SIMPLIFY_FLAGS,
      );

      for (const v of lockedVerts) vertexLock[v] = 0;

      // Stall protection: keep children as DAG roots if simplification made insufficient progress.
      if (
        simplified.length === 0 ||
        simplified.length >= Math.floor(groupIndices.length * STALL_RATIO)
      ) {
        continue;
      }

      const groupSphere = mergeLodSpheres(children);
      let maxChildError = 0;
      for (const child of children) {
        if (child.lodError > maxChildError) maxChildError = child.lodError;
      }
      const simplifyError = Number.isFinite(rawError) && rawError > 0 ? rawError : 0;
      const groupError = Math.fround(Math.max(maxChildError + simplifyError, maxChildError));

      for (const child of children) {
        child.parentSphere = [groupSphere[0], groupSphere[1], groupSphere[2], groupSphere[3]];
        child.parentError = groupError;
        child.isRoot = false;
      }

      const groupId = nextGroupId++ & 0xffff;
      const parents = buildSectionClusters(
        simplified,
        positions,
        level + 1,
        false,
        groupSphere,
        groupError,
        groupId,
      );
      for (const p of parents) {
        allClusters.push(p);
        nextFrontier.push(p);
      }
    }

    for (const pid of touchedPos) posGroupCount[pid] = 0;
    frontier = nextFrontier;
  }

  return { clusters: allClusters, leafClusterCount };
}

/**
 * Deterministically builds a multi-level Cluster DAG per Section, storing LOD 0 leaves contiguously
 * at `[firstCluster, firstCluster + leafClusterCount)` followed by simplified parent levels.
 */
export async function buildClusterDag(source: MeshSource): Promise<ClusterDagResult> {
  const vertexCount = source.positions.length / 3;
  await Promise.all([MeshoptClusterizer.ready, MeshoptSimplifier.ready]);

  const posRemap =
    vertexCount > 0
      ? MeshoptSimplifier.generatePositionRemap(source.positions, 3)
      : new Uint32Array(0);

  // Mark canonical positions shared by more than one Section so multi-material seams stay locked.
  const crossSectionPos = new Uint8Array(vertexCount);
  if (source.sections.length > 1) {
    const firstSection = new Int32Array(vertexCount);
    for (let si = 0; si < source.sections.length; si++) {
      const indices = source.sections[si]!.indices;
      const mark = si + 1;
      for (let i = 0; i < indices.length; i++) {
        const pid = posRemap[indices[i]!]!;
        const prev = firstSection[pid]!;
        if (prev === 0) firstSection[pid] = mark;
        else if (prev !== mark) crossSectionPos[pid] = 1;
      }
    }
  }

  const built = source.sections.map((section) => ({
    material: section.material,
    ...buildSectionDag(section, source.positions, posRemap, crossSectionPos, vertexCount),
  }));

  let totalClusters = 0;
  let totalVertices = 0;
  let totalTriangles = 0;
  for (const part of built) {
    totalClusters += part.clusters.length;
    for (const c of part.clusters) {
      totalVertices += c.vertices.length;
      totalTriangles += c.triangles.length;
    }
  }

  const clusters = new Uint32Array(totalClusters * 4);
  const clusterBounds = new Float32Array(totalClusters * 8);
  const clusterLod = new Uint32Array(totalClusters * CLUSTER_LOD_WORDS);
  const clusterLodF32 = new Float32Array(clusterLod.buffer);
  const clusterVertices = new Uint32Array(totalVertices);
  const clusterTriangles = new Uint8Array(totalTriangles);
  const sections: DagSection[] = [];

  let cIdx = 0;
  let vOff = 0;
  let tOff = 0;
  for (const part of built) {
    sections.push({
      material: part.material,
      firstCluster: cIdx,
      clusterCount: part.clusters.length,
      leafClusterCount: part.leafClusterCount,
    });
    for (const c of part.clusters) {
      clusters[cIdx * 4] = vOff;
      clusters[cIdx * 4 + 1] = tOff;
      clusters[cIdx * 4 + 2] = c.vertices.length;
      clusters[cIdx * 4 + 3] = c.triangles.length / 3;

      clusterBounds.set(c.cullSphere, cIdx * 8);
      clusterBounds.set(c.cone, cIdx * 8 + 4);

      const lo = cIdx * CLUSTER_LOD_WORDS;
      clusterLodF32.set(c.lodSphere, lo);
      clusterLodF32.set(c.parentSphere, lo + 4);
      clusterLodF32[lo + 8] = c.lodError;
      clusterLodF32[lo + 9] = c.isRoot ? -1 : c.parentError;
      clusterLod[lo + 10] =
        (c.lodLevel & 0xff) |
        (c.isLeaf ? CLUSTER_LOD_IS_LEAF : 0) |
        (c.isRoot ? CLUSTER_LOD_IS_ROOT : 0) |
        ((c.groupId & 0xffff) << 16);
      clusterLod[lo + 11] = 0;

      clusterVertices.set(c.vertices, vOff);
      clusterTriangles.set(c.triangles, tOff);
      vOff += c.vertices.length;
      tOff += c.triangles.length;
      cIdx++;
    }
  }

  return {
    sections,
    clusters,
    clusterBounds,
    clusterLod,
    clusterVertices,
    clusterTriangles,
  };
}
