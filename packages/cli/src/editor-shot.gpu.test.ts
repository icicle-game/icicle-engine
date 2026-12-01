import { execFile, spawn } from "node:child_process";
import { once } from "node:events";
import { existsSync } from "node:fs";
import { mkdtemp, readdir, readFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { decodePng, type RgbaImage } from "@icicle-engine/host-node";
import { beforeEach, expect, test } from "vitest";

const adapter = process.env.ICICLE_GPU === "hardware" ? "hardware" : "software";

let dir: string;
beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-editor-shot-"));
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

/** How many distinct colors the image has, so a flat fill counts 1. */
function colors(img: RgbaImage): number {
  const seen = new Set<number>();
  for (let i = 0; i < img.data.length; i += 4) {
    seen.add(new DataView(img.data.buffer, img.data.byteOffset + i, 4).getUint32(0));
  }
  return seen.size;
}

interface Shot {
  readonly locale: string;
  readonly theme: string;
  readonly state: string;
  readonly uiScale: number;
  readonly path: string;
  readonly selection: readonly string[];
  readonly play: string;
}

const shoot = async (out: string, ...args: string[]): Promise<Shot[]> =>
  JSON.parse(
    (await node("./bin.ts", "editor-shot", "--demo", "--out", out, "--adapter", adapter, ...args))
      .stdout,
  ).shots;

test("editor-shot --demo shoots the Editor App on the App Host: a PNG of the asked size per theme and state, the state set through editor.run_command, the Project left as it was", {
  timeout: 300_000,
}, async () => {
  const projectState = fileURLToPath(new URL("../../../templates/3d/.icicle", import.meta.url));
  const hadProjectState = existsSync(projectState);
  const shots = await shoot(
    dir,
    "--size",
    "960x540",
    "--theme",
    "glacier,glacier-light",
    "--state",
    "default,selected",
  );
  expect(shots.map((s) => s.path).sort()).toEqual(
    ["glacier-default", "glacier-light-default", "glacier-light-selected", "glacier-selected"].map(
      (n) => join(dir, `${n}.png`),
    ),
  );
  expect(existsSync(projectState)).toBe(hadProjectState);
  const selections = (state: string) =>
    shots.filter((s) => s.state === state).map((s) => s.selection);
  expect(selections("default")).toEqual([[], []]);
  expect(selections("selected")).toEqual([["cube"], ["cube"]]);

  const dark = await png(join(dir, "glacier-default.png"));
  const light = await png(join(dir, "glacier-light-default.png"));
  expect([dark.width, dark.height, light.width, light.height]).toEqual([960, 540, 960, 540]);
  expect(colors(dark)).toBeGreaterThan(100);
  expect(meanLuma(dark)).toBeLessThan(meanLuma(light) - 10);

  // --ui-scale lays the Editor out in fewer logical pixels and draws it larger, at the same size.
  await shoot(join(dir, "scaled"), "--size", "960x540", "--theme", "glacier", "--ui-scale", "1.5");
  const scaled = await png(join(dir, "scaled", "glacier-default.png"));
  expect([scaled.width, scaled.height]).toEqual([960, 540]);
  expect(changed(dark, scaled)).toBeGreaterThan(0.01);
});

test("editor-shot play-viewport pauses Play through the Editor, so the shot shows Play paused", {
  timeout: 300_000,
}, async () => {
  const shots = await shoot(
    dir,
    "--size",
    "960x540",
    "--theme",
    "glacier",
    "--state",
    "play-viewport",
  );
  expect(shots.map((s) => [s.state, s.play])).toEqual([["play-viewport", "paused"]]);
});

test("editor-shot --scale shoots the logical size at each UI scale, named by scale", {
  timeout: 300_000,
}, async () => {
  const shots = await shoot(dir, "--size", "480x270", "--theme", "glacier", "--scale", "1,2");
  expect(shots.map((s) => [s.uiScale, s.path])).toEqual([
    [1, join(dir, "glacier-default@1x.png")],
    [2, join(dir, "glacier-default@2x.png")],
  ]);
  const at1 = await png(join(dir, "glacier-default@1x.png"));
  const at2 = await png(join(dir, "glacier-default@2x.png"));
  expect([at1.width, at1.height, at2.width, at2.height]).toEqual([480, 270, 960, 540]);
  expect(colors(at2)).toBeGreaterThan(100);
});

test("editor-shot --locale all shoots each Editor locale, a locale other than en-US named by its prefix", {
  timeout: 300_000,
}, async () => {
  const shots = await shoot(dir, "--size", "480x270", "--theme", "glacier", "--locale", "all");
  expect(shots.map((s) => [s.locale, s.path])).toEqual([
    ["en-US", join(dir, "glacier-default.png")],
    ["zh-CN", join(dir, "zh-CN-glacier-default.png")],
    ["en-XA", join(dir, "en-XA-glacier-default.png")],
  ]);
  const en = await png(join(dir, "glacier-default.png"));
  expect(changed(en, await png(join(dir, "zh-CN-glacier-default.png")))).toBeGreaterThan(0);
  expect(changed(en, await png(join(dir, "en-XA-glacier-default.png")))).toBeGreaterThan(0);
});

test("editor-shot poses a state that points at the Editor's UI alike in every locale", {
  timeout: 300_000,
}, async () => {
  const shots = await shoot(
    dir,
    "--size",
    "960x600",
    "--theme",
    "glacier",
    "--locale",
    "zh-CN",
    "--state",
    "menu,drag,selected",
  );
  expect(shots.map((s) => s.state)).toEqual(["menu", "drag", "selected"]);
});

test("editor-shot poses hover and focus through editor.input: the focus state draws the Viewport's focus ring", {
  timeout: 300_000,
}, async () => {
  // The stats HUD's live frame times would differ between the shots.
  await shoot(
    dir,
    "--size",
    "960x600",
    "--theme",
    "glacier",
    "--state",
    "default,hover,focus",
    "--hide-stats",
  );
  const plain = await png(join(dir, "glacier-default.png"));
  const focused = await png(join(dir, "glacier-focus.png"));
  expect(changed(plain, focused)).toBeGreaterThan(0.005);
  expect(changed(plain, await png(join(dir, "glacier-hover.png")))).toBeLessThan(0.005);
});

test("editor-shot poses a Tooltip: the pointer rests on the Viewport's Maximize button until its Tooltip shows", {
  timeout: 300_000,
}, async () => {
  await shoot(dir, "--size", "960x600", "--theme", "glacier", "--state", "default,tooltip");
  const plain = await png(join(dir, "glacier-default.png"));
  expect(changed(plain, await png(join(dir, "glacier-tooltip.png")))).toBeGreaterThan(0.01);
});

test("editor-shot prototype poses the prototype's default shot: the last Entity selected, Assets on the first folder, the Move tool's Tooltip", {
  timeout: 300_000,
}, async () => {
  const shots = await shoot(
    dir,
    "--size",
    "960x600",
    "--theme",
    "glacier",
    "--state",
    "selected,prototype",
  );
  expect(shots.map((s) => s.selection)).toEqual([["cube"], ["cube"]]);
  const selected = await png(join(dir, "glacier-selected.png"));
  expect(changed(selected, await png(join(dir, "glacier-prototype.png")))).toBeGreaterThan(0.01);
});

test.each(["SIGINT", "SIGTERM"] as const)(
  "editor-shot ended by %s leaves nothing in the temporary directory",
  async (signal) => {
    const bin = fileURLToPath(new URL("./bin.ts", import.meta.url));
    const args = [bin, "editor-shot", "--demo", "--out", join(dir, "out"), "--adapter", adapter];
    const child = spawn(process.execPath, args, {
      env: { ...process.env, TMPDIR: dir },
      stdio: "ignore",
    });
    const ended = once(child, "exit");
    const roots = async () => (await readdir(dir)).filter((name) => name.startsWith("icicle-"));
    await expect.poll(roots, { timeout: 30_000 }).toHaveLength(1);
    child.kill(signal);
    expect(await ended).toEqual([null, signal]);
    expect(await roots()).toEqual([]);
  },
);
