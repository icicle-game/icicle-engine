import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { decode } from "../test/decode.ts";
import { InstancePool, type InstanceRecord, instancePoolLibrary } from "./instance-pool.ts";

const fields = 23;
const main = /* wgsl */ `
import icicle_instance_pool::Instance;

@group(0) @binding(0) var<storage, read> instances: array<Instance>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let i = instances[id.x];
  let o = id.x * ${fields}u;
  for (var r = 0u; r < 3u; r++) {
    for (var c = 0u; c < 4u; c++) { out[o + 4u * r + c] = i.world[r][c]; }
  }
  for (var k = 0u; k < 4u; k++) { out[o + 12u + k] = i.bounds[k]; }
  out[o + 16u] = f32(i.first_cluster);
  out[o + 17u] = f32(i.cluster_count);
  out[o + 18u] = f32(i.material);
  out[o + 19u] = f32(i.flags);
  out[o + 20u] = f32(i.deform_vertex_base);
  out[o + 21u] = f32(i.static_vertex_base);
  out[o + 22u] = f32(i.instance_data);
}
`;

/** A record whose every number is distinct and derived from `n`. */
const record = (n: number): InstanceRecord => ({
  world: Array.from({ length: 12 }, (_, i) => n * 100 + i + 0.5),
  bounds: [n, n + 1, n + 2, n + 3],
  firstCluster: n + 10,
  clusterCount: n + 11,
  material: n + 12,
  flags: n + 13,
  deformVertexBase: n + 14,
  staticVertexBase: n + 15,
  instanceData: n + 16,
});
const flat = (r: InstanceRecord): number[] => [
  ...Array.from(r.world),
  ...Array.from(r.bounds),
  r.firstCluster,
  r.clusterCount,
  r.material,
  r.flags,
  r.deformVertexBase,
  r.staticVertexBase,
  r.instanceData,
];

test("the GPU reads back each record as written, and an upload writes only changed records", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new InstancePool();
  pool.allocate(10, 2);
  pool.allocate(20, 1);
  for (const slot of [0, 1, 2]) pool.write(slot, record(slot));
  pool.upload(session);

  const writes = vi.spyOn(session.device.queue, "writeBuffer");
  pool.write(2, record(7));
  pool.free(10);
  const buffer = pool.upload(session);
  // Freed slots 0 and 1 are zeroed, then slot 2 is rewritten: 3 records of 96 bytes in one run.
  expect(writes.mock.calls.map((c) => [c[1], (c[2] as Uint32Array).byteLength])).toEqual([
    [0, 3 * 96],
  ]);
  writes.mockClear();
  pool.upload(session);
  expect(writes).not.toHaveBeenCalled();

  const out = await decode(session, [instancePoolLibrary], main, [buffer], 3, 3 * fields);
  session.device.destroy();
  expect(out).toEqual([...Array(2 * fields).fill(0), ...flat(record(7))]);
});
