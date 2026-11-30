// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.
import type { Nullable, Optional } from "@icicle-engine/core";
import { type Bounds, MeshoptClusterizer } from "meshoptimizer/clusterizer";
import { MeshoptSimplifier, type SimplifierFlags } from "meshoptimizer/simplifier";
import type { MeshSource, MeshSourceSection } from "./bake-mesh.ts";
import { rowIds } from "./row-ids.ts";

/** Words per Cluster in Stream 10 (`clusterLod`): lodSphere(4f), parentSphere(4f), lodError(f), parentError(f), packedMeta(u32), packedPages(u32). */
export const CLUSTER_LOD_WORDS = 12;

const CLUSTER_LOD_IS_LEAF = 0x100;
const CLUSTER_LOD_IS_ROOT = 0x200;
/** Sentinel child page index for leaf Clusters that have no finer children. */
export const PAGE_CHILD_NONE = 0xffff;
const DEFAULT_PAGE_CLUSTER_TARGET = 32;
const DEFAULT_ROOT_PAGE_CLUSTER_LIMIT = 32;

export interface ClusterDagOptions {
  /** Partitions the Cluster DAG into coarse-to-fine streaming pages when total Clusters exceed `rootPageClusterLimit`. */
  readonly streaming?: Optional<boolean>;
  /** Target Cluster count per non-root streaming page; 32 by default. */
  readonly pageClusterTarget?: Optional<number>;
  /** Meshes with total Clusters <= this limit stay single-page non-streamed; 32 by default. */
  readonly rootPageClusterLimit?: Optional<number>;
}

export interface DagSection {
  readonly material: string;
  readonly firstCluster: number;
  readonly clusterCount: number;
  readonly leafClusterCount: number;
}

/** One coarse-to-fine streaming geometry page produced by `buildClusterDag`. */
export interface ClusterDagPage {
  /** Section index (0 for the shared root page 0). */
  readonly section: number;
  /** First mesh-local Cluster index of this page (contiguous for every page >= 1). */
  readonly clusterOffset: number;
  readonly clusterCount: number;
  /** Sorted unique parent page indices, every q < this page index. */
  readonly deps: readonly number[];
  /** Original Mesh vertex indices referenced by this page, in deterministic compacted order. */
  readonly sourceVertices: Uint32Array;
  /** Page-local Cluster vertex slots, each indexing into `0..sourceVertices.length - 1`. */
  readonly clusterVertices: Uint32Array;
  /** Page-local Cluster triangle byte indices. */
  readonly clusterTriangles: Uint8Array;
  /** Per Cluster in this page: vertexOffset, triangleOffset (bytes), vertexCount, triangleCount. */
  readonly clusterOffsets: Uint32Array;
}

export interface ClusterDagResult {
  readonly sections: readonly DagSection[];
  /** Per Cluster: vertexOffset, triangleOffset (in bytes), vertexCount, triangleCount. */
  readonly clusters: Uint32Array;
  /** Per Cluster: bounding sphere center xyz and radius, normal cone axis xyz and cutoff. */
  readonly clusterBounds: Float32Array;
  /** Per Cluster (12 words = 48 B): lodSphere, parentSphere, lodError, parentError, packedMeta, packedPages. */
  readonly clusterLod: Uint32Array;
  /** Cluster-local vertex slots (all Clusters when non-streamed; Page 0 only when streamed). */
  readonly clusterVertices: Uint32Array;
  /** Three Cluster-local vertex slots per triangle (all Clusters when non-streamed; Page 0 only when streamed). */
  readonly clusterTriangles: Uint8Array;
  /** Streaming pages (Page 0 root + Pages 1..N-1 on-demand) when partitioned for streaming. */
  readonly pages?: Optional<readonly ClusterDagPage[]>;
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
  /** Unwrapped simplification group id that created this parent Cluster (0 for leaves). */
  readonly createdGroupId: number;
  /** Unwrapped simplification group id of this Cluster's parents (0 for roots). */
  parentGroupId: number;
  localPageId: number;
  childPageId: number;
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
const SIMPLIFY_FLAGS: SimplifierFlags[] = ["ErrorAbsolute", "LockBorder", "Regularize"];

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

/** One Mesh's vertices while its Cluster DAG is built. */
interface DagVertices {
  readonly positions: Float32Array;
  /** Per vertex: the vertex its position goes by. */
  readonly posRemap: Uint32Array;
  /** Per position: 1 where more than one Section has it. */
  readonly crossSectionPos: Uint8Array;
  /** Per position: how many of a level's groups have it; all 0 between levels. */
  readonly posGroupCount: Int32Array;
  /** Groups counted so far, over every level and Section. */
  groupsCounted: number;
  /** Per position: `groupsCounted` when a group last had it. */
  readonly posLastGroup: Int32Array;
  /** Per vertex: its number in the list being compacted, plus 1; all 0 between lists. */
  readonly localOf: Uint32Array;
}

/**
 * A triangle list over only the vertices it uses, numbered in order of first use, and the Mesh
 * vertex of each: meshoptimizer copies every vertex it is given.
 */
function compactTriangles(
  meshIndices: Uint32Array,
  { positions: meshPositions, localOf }: DagVertices,
): {
  readonly indices: Uint32Array;
  readonly positions: Float32Array;
  readonly vertices: Uint32Array;
} {
  const indices = new Uint32Array(meshIndices.length);
  const used = new Uint32Array(meshIndices.length);
  let count = 0;
  for (let i = 0; i < meshIndices.length; i++) {
    const v = meshIndices[i]!;
    if (localOf[v] === 0) {
      used[count++] = v;
      localOf[v] = count;
    }
    indices[i] = localOf[v]! - 1;
  }
  const positions = new Float32Array(count * 3);
  for (let i = 0; i < count; i++) {
    const v = used[i]!;
    localOf[v] = 0;
    for (let k = 0; k < 3; k++) positions[i * 3 + k] = meshPositions[v * 3 + k]!;
  }
  return { indices, positions, vertices: used.subarray(0, count) };
}

/**
 * Deterministic adjacency + Morton spatial partitioning into groups of ~`TARGET_GROUP_SIZE` clusters.
 */
function partitionClusters(frontier: readonly DagCluster[], posRemap: Uint32Array): number[][] {
  const n = frontier.length;
  if (n <= TARGET_GROUP_SIZE) return [Array.from({ length: n }, (_, i) => i)];

  // 1. Build undirected cluster adjacency weighted by shared canonical position edges.
  const corners = frontier.reduce((sum, c) => sum + c.triangles.length, 0);
  const edges = new Int32Array(corners * 2);
  const owners = new Uint32Array(corners);
  let edgeCount = 0;
  for (let fi = 0; fi < n; fi++) {
    const { vertices, triangles } = frontier[fi]!;
    for (let i = 0; i < triangles.length; i++) {
      const a = posRemap[vertices[triangles[i]!]!]!;
      const b = posRemap[vertices[triangles[i % 3 === 2 ? i - 2 : i + 1]!]!]!;
      if (a === b) continue;
      edges[edgeCount * 2] = Math.min(a, b);
      edges[edgeCount * 2 + 1] = Math.max(a, b);
      owners[edgeCount++] = fi;
    }
  }
  const { ids, first } = rowIds(edges.subarray(0, edgeCount * 2), 2);
  const adj: Map<number, number>[] = Array.from({ length: n }, () => new Map<number, number>());
  // Per distinct edge the last of its owners so far, per owner the one before it.
  const last = new Int32Array(first.length).fill(-1);
  const before = new Int32Array(edgeCount);
  for (let e = 0; e < edgeCount; e++) {
    const v = owners[e]!;
    const tail = last[ids[e]!]!;
    if (tail >= 0 && owners[tail] === v) continue;
    const adjV = adj[v]!;
    for (let o = tail; o >= 0; o = before[o]!) {
      const u = owners[o]!;
      const shared = (adjV.get(u) ?? 0) + 1;
      adjV.set(u, shared);
      adj[u]!.set(v, shared);
    }
    before[e] = tail;
    last[ids[e]!] = e;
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
  meshIndices: Uint32Array,
  mesh: DagVertices,
  lodLevel: number,
  isLeaf: boolean,
  lodSphere: Nullable<[number, number, number, number]>,
  lodError: number,
  rawGroupId: number,
): DagCluster[] {
  if (meshIndices.length === 0) return [];
  const { indices, positions, vertices } = compactTriangles(meshIndices, mesh);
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
      vertices: buffers.vertices.subarray(vOff, vOff + vCount).map((v) => vertices[v]!),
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
      groupId: rawGroupId & 0xffff,
      createdGroupId: rawGroupId,
      parentGroupId: 0,
      localPageId: 0,
      childPageId: PAGE_CHILD_NONE,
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
  mesh: DagVertices,
): { readonly clusters: DagCluster[]; readonly leafClusterCount: number } {
  const leaves = buildSectionClusters(section.indices, mesh, 0, true, null, 0, 0);
  const leafClusterCount = leaves.length;
  if (leafClusterCount <= 1) {
    return { clusters: leaves, leafClusterCount };
  }

  const allClusters: DagCluster[] = [...leaves];
  let frontier: DagCluster[] = leaves;
  const { posRemap, crossSectionPos, posGroupCount, posLastGroup } = mesh;
  let nextGroupId = 1;

  for (let level = 0; level < MAX_LEVELS && frontier.length > 1; level++) {
    const groups = partitionClusters(frontier, posRemap);

    // Count how many groups reference each canonical position id so inter-group borders stay locked.
    const touchedPos: number[] = [];
    for (const g of groups) {
      const stamp = ++mesh.groupsCounted;
      for (const fi of g) {
        const { vertices } = frontier[fi]!;
        for (let i = 0; i < vertices.length; i++) {
          const pid = posRemap[vertices[i]!]!;
          if (posLastGroup[pid] === stamp) continue;
          posLastGroup[pid] = stamp;
          if (posGroupCount[pid] === 0) touchedPos.push(pid);
          posGroupCount[pid]!++;
        }
      }
    }

    const nextFrontier: DagCluster[] = [];
    for (const g of groups) {
      const children = g.map((fi) => frontier[fi]!);
      const groupIndices = new Uint32Array(children.reduce((n, c) => n + c.triangles.length, 0));
      if (groupIndices.length === 0) continue;
      let at = 0;
      for (const { vertices, triangles } of children) {
        for (let i = 0; i < triangles.length; i++) groupIndices[at++] = vertices[triangles[i]!]!;
      }

      const group = compactTriangles(groupIndices, mesh);
      const locked = new Uint8Array(group.vertices.length);
      for (let i = 0; i < locked.length; i++) {
        const pid = posRemap[group.vertices[i]!]!;
        if (posGroupCount[pid]! > 1 || crossSectionPos[pid] === 1) locked[i] = 1;
      }

      const targetIndices = Math.max(3, Math.floor((groupIndices.length / 3) * SIMPLIFY_RATIO) * 3);
      const [simplified, rawError] = MeshoptSimplifier.simplifyWithAttributes(
        group.indices,
        group.positions,
        3,
        EMPTY_ATTRS,
        0,
        EMPTY_WEIGHTS,
        locked,
        targetIndices,
        1e30,
        SIMPLIFY_FLAGS,
      );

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

      const rawGroupId = nextGroupId++;
      for (const child of children) {
        child.parentSphere = [groupSphere[0], groupSphere[1], groupSphere[2], groupSphere[3]];
        child.parentError = groupError;
        child.isRoot = false;
        child.parentGroupId = rawGroupId;
      }

      const parents = buildSectionClusters(
        simplified.map((v) => group.vertices[v]!),
        mesh,
        level + 1,
        false,
        groupSphere,
        groupError,
        rawGroupId,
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

function compactPageGeometry(pageClusters: readonly DagCluster[]): {
  readonly sourceVertices: Uint32Array;
  readonly clusterVertices: Uint32Array;
  readonly clusterTriangles: Uint8Array;
  readonly clusterOffsets: Uint32Array;
} {
  const remap = new Map<number, number>();
  const sourceVertices: number[] = [];
  let totalSlots = 0;
  let totalTriBytes = 0;
  for (const c of pageClusters) {
    totalSlots += c.vertices.length;
    totalTriBytes += c.triangles.length;
  }
  const clusterVertices = new Uint32Array(totalSlots);
  const clusterTriangles = new Uint8Array(totalTriBytes);
  const clusterOffsets = new Uint32Array(pageClusters.length * 4);
  let vOff = 0;
  let tOff = 0;
  for (let i = 0; i < pageClusters.length; i++) {
    const c = pageClusters[i]!;
    clusterOffsets[i * 4] = vOff;
    clusterOffsets[i * 4 + 1] = tOff;
    clusterOffsets[i * 4 + 2] = c.vertices.length;
    clusterOffsets[i * 4 + 3] = c.triangles.length / 3;
    for (let k = 0; k < c.vertices.length; k++) {
      const orig = c.vertices[k]!;
      let local = remap.get(orig);
      if (local === undefined) {
        local = sourceVertices.length;
        remap.set(orig, local);
        sourceVertices.push(orig);
      }
      clusterVertices[vOff + k] = local;
    }
    clusterTriangles.set(c.triangles, tOff);
    vOff += c.vertices.length;
    tOff += c.triangles.length;
  }
  return {
    sourceVertices: Uint32Array.from(sourceVertices),
    clusterVertices,
    clusterTriangles,
    clusterOffsets,
  };
}

interface ClusterMetadataBuffers {
  readonly clusters: Uint32Array;
  readonly clusterBounds: Float32Array;
  readonly clusterLod: Uint32Array;
  readonly clusterLodF32: Float32Array;
}

function createClusterMetadataBuffers(totalClusters: number): ClusterMetadataBuffers {
  const clusterLod = new Uint32Array(totalClusters * CLUSTER_LOD_WORDS);
  return {
    clusters: new Uint32Array(totalClusters * 4),
    clusterBounds: new Float32Array(totalClusters * 8),
    clusterLod,
    clusterLodF32: new Float32Array(clusterLod.buffer),
  };
}

function writeClusterMetadata(
  out: ClusterMetadataBuffers,
  c: DagCluster,
  cIdx: number,
  vOff: number,
  tOff: number,
  packedPages: number,
): void {
  out.clusters[cIdx * 4] = vOff;
  out.clusters[cIdx * 4 + 1] = tOff;
  out.clusters[cIdx * 4 + 2] = c.vertices.length;
  out.clusters[cIdx * 4 + 3] = c.triangles.length / 3;

  out.clusterBounds.set(c.cullSphere, cIdx * 8);
  out.clusterBounds.set(c.cone, cIdx * 8 + 4);

  const lo = cIdx * CLUSTER_LOD_WORDS;
  out.clusterLodF32.set(c.lodSphere, lo);
  out.clusterLodF32.set(c.parentSphere, lo + 4);
  out.clusterLodF32[lo + 8] = c.lodError;
  out.clusterLodF32[lo + 9] = c.isRoot ? -1 : c.parentError;
  out.clusterLod[lo + 10] =
    (c.lodLevel & 0xff) |
    (c.isLeaf ? CLUSTER_LOD_IS_LEAF : 0) |
    (c.isRoot ? CLUSTER_LOD_IS_ROOT : 0) |
    ((c.groupId & 0xffff) << 16);
  out.clusterLod[lo + 11] = packedPages;
}

/**
 * Partitions built Section DAGs into coarse-to-fine, group-atomic streaming pages:
 * Page 0 holds all root Clusters across all Sections; Pages 1..N-1 each belong to one Section,
 * packed in descending `lodLevel` and Morton order of `parentSphere` without splitting any Child Group.
 */
function buildStreamedResult(
  built: readonly {
    readonly material: string;
    readonly clusters: DagCluster[];
    readonly leafClusterCount: number;
  }[],
  totalClusters: number,
  pageClusterTarget: number,
): Optional<ClusterDagResult> {
  const rootClusters: DagCluster[] = [];
  const sectionRoots: DagCluster[][] = built.map(() => []);
  const sectionChildPages: { section: number; clusters: DagCluster[] }[][] = built.map(() => []);
  const sectionGroupParents: Map<number, DagCluster[]>[] = [];
  const sectionChildGroupPage: Map<number, number>[] = [];

  interface RawPage {
    readonly section: number;
    readonly clusters: DagCluster[];
    clusterOffset: number;
    deps: number[];
  }
  const rawPages: RawPage[] = [{ section: 0, clusters: rootClusters, clusterOffset: 0, deps: [] }];

  for (let si = 0; si < built.length; si++) {
    const part = built[si]!;
    const groupParents = new Map<number, DagCluster[]>();
    const childGroups = new Map<number, DagCluster[]>();
    for (const c of part.clusters) {
      if (c.createdGroupId > 0) {
        let list = groupParents.get(c.createdGroupId);
        if (!list) {
          list = [];
          groupParents.set(c.createdGroupId, list);
        }
        list.push(c);
      }
      if (c.isRoot) {
        c.localPageId = 0;
        rootClusters.push(c);
        sectionRoots[si]!.push(c);
      } else {
        let group = childGroups.get(c.parentGroupId);
        if (!group) {
          group = [];
          childGroups.set(c.parentGroupId, group);
        }
        group.push(c);
      }
    }
    sectionGroupParents.push(groupParents);

    // Group Child Groups by lodLevel (every Cluster in a Child Group shares the same lodLevel).
    const byLevel = new Map<number, { readonly id: number; readonly clusters: DagCluster[] }[]>();
    for (const [id, group] of childGroups) {
      const level = group[0]!.lodLevel;
      let list = byLevel.get(level);
      if (!list) {
        list = [];
        byLevel.set(level, list);
      }
      list.push({ id, clusters: group });
    }

    const sortedLevels = [...byLevel.keys()].sort((a, b) => b - a);
    const orderedGroups: { readonly id: number; readonly clusters: DagCluster[] }[] = [];
    for (const level of sortedLevels) {
      const list = byLevel.get(level)!;
      let minX = Infinity;
      let minY = Infinity;
      let minZ = Infinity;
      let maxX = -Infinity;
      let maxY = -Infinity;
      let maxZ = -Infinity;
      for (const g of list) {
        const [x, y, z] = g.clusters[0]!.parentSphere;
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
      const keyed = list.map((g) => {
        const [x, y, z] = g.clusters[0]!.parentSphere;
        return {
          ...g,
          morton: morton30((x - minX) / extX, (y - minY) / extY, (z - minZ) / extZ),
        };
      });
      keyed.sort((a, b) => a.morton - b.morton || a.id - b.id);
      for (const g of keyed) orderedGroups.push({ id: g.id, clusters: g.clusters });
    }

    // Greedily pack Child Groups without splitting any group across pages.
    const childGroupPage = new Map<number, number>();
    let current: DagCluster[] = [];
    const flushPage = () => {
      if (current.length === 0) return;
      const pageId = rawPages.length;
      for (const c of current) c.localPageId = pageId;
      const page: RawPage = { section: si, clusters: current, clusterOffset: 0, deps: [] };
      rawPages.push(page);
      sectionChildPages[si]!.push(page);
      current = [];
    };
    for (const g of orderedGroups) {
      if (current.length > 0 && current.length + g.clusters.length > pageClusterTarget) {
        flushPage();
      }
      const pageId = rawPages.length;
      childGroupPage.set(g.id, pageId);
      for (const c of g.clusters) current.push(c);
    }
    flushPage();
    sectionChildGroupPage.push(childGroupPage);
  }

  // If every Cluster stalled as a root, there are no non-root pages to stream.
  if (rawPages.length <= 1) return undefined;
  if (rawPages.length >= PAGE_CHILD_NONE) {
    throw new RangeError(`Mesh requires ${rawPages.length} streaming pages, exceeding 65534.`);
  }

  // Resolve each Cluster's childPageId and each page's acyclic parent dependencies (q < p).
  for (let si = 0; si < built.length; si++) {
    const childGroupPage = sectionChildGroupPage[si]!;
    for (const c of built[si]!.clusters) {
      c.childPageId = c.isLeaf
        ? PAGE_CHILD_NONE
        : (childGroupPage.get(c.createdGroupId) ?? PAGE_CHILD_NONE);
    }
  }
  for (let p = 1; p < rawPages.length; p++) {
    const page = rawPages[p]!;
    const groupParents = sectionGroupParents[page.section]!;
    const depSet = new Set<number>();
    for (const c of page.clusters) {
      const parents = groupParents.get(c.parentGroupId);
      if (!parents) continue;
      for (const parent of parents) {
        const q = parent.localPageId;
        if (q > p) {
          throw new Error(`Streaming page ${p} depends on later page ${q}.`);
        }
        if (q < p) depSet.add(q);
      }
    }
    page.deps = [...depSet].sort((a, b) => a - b);
  }

  // Compact Page 0 geometry in the order Page 0 Clusters appear across Sections.
  const orderedRootClusters = sectionRoots.flat();
  const rootCompact = compactPageGeometry(orderedRootClusters);
  const rootClusterPos = new Map<DagCluster, number>();
  for (let i = 0; i < orderedRootClusters.length; i++)
    rootClusterPos.set(orderedRootClusters[i]!, i);

  const meta = createClusterMetadataBuffers(totalClusters);
  const sections: DagSection[] = [];

  let cIdx = 0;
  for (let si = 0; si < built.length; si++) {
    const part = built[si]!;
    const firstCluster = cIdx;
    // Page 0 root Clusters of this Section sit first.
    for (const c of sectionRoots[si]!) {
      const ri = rootClusterPos.get(c)!;
      const vOff = rootCompact.clusterOffsets[ri * 4]!;
      const tOff = rootCompact.clusterOffsets[ri * 4 + 1]!;
      const packed = (c.localPageId & 0xffff) | ((c.childPageId & 0xffff) << 16);
      writeClusterMetadata(meta, c, cIdx, vOff, tOff, packed);
      cIdx++;
    }
    // Non-root pages of this Section follow in ascending pageId order, each 1 contiguous slice.
    for (const page of sectionChildPages[si]!) {
      const raw = page as RawPage;
      raw.clusterOffset = cIdx;
      for (const c of raw.clusters) {
        const packed = (c.localPageId & 0xffff) | ((c.childPageId & 0xffff) << 16);
        writeClusterMetadata(meta, c, cIdx, 0, 0, packed);
        cIdx++;
      }
    }
    sections.push({
      material: part.material,
      firstCluster,
      clusterCount: part.clusters.length,
      leafClusterCount: part.leafClusterCount,
    });
  }

  const pages: ClusterDagPage[] = [
    {
      section: 0,
      clusterOffset: 0,
      clusterCount: orderedRootClusters.length,
      deps: [],
      ...rootCompact,
    },
  ];
  for (let p = 1; p < rawPages.length; p++) {
    const raw = rawPages[p]!;
    const compact = compactPageGeometry(raw.clusters);
    pages.push({
      section: raw.section,
      clusterOffset: raw.clusterOffset,
      clusterCount: raw.clusters.length,
      deps: raw.deps,
      ...compact,
    });
  }

  return {
    sections,
    clusters: meta.clusters,
    clusterBounds: meta.clusterBounds,
    clusterLod: meta.clusterLod,
    clusterVertices: rootCompact.clusterVertices,
    clusterTriangles: rootCompact.clusterTriangles,
    pages,
  };
}

/**
 * Deterministically builds a multi-level Cluster DAG per Section.
 * Non-streamed meshes store LOD 0 leaves contiguously at `[firstCluster, firstCluster + leafClusterCount)`.
 * Streamed meshes partition Clusters into coarse-to-fine, group-atomic pages with Page 0 pinned inline.
 */
export async function buildClusterDag(
  source: MeshSource,
  options: ClusterDagOptions = {},
): Promise<ClusterDagResult> {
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

  const mesh: DagVertices = {
    positions: source.positions,
    posRemap,
    crossSectionPos,
    posGroupCount: new Int32Array(vertexCount),
    groupsCounted: 0,
    posLastGroup: new Int32Array(vertexCount),
    localOf: new Uint32Array(vertexCount),
  };
  const built = source.sections.map((section) => ({
    material: section.material,
    ...buildSectionDag(section, mesh),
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

  const rootLimit = options.rootPageClusterLimit ?? DEFAULT_ROOT_PAGE_CLUSTER_LIMIT;
  const pageTarget = Math.max(1, options.pageClusterTarget ?? DEFAULT_PAGE_CLUSTER_TARGET);
  if (options.streaming === true && totalClusters > rootLimit) {
    const streamed = buildStreamedResult(built, totalClusters, pageTarget);
    if (streamed) return streamed;
  }

  const meta = createClusterMetadataBuffers(totalClusters);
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
      writeClusterMetadata(meta, c, cIdx, vOff, tOff, 0);
      clusterVertices.set(c.vertices, vOff);
      clusterTriangles.set(c.triangles, tOff);
      vOff += c.vertices.length;
      tOff += c.triangles.length;
      cIdx++;
    }
  }

  return {
    sections,
    clusters: meta.clusters,
    clusterBounds: meta.clusterBounds,
    clusterLod: meta.clusterLod,
    clusterVertices,
    clusterTriangles,
  };
}
