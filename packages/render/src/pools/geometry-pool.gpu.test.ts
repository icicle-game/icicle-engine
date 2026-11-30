import { createGpuSession, type GpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { decode } from "../test/decode.ts";
import { GeometryPool, geometryLibrary, type MeshData } from "./geometry-pool.ts";
import { encodeOctahedral } from "./octahedral.ts";

/** Every attribute of the vertex labelled `n` is derived from `n`. */
const attributes = (n: number) => ({
  position: [n, n + 0.25, n + 0.5],
  normal: [n + 1, n + 2, n + 3],
  tangent: [n + 4, n + 5, n + 6, -1],
  outline: n + 7,
  uv: [n + 8, n + 9],
  color: [n % 256, 1, 2, 255],
});

/** A Mesh whose vertex `i` carries the attributes of label `labels[i]`. */
function mesh(labels: number[], parts: Omit<MeshData, "positions" | "normals" | "attributes">) {
  const words = new Uint32Array(3 * labels.length);
  const floats = new Float32Array(words.buffer);
  labels.forEach((n, i) => {
    const a = attributes(n);
    floats.set(a.uv, 3 * i);
    words[3 * i + 2] = new Uint32Array(new Uint8Array(a.color).buffer)[0] as number;
  });
  return {
    ...parts,
    positions: new Float32Array(labels.flatMap((n) => attributes(n).position)),
    normals: new Float32Array(
      labels.flatMap((n) => [...attributes(n).normal, ...attributes(n).tangent]),
    ),
    outlineNormals: new Uint32Array(labels.map((n) => attributes(n).outline)),
    attributes: words,
  };
}

const quad = mesh([0, 1, 2, 3], {
  bounds: new Float32Array([0, 0, 0, 2, 4, 4]),
  sections: [{ firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 4, 2]),
  clusterBounds: new Float32Array([1, 2, 3, 4, 5, 6, 7, 8]),
  clusterVertices: new Uint32Array([0, 1, 2, 3]),
  // Six bytes: the next Mesh's triangles start after two bytes of padding.
  clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
});
const twoSections = mesh([10, 11, 12], {
  bounds: new Float32Array([-1, -1, -1, 1, 1, 1]),
  sections: [
    { firstCluster: 0, clusterCount: 1 },
    { firstCluster: 1, clusterCount: 1 },
  ],
  clusters: new Uint32Array([0, 0, 3, 1, 3, 3, 3, 1]),
  clusterBounds: new Float32Array([
    ...[11, 12, 13, 14, 15, 16, 17, 18],
    ...[21, 22, 23, 24, 25, 26, 27, 28],
  ]),
  clusterVertices: new Uint32Array([0, 1, 2, 2, 1, 0]),
  clusterTriangles: new Uint8Array([0, 1, 2, 0, 1, 2]),
});

const perCorner = 17;
const perDraw = 8 + 3 * perCorner;

/** Per draw: the Cluster's bounds, then every attribute of its first triangle's three corners. */
async function firstTriangles(
  session: GpuSession,
  pool: GeometryPool,
  draws: readonly (readonly [cluster: number, vertexBase: number, staticVertexBase?: number])[],
) {
  const main = /* wgsl */ `
import icicle_geometry::{cluster, cluster_bounds, cluster_vertex, position, normal, tangent, outline_normal, uv, color};

@group(0) @binding(0) var<storage, read> geometry: array<u32>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;

const draws = array(${draws.map(([c, v, s = v]) => `vec3u(${c}u, ${v}u, ${s}u)`).join(", ")});

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let draw = draws[id.x];
  let c = cluster(&geometry, draw.x);
  let b = cluster_bounds(&geometry, draw.x);
  var o = id.x * ${perDraw}u;
  for (var k = 0u; k < 4u; k++) { out[o + k] = b.sphere[k]; out[o + 4u + k] = b.cone[k]; }
  o += 8u;
  for (var corner = 0u; corner < 3u; corner++) {
    let k = cluster_vertex(&geometry, c, corner);
    let v = draw.y + k;
    let p = position(&geometry, v); let n = normal(&geometry, v); let t = tangent(&geometry, v);
    let tc = uv(&geometry, draw.z + k); let col = color(&geometry, draw.z + k) * 255.0;
    let values = array<f32, ${perCorner}>(p.x, p.y, p.z, n.x, n.y, n.z, t.x, t.y, t.z, t.w,
      f32(outline_normal(&geometry, v)), tc.x, tc.y, round(col.x), round(col.y), round(col.z), round(col.w));
    for (var k = 0u; k < ${perCorner}u; k++) { out[o + k] = values[k]; }
    o += ${perCorner}u;
  }
}
`;
  return decode(
    session,
    [geometryLibrary],
    main,
    [pool.buffer],
    draws.length,
    draws.length * perDraw,
  );
}

const corner = (n: number): number[] => {
  const a = attributes(n);
  return [...a.position, ...a.normal, ...a.tangent, a.outline, ...a.uv, ...a.color];
};
const draw = (bounds: number[], labels: number[]) => [...bounds, ...labels.flatMap(corner)];

test("Meshes in the Geometry Pool read back through their Clusters, also after the pool grows", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);
  const a = pool.add(quad);
  const b = pool.add(twoSections);
  // The box as given, and its bounding sphere: its center and half its diagonal.
  expect(a).toEqual({
    vertexBase: 0,
    staticVertexBase: 0,
    vertexCount: 4,
    aabb: [0, 0, 0, 2, 4, 4],
    bounds: [1, 2, 2, 3],
    sections: [{ firstCluster: 0, clusterCount: 1, leafClusterCount: 1 }],
  });
  expect(b.vertexBase).toBe(4);
  expect(b.sections).toEqual([
    { firstCluster: 1, clusterCount: 1, leafClusterCount: 1 },
    { firstCluster: 2, clusterCount: 1, leafClusterCount: 1 },
  ]);
  const expected = [
    ...draw([1, 2, 3, 4, 5, 6, 7, 8], [0, 1, 2]),
    ...draw([11, 12, 13, 14, 15, 16, 17, 18], [10, 11, 12]),
    // The second Section's Cluster lists the vertices in reverse.
    ...draw([21, 22, 23, 24, 25, 26, 27, 28], [12, 11, 10]),
  ];
  const draws = [
    [0, 0],
    [1, 4],
    [2, 4],
  ] as const;
  expect(await firstTriangles(session, pool, draws)).toEqual(expected);

  // Far more vertices than the pool starts with, so every stream moves.
  const big = Array.from({ length: 50_000 }, (_, i) => 1000 + i);
  const c = pool.add(
    mesh(big, {
      bounds: new Float32Array(6),
      sections: [{ firstCluster: 0, clusterCount: 1 }],
      clusters: new Uint32Array([0, 0, 3, 1]),
      clusterBounds: new Float32Array(8),
      clusterVertices: new Uint32Array([0, 25_000, 49_999]),
      clusterTriangles: new Uint8Array([0, 1, 2]),
    }),
  );
  expect(c.vertexBase).toBe(7);
  expect(await firstTriangles(session, pool, [...draws, [3, 7]])).toEqual([
    ...expected,
    ...draw(Array(8).fill(0), [1000, 26_000, 50_999]),
  ]);
  session.device.destroy();
});

test("a released Mesh's ranges take later Meshes that fit, and the Meshes around them keep their data", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);
  const a = pool.add(quad);
  const b = pool.add(twoSections);
  pool.release(a);
  const c = pool.add(twoSections);
  const d = pool.add(quad);
  pool.release(b);
  pool.release(c);
  // Freed neighbours merge: vertices 0..2 of c and 4..6 of b around the 3 that c left.
  const e = pool.add(quad);

  // Each stream fits on its own: c's vertices fit where a's were, its two Clusters did not.
  expect([c.vertexBase, c.sections[0]?.firstCluster]).toEqual([0, 3]);
  expect([d.vertexBase, d.sections[0]?.firstCluster]).toEqual([7, 0]);
  expect([e.vertexBase, e.sections[0]?.firstCluster]).toEqual([0, 1]);
  expect(
    await firstTriangles(session, pool, [
      [0, 7],
      [1, 0],
    ]),
  ).toEqual([
    ...draw([1, 2, 3, 4, 5, 6, 7, 8], [0, 1, 2]),
    ...draw([1, 2, 3, 4, 5, 6, 7, 8], [0, 1, 2]),
  ]);
  session.device.destroy();
});

test("stats count each stream's live, made and largest free room, freed ranges at the end joining the room past it", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);
  pool.add(quad);
  const b = pool.add(twoSections);
  const c = pool.add(quad);
  pool.release(b);
  pool.release(c);

  // Only the first quad is left: 4 vertices, 1 Cluster, 4 slots and 2 triangle words.
  expect(pool.stats()).toEqual({
    bytes: { used: 4 * (12 + 16 * 4 + 24 * 1 + 4 + 2), capacity: 319536 },
    streams: {
      vertices: { used: 4, capacity: 4096, largestFree: 4092 },
      staticVertices: { used: 4, capacity: 4096, largestFree: 4092 },
      clusters: { used: 1, capacity: 256, largestFree: 255 },
      slots: { used: 4, capacity: 4096, largestFree: 4092 },
      triangleWords: { used: 2, capacity: 4096, largestFree: 4094 },
      deformWords: { used: 0, capacity: 0, largestFree: 0 },
      pages: { used: 0, capacity: 0, largestFree: 0 },
    },
    regions: { count: 0, vertices: 0, bytes: 0 },
  });
  session.device.destroy();
});

test("the outline direction is a vertex's Outline Normal, or its normal where the Mesh has none", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);
  const posX = encodeOctahedral(1, 0, 0);
  const negZ = encodeOctahedral(0, 0, -1);
  const outlined = pool.add({
    ...quad,
    outlineNormals: new Uint32Array([posX, negZ, posX, posX]),
  });
  // The next Mesh takes this one's vertices and must not inherit its Outline Normals.
  pool.release(pool.add({ ...quad, outlineNormals: new Uint32Array(4).fill(posX) }));
  const { outlineNormals: _, ...withoutOutlineNormals } = quad;
  const plain = pool.add({
    ...withoutOutlineNormals,
    normals: new Float32Array(Array.from({ length: 4 }, () => [0, 3, 0, 1, 0, 0, 1]).flat()),
  });
  const main = /* wgsl */ `
import icicle_geometry::outline_direction;

@group(0) @binding(0) var<storage, read> geometry: array<u32>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;

const vertices = array(${outlined.vertexBase}u, ${outlined.vertexBase + 1}u, ${plain.vertexBase}u);

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let d = outline_direction(&geometry, vertices[id.x]);
  for (var k = 0u; k < 3u; k++) { out[3u * id.x + k] = d[k]; }
}
`;
  const directions = await decode(session, [geometryLibrary], main, [pool.buffer], 3, 9);
  session.device.destroy();

  expect(plain.vertexBase).toBe(4);
  expect(directions.map((v) => Math.round(v * 1000) / 1000 || 0)).toEqual([
    1, 0, 0, 0, 0, -1, 0, 1, 0,
  ]);
});

test("the second UV set reads back per vertex, and zero where the Mesh has none", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);
  const second = pool.add({ ...quad, uv1: new Float32Array([1, 2, 3, 4, 5, 6, 7, 8]) });
  // The next Mesh takes this one's vertices and must not inherit its second UV set.
  pool.release(pool.add({ ...quad, uv1: new Float32Array(8).fill(9) }));
  const plain = pool.add(quad);
  const main = /* wgsl */ `
import icicle_geometry::uv1;

@group(0) @binding(0) var<storage, read> geometry: array<u32>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;

const vertices = array(${second.staticVertexBase}u, ${second.staticVertexBase + 3}u, ${plain.staticVertexBase}u);

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let uv = uv1(&geometry, vertices[id.x]);
  out[2u * id.x] = uv.x;
  out[2u * id.x + 1u] = uv.y;
}
`;
  const uvs = await decode(session, [geometryLibrary], main, [pool.buffer], 3, 6);
  session.device.destroy();

  expect(plain.staticVertexBase).toBe(4);
  expect(uvs).toEqual([1, 2, 7, 8, 0, 0]);
});

test("an exclusive region takes room only in the streams a Deformer rewrites, and stats count it", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);
  pool.add(quad);
  const region = pool.addRegion(4);
  const b = pool.add(twoSections);

  expect(region).toEqual({ vertexBase: 4 });
  expect([b.vertexBase, b.staticVertexBase]).toEqual([8, 4]);
  expect(await firstTriangles(session, pool, [[1, 8, 4]])).toEqual(
    draw([11, 12, 13, 14, 15, 16, 17, 18], [10, 11, 12]),
  );
  const { streams, regions } = pool.stats();
  expect([streams.vertices.used, streams.staticVertices.used]).toEqual([11, 7]);
  // Positions, normals and tangents, and an Outline Normal: 11 words a vertex.
  expect(regions).toEqual({ count: 1, vertices: 4, bytes: 4 * 4 * 11 });

  pool.release(region);
  expect(pool.stats().regions).toEqual({ count: 0, vertices: 0, bytes: 0 });
  expect(pool.addRegion(3)).toEqual({ vertexBase: 4 });
  session.device.destroy();
});

test("a Mesh whose vertex streams disagree on the vertex count is rejected", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);
  expect(() => pool.add({ ...quad, normals: new Float32Array(7) })).toThrow(
    "normals hold 1 vertices, but positions hold 4",
  );
  session.device.destroy();
});

test("reserveFor and batch coalesce writes across many Meshes into one writeBuffer per stream, including mid-batch grow", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);
  let writeCalls = 0;
  const origWrite = session.device.queue.writeBuffer.bind(session.device.queue);
  session.device.queue.writeBuffer = ((...args: Parameters<typeof origWrite>) => {
    writeCalls++;
    return origWrite(...args);
  }) as typeof origWrite;

  // Reserve enough room up front so 40 meshes fit without mid-batch grows and upload in coalesced writes.
  const count = 40;
  const batchMeshes = Array.from({ length: count }, () => quad);
  pool.reserveFor(batchMeshes);
  writeCalls = 0;

  const added = pool.batch(() => batchMeshes.map((m) => pool.add(m)));

  // 9 active streams (positions, normals, outlineNormals, attributes, clusters, clusterBounds, clusterVertices, triangles, clusterLod);
  // uv1 is skipped on fresh virgin tail memory and deform is absent.
  expect(writeCalls).toBeLessThanOrEqual(10);
  expect(added).toHaveLength(count);
  const firstAdded = added[0];
  const lastAdded = added[count - 1];
  expect(firstAdded && lastAdded).toBeTruthy();
  expect(
    await firstTriangles(session, pool, [
      [firstAdded?.sections[0]?.firstCluster ?? -1, firstAdded?.vertexBase ?? -1],
      [lastAdded?.sections[0]?.firstCluster ?? -1, lastAdded?.vertexBase ?? -1],
    ]),
  ).toEqual([
    ...draw([1, 2, 3, 4, 5, 6, 7, 8], [0, 1, 2]),
    ...draw([1, 2, 3, 4, 5, 6, 7, 8], [0, 1, 2]),
  ]);

  // Mid-batch grow flushes prior pending writes before copying to the bigger buffer.
  const bigVerts = Array.from({ length: 5000 }, (_, i) => 100 + i);
  const bigMesh = mesh(bigVerts, {
    bounds: new Float32Array(6),
    sections: [{ firstCluster: 0, clusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 3, 1]),
    clusterBounds: new Float32Array(8),
    clusterVertices: new Uint32Array([0, 2500, 4999]),
    clusterTriangles: new Uint8Array([0, 1, 2]),
  });
  const [preGrow, postGrow] = pool.batch(() => [pool.add(twoSections), pool.add(bigMesh)]);
  expect(
    await firstTriangles(session, pool, [
      [preGrow.sections[0]?.firstCluster ?? -1, preGrow.vertexBase],
      [postGrow.sections[0]?.firstCluster ?? -1, postGrow.vertexBase],
    ]),
  ).toEqual([
    ...draw([11, 12, 13, 14, 15, 16, 17, 18], [10, 11, 12]),
    ...draw(Array(8).fill(0), [100, 2600, 5099]),
  ]);

  session.device.queue.writeBuffer = origWrite;
  session.device.destroy();
});

test("batch with reserve pre-allocates deformWords in one grow and coalesces deform stream writes", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);
  let grows = 0;
  let writeCalls = 0;
  const origCreateBuffer = session.createBuffer.bind(session);
  const origWrite = session.device.queue.writeBuffer.bind(session.device.queue);
  session.createBuffer = ((...args: Parameters<typeof origCreateBuffer>) => {
    grows++;
    return origCreateBuffer(...args);
  }) as typeof origCreateBuffer;
  session.device.queue.writeBuffer = ((...args: Parameters<typeof origWrite>) => {
    writeCalls++;
    return origWrite(...args);
  }) as typeof origWrite;

  const wordsPerMesh = 32;
  const count = 16;
  const deformedMeshes: MeshData[] = Array.from({ length: count }, (_, i) => ({
    ...quad,
    deform: Uint32Array.from({ length: wordsPerMesh }, (_, w) => 1000 * (i + 1) + w),
  }));

  const added = pool.batch(() => deformedMeshes.map((m) => pool.add(m)), {
    reserve: deformedMeshes,
  });

  // One grow up front for all 512 deformWords, plus 1 header write + 10 active streams coalesced.
  expect(grows).toBe(1);
  expect(writeCalls).toBeLessThanOrEqual(11);
  expect(pool.stats().streams.deformWords).toEqual({
    used: count * wordsPerMesh,
    capacity: count * wordsPerMesh,
    largestFree: 0,
  });
  expect(added.map((m) => m.deform)).toEqual(
    Array.from({ length: count }, (_, i) => i * wordsPerMesh),
  );

  // Read back deform stream words from the first and last Mesh on the GPU.
  const firstDeform = added[0]?.deform ?? -1;
  const lastDeform = added[count - 1]?.deform ?? -1;
  const main = /* wgsl */ `
import icicle_geometry::word;

@group(0) @binding(0) var<storage, read> geometry: array<u32>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;

const offsets = array(${firstDeform}u, ${firstDeform + wordsPerMesh - 1}u, ${lastDeform}u, ${lastDeform + wordsPerMesh - 1}u);

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  out[id.x] = f32(word(&geometry, 8u, offsets[id.x]));
}
`;
  expect(await decode(session, [geometryLibrary], main, [pool.buffer], 4, 4)).toEqual([
    1000,
    1000 + wordsPerMesh - 1,
    1000 * count,
    1000 * count + wordsPerMesh - 1,
  ]);

  session.createBuffer = origCreateBuffer;
  session.device.queue.writeBuffer = origWrite;
  session.device.destroy();
});

test("batch with reserve skips growing when the combined reservation exceeds the Residency Budget, so add enforces per-Mesh limits", async () => {
  const session = await createGpuSession(navigator.gpu);
  // Room for the initial 4096 vertices (319532 bytes) plus a small deform stream, but not a 5000-vertex Mesh.
  const pool = new GeometryPool(session, { budget: 332_000 });
  const bigVerts = Array.from({ length: 5000 }, (_, i) => i);
  const oversized = mesh(bigVerts, {
    bounds: new Float32Array(6),
    sections: [{ firstCluster: 0, clusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 3, 1]),
    clusterBounds: new Float32Array(8),
    clusterVertices: new Uint32Array([0, 1, 2]),
    clusterTriangles: new Uint8Array([0, 1, 2]),
  });

  const beforeBuffer = pool.buffer;
  let refused = false;
  const kept = pool.batch(
    () => {
      const ok = pool.add(quad);
      try {
        pool.add(oversized);
      } catch (error) {
        if (!(error instanceof RangeError)) throw error;
        refused = true;
      }
      return ok;
    },
    { reserve: [quad, oversized] },
  );

  expect(pool.buffer).toBe(beforeBuffer);
  expect(refused).toBe(true);
  expect(kept.vertexBase).toBe(0);
  expect(pool.stats().streams.vertices.used).toBe(4);
  session.device.destroy();
});

test("cluster_lod reads explicit Stream 10 LOD records and backfills single-root defaults when omitted", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);

  const explicitLod = new Uint32Array(12);
  const explicitF32 = new Float32Array(explicitLod.buffer);
  explicitF32.set([10, 20, 30, 4, 11, 21, 31, 8, 0.25, 1.5], 0);
  explicitLod[10] = 2 | 0x200 | (7 << 16);
  explicitLod[11] = 42;

  const a = pool.add({ ...quad, clusterLod: explicitLod });
  const b = pool.add(twoSections);

  const main = /* wgsl */ `
import icicle_geometry::cluster_lod;

@group(0) @binding(0) var<storage, read> geometry: array<u32>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;

const ids = array(${a.sections[0]?.firstCluster}u, ${b.sections[0]?.firstCluster}u, ${b.sections[1]?.firstCluster}u);

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let l = cluster_lod(&geometry, ids[id.x]);
  let o = 12u * id.x;
  for (var k = 0u; k < 4u; k++) {
    out[o + k] = l.lod_sphere[k];
    out[o + 4u + k] = l.parent_sphere[k];
  }
  out[o + 8u] = l.lod_error;
  out[o + 9u] = l.parent_error;
  out[o + 10u] = f32(l.packed_meta);
  out[o + 11u] = f32(l.packed_pages);
}
`;
  const readback = await decode(session, [geometryLibrary], main, [pool.buffer], 3, 36);
  session.device.destroy();

  expect(readback.slice(0, 12)).toEqual([
    10,
    20,
    30,
    4,
    11,
    21,
    31,
    8,
    0.25,
    1.5,
    2 | 0x200 | (7 << 16),
    42,
  ]);
  // Backfilled defaults copy cullSphere to both lodSphere and parentSphere, lodError=0, parentError=-1, meta=isLeaf|isRoot (0x300).
  expect(readback.slice(12, 24)).toEqual([11, 12, 13, 14, 11, 12, 13, 14, 0, -1, 0x300, 0]);
  expect(readback.slice(24, 36)).toEqual([21, 22, 23, 24, 21, 22, 23, 24, 0, -1, 0x300, 0]);
});

test("add of a streamed Mesh, mountPage, unmountPage, releasePage, and vertex_bases manage Stream 11 pages cleanly", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new GeometryPool(session);

  // Two-cluster streamed mesh: Cluster 0 in Page 0 (root), Cluster 1 in Page 1 (child).
  const clusterLod = new Uint32Array(24);
  const lodF32 = new Float32Array(clusterLod.buffer);
  lodF32.set([0, 0, 0, 2, 0, 0, 0, 2, 1.0, -1], 0);
  clusterLod[10] = 1 | 0x200; // level 1, isRoot
  clusterLod[11] = 0 | (1 << 16); // localPage=0, childPage=1
  lodF32.set([0, 0, 0, 1, 0, 0, 0, 2, 0, 1.0], 12);
  clusterLod[22] = 0 | 0x100; // level 0, isLeaf
  clusterLod[23] = 1 | (0xffff << 16); // localPage=1, childPage=none

  const resident = pool.add({
    bounds: [0, 0, 0, 5, 5, 0],
    sections: [{ firstCluster: 0, clusterCount: 2, leafClusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 3, 1, 0, 0, 3, 1]),
    clusterBounds: new Float32Array([0, 0, 0, 2, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 1, 0]),
    clusterLod,
    clusterVertices: new Uint32Array([0, 1, 2]),
    clusterTriangles: new Uint8Array([0, 1, 2]),
    positions: new Float32Array([1, 2, 3, 4, 5, 6, 7, 8, 9]),
    normals: new Float32Array(21).fill(1),
    attributes: new Uint32Array(9),
    streaming: {
      pages: [
        { section: 0, clusterOffset: 0, clusterCount: 1, vertexCount: 3, deps: [], chunkId: "" },
        {
          section: 0,
          clusterOffset: 1,
          clusterCount: 1,
          vertexCount: 3,
          deps: [0],
          chunkId: "mesh/0/page-1.bin",
        },
      ],
    },
  });

  expect(resident.pageBase).toBe(0);
  expect(resident.pageCount).toBe(2);
  expect(pool.usedPages).toBe(2);

  const probeShader = (clusterIdx: number) => /* wgsl */ `
import icicle_geometry::{cluster, cluster_vertex, position, page_is_resident, vertex_bases};
@group(0) @binding(0) var<storage, read> geometry: array<u32>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;
@compute @workgroup_size(1) fn main() {
  out[0] = select(0.0, 1.0, page_is_resident(&geometry, ${resident.pageBase}u));
  out[1] = select(0.0, 1.0, page_is_resident(&geometry, ${(resident.pageBase ?? 0) + 1}u));
  let c = cluster(&geometry, ${clusterIdx}u);
  let vb = vertex_bases(&geometry, ${clusterIdx}u, ${resident.pageBase}u, ${resident.vertexBase}u, ${resident.staticVertexBase}u);
  let p = position(&geometry, vb.x + cluster_vertex(&geometry, c, 0u));
  out[2] = p.x;
  out[3] = p.y;
  out[4] = p.z;
}
`;

  // Before mounting Page 1: Page 0 is resident, Page 1 is not, Cluster 0 reads Page 0 vertex 0 = (1, 2, 3).
  const before = await decode(session, [geometryLibrary], probeShader(0), [pool.buffer], 1, 5);
  expect(before).toEqual([1, 0, 1, 2, 3]);

  // Mount Page 1 with distinct vertex positions (10, 20, 30).
  const page1 = {
    positions: new Float32Array([10, 20, 30, 11, 21, 31, 12, 22, 32]),
    normals: new Float32Array(21).fill(1),
    attributes: new Uint32Array(9),
    clusterVertices: new Uint32Array([0, 1, 2]),
    clusterTriangles: new Uint8Array([0, 1, 2]),
    clusterOffsets: new Uint32Array([0, 0, 3, 1]),
  };
  expect(pool.wouldFitPage(page1)).toBe(true);
  const alloc = pool.mountPage(resident, 1, page1);
  expect(alloc.bytes).toBe(4 * (16 * 3 + 3 + 1));
  expect(pool.stats().streams.vertices.used).toBe(6);

  // After mounting Page 1: both pages are resident and Cluster 1 reads Page 1 vertex 0 = (10, 20, 30).
  const afterMount = await decode(session, [geometryLibrary], probeShader(1), [pool.buffer], 1, 5);
  expect(afterMount).toEqual([1, 1, 10, 20, 30]);

  // Unmount Page 1: immediately marked non-resident on GPU; bytes stay allocated until releasePage.
  pool.unmountPage(resident, 1);
  const afterUnmount = await decode(
    session,
    [geometryLibrary],
    probeShader(0),
    [pool.buffer],
    1,
    5,
  );
  expect(afterUnmount).toEqual([1, 0, 1, 2, 3]);
  expect(pool.stats().streams.vertices.used).toBe(6);

  // Deferred release frees Page 1's ranges back to the pool.
  pool.releasePage(alloc);
  expect(pool.stats().streams.vertices.used).toBe(3);
  session.device.destroy();
});
