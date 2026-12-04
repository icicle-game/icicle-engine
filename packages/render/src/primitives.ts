import type { MeshData } from "./pools/geometry-pool.ts";

/** Packs UV0 (`f32x2`) + white vertex color (`0xffffffff`) per vertex (3 u32 words / vertex). */
function packAttributes(uvs: readonly (readonly [number, number])[]): Uint32Array {
  const words = new Uint32Array(3 * uvs.length);
  for (let i = 0; i < uvs.length; i++) {
    const uv = uvs[i] as readonly [number, number];
    new Float32Array(words.buffer, 12 * i, 2).set(uv);
    words[3 * i + 2] = 0xffffffff;
  }
  return words;
}

/** Splits indexed triangles into Meshlet Clusters of <= 124 triangles and <= 64 vertices. */
function buildMeshData(
  positions: readonly number[],
  normals: readonly number[],
  uvs: readonly (readonly [number, number])[],
  indices: readonly number[],
  uv1s?: readonly (readonly [number, number])[],
): MeshData {
  const vertCount = positions.length / 3;
  let minX = Number.POSITIVE_INFINITY;
  let minY = Number.POSITIVE_INFINITY;
  let minZ = Number.POSITIVE_INFINITY;
  let maxX = Number.NEGATIVE_INFINITY;
  let maxY = Number.NEGATIVE_INFINITY;
  let maxZ = Number.NEGATIVE_INFINITY;
  for (let i = 0; i < vertCount; i++) {
    const x = positions[i * 3] ?? 0;
    const y = positions[i * 3 + 1] ?? 0;
    const z = positions[i * 3 + 2] ?? 0;
    if (x < minX) minX = x;
    if (y < minY) minY = y;
    if (z < minZ) minZ = z;
    if (x > maxX) maxX = x;
    if (y > maxY) maxY = y;
    if (z > maxZ) maxZ = z;
  }

  // Partition triangles into valid clusters (max 64 unique vertices, max 124 triangles per cluster).
  const clusters: number[] = [];
  const clusterBounds: number[] = [];
  const clusterVertices: number[] = [];
  const clusterTriangles: number[] = [];

  const triCount = Math.floor(indices.length / 3);
  let t = 0;
  while (t < triCount) {
    const localMap = new Map<number, number>();
    const localVerts: number[] = [];
    const localTris: number[] = [];
    let cMinX = Number.POSITIVE_INFINITY;
    let cMinY = Number.POSITIVE_INFINITY;
    let cMinZ = Number.POSITIVE_INFINITY;
    let cMaxX = Number.NEGATIVE_INFINITY;
    let cMaxY = Number.NEGATIVE_INFINITY;
    let cMaxZ = Number.NEGATIVE_INFINITY;

    while (t < triCount && localTris.length / 3 < 124) {
      const i0 = indices[t * 3] as number;
      const i1 = indices[t * 3 + 1] as number;
      const i2 = indices[t * 3 + 2] as number;
      let needed = 0;
      if (!localMap.has(i0)) needed++;
      if (!localMap.has(i1) && i1 !== i0) needed++;
      if (!localMap.has(i2) && i2 !== i0 && i2 !== i1) needed++;
      if (localVerts.length + needed > 64) break;

      for (const idx of [i0, i1, i2]) {
        let local = localMap.get(idx);
        if (local === undefined) {
          local = localVerts.length;
          localMap.set(idx, local);
          localVerts.push(idx);
          const x = positions[idx * 3] ?? 0;
          const y = positions[idx * 3 + 1] ?? 0;
          const z = positions[idx * 3 + 2] ?? 0;
          if (x < cMinX) cMinX = x;
          if (y < cMinY) cMinY = y;
          if (z < cMinZ) cMinZ = z;
          if (x > cMaxX) cMaxX = x;
          if (y > cMaxY) cMaxY = y;
          if (z > cMaxZ) cMaxZ = z;
        }
        localTris.push(local);
      }
      t++;
    }

    const firstVertex = clusterVertices.length;
    const firstTriangle = clusterTriangles.length / 3;
    clusters.push(firstVertex, firstTriangle, localVerts.length, localTris.length / 3);
    for (const v of localVerts) clusterVertices.push(v);
    for (const ti of localTris) clusterTriangles.push(ti);

    const cx = 0.5 * (cMinX + cMaxX);
    const cy = 0.5 * (cMinY + cMaxY);
    const cz = 0.5 * (cMinZ + cMaxZ);
    const r = Math.hypot(cMaxX - cx, cMaxY - cy, cMaxZ - cz);
    clusterBounds.push(cx, cy, cz, r, 0, 0, 0, 0);
  }

  const uv1 = new Float32Array(vertCount * 2);
  if (uv1s) {
    for (let i = 0; i < vertCount; i++) {
      const pair = uv1s[i] as readonly [number, number];
      uv1[i * 2] = pair[0];
      uv1[i * 2 + 1] = pair[1];
    }
  } else {
    const pad = 0.02;
    const span = 1 - 2 * pad;
    for (let i = 0; i < vertCount; i++) {
      const pair = uvs[i] as readonly [number, number];
      uv1[i * 2] = pad + pair[0] * span;
      uv1[i * 2 + 1] = pad + pair[1] * span;
    }
  }

  return {
    bounds: new Float32Array([minX, minY, minZ, maxX, maxY, maxZ]),
    sections: [{ firstCluster: 0, clusterCount: clusters.length / 4 }],
    clusters: new Uint32Array(clusters),
    clusterBounds: new Float32Array(clusterBounds),
    clusterVertices: new Uint32Array(clusterVertices),
    clusterTriangles: new Uint8Array(clusterTriangles),
    positions: new Float32Array(positions),
    normals: new Float32Array(normals),
    attributes: packAttributes(uvs),
    uv1,
  };
}

/** Creates an axis-aligned 3D box mesh centered at the origin with half-extents `(hx, hy, hz)`. */
export function createBoxMesh(hx = 0.5, hy = 0.5, hz = 0.5): MeshData {
  const faces: ReadonlyArray<{
    readonly n: readonly [number, number, number];
    readonly t: readonly [number, number, number];
    readonly verts: readonly (readonly [number, number, number])[];
  }> = [
    // +Z front
    {
      n: [0, 0, 1],
      t: [1, 0, 0],
      verts: [
        [-hx, -hy, hz],
        [hx, -hy, hz],
        [hx, hy, hz],
        [-hx, hy, hz],
      ],
    },
    // -Z back
    {
      n: [0, 0, -1],
      t: [-1, 0, 0],
      verts: [
        [hx, -hy, -hz],
        [-hx, -hy, -hz],
        [-hx, hy, -hz],
        [hx, hy, -hz],
      ],
    },
    // +X right
    {
      n: [1, 0, 0],
      t: [0, 0, -1],
      verts: [
        [hx, -hy, hz],
        [hx, -hy, -hz],
        [hx, hy, -hz],
        [hx, hy, hz],
      ],
    },
    // -X left
    {
      n: [-1, 0, 0],
      t: [0, 0, 1],
      verts: [
        [-hx, -hy, -hz],
        [-hx, -hy, hz],
        [-hx, hy, hz],
        [-hx, hy, -hz],
      ],
    },
    // +Y top
    {
      n: [0, 1, 0],
      t: [1, 0, 0],
      verts: [
        [-hx, hy, hz],
        [hx, hy, hz],
        [hx, hy, -hz],
        [-hx, hy, -hz],
      ],
    },
    // -Y bottom
    {
      n: [0, -1, 0],
      t: [1, 0, 0],
      verts: [
        [-hx, -hy, -hz],
        [hx, -hy, -hz],
        [hx, -hy, hz],
        [-hx, -hy, hz],
      ],
    },
  ];
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: [number, number][] = [];
  const uv1s: [number, number][] = [];
  const indices: number[] = [];
  const faceUvs: readonly [number, number][] = [
    [0, 1],
    [1, 1],
    [1, 0],
    [0, 0],
  ];
  const cellW = 1 / 3;
  const cellH = 1 / 2;
  const padU = 0.03 * cellW;
  const padV = 0.03 * cellH;
  for (let fi = 0; fi < faces.length; fi++) {
    const f = faces[fi] as (typeof faces)[number];
    const col = fi % 3;
    const row = Math.floor(fi / 3);
    const u0 = col * cellW + padU;
    const v0 = row * cellH + padV;
    const su = cellW - 2 * padU;
    const sv = cellH - 2 * padV;
    const base = positions.length / 3;
    for (let i = 0; i < 4; i++) {
      const v = f.verts[i] as readonly [number, number, number];
      const fu = faceUvs[i] as [number, number];
      positions.push(v[0], v[1], v[2]);
      normals.push(f.n[0], f.n[1], f.n[2], f.t[0], f.t[1], f.t[2], 1);
      uvs.push(fu);
      uv1s.push([u0 + fu[0] * su, v0 + fu[1] * sv]);
    }
    indices.push(base, base + 1, base + 2, base, base + 2, base + 3);
  }
  return buildMeshData(positions, normals, uvs, indices, uv1s);
}

/** Creates a UV sphere centered at the origin. */
export function createSphereMesh(radius = 0.5, segments = 24, rings = 16): MeshData {
  const seg = Math.max(4, Math.floor(segments));
  const rng = Math.max(3, Math.floor(rings));
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: [number, number][] = [];
  const indices: number[] = [];

  for (let r = 0; r <= rng; r++) {
    const v = r / rng;
    const theta = Math.PI * v;
    const sinT = Math.sin(theta);
    const cosT = Math.cos(theta);
    for (let s = 0; s <= seg; s++) {
      const u = s / seg;
      const phi = 2 * Math.PI * u;
      const nx = sinT * Math.cos(phi);
      const ny = cosT;
      const nz = -sinT * Math.sin(phi);
      positions.push(nx * radius, ny * radius, nz * radius);
      const tx = -Math.sin(phi);
      const tz = -Math.cos(phi);
      normals.push(nx, ny, nz, tx, 0, tz, 1);
      uvs.push([u, v]);
    }
  }
  for (let r = 0; r < rng; r++) {
    for (let s = 0; s < seg; s++) {
      const a = r * (seg + 1) + s;
      const b = a + seg + 1;
      indices.push(a, b, a + 1, a + 1, b, b + 1);
    }
  }
  return buildMeshData(positions, normals, uvs, indices);
}

/** Creates a horizontal XZ plane facing `+Y`, centered at the origin. */
export function createPlaneMesh(width = 1, depth = 1, subdivX = 1, subdivZ = 1): MeshData {
  const sx = Math.max(1, Math.floor(subdivX));
  const sz = Math.max(1, Math.floor(subdivZ));
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: [number, number][] = [];
  const indices: number[] = [];

  for (let iz = 0; iz <= sz; iz++) {
    const v = iz / sz;
    const z = (v - 0.5) * depth;
    for (let ix = 0; ix <= sx; ix++) {
      const u = ix / sx;
      const x = (u - 0.5) * width;
      positions.push(x, 0, z);
      normals.push(0, 1, 0, 1, 0, 0, 1);
      uvs.push([u, v]);
    }
  }
  for (let iz = 0; iz < sz; iz++) {
    for (let ix = 0; ix < sx; ix++) {
      const a = iz * (sx + 1) + ix;
      const b = a + sx + 1;
      indices.push(a, b, a + 1, a + 1, b, b + 1);
    }
  }
  return buildMeshData(positions, normals, uvs, indices);
}

/** Creates a vertical Y-axis capsule mesh matching `Collider` / `CharacterController` geometry. */
export function createCapsuleMesh(
  radius = 0.35,
  halfHeight = 0.55,
  segments = 20,
  hemiRings = 6,
): MeshData {
  const seg = Math.max(4, Math.floor(segments));
  const hr = Math.max(2, Math.floor(hemiRings));
  const totalRings = hr * 2 + 1;
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: [number, number][] = [];
  const indices: number[] = [];

  for (let r = 0; r <= totalRings; r++) {
    const isTop = r <= hr;
    const theta = isTop
      ? (Math.PI * 0.5 * r) / hr
      : Math.PI * 0.5 + (Math.PI * 0.5 * (r - hr - 1)) / hr;
    const yOffset = isTop ? halfHeight : -halfHeight;
    const sinT = Math.sin(theta);
    const cosT = Math.cos(theta);
    const v = r / totalRings;
    for (let s = 0; s <= seg; s++) {
      const u = s / seg;
      const phi = 2 * Math.PI * u;
      const nx = sinT * Math.cos(phi);
      const ny = cosT;
      const nz = -sinT * Math.sin(phi);
      positions.push(nx * radius, ny * radius + yOffset, nz * radius);
      normals.push(nx, ny, nz, -Math.sin(phi), 0, -Math.cos(phi), 1);
      uvs.push([u, v]);
    }
  }
  for (let r = 0; r < totalRings; r++) {
    for (let s = 0; s < seg; s++) {
      const a = r * (seg + 1) + s;
      const b = a + seg + 1;
      indices.push(a, b, a + 1, a + 1, b, b + 1);
    }
  }
  return buildMeshData(positions, normals, uvs, indices);
}
