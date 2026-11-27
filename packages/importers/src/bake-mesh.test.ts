// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.
import { expect, test } from "vitest";
import { bakeMesh, type ClusteredMesh } from "./bake-mesh.ts";

// A wavy n×n quad grid, so clusters get distinct normal cones.
function grid(n: number): { positions: Float32Array; indices: Uint32Array } {
  const positions = new Float32Array((n + 1) * (n + 1) * 3);
  for (let y = 0; y <= n; y++) {
    for (let x = 0; x <= n; x++) {
      positions.set([x, Math.sin(x * 0.7) * Math.cos(y * 0.5) * 3, y], (y * (n + 1) + x) * 3);
    }
  }
  const indices: number[] = [];
  for (let y = 0; y < n; y++) {
    for (let x = 0; x < n; x++) {
      const a = y * (n + 1) + x;
      const b = a + n + 1;
      indices.push(a, b, a + 1, a + 1, b, b + 1);
    }
  }
  return { positions, indices: new Uint32Array(indices) };
}

// Rotates each triangle to start at its smallest index, keeping winding, then sorts.
function canonicalTriangles(indices: ArrayLike<number>): string[] {
  const out: string[] = [];
  for (let i = 0; i < indices.length; i += 3) {
    const t = [indices[i], indices[i + 1], indices[i + 2]] as number[];
    const r = t.indexOf(Math.min(...t));
    out.push([t[r], t[(r + 1) % 3], t[(r + 2) % 3]].join(","));
  }
  return out.sort();
}

function clusterTriangles(mesh: ClusteredMesh, first: number, count: number): number[] {
  const out: number[] = [];
  for (let c = first; c < first + count; c++) {
    const [vertexOffset, triangleOffset, , triangleCount] = mesh.clusters.subarray(
      c * 4,
      c * 4 + 4,
    );
    for (let k = 0; k < triangleCount! * 3; k++) {
      out.push(mesh.clusterVertices[vertexOffset! + mesh.clusterTriangles[triangleOffset! + k]!]!);
    }
  }
  return out;
}

test("clusters hold exactly the source triangles, at most 128 triangles and 128 vertices each", async () => {
  const { positions, indices } = grid(40);
  const mesh = await bakeMesh({ positions, sections: [{ material: "m", indices }] });

  const clusterCount = mesh.clusters.length / 4;
  const leafCount = mesh.sections[0]!.leafClusterCount;
  expect(leafCount).toBeGreaterThan(1);
  expect(clusterCount).toBeGreaterThanOrEqual(leafCount);
  expect(mesh.clusterLod.length).toBe(clusterCount * 12);
  for (let c = 0; c < clusterCount; c++) {
    expect(mesh.clusters[c * 4 + 2]).toBeLessThanOrEqual(128);
    expect(mesh.clusters[c * 4 + 3]).toBeLessThanOrEqual(128);
  }
  expect(canonicalTriangles(clusterTriangles(mesh, 0, leafCount))).toEqual(
    canonicalTriangles(indices),
  );
});

test("each Cluster's bounding sphere holds its vertices and its normal cone holds its triangle normals", async () => {
  const { positions, indices } = grid(40);
  const mesh = await bakeMesh({ positions, sections: [{ material: "m", indices }] });
  const p = (i: number) => [positions[i * 3]!, positions[i * 3 + 1]!, positions[i * 3 + 2]!];

  let cullableCones = 0;
  for (let c = 0; c < mesh.clusters.length / 4; c++) {
    const [cx, cy, cz, radius, ax, ay, az, cutoff] = mesh.clusterBounds.subarray(c * 8, c * 8 + 8);
    const tris = clusterTriangles(mesh, c, 1);
    for (const v of tris) {
      const [x, y, z] = p(v);
      expect(Math.hypot(x! - cx!, y! - cy!, z! - cz!)).toBeLessThanOrEqual(radius! * 1.0001);
    }
    if (cutoff! >= 1) continue; // the normals spread too wide to cull
    cullableCones++;
    const minCos = Math.sqrt(1 - cutoff! * cutoff!);
    for (let k = 0; k < tris.length; k += 3) {
      const [a, b, d] = [p(tris[k]!), p(tris[k + 1]!), p(tris[k + 2]!)];
      const e1 = [b[0]! - a[0]!, b[1]! - a[1]!, b[2]! - a[2]!];
      const e2 = [d[0]! - a[0]!, d[1]! - a[1]!, d[2]! - a[2]!];
      const n = [
        e1[1]! * e2[2]! - e1[2]! * e2[1]!,
        e1[2]! * e2[0]! - e1[0]! * e2[2]!,
        e1[0]! * e2[1]! - e1[1]! * e2[0]!,
      ];
      const cos = (n[0]! * ax! + n[1]! * ay! + n[2]! * az!) / Math.hypot(n[0]!, n[1]!, n[2]!);
      expect(cos).toBeGreaterThanOrEqual(minCos - 1e-2);
    }
  }
  expect(cullableCones).toBeGreaterThan(0);
});

test("baking the same source twice gives byte-identical streams", async () => {
  const { positions, indices } = grid(100);
  const source = { positions, sections: [{ material: "m", indices }] };
  const bytes = (mesh: ClusteredMesh) =>
    [
      mesh.bounds,
      mesh.clusters,
      mesh.clusterBounds,
      mesh.clusterLod,
      mesh.clusterVertices,
      mesh.clusterTriangles,
      mesh.outlineNormals!,
    ].map((a) => new Uint8Array(a.buffer, a.byteOffset, a.byteLength));

  const first = await bakeMesh(source, { outlineNormals: true });
  const second = await bakeMesh(source, { outlineNormals: true });
  expect(bytes(second)).toEqual(bytes(first));
  expect(second.sections).toEqual(first.sections);
});

test("a Section indexing past the vertex streams is rejected", async () => {
  const positions = new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]);
  await expect(
    bakeMesh({ positions, sections: [{ material: "m", indices: new Uint32Array([0, 1, 3]) }] }),
  ).rejects.toThrow(/Section "m" indexes vertex 3 but the Mesh has 3 vertices/);
});

test("the Mesh's bounding box spans all its vertices", async () => {
  const positions = new Float32Array([-1, 2, 3, 4, -5, 6, 0, 0, -7]);
  const mesh = await bakeMesh({
    positions,
    sections: [{ material: "m", indices: new Uint32Array([0, 1, 2]) }],
  });
  expect([...mesh.bounds]).toEqual([-1, -5, -7, 4, 2, 6]);
});

test("each Section keeps its default Material and owns the Clusters cut from its triangles", async () => {
  const { positions, indices } = grid(30);
  const split = indices.length / 2 - ((indices.length / 2) % 3);
  const skin = indices.subarray(0, split);
  const cloth = indices.subarray(split);
  const mesh = await bakeMesh({
    positions,
    sections: [
      { material: "skin", indices: skin },
      { material: "cloth", indices: cloth },
    ],
  });

  expect(mesh.sections.map((s) => s.material)).toEqual(["skin", "cloth"]);
  const [a, b] = mesh.sections;
  expect(a!.firstCluster).toBe(0);
  expect(b!.firstCluster).toBe(a!.clusterCount);
  expect(b!.firstCluster + b!.clusterCount).toBe(mesh.clusters.length / 4);
  expect(canonicalTriangles(clusterTriangles(mesh, a!.firstCluster, a!.leafClusterCount))).toEqual(
    canonicalTriangles(skin),
  );
  expect(canonicalTriangles(clusterTriangles(mesh, b!.firstCluster, b!.leafClusterCount))).toEqual(
    canonicalTriangles(cloth),
  );
});
