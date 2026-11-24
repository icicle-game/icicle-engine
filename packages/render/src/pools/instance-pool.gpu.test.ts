import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { readInstances } from "../test/decode.ts";
import { InstancePool, type InstanceRecord } from "./instance-pool.ts";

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
const zero: InstanceRecord = {
  world: Array(12).fill(0),
  bounds: [0, 0, 0, 0],
  firstCluster: 0,
  clusterCount: 0,
  material: 0,
  flags: 0,
  deformVertexBase: 0,
  staticVertexBase: 0,
  instanceData: 0,
};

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

  const records = await readInstances(session, buffer, 3);
  session.device.destroy();
  expect(records).toEqual([zero, zero, record(7)]);
});

test("an empty pool uploads a buffer that holds one record, the least a shader binds", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { size } = new InstancePool().upload(session);
  session.device.destroy();
  // A record is 24 words.
  expect(size).toBeGreaterThanOrEqual(96);
});
