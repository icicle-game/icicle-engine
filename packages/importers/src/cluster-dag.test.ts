// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.
import { expect, test } from "vitest";
import { buildClusterDag, CLUSTER_LOD_WORDS, PAGE_CHILD_NONE } from "./cluster-dag.ts";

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

test("streaming paging partitions high-poly DAG into coarse-to-fine acyclic group-atomic pages with zero-hole cuts", async () => {
  const { positions, indices } = uvSphere(48, 64);
  const dag = await buildClusterDag(
    { positions, sections: [{ material: "m", indices }] },
    { streaming: true, pageClusterTarget: 24, rootPageClusterLimit: 16 },
  );
  const pages = dag.pages;
  expect(pages).toBeDefined();
  expect(pages!.length).toBeGreaterThanOrEqual(3);

  // Page 0 has no dependencies and contains all root clusters.
  expect(pages![0]!.deps).toEqual([]);
  const totalClusters = dag.clusters.length / 4;
  const packedWord11 = (c: number) => dag.clusterLod[c * CLUSTER_LOD_WORDS + 11]!;
  const localPageOf = (c: number) => packedWord11(c) & 0xffff;
  const childPageOf = (c: number) => (packedWord11(c) >>> 16) & 0xffff;

  // Acyclic dependency invariant: every q in deps[p] satisfies q < p.
  for (let p = 0; p < pages!.length; p++) {
    const page = pages![p]!;
    for (let i = 0; i < page.deps.length; i++) {
      expect(page.deps[i]!).toBeLessThan(p);
      if (i > 0) expect(page.deps[i]!).toBeGreaterThan(page.deps[i - 1]!);
    }
    if (p > 0) {
      // Every non-root page is a single contiguous cluster slice in Stream 4.
      for (let c = page.clusterOffset; c < page.clusterOffset + page.clusterCount; c++) {
        expect(localPageOf(c)).toBe(p);
      }
      // Every cluster in page p references vertices within [0, page.sourceVertices.length).
      for (let k = 0; k < page.clusterVertices.length; k++) {
        expect(page.clusterVertices[k]!).toBeLessThan(page.sourceVertices.length);
      }
    }
  }

  const lods = Array.from({ length: totalClusters }, (_, c) => decodeLod(dag.clusterLod, c));
  for (let c = 0; c < totalClusters; c++) {
    const l = lods[c]!;
    if (l.isRoot) expect(localPageOf(c)).toBe(0);
    if (l.isLeaf) expect(childPageOf(c)).toBe(PAGE_CHILD_NONE);
    else {
      const cp = childPageOf(c);
      expect(cp).toBeLessThan(pages!.length);
      expect(cp).toBeGreaterThanOrEqual(localPageOf(c));
    }
  }

  // Verify zero-hole & zero-overdraw residency-clamped cut across multiple dependency-closed subsets.
  const camPos = [0, 0, 6];
  const projError = (sphere: readonly number[], err: number): number => {
    const d = Math.max(dist3(sphere, camPos) - sphere[3]!, 0.1);
    return (err * 500) / d;
  };
  const evalCut = (resident: ReadonlySet<number>, threshold: number): number[] => {
    const active: number[] = [];
    for (let c = 0; c < totalClusters; c++) {
      const lp = localPageOf(c);
      if (!resident.has(lp)) continue;
      const l = lods[c]!;
      const parentSplits = l.isRoot || projError(l.parentSphere, l.parentError) > threshold;
      if (!parentSplits) continue;
      const selfWantsSplit = !l.isLeaf && projError(l.lodSphere, l.lodError) > threshold;
      const cp = childPageOf(c);
      const childResident = cp !== PAGE_CHILD_NONE && resident.has(cp);
      if (!selfWantsSplit || !childResident) active.push(c);
    }
    return active;
  };

  // Build parent -> child-group mapping directly from matching (sphere, error) keys so we can verify
  // that every root-to-leaf path hits the active cut at exactly one cluster (zero holes & zero overlap).
  const keyOf = (sphere: readonly number[], err: number): string =>
    `${sphere[0]},${sphere[1]},${sphere[2]},${sphere[3]},${err}`;
  const childrenByParentKey = new Map<string, number[]>();
  const roots: number[] = [];
  for (let c = 0; c < totalClusters; c++) {
    const l = lods[c]!;
    if (l.isRoot) {
      roots.push(c);
    } else {
      const k = keyOf(l.parentSphere, l.parentError);
      let list = childrenByParentKey.get(k);
      if (!list) {
        list = [];
        childrenByParentKey.set(k, list);
      }
      list.push(c);
    }
  }
  const assertZeroHoleZeroOverlapCut = (resident: ReadonlySet<number>, threshold: number) => {
    const cut = new Set(evalCut(resident, threshold));
    expect(cut.size).toBeGreaterThan(0);
    // Every cluster on the cut must belong to a resident page.
    for (const c of cut) expect(resident.has(localPageOf(c))).toBe(true);
    // Every root-to-leaf path must intersect `cut` at exactly one cluster.
    const verifySubtree = (c: number, ancestorOnCut: boolean): void => {
      const selfOnCut = cut.has(c);
      if (ancestorOnCut) expect(selfOnCut).toBe(false);
      const l = lods[c]!;
      if (l.isLeaf) {
        expect(ancestorOnCut || selfOnCut).toBe(true);
        return;
      }
      const children = childrenByParentKey.get(keyOf(l.lodSphere, l.lodError)) ?? [];
      expect(children.length).toBeGreaterThan(0);
      for (const ch of children) verifySubtree(ch, ancestorOnCut || selfOnCut);
    };
    for (const r of roots) verifySubtree(r, false);
    return [...cut];
  };

  // Helper to compute the minimal dependency-closed resident set containing Page 0 and `seed`.
  const closeUnderDeps = (seed: readonly number[]): Set<number> => {
    const out = new Set<number>([0]);
    const stack = [...seed];
    while (stack.length > 0) {
      const p = stack.pop()!;
      if (out.has(p)) continue;
      out.add(p);
      for (const dep of pages![p]!.deps) stack.push(dep);
    }
    return out;
  };

  // 1. Every dependency-closed prefix {0..k} produces a zero-hole, zero-overlap cut whose triangle
  // count increases monotonically to the full LOD 0 mesh at threshold 0.
  const fullTris = indices.length / 3;
  let prevTris = 0;
  for (let k = 0; k < pages!.length; k++) {
    const resident = new Set(Array.from({ length: k + 1 }, (_, i) => i));
    const cut = assertZeroHoleZeroOverlapCut(resident, 0);
    const tris = cut.reduce((acc, c) => acc + dag.clusters[c * 4 + 3]!, 0);
    expect(tris).toBeGreaterThanOrEqual(prevTris);
    prevTris = tris;
  }
  expect(prevTris).toBe(fullTris);

  // 2. Arbitrary non-prefix dependency-closed subsets (single-branch closures and disjoint pairs)
  // satisfy zero-hole & zero-overlap across multiple error thresholds.
  const nonPrefixSubsets: Set<number>[] = [];
  for (let p = 1; p < pages!.length; p++) {
    nonPrefixSubsets.push(closeUnderDeps([p]));
  }
  if (pages!.length >= 4) {
    nonPrefixSubsets.push(closeUnderDeps([1, pages!.length - 1]));
    nonPrefixSubsets.push(closeUnderDeps([2, pages!.length - 1]));
  }
  for (const resident of nonPrefixSubsets) {
    for (const threshold of [0, 0.5, 5, 1e6]) {
      assertZeroHoleZeroOverlapCut(resident, threshold);
    }
  }

  // Small mesh stays single-page non-streamed.
  const small = await buildClusterDag(
    {
      positions: new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]),
      sections: [{ material: "m", indices: new Uint32Array([0, 1, 2]) }],
    },
    { streaming: true },
  );
  expect(small.pages).toBeUndefined();
});

test("streaming paging is deterministic and preserves multi-section seams", async () => {
  const { positions, indices } = uvSphere(40, 48);
  const half = Math.floor(indices.length / 6) * 3;
  const source = {
    positions,
    sections: [
      { material: "north", indices: indices.subarray(0, half) },
      { material: "south", indices: indices.subarray(half) },
    ],
  };
  const a = await buildClusterDag(source, {
    streaming: true,
    pageClusterTarget: 20,
    rootPageClusterLimit: 12,
  });
  const b = await buildClusterDag(source, {
    streaming: true,
    pageClusterTarget: 20,
    rootPageClusterLimit: 12,
  });
  expect(a.pages).toBeDefined();
  expect(a.pages!.length).toBeGreaterThan(2);
  expect(a).toEqual(b);
  // Every non-root page belongs to a single section.
  for (let p = 1; p < a.pages!.length; p++) {
    const pg = a.pages![p]!;
    expect(pg.section === 0 || pg.section === 1).toBe(true);
    const sec = a.sections[pg.section]!;
    expect(pg.clusterOffset).toBeGreaterThanOrEqual(sec.firstCluster);
    expect(pg.clusterOffset + pg.clusterCount).toBeLessThanOrEqual(
      sec.firstCluster + sec.clusterCount,
    );
  }
});
