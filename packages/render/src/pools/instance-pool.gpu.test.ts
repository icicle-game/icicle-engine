import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { decode, readInstances } from "../test/decode.ts";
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
  leafClusterCount: n + 17,
  sdfId: n + 18,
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
  leafClusterCount: 0,
  sdfId: 0,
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
  // Freed slots 0 and 1 are zeroed, then slot 2 is rewritten: 3 records of 112 bytes in one run.
  expect(writes.mock.calls.map((c) => [c[1], (c[2] as Uint32Array).byteLength])).toEqual([
    [0, 3 * 112],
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
  // A record is 28 words (112 bytes).
  expect(size).toBeGreaterThanOrEqual(112);
});

test("upload coalesces dirty runs across 32-slot bitset word boundaries without uploading clean gaps", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new InstancePool();
  for (let i = 0; i < 80; i++) {
    pool.allocate(i, 1);
    pool.write(i, record(i));
  }
  pool.upload(session);

  const writes = vi.spyOn(session.device.queue, "writeBuffer");
  // Touch slots 30..65 (spans word 0 tail, full word 1, and word 2 head) plus isolated slot 75.
  for (let s = 30; s <= 65; s++) pool.write(s, record(s + 100));
  pool.write(75, record(999));
  const buffer = pool.upload(session);

  expect(writes.mock.calls.map((c) => [c[1], (c[2] as Uint32Array).byteLength])).toEqual([
    [30 * 112, 36 * 112],
    [75 * 112, 112],
  ]);

  const back = await readInstances(session, buffer, 80);
  session.device.destroy();
  expect(back[29]).toEqual(record(29));
  expect(back[30]).toEqual(record(130));
  expect(back[65]).toEqual(record(165));
  expect(back[66]).toEqual(record(66));
  expect(back[75]).toEqual(record(999));
});

test("uploadPrevWorlds provides a GPU mat3x4f array matching each slot's previous-frame transform", async () => {
  const session = await createGpuSession(navigator.gpu);
  const pool = new InstancePool();
  const a = pool.allocate(1, 1);
  const b = pool.allocate(2, 1);
  const wA0 = [1, 0, 0, 1, 0, 1, 0, 2, 0, 0, 1, 3];
  const wB0 = [1, 0, 0, 4, 0, 1, 0, 5, 0, 0, 1, 6];
  const wA1 = [1, 0, 0, 9, 0, 1, 0, 8, 0, 0, 1, 7];
  pool.write(a, { ...record(0), world: wA0 });
  pool.write(b, { ...record(1), world: wB0 });
  pool.advancePrevWorlds();
  pool.uploadPrevWorlds(session);

  // Frame 1 moves slot `a`; GPU prevWorlds holds wA0 until the next frame.
  pool.writeWorld(a, 1, wA1);
  pool.advancePrevWorlds();
  const writes = vi.spyOn(session.device.queue, "writeBuffer");
  const prevBuf1 = pool.uploadPrevWorlds(session);
  expect(writes).not.toHaveBeenCalled();

  const readPrev = (buf: GPUBuffer) =>
    decode(
      session,
      [],
      /* wgsl */ `
@group(0) @binding(0) var<storage, read> prev: array<mat3x4f>;
@group(0) @binding(1) var<storage, read_write> out: array<f32>;
@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let m = prev[id.x];
  for (var r = 0u; r < 3u; r++) {
    for (var c = 0u; c < 4u; c++) { out[id.x * 12u + r * 4u + c] = m[r][c]; }
  }
}
`,
      [buf],
      2,
      24,
    );
  expect(await readPrev(prevBuf1)).toEqual([...wA0, ...wB0]);

  // Next frame: slot `a` stops moving, advancePrevWorlds copies wA1 and uploads only slot `a` (48 B).
  pool.advancePrevWorlds();
  const prevBuf2 = pool.uploadPrevWorlds(session);
  expect(writes.mock.calls.map((c) => [c[1], (c[2] as Float32Array).byteLength])).toEqual([
    [0, 48],
  ]);
  expect(await readPrev(prevBuf2)).toEqual([...wA1, ...wB0]);

  // Moving in two frames running, the previous transform is each time the one of the frame before.
  pool.writeWorld(a, 1, wB0);
  pool.advancePrevWorlds();
  expect(await readPrev(pool.uploadPrevWorlds(session))).toEqual([...wA1, ...wB0]);
  pool.writeWorld(a, 1, wA0);
  pool.advancePrevWorlds();
  expect(await readPrev(pool.uploadPrevWorlds(session))).toEqual([...wB0, ...wB0]);

  // A redraw moves no previous transform: the next advancing frame's is the last advancing frame's own.
  pool.writeWorld(a, 1, wA1);
  expect(await readPrev(pool.uploadPrevWorlds(session))).toEqual([...wB0, ...wB0]);
  pool.advancePrevWorlds();
  expect(await readPrev(pool.uploadPrevWorlds(session))).toEqual([...wA0, ...wB0]);
  pool.advancePrevWorlds();
  expect(await readPrev(pool.uploadPrevWorlds(session))).toEqual([...wA1, ...wB0]);

  // A freed slot is zeroed, and reused it starts at its new transform.
  pool.free(1);
  expect(await readPrev(pool.uploadPrevWorlds(session))).toEqual([...Array(12).fill(0), ...wB0]);
  expect(pool.allocate(3, 1)).toBe(a);
  pool.write(a, { ...record(2), world: wA1 });
  pool.advancePrevWorlds();
  expect(await readPrev(pool.uploadPrevWorlds(session))).toEqual([...wA1, ...wB0]);

  // Also when a redraw moves it in the frame it appeared in.
  pool.writeWorld(a, 1, wA0);
  pool.advancePrevWorlds();
  expect(await readPrev(pool.uploadPrevWorlds(session))).toEqual([...wA1, ...wB0]);
  session.device.destroy();
});
