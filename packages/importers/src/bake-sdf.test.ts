import { type BakedMeshSdf, decodeBakedMesh, encodeBakedMesh } from "@icicle-engine/render";
import { describe, expect, test, vi } from "vitest";
import { bakeMesh } from "./bake-mesh.ts";
import { bakeMeshSdf, soup } from "./corpus.fixture.ts";

/** Unpacked voxel distance (meters) and closest-surface UV0. */
interface UnpackedSdfVoxel {
  readonly dist: number;
  readonly u: number;
  readonly v: number;
}

const clamp = (v: number, lo: number, hi: number) => Math.max(lo, Math.min(hi, v));

/** Unpacks a packed Mesh SDF voxel into signed distance (meters) and UV0. */
function unpackMeshSdfVoxel(voxel: number, maxDist: number): UnpackedSdfVoxel {
  const raw = (voxel << 16) >> 16;
  const dist = (Math.max(-32767, raw) / 32767) * maxDist;
  const u = ((voxel >>> 16) & 0xff) / 255;
  const v = ((voxel >>> 24) & 0xff) / 255;
  return { dist, u, v };
}

/** Trilinearly samples a `BakedMeshSdf` in local space on the CPU (nearest-voxel UV). */
function sampleBakedSdfCpu(sdf: BakedMeshSdf, x: number, y: number, z: number): UnpackedSdfVoxel {
  const [dx, dy, dz] = sdf.dims;
  const [minX, minY, minZ] = sdf.min;
  const [maxX, maxY, maxZ] = sdf.max;
  const sx = maxX - minX;
  const sy = maxY - minY;
  const sz = maxZ - minZ;
  // Clamp to the center of the outermost voxels so exterior points extend smoothly at unit slope.
  const hx = 0.5 * (sx / dx);
  const hy = 0.5 * (sy / dy);
  const hz = 0.5 * (sz / dz);
  const cx = clamp(x, minX + hx, maxX - hx);
  const cy = clamp(y, minY + hy, maxY - hy);
  const cz = clamp(z, minZ + hz, maxZ - hz);
  const outer = Math.hypot(x - cx, y - cy, z - cz);

  const fx = ((cx - minX) / sx) * dx - 0.5;
  const fy = ((cy - minY) / sy) * dy - 0.5;
  const fz = ((cz - minZ) / sz) * dz - 0.5;

  const x0 = clamp(Math.floor(fx), 0, dx - 1);
  const y0 = clamp(Math.floor(fy), 0, dy - 1);
  const z0 = clamp(Math.floor(fz), 0, dz - 1);
  const x1 = Math.min(x0 + 1, dx - 1);
  const y1 = Math.min(y0 + 1, dy - 1);
  const z1 = Math.min(z0 + 1, dz - 1);
  const tx = clamp(fx - x0, 0, 1);
  const ty = clamp(fy - y0, 0, 1);
  const tz = clamp(fz - z0, 0, 1);

  const at = (ix: number, iy: number, iz: number) =>
    unpackMeshSdfVoxel(sdf.voxels[(iz * dy + iy) * dx + ix] as number, sdf.maxDist).dist;

  const c00 = at(x0, y0, z0) * (1 - tx) + at(x1, y0, z0) * tx;
  const c10 = at(x0, y1, z0) * (1 - tx) + at(x1, y1, z0) * tx;
  const c01 = at(x0, y0, z1) * (1 - tx) + at(x1, y0, z1) * tx;
  const c11 = at(x0, y1, z1) * (1 - tx) + at(x1, y1, z1) * tx;
  const c0 = c00 * (1 - ty) + c10 * ty;
  const c1 = c01 * (1 - ty) + c11 * ty;
  const dist = c0 * (1 - tz) + c1 * tz + outer;

  const nx = clamp(Math.round(fx), 0, dx - 1);
  const ny = clamp(Math.round(fy), 0, dy - 1);
  const nz = clamp(Math.round(fz), 0, dz - 1);
  const nearest = unpackMeshSdfVoxel(sdf.voxels[(nz * dy + ny) * dx + nx] as number, sdf.maxDist);
  return { dist, u: nearest.u, v: nearest.v };
}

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
  test("computes accurate signed distance and closest-point UV for a closed split-vertex cube", async () => {
    const { positions, indices, uvs } = splitVertexUnitCube();
    const sdf = await bakeMeshSdf(positions, indices, uvs, { resolution: 16 });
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

  test("computes accurate signed distance for a closed sphere", async () => {
    const { positions, indices, uvs } = uvSphere(1.0);
    const sdf = await bakeMeshSdf(positions, indices, uvs, { resolution: 16 });
    expect(sdf).not.toBeNull();
    if (!sdf) return;
    expect(sdf.flags & 1).toBe(0);

    expect(sampleBakedSdfCpu(sdf, 0, 0, 0).dist).toBeLessThan(-0.8);
    expect(Math.abs(sampleBakedSdfCpu(sdf, 1.0, 0, 0).dist)).toBeLessThan(0.15);
    expect(sampleBakedSdfCpu(sdf, 1.35, 0, 0).dist).toBeCloseTo(0.35, 1);
  });

  test("thickens an open single-sided plane into a stable shell with negative core and positive exterior", async () => {
    const positions = new Float32Array([-1, 0, -1, 1, 0, -1, 1, 0, 1, -1, 0, 1]);
    const indices = new Uint32Array([0, 2, 1, 0, 3, 2]);
    const uvs = new Float32Array([0, 0, 1, 0, 1, 1, 0, 1]);
    const sdf = await bakeMeshSdf(positions, indices, uvs, { resolution: 16 });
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

  test.each([
    [10, 3, 0.2],
    [6, 3, 0.1],
    [20, 0.15, 20],
  ])(
    "keeps a closed %s x %s x %s m slab solid with its faces where the Mesh has them",
    async (w, h, d) => {
      const cube = splitVertexUnitCube();
      const size = [w, h, d];
      const positions = cube.positions.map((v, i) => v * (size[i % 3] as number));
      const sdf = await bakeMeshSdf(positions, cube.indices, cube.uvs);
      if (!sdf) throw new Error("no Mesh SDF");
      expect(sdf.flags & 1).toBe(0);
      const thin = size.indexOf(Math.min(...size));
      const at = (offset: number) => {
        const p: [number, number, number] = [0.02, 0.02, 0.02];
        p[thin] = offset;
        return sampleBakedSdfCpu(sdf, ...p).dist;
      };
      const half = (size[thin] as number) / 2;
      expect(at(0)).toBeLessThan(-0.6 * half);
      expect(Math.abs(at(half))).toBeLessThan(0.3 * half);
      expect(at(-half - 0.3)).toBeCloseTo(0.3, 1);
    },
  );

  test("thickens a large open plane by no more than a few centimeters", async () => {
    const positions = new Float32Array([-10, 0, -10, 10, 0, -10, 10, 0, 10, -10, 0, 10]);
    const sdf = await bakeMeshSdf(positions, new Uint32Array([0, 2, 1, 0, 3, 2]));
    if (!sdf) throw new Error("no Mesh SDF");
    expect(sampleBakedSdfCpu(sdf, 0.3, 0, 0.3).dist).toBeLessThan(0);
    expect(sampleBakedSdfCpu(sdf, 0.3, 0.25, 0.3).dist).toBeGreaterThan(0.18);
  });

  test("resolves a large Mesh more finely than a small one", async () => {
    const { positions, indices } = splitVertexUnitCube();
    const size = async (scale: number) => {
      const scaled = positions.map((v) => v * scale);
      return (await bakeMeshSdf(scaled, indices))?.dims[0];
    };
    expect(await size(1)).toBe(16);
    expect(await size(3)).toBe(30);
    expect(await size(100)).toBe(48);
  });

  test("produces byte-identical output across repeated bakes and round-trips through encodeBakedMesh", async () => {
    const { positions, indices, uvs } = splitVertexUnitCube();
    const first = await bakeMeshSdf(positions, indices, uvs, { resolution: 12 });
    const second = await bakeMeshSdf(positions, indices, uvs, { resolution: 12 });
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

test("a Mesh's vertices are copied once for the Mesh SDFs of all its Sections", async () => {
  const { positions, uvs } = soup(200, 0.5);
  const sections = Array.from({ length: 20 }, (_, s) => ({
    material: `m${s}`,
    indices: Uint32Array.from({ length: 30 }, (_, i) => s * 30 + i),
  }));
  const set = vi.spyOn(Object.getPrototypeOf(Uint8Array.prototype), "set");
  const copies = async (sdfResolution: number) => {
    set.mockClear();
    const { sdfs } = await bakeMesh({ positions, uvs, sections }, { sdfResolution });
    const whole = set.mock.calls.filter(([from]) => {
      const { buffer, byteLength } = from as Uint8Array;
      return buffer === positions.buffer && byteLength === positions.byteLength;
    });
    return { count: whole.length, sdfs };
  };
  const without = await copies(0);
  const { count, sdfs } = await copies(4);
  set.mockRestore();
  expect(count).toBe(without.count + 1);
  const alone = await Promise.all(
    sections.map((s) => bakeMeshSdf(positions, s.indices, uvs, { resolution: 4 })),
  );
  expect(alone.every((sdf) => sdf)).toBe(true);
  expect(sdfs).toEqual(alone);
});
