import { decodeBakedMesh, encodeBakedMesh } from "@icicle-engine/render";
import { describe, expect, test } from "vitest";
import { bakeMesh } from "./bake-mesh.ts";
import { bakeMeshSdf, sampleBakedSdfCpu, unpackMeshSdfVoxel } from "./bake-sdf.ts";

/** Unit cube centered at origin ([-0.5, 0.5]^3) with 24 split-normal vertices and [0,1]^2 face UVs. */
function splitVertexUnitCube(): {
  positions: Float32Array;
  indices: Uint32Array;
  uvs: Float32Array;
} {
  const faces: readonly [readonly [number, number, number][], readonly [number, number][]][] = [
    [
      [
        [-0.5, -0.5, 0.5],
        [0.5, -0.5, 0.5],
        [0.5, 0.5, 0.5],
        [-0.5, 0.5, 0.5],
      ],
      [
        [0, 0],
        [1, 0],
        [1, 1],
        [0, 1],
      ],
    ],
    [
      [
        [0.5, -0.5, -0.5],
        [-0.5, -0.5, -0.5],
        [-0.5, 0.5, -0.5],
        [0.5, 0.5, -0.5],
      ],
      [
        [0, 0],
        [1, 0],
        [1, 1],
        [0, 1],
      ],
    ],
    [
      [
        [0.5, -0.5, 0.5],
        [0.5, -0.5, -0.5],
        [0.5, 0.5, -0.5],
        [0.5, 0.5, 0.5],
      ],
      [
        [0, 0],
        [1, 0],
        [1, 1],
        [0, 1],
      ],
    ],
    [
      [
        [-0.5, -0.5, -0.5],
        [-0.5, -0.5, 0.5],
        [-0.5, 0.5, 0.5],
        [-0.5, 0.5, -0.5],
      ],
      [
        [0, 0],
        [1, 0],
        [1, 1],
        [0, 1],
      ],
    ],
    [
      [
        [-0.5, 0.5, 0.5],
        [0.5, 0.5, 0.5],
        [0.5, 0.5, -0.5],
        [-0.5, 0.5, -0.5],
      ],
      [
        [0, 0],
        [1, 0],
        [1, 1],
        [0, 1],
      ],
    ],
    [
      [
        [-0.5, -0.5, -0.5],
        [0.5, -0.5, -0.5],
        [0.5, -0.5, 0.5],
        [-0.5, -0.5, 0.5],
      ],
      [
        [0, 0],
        [1, 0],
        [1, 1],
        [0, 1],
      ],
    ],
  ];
  const positions: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];
  faces.forEach(([pts, fuv], f) => {
    const base = f * 4;
    for (let i = 0; i < 4; i++) {
      const pt = pts[i];
      const uv = fuv[i];
      if (pt) positions.push(...pt);
      if (uv) uvs.push(...uv);
    }
    indices.push(base, base + 1, base + 2, base, base + 2, base + 3);
  });
  return {
    positions: new Float32Array(positions),
    indices: new Uint32Array(indices),
    uvs: new Float32Array(uvs),
  };
}

/** UV sphere centered at origin with given radius. */
function uvSphere(
  radius: number,
  rings = 10,
  segments = 16,
): { positions: Float32Array; indices: Uint32Array; uvs: Float32Array } {
  const positions: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];
  for (let r = 0; r <= rings; r++) {
    const v = r / rings;
    const phi = v * Math.PI;
    for (let s = 0; s <= segments; s++) {
      const u = s / segments;
      const theta = u * 2 * Math.PI;
      positions.push(
        radius * Math.sin(phi) * Math.cos(theta),
        radius * Math.cos(phi),
        radius * Math.sin(phi) * Math.sin(theta),
      );
      uvs.push(u, v);
    }
  }
  const stride = segments + 1;
  for (let r = 0; r < rings; r++) {
    for (let s = 0; s < segments; s++) {
      const a = r * stride + s;
      const b = a + stride;
      if (r > 0) indices.push(a, a + 1, b);
      if (r < rings - 1) indices.push(a + 1, b + 1, b);
    }
  }
  return {
    positions: new Float32Array(positions),
    indices: new Uint32Array(indices),
    uvs: new Float32Array(uvs),
  };
}

describe("bakeMeshSdf", () => {
  test("computes accurate signed distance and closest-point UV for a closed split-vertex cube", () => {
    const { positions, indices, uvs } = splitVertexUnitCube();
    const sdf = bakeMeshSdf(positions, indices, uvs, { resolution: 16 });
    expect(sdf).not.toBeNull();
    if (!sdf) return;
    expect(sdf.flags & 1).toBe(0);
    expect(sdf.dims).toEqual([16, 16, 16]);

    const center = sampleBakedSdfCpu(sdf, 0, 0, 0);
    expect(center.dist).toBeCloseTo(-0.5, 1);

    const outside = sampleBakedSdfCpu(sdf, 0, 0, 0.7);
    expect(outside.dist).toBeCloseTo(0.2, 1);
    expect(outside.u).toBeCloseTo(0.5, 1);
    expect(outside.v).toBeCloseTo(0.5, 1);

    const cornerUv = sampleBakedSdfCpu(sdf, 0.35, 0.35, 0.6);
    expect(cornerUv.u).toBeGreaterThan(0.7);
    expect(cornerUv.v).toBeGreaterThan(0.7);
  });

  test("computes accurate signed distance for a closed sphere", () => {
    const { positions, indices, uvs } = uvSphere(1.0);
    const sdf = bakeMeshSdf(positions, indices, uvs, { resolution: 16 });
    expect(sdf).not.toBeNull();
    if (!sdf) return;
    expect(sdf.flags & 1).toBe(0);

    expect(sampleBakedSdfCpu(sdf, 0, 0, 0).dist).toBeLessThan(-0.8);
    expect(Math.abs(sampleBakedSdfCpu(sdf, 1.0, 0, 0).dist)).toBeLessThan(0.15);
    expect(sampleBakedSdfCpu(sdf, 1.35, 0, 0).dist).toBeCloseTo(0.35, 1);
  });

  test("thickens an open single-sided plane into a stable shell with negative core and positive exterior", () => {
    const positions = new Float32Array([-1, 0, -1, 1, 0, -1, 1, 0, 1, -1, 0, 1]);
    const indices = new Uint32Array([0, 2, 1, 0, 3, 2]);
    const uvs = new Float32Array([0, 0, 1, 0, 1, 1, 0, 1]);
    const sdf = bakeMeshSdf(positions, indices, uvs, { resolution: 16 });
    expect(sdf).not.toBeNull();
    if (!sdf) return;
    expect(sdf.flags & 1).toBe(1);

    const onPlane = sampleBakedSdfCpu(sdf, 0, 0, 0);
    expect(onPlane.dist).toBeLessThan(0);
    expect(onPlane.u).toBeCloseTo(0.5, 1);
    expect(onPlane.v).toBeCloseTo(0.5, 1);

    const above = sampleBakedSdfCpu(sdf, 0, 0.4, 0);
    expect(above.dist).toBeGreaterThan(0.15);
  });

  test("produces byte-identical output across repeated bakes and round-trips through encodeBakedMesh", async () => {
    const { positions, indices, uvs } = splitVertexUnitCube();
    const first = bakeMeshSdf(positions, indices, uvs, { resolution: 12 });
    const second = bakeMeshSdf(positions, indices, uvs, { resolution: 12 });
    expect(first).toEqual(second);
    if (!first) return;

    const voxel = unpackMeshSdfVoxel(first.voxels[0] ?? 0, first.maxDist);
    expect(voxel.dist).toBeGreaterThan(0);

    const clustered = await bakeMesh(
      { positions, uvs, sections: [{ material: "icicle.material:test", indices }] },
      { sdfResolution: 12 },
    );
    expect(clustered.sdfs).toHaveLength(1);
    expect(clustered.sdfs?.[0]).toEqual(first);

    const encoded = encodeBakedMesh({
      ...clustered,
      positions,
      normals: new Float32Array((positions.length / 3) * 7),
      attributes: new Uint32Array((positions.length / 3) * 3),
    });
    const decoded = decodeBakedMesh(encoded);
    expect(decoded.sdfs).toEqual(clustered.sdfs);
  });
});
