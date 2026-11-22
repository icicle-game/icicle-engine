import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { expect, test } from "vitest";
import { nodeHost } from "./node-host.ts";
import { decodePng } from "./png.ts";

test("the Node Host is named node", () => {
  expect(nodeHost().name).toBe("node");
});

test("the Node Host writes an image as a PNG file, making the directories on its path", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-host-"));
  const image = { width: 2, height: 1, data: new Uint8Array([1, 2, 3, 4, 250, 251, 252, 253]) };
  const path = join(dir, "out", "shot.png");
  await nodeHost().writeImage?.(path, image);
  expect(decodePng(await readFile(path))).toEqual(image);
  await rm(dir, { recursive: true });
});
