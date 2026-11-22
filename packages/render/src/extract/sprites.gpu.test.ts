import { createApp, Transform } from "@icicle-engine/core";
import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test, vi } from "vitest";
import { readWords as read } from "../test/decode.ts";
import { Sprite, SpritePlugin, SpritePool } from "./sprites.ts";

test("upload sends the changed records, and the sorted slots and segments only when they change", async () => {
  const session = await createGpuSession(navigator.gpu);
  const app = createApp({ plugins: [SpritePlugin] });
  await app.start();
  const { world } = app;
  const pool = world.resource(SpritePool) as SpritePool;
  pool.drawBucket = (material) => material;
  const at = (z: number, material: number) =>
    world.spawn([Sprite, { material }], [Transform, { translation: [0, 0, z] }]);
  const [a, b, c] = [at(3, 0), at(1, 0), at(2, 1)];
  app.step(0);
  const slot = (e: number) => pool.slotOf(e) as number;

  const first = pool.upload(session);
  const recordWords = pool.records.length / 3;
  expect(await read(session, first.records, 3 * recordWords)).toEqual([...pool.records]);
  expect(await read(session, first.sorted, 3)).toEqual([slot(b), slot(c), slot(a)]);
  // Each segment is its first sorted index and its count.
  expect(await read(session, first.segments, 6)).toEqual([0, 1, 1, 1, 2, 1]);

  const writes = vi.spyOn(session.device.queue, "writeBuffer");
  app.step(0);
  expect(pool.upload(session)).toEqual(first);
  expect(writes).not.toHaveBeenCalled();

  // A tint changes one record and leaves the order alone.
  world.insert(a, Sprite, { color: [1, 0, 0, 1] });
  app.step(0);
  pool.upload(session);
  expect(
    writes.mock.calls.map((call) => [call[0], call[1], (call[2] as Uint32Array).length]),
  ).toEqual([[first.records, 4 * recordWords * slot(a), recordWords]]);
  writes.mockClear();

  // Moving `a` to the back re-sorts it into the first segment.
  world.insert(a, Transform, { translation: [0, 0, 0] });
  app.step(0);
  const moved = pool.upload(session);
  expect(writes.mock.calls.map((call) => call[0])).toEqual([
    moved.records,
    moved.sorted,
    moved.segments,
  ]);
  expect(await read(session, moved.sorted, 3)).toEqual([slot(a), slot(b), slot(c)]);
  expect(await read(session, moved.segments, 4)).toEqual([0, 2, 2, 1]);
  session.device.destroy();
});
