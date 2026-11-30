import type { Nullable } from "@icicle-engine/core";
import { createGpuSession, createRenderGraph } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import type { BakedMesh } from "../pools/baked-mesh.ts";
import { GeometryPool, geometryLibrary } from "../pools/geometry-pool.ts";
import { InstancePool, type InstanceRecord } from "../pools/instance-pool.ts";
import { decodeOctahedral, encodeOctahedral } from "../pools/octahedral.ts";
import { decode, readInstances } from "../test/decode.ts";
import { createDeformer, deformData } from "./deformer.ts";

type Affine = number[]; // row-major 3×4

const mul = (a: Affine, b: Affine): Affine =>
  [0, 1, 2].flatMap((r) =>
    [0, 1, 2, 3].map(
      (c) =>
        (a[4 * r] as number) * (b[c] as number) +
        (a[4 * r + 1] as number) * (b[4 + c] as number) +
        (a[4 * r + 2] as number) * (b[8 + c] as number) +
        (c === 3 ? (a[4 * r + 3] as number) : 0),
    ),
  );
const apply = (m: Affine, v: readonly number[], w: number): [number, number, number] =>
  [0, 1, 2].map(
    (r) =>
      (m[4 * r] as number) * (v[0] as number) +
      (m[4 * r + 1] as number) * (v[1] as number) +
      (m[4 * r + 2] as number) * (v[2] as number) +
      (m[4 * r + 3] as number) * w,
  ) as [number, number, number];
const normalize = (v: number[]): number[] => {
  const l = Math.hypot(...v);
  return v.map((x) => x / l);
};
const dot = (a: number[], b: number[]) => a.reduce((s, x, i) => s + x * (b[i] as number), 0);
const invert = (m: Affine): Affine => {
  // A rotation times a uniform scale `s`, then a translation.
  const s2 = dot([m[0], m[4], m[8]] as number[], [m[0], m[4], m[8]] as number[]);
  const r = [0, 1, 2].flatMap((i) => [0, 1, 2].map((j) => (m[4 * j + i] as number) / s2));
  const t = [0, 1, 2].map((i) => -dot(r.slice(3 * i, 3 * i + 3), [m[3], m[7], m[11]] as number[]));
  return [0, 1, 2].flatMap((i) => [...r.slice(3 * i, 3 * i + 3), t[i] as number]);
};
const rotateZ = (deg: number, s = 1, t = [0, 0, 0]): Affine => {
  const [c, n] = [Math.cos((deg * Math.PI) / 180) * s, Math.sin((deg * Math.PI) / 180) * s];
  return [c, -n, 0, t[0], n, c, 0, t[1], 0, 0, s, t[2]] as Affine;
};
const rotateY = (deg: number, t = [0, 0, 0]): Affine => {
  const [c, n] = [Math.cos((deg * Math.PI) / 180), Math.sin((deg * Math.PI) / 180)];
  return [c, 0, n, t[0], 0, 1, 0, t[1], -n, 0, c, t[2]] as Affine;
};
/** Column-major 4×4 of an affine, as glTF stores inverse bind matrices. */
const columnMajor = (m: Affine): number[] =>
  [0, 1, 2, 3].flatMap((c) => [m[c], m[4 + c], m[8 + c], c === 3 ? 1 : 0] as number[]);

const normals = [
  [0, 0, 1],
  [0, 0.6, 0.8],
  [0, 0, 1],
  [0.6, 0, 0.8],
];
/** Two triangles skinned to two local joints, with two sparse Morph Targets. */
const quad: BakedMesh = {
  bounds: new Float32Array([0, 0, 0, 1, 1, 0]),
  sections: [{ material: "icicle.material:m", firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 4, 2]),
  clusterBounds: new Float32Array(8),
  clusterVertices: new Uint32Array([0, 1, 2, 3]),
  clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
  positions: new Float32Array([0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0]),
  normals: new Float32Array(
    normals.flatMap((n, i) => {
      // Orthogonal to the normal, the second one mirrored.
      const t = normalize([n[2] as number, 0, -(n[0] as number)]);
      return [...n, ...t, i === 1 ? -1 : 1];
    }),
  ),
  outlineNormals: new Uint32Array([
    encodeOctahedral(0, 0, 1),
    encodeOctahedral(1, 0, 1),
    0x80008000,
    encodeOctahedral(0, -1, 1),
  ]),
  attributes: new Uint32Array(12),
  joints: new Uint16Array([0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0]),
  weights: new Uint16Array([
    65535, 0, 0, 0, 32768, 32767, 0, 0, 65535, 0, 0, 0, 16384, 49151, 0, 0,
  ]),
  skin: {
    joints: ["a", "b"],
    skeletonIndices: new Uint32Array([2, 0]),
    inverseBindMatrices: new Float32Array([
      ...columnMajor(rotateZ(0, 1, [-1, 0, 0])),
      ...columnMajor(rotateZ(-90, 1, [0, -1, 0])),
    ]),
  },
  morphTargets: [
    { name: "smile", weight: 0 },
    { name: "blink", weight: 0 },
  ],
  morphDeltas: {
    offsets: new Uint32Array([0, 1, 3, 3, 4]),
    targets: new Uint8Array([0, 0, 1, 1]),
    positions: new Float32Array([0, 0, 0.5, 0.2, 0, 0, 0, 0.4, 0, 0, 0, -1]),
    normals: new Float32Array([0.1, 0, 0, 0, 0, 0.3, 0, -0.2, 0, 0.5, 0, 0]),
  },
};

/** The Skeleton's joint worlds, the instance's world and the Morph Target weights it is posed with. */
const skeleton: Affine[] = [rotateZ(30, 1.5, [0, 2, 0]), rotateZ(0), rotateZ(45, 1, [3, 1, -1])];
const world = rotateY(30, [5, 0, 0]);
const weights = [0.5, 0.25];

/**
 * The posed vertices as the Deformer contract says: Morph Targets add up, the tangent is made
 * orthogonal to the new normal, then each vertex is skinned by its blended palette
 * `inverse(world) × joint world × inverse bind`, normals and Outline Normals by its linear part.
 */
function reference(mesh: BakedMesh) {
  const out = {
    positions: [] as number[][],
    normals: [] as number[][],
    tangents: [] as number[][],
    outlines: [] as Nullable<number[]>[],
  };
  const deltas = mesh.morphDeltas as NonNullable<BakedMesh["morphDeltas"]>;
  const skin = mesh.skin as NonNullable<BakedMesh["skin"]>;
  const palette = [0, 1].map((j) => {
    const ibm = Array.from(skin.inverseBindMatrices.subarray(16 * j, 16 * j + 16));
    const bind = [0, 1, 2].flatMap((r) => [0, 1, 2, 3].map((c) => ibm[4 * c + r] as number));
    return mul(invert(world), mul(skeleton[skin.skeletonIndices?.[j] as number] as Affine, bind));
  });
  for (let v = 0; v < mesh.positions.length / 3; v++) {
    let p = Array.from(mesh.positions.subarray(3 * v, 3 * v + 3));
    let n = Array.from(mesh.normals.subarray(7 * v, 7 * v + 3));
    const t = Array.from(mesh.normals.subarray(7 * v + 3, 7 * v + 7));
    for (let d = deltas.offsets[v] as number; d < (deltas.offsets[v + 1] as number); d++) {
      const w = weights[deltas.targets[d] as number] as number;
      p = p.map((x, k) => x + w * (deltas.positions[3 * d + k] as number));
      n = n.map((x, k) => x + w * (deltas.normals[3 * d + k] as number));
    }
    n = normalize(n);
    const t3 = normalize(t.slice(0, 3).map((x, k) => x - (n[k] as number) * dot(n, t)));
    const m = Array(12).fill(0) as Affine;
    for (let i = 0; i < 4; i++) {
      const w = (mesh.weights?.[4 * v + i] as number) / 65535;
      const joint = palette[mesh.joints?.[4 * v + i] as number] as Affine;
      for (let k = 0; k < 12; k++) m[k] = (m[k] as number) + w * (joint[k] as number);
    }
    const packed = mesh.outlineNormals?.[v] as number;
    out.positions.push(apply(m, p, 1));
    out.normals.push(normalize(apply(m, n, 0)));
    out.tangents.push([...normalize(apply(m, t3, 0)), t[3] as number]);
    out.outlines.push(
      packed === 0x80008000
        ? null
        : decodeOctahedral(encodeOctahedral(...apply(m, decodeOctahedral(packed), 0))),
    );
  }
  return out;
}

const close = (actual: number[], expected: number[]) =>
  actual.every((x, i) => Math.abs(x - (expected[i] as number)) < 1e-4) || actual;

const other: InstanceRecord = {
  world: [1, 0, 0, 7, 0, 1, 0, 8, 0, 0, 1, 9],
  bounds: [1, 2, 3, 4],
  firstCluster: 5,
  clusterCount: 1,
  material: 2,
  flags: 0,
  deformVertexBase: 3,
  staticVertexBase: 3,
  instanceData: 0,
  leafClusterCount: 1,
  sdfId: 0,
};

test("icicle.deform adds Morph Targets then skins into the exclusive region, and icicle.deform.bounds writes the posed bounds back", async () => {
  const session = await createGpuSession(navigator.gpu);
  const geometry = new GeometryPool(session);
  const instances = new InstancePool();
  const mesh = geometry.add({ ...quad, deform: deformData(quad) });
  const deformer = createDeformer({ session, geometry, instances });
  instances.allocate(1, 1);
  instances.write(0, other);
  const slot = instances.allocate(2, 1);
  const region = deformer.place(2, mesh) as number;
  instances.write(slot, {
    ...other,
    world,
    bounds: mesh.bounds,
    deformVertexBase: region,
    flags: 1,
  });
  instances.upload(session);
  deformer.pose({
    joints: new Float32Array(skeleton.flat()),
    weights: new Float32Array(weights),
    instances: new Map([[2, { world, joints: 0, weights: 0 }]]),
  });
  const graph = createRenderGraph(session, { features: deformer.features });
  await session.pipelines.ready();
  graph.render([]);

  expect(region).not.toBe(mesh.vertexBase);
  const posed = await decode(
    session,
    [geometryLibrary],
    /* wgsl */ `
import icicle_geometry::{position, normal, tangent, outline_normal, outline_direction, no_outline_normal};
@group(0) @binding(0) var<storage, read> geometry: array<u32>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;
@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let v = ${region}u + id.x;
  let p = position(&geometry, v); let n = normal(&geometry, v); let t = tangent(&geometry, v);
  let o = outline_direction(&geometry, v);
  let none = f32(outline_normal(&geometry, v) == no_outline_normal);
  let values = array<f32, 14>(p.x, p.y, p.z, n.x, n.y, n.z, t.x, t.y, t.z, t.w, o.x, o.y, o.z, none);
  for (var k = 0u; k < 14u; k++) { out[14u * id.x + k] = values[k]; }
}
`,
    [geometry.buffer],
    4,
    56,
  );
  const expected = reference(quad);
  for (let v = 0; v < 4; v++) {
    const at = (k: number, n: number) => posed.slice(14 * v + k, 14 * v + k + n);
    expect(close(at(0, 3), expected.positions[v] as number[])).toBe(true);
    expect(close(at(3, 3), expected.normals[v] as number[])).toBe(true);
    expect(close(at(6, 4), expected.tangents[v] as number[])).toBe(true);
    const outline = expected.outlines[v];
    // A vertex without an Outline Normal keeps none, so outlines follow its posed normal.
    if (outline === null) expect(at(13, 1)).toEqual([1]);
    else expect(close(at(10, 3), outline as number[])).toBe(true);
  }

  const lo = [0, 1, 2].map((k) => Math.min(...expected.positions.map((p) => p[k] as number)));
  const hi = [0, 1, 2].map((k) => Math.max(...expected.positions.map((p) => p[k] as number)));
  const sphere = [
    ...lo.map((x, k) => (x + (hi[k] as number)) / 2),
    Math.hypot(...lo.map((x, k) => (hi[k] as number) - x)) / 2,
  ];
  const [unchanged, deformed] = await readInstances(session, instances.upload(session), 2);
  expect(unchanged).toEqual(other);
  expect(close(deformed?.bounds as number[], sphere)).toBe(true);
  session.device.destroy();
});

test("buffers the poses outgrow double, so one Entity more does not make them again", async () => {
  const session = await createGpuSession(navigator.gpu);
  const geometry = new GeometryPool(session);
  const deformer = createDeformer({ session, geometry, instances: new InstancePool() });
  const mesh = geometry.add({ ...quad, deform: deformData(quad) });
  const made = vi.spyOn(session, "createBuffer");
  const pose = (entities: number) => {
    made.mockClear();
    deformer.place(entities, mesh);
    deformer.pose({
      joints: new Float32Array(16 * entities),
      weights: new Float32Array(8 * entities),
      instances: new Map(),
    });
    return made.mock.calls.length;
  };
  expect([1, 2, 3, 4, 5].map(pose)).toEqual([3, 0, 3, 0, 0]);
  session.device.destroy();
});
