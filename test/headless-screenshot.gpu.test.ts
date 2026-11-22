import { copyFile, mkdir, mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { decodePng, runHeadless } from "@icicle-engine/host-node";
import { expect, test } from "vitest";
import Game from "./relay-page/game-render.ts";
import Scene from "./relay-page/game-scene.ts";

test("a Headless run's shots are render.screenshot PNGs on disk, compared with Golden Images", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-shots-"));
  const golden = join(dir, "golden");
  await mkdir(golden);
  const run = () =>
    runHeadless({
      game: Game,
      shots: [{ frame: 2, name: "end" }],
      out: join(dir, "out"),
      golden,
      configure: { "icicle.render": { width: 8, height: 4 } },
      log: { write() {} },
    });

  const first = await run();
  expect(first).toMatchObject({
    exitCode: 1,
    shots: [
      {
        name: "end",
        frame: 2,
        path: join(dir, "out", "end.png"),
        width: 8,
        height: 4,
        likelyBlank: false,
        golden: { status: "missing" },
      },
    ],
  });
  const image = decodePng(await readFile(join(dir, "out", "end.png")));
  expect([...image.data.subarray(0, 4)]).toEqual([255, 128, 0, 255]);
  expect([...image.data.subarray(28, 32)]).toEqual([0, 0, 0, 0]);

  await copyFile(join(dir, "out", "end.png"), join(golden, "end.png"));
  expect(await run()).toMatchObject({ exitCode: 0, shots: [{ golden: { status: "match" } }] });
  await rm(dir, { recursive: true });
});

test("a Headless run renders the default render Plugins' forward+ and 2D Views, as the Browser Host does", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-shots-"));
  const result = await runHeadless({
    game: Scene,
    frames: 3,
    shots: [{ frame: 3, name: "scene" }],
    out: dir,
    configure: { "icicle.render": { width: 16, height: 8 } },
    log: { write() {} },
  });
  expect(result).toMatchObject({ shots: [{ name: "scene", likelyBlank: false }] });
  await rm(dir, { recursive: true });
});
