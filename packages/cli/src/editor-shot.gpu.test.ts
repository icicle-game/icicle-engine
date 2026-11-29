import { execFile } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { decodePng, type RgbaImage } from "@icicle-engine/host-node";
import { afterEach, beforeEach, expect, test } from "vitest";

const adapter = process.env.ICICLE_GPU === "hardware" ? "hardware" : "software";

let dir: string;
beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-editor-shot-"));
});
afterEach(async () => {
  await rm(dir, { recursive: true, force: true });
});

// In a process of its own, as people run it: Node loads the Project's Game as it ships.
const node = (script: string, ...args: string[]) =>
  promisify(execFile)(process.execPath, [fileURLToPath(new URL(script, import.meta.url)), ...args]);

const png = async (path: string) => decodePng(await readFile(path));

/** The share of pixels whose color differs between two images of one size. */
function changed(a: RgbaImage, b: RgbaImage): number {
  let n = 0;
  for (let i = 0; i < a.data.length; i += 4) {
    if (a.data.subarray(i, i + 4).some((v, k) => v !== b.data[i + k])) n++;
  }
  return n / (a.width * a.height);
}

function meanLuma(img: RgbaImage): number {
  let sum = 0;
  for (let i = 0; i < img.data.length; i += 4) {
    const [r = 0, g = 0, b = 0] = img.data.subarray(i, i + 3);
    sum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
  }
  return sum / (img.width * img.height);
}

test("editor-shot --demo writes a PNG of the asked size per theme and state, with FreeType text instead of the 5x7 fallback, and leaves the Project as it was", {
  timeout: 300_000,
}, async () => {
  const projectState = fileURLToPath(new URL("../../../templates/3d/.icicle", import.meta.url));
  const hadProjectState = existsSync(projectState);
  const { stdout } = await node(
    "./bin.ts",
    "editor-shot",
    "--demo",
    "--out",
    dir,
    "--size",
    "960x540",
    "--theme",
    "glacier,glacier-light",
    "--state",
    "default,selected",
    "--adapter",
    adapter,
  );
  expect(JSON.parse(stdout).shots.map((s: { path: string }) => s.path)).toEqual(
    ["glacier-default", "glacier-selected", "glacier-light-default", "glacier-light-selected"].map(
      (n) => join(dir, `${n}.png`),
    ),
  );
  expect(existsSync(projectState)).toBe(hadProjectState);

  const dark = await png(join(dir, "glacier-default.png"));
  const light = await png(join(dir, "glacier-light-default.png"));
  expect([dark.width, dark.height, light.width, light.height]).toEqual([960, 540, 960, 540]);
  expect(meanLuma(dark)).toBeLessThan(meanLuma(light) - 40);
  expect(changed(dark, await png(join(dir, "glacier-selected.png")))).toBeGreaterThan(0.01);

  // The same shot on a Host without a glyph rasterizer draws every glyph with the 5x7 fallback.
  await node("./test/shoot-without-rasterizer.ts", join(dir, "fallback"), adapter);
  const fallback = await png(join(dir, "fallback", "glacier-default.png"));
  expect(changed(dark, fallback)).toBeGreaterThan(0.01);
});
