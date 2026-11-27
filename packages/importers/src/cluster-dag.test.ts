// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.
import { expect, test } from "vitest";
import { buildClusterDag, CLUSTER_LOD_WORDS } from "./cluster-dag.ts";

/** Generates a closed UV sphere with a UV seam along longitude 0 (duplicate positions). */
function uvSphere(
  rings: number,
  segments: number,
  radius = 2,
): {
  positions: Float32Array;
  indices: Uint32Array;
} {
  const cols = segments + 1;
  const positions = new Float32Array((rings + 1) * cols * 3);
  for (let r = 0; r <= rings; r++) {
    const phi = (r / rings) * Math.PI;
    const sinPhi = Math.sin(phi);
    const cosPhi = Math.cos(phi);
    for (let s = 0; s <= segments; s++) {
      // s === segments duplicates s === 0 at the exact same position to create a UV seam.
      const theta = ((s % segments) / segments) * Math.PI * 2;
      const idx = (r * cols + s) * 3;
      positions[idx] = radius * sinPhi * Math.cos(theta);
      positions[idx + 1] = radius * cosPhi;
      positions[idx + 2] = radius * sinPhi * Math.sin(theta);
    }
  }
  const indices: number[] = [];
  for (let r = 0; r < rings; r++) {
    for (let s = 0; s < segments; s++) {
      const a = r * cols + s;
      const b = a + cols;
      if (r > 0) indices.push(a, b, a + 1);
      if (r < rings - 1) indices.push(a + 1, b, b + 1);
    }
  }
  return { positions, indices: new Uint32Array(indices) };
}

interface DecodedLod {
  lodSphere: [number, number, number, number];
  parentSphere: [number, number, number, number];
  lodError: number;
  parentError: number;
  lodLevel: number;
  isLeaf: boolean;
  isRoot: boolean;
  groupId: number;
}

function decodeLod(clusterLod: Uint32Array, index: number): DecodedLod {
  const f32 = new Float32Array(clusterLod.buffer, clusterLod.byteOffset, clusterLod.length);
  const o = index * CLUSTER_LOD_WORDS;
  const meta = clusterLod[o + 10]!;
  return {
    lodSphere: [f32[o]!, f32[o + 1]!, f32[o + 2]!, f32[o + 3]!],
    parentSphere: [f32[o + 4]!, f32[o + 5]!, f32[o + 6]!, f32[o + 7]!],
    lodError: f32[o + 8]!,
    parentError: f32[o + 9]!,
    lodLevel: meta & 0xff,
    isLeaf: (meta & 0x100) !== 0,
    isRoot: (meta & 0x200) !== 0,
    groupId: meta >>> 16,
  };
}

function dist3(a: readonly number[], b: readonly number[]): number {
  return Math.hypot(a[0]! - b[0]!, a[1]! - b[1]!, a[2]! - b[2]!);
}

test("low-poly meshes with at most one cluster short-circuit to a single LOD 0 root", async () => {
  const positions = new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]);
  const indices = new Uint32Array([0, 1, 2]);
  const dag = await buildClusterDag({ positions, sections: [{ material: "m", indices }] });

  expect(dag.sections).toEqual([
    { material: "m", firstCluster: 0, clusterCount: 1, leafClusterCount: 1 },
  ]);
  expect(dag.clusters.length / 4).toBe(1);
  expect(dag.clusterLod.length).toBe(CLUSTER_LOD_WORDS);
  const lod = decodeLod(dag.clusterLod, 0);
  expect(lod.lodLevel).toBe(0);
  expect(lod.isLeaf).toBe(true);
  expect(lod.isRoot).toBe(true);
  expect(lod.lodError).toBe(0);
  expect(lod.parentError).toBe(-1);
});

test("high-poly sphere builds multi-level Cluster DAG with monotonic spheres, monotonic errors, and exact group cuts", async () => {
  const { positions, indices } = uvSphere(48, 64);
  const dag = await buildClusterDag({ positions, sections: [{ material: "m", indices }] });
  const section = dag.sections[0]!;
  expect(section.leafClusterCount).toBeGreaterThan(16);
  expect(section.clusterCount).toBeGreaterThan(section.leafClusterCount);

  const lods = Array.from({ length: section.clusterCount }, (_, c) => decodeLod(dag.clusterLod, c));
  // LOD 0 leaves sit contiguously at [0, leafClusterCount).
  for (let c = 0; c < section.clusterCount; c++) {
    const lod = lods[c]!;
    if (c < section.leafClusterCount) {
      expect(lod.lodLevel).toBe(0);
      expect(lod.isLeaf).toBe(true);
      expect(lod.lodError).toBe(0);
    } else {
      expect(lod.lodLevel).toBeGreaterThan(0);
      expect(lod.isLeaf).toBe(false);
    }
    if (lod.isRoot) {
      expect(lod.parentError).toBe(-1);
    } else {
      expect(lod.parentError).toBeGreaterThanOrEqual(lod.lodError);
      const containment =
        dist3(lod.lodSphere, lod.parentSphere) + lod.lodSphere[3] - lod.parentSphere[3];
      expect(containment).toBeLessThanOrEqual(1e-4);
    }
  }

  const maxLevel = Math.max(...lods.map((l) => l.lodLevel));
  expect(maxLevel).toBeGreaterThanOrEqual(2);

  // Every threshold sweep selects a valid non-empty cut whose triangle count drops monotonically.
  const camPos = [0, 0, 12];
  const projError = (sphere: readonly number[], err: number): number => {
    const d = Math.max(dist3(sphere, camPos) - sphere[3]!, 0.1);
    return (err * 500) / d;
  };
  const cutTriangles = (threshold: number): number => {
    let tris = 0;
    for (let c = 0; c < section.clusterCount; c++) {
      const l = lods[c]!;
      const selfOk = projError(l.lodSphere, l.lodError) <= threshold;
      const parentFail = l.isRoot || projError(l.parentSphere, l.parentError) > threshold;
      if (selfOk && parentFail) tris += dag.clusters[c * 4 + 3]!;
    }
    return tris;
  };

  const t0 = cutTriangles(0);
  const tMed = cutTriangles(2);
  const tHigh = cutTriangles(20);
  const tMax = cutTriangles(1e6);
  expect(t0).toBe(indices.length / 3);
  expect(tMed).toBeGreaterThan(0);
  expect(tMed).toBeLessThan(t0);
  expect(tHigh).toBeLessThanOrEqual(tMed);
  expect(tMax).toBeGreaterThan(0);
  expect(tMax).toBeLessThan(t0 / 4);
});

test("multi-section seam vertices remain locked across all LOD levels", async () => {
  const { positions, indices } = uvSphere(24, 32);
  const half = Math.floor(indices.length / 6) * 3;
  const secA = indices.subarray(0, half);
  const secB = indices.subarray(half);
  const dag = await buildClusterDag({
    positions,
    sections: [
      { material: "north", indices: secA },
      { material: "south", indices: secB },
    ],
  });

  // Collect canonical seam positions shared between north and south sections.
  const posKey = (v: number) =>
    `${positions[v * 3]!.toFixed(5)},${positions[v * 3 + 1]!.toFixed(5)},${positions[v * 3 + 2]!.toFixed(5)}`;
  const northPos = new Set<string>();
  for (let i = 0; i < secA.length; i++) northPos.add(posKey(secA[i]!));
  const seamPos = new Set<string>();
  for (let i = 0; i < secB.length; i++) {
    const k = posKey(secB[i]!);
    if (northPos.has(k)) seamPos.add(k);
  }
  expect(seamPos.size).toBeGreaterThan(8);

  // Every coarsest cut of both sections must still contain all seam positions (no gaps along seam).
  for (const section of dag.sections) {
    const rootPositions = new Set<string>();
    for (let c = section.firstCluster; c < section.firstCluster + section.clusterCount; c++) {
      const lod = decodeLod(dag.clusterLod, c);
      if (!lod.isRoot) continue;
      const vOff = dag.clusters[c * 4]!;
      const tOff = dag.clusters[c * 4 + 1]!;
      const tCount = dag.clusters[c * 4 + 3]!;
      for (let k = 0; k < tCount * 3; k++) {
        const v = dag.clusterVertices[vOff + dag.clusterTriangles[tOff + k]!]!;
        rootPositions.add(posKey(v));
      }
    }
    for (const k of seamPos) {
      expect(rootPositions.has(k)).toBe(true);
    }
  }
});

test("Cluster DAG baking is byte-identical across repeated runs", async () => {
  const { positions, indices } = uvSphere(32, 48);
  const source = { positions, sections: [{ material: "m", indices }] };
  const a = await buildClusterDag(source);
  const b = await buildClusterDag(source);
  expect(a.sections).toEqual(b.sections);
  expect(a.clusters).toEqual(b.clusters);
  expect(a.clusterBounds).toEqual(b.clusterBounds);
  expect(a.clusterLod).toEqual(b.clusterLod);
  expect(a.clusterVertices).toEqual(b.clusterVertices);
  expect(a.clusterTriangles).toEqual(b.clusterTriangles);
});

test("disconnected triangle soup terminates cleanly via stall protection", async () => {
  // 300 isolated disconnected triangles: every edge is an open border, so simplification stalls.
  const triCount = 300;
  const positions = new Float32Array(triCount * 9);
  const indices = new Uint32Array(triCount * 3);
  for (let i = 0; i < triCount; i++) {
    const x = (i % 20) * 2;
    const z = Math.floor(i / 20) * 2;
    positions.set([x, 0, z, x + 1, 0, z, x, 0, z + 1], i * 9);
    indices.set([i * 3, i * 3 + 1, i * 3 + 2], i * 3);
  }
  const dag = await buildClusterDag({ positions, sections: [{ material: "m", indices }] });
  expect(dag.sections[0]!.leafClusterCount).toBeGreaterThan(1);
  // Every leaf that stalled must remain marked as a root so nothing disappears from the cut.
  const roots = Array.from({ length: dag.sections[0]!.clusterCount }, (_, c) =>
    decodeLod(dag.clusterLod, c),
  ).filter((l) => l.isRoot);
  expect(roots.length).toBeGreaterThan(0);
});
