import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, beforeEach, expect, test, vi } from "vitest";
import { compareImages, expectGolden } from "./golden.ts";
import { decodePng, encodePng, type RgbaImage } from "./png.ts";

/** A `width`×1 image of one color, with the pixels at `odd` set to `other`. */
function strip(width: number, color: number[], odd: Record<number, number[]> = {}): RgbaImage {
  const data = new Uint8Array(width * 4);
  for (let x = 0; x < width; x++) data.set(odd[x] ?? color, x * 4);
  return { width, height: 1, data };
}

const grey = [100, 100, 100, 255];

test("images that differ only within the per-pixel threshold match", () => {
  // The default threshold is 2/255.
  const result = compareImages(strip(10, grey), strip(10, grey, { 3: [102, 100, 99, 255] }));
  expect(result).toMatchObject({ match: true, diffRatio: 0 });
  expect(result.maxDelta).toBeCloseTo(2 / 255);
  expect(
    compareImages(strip(10, grey), strip(10, grey, { 3: [103, 100, 100, 255] })),
  ).toMatchObject({ diffRatio: 0.1 });
});

test("too many pixels past the threshold make a mismatch, and the diff marks them red", () => {
  // The default ratio is 0.5%.
  const actual = strip(200, grey, { 7: [255, 100, 100, 255], 8: [0, 0, 0, 255] });
  const result = compareImages(actual, strip(200, grey));
  expect(result).toMatchObject({ match: false, diffRatio: 0.01, maxDelta: 155 / 255 });
  expect([...result.diff.data.subarray(7 * 4, 9 * 4)]).toEqual([255, 0, 0, 255, 255, 0, 0, 255]);
  expect(compareImages(actual, strip(200, grey), { ratio: 0.01 }).match).toBe(true);
  expect(compareImages(strip(200, grey, { 7: [0, 0, 0, 255] }), strip(200, grey)).match).toBe(true);
});

test("images of different sizes never match", () => {
  expect(compareImages(strip(2, grey), strip(3, grey))).toMatchObject({
    match: false,
    diffRatio: 1,
  });
});

let dir: string;
beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-golden-"));
});
afterEach(async () => {
  vi.unstubAllEnvs();
  await rm(dir, { recursive: true, force: true });
});

test("an image within tolerance of its Golden Image matches and writes nothing", async () => {
  await writeFile(join(dir, "start.png"), encodePng(strip(4, grey)));
  const result = await expectGolden(strip(4, grey), join(dir, "start.png"));
  expect(result).toEqual({ status: "match", diffRatio: 0, maxDelta: 0 });
});

test("a mismatch writes the actual and diff images beside the Golden Image", async () => {
  await writeFile(join(dir, "start.png"), encodePng(strip(4, grey)));
  const actual = strip(4, grey, { 0: [0, 0, 0, 255] });
  const result = await expectGolden(actual, join(dir, "start.png"));
  expect(result).toEqual({
    status: "mismatch",
    diffRatio: 0.25,
    maxDelta: 100 / 255,
    actualPath: join(dir, "start.actual.png"),
    diffPath: join(dir, "start.diff.png"),
  });
  expect(decodePng(await readFile(join(dir, "start.actual.png")))).toEqual(actual);
  const diff = decodePng(await readFile(join(dir, "start.diff.png")));
  expect([...diff.data.subarray(0, 4)]).toEqual([255, 0, 0, 255]);
});

test("a missing Golden Image is reported and the actual image written for review", async () => {
  const result = await expectGolden(strip(4, grey), join(dir, "end.png"));
  expect(result).toEqual({
    status: "missing",
    diffRatio: 1,
    maxDelta: 1,
    actualPath: join(dir, "end.actual.png"),
  });
  expect(decodePng(await readFile(join(dir, "end.actual.png")))).toEqual(strip(4, grey));
});

test("ICICLE_UPDATE_GOLDEN=1 rewrites the Golden Image", async () => {
  vi.stubEnv("ICICLE_UPDATE_GOLDEN", "1");
  await writeFile(join(dir, "start.png"), encodePng(strip(4, grey)));
  const actual = strip(4, grey, { 0: [0, 0, 0, 255] });
  const result = await expectGolden(actual, join(dir, "sub", "start.png"));
  expect(result).toMatchObject({ status: "updated" });
  expect(decodePng(await readFile(join(dir, "sub", "start.png")))).toEqual(actual);
});

test("a custom comparer decides the match", async () => {
  await writeFile(join(dir, "start.png"), encodePng(strip(4, grey)));
  const result = await expectGolden(strip(4, [0, 0, 0, 255]), join(dir, "start.png"), {
    compare: (a, b) => ({ ...compareImages(a, b), match: true }),
  });
  expect(result.status).toBe("match");
});

test("a Golden Image or actual image rewritten while it is read is always read whole", async () => {
  const image = { width: 64, height: 64, data: new Uint8Array(64 * 64 * 4).fill(7) };
  const golden = join(dir, "start.png");
  const readsWhileRewritten = async (path: string) => {
    await expectGolden(image, golden);
    const writes = Array.from({ length: 20 }, () => expectGolden(image, golden));
    const reads = Array.from({ length: 200 }, async () => decodePng(await readFile(path)));
    const [, read] = await Promise.all([Promise.all(writes), Promise.all(reads)]);
    for (const r of read) expect(r).toEqual(image);
  };
  await readsWhileRewritten(join(dir, "start.actual.png"));
  vi.stubEnv("ICICLE_UPDATE_GOLDEN", "1");
  await readsWhileRewritten(golden);
});
