/** The default Golden Image tolerance on a real scene: it catches a small change to the lighting. */
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { definePlugin } from "@icicle-engine/core";
import { compareImages, decodePng, loadGame, runHeadless } from "@icicle-engine/host-node";
import { ForwardPlus } from "@icicle-engine/render";
import { afterAll, beforeAll, expect, test } from "vitest";

const project = fileURLToPath(new URL("../examples/showcase/", import.meta.url));
type Rgb = [number, number, number];
const sun: Rgb = [2.6, 2.5, 2.3];

let out: string;
beforeAll(async () => {
  out = await mkdtemp(join(tmpdir(), "icicle-tolerance-"));
});
afterAll(async () => {
  await rm(out, { recursive: true, force: true });
});

/** The showcase's first frame, as its `start` Golden Image shows it, under a sun of `sunColor`. */
async function start(name: string, sunColor: Rgb) {
  const game = definePlugin({
    name: "tolerance",
    requires: [await loadGame(join(project, "src/game.ts"))],
    build() {},
    start({ world }) {
      const forwardPlus = world.resource(ForwardPlus);
      if (forwardPlus) forwardPlus.lighting = { ...forwardPlus.lighting, sunColor };
    },
  });
  const result = await runHeadless({
    game,
    scene: join(project, "assets/scenes/main.scene.json"),
    assets: join(project, "assets"),
    seed: 7,
    executor: "single",
    shots: [{ frame: 1, name }],
    out,
    log: { write: () => true },
  });
  expect(result.errors).toEqual([]);
  return decodePng(await readFile(join(out, `${name}.png`)));
}

test("by the default tolerance the showcase's start shot matches its Golden Image, but not under a sun 5% dimmer or 5% bluer", async () => {
  const golden = decodePng(await readFile(join(project, "__golden__/start.png")));
  expect(compareImages(await start("same", sun), golden).match).toBe(true);
  const dimmer = sun.map((c) => c * 0.95) as Rgb;
  expect(compareImages(await start("dimmer", dimmer), golden).match).toBe(false);
  const bluer: Rgb = [sun[0], sun[1], sun[2] * 1.05];
  expect(compareImages(await start("bluer", bluer), golden).match).toBe(false);
}, 60_000);
