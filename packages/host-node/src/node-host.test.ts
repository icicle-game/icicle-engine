import { mkdir, mkdtemp, readdir, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import {
  AssetKindKind,
  AssetSourceKind,
  createApp,
  definePlugin,
  type Importer,
  ImporterKind,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { fileAssetSource } from "./file-asset-source.ts";
import { nodeHost } from "./node-host.ts";
import { decodePng } from "./png.ts";

test("the Node Host keeps the Import Cache in .icicle/cache under its root, so a later App loads from it without importing", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-host-"));
  await mkdir(join(dir, "assets"));
  await writeFile(join(dir, "assets/a.txt"), "ab");
  let runs = 0;
  const upper: Importer<object> = {
    id: "game.upper",
    version: 1,
    extensions: [".txt"],
    produces: ["game.text"],
    settings: { json: {}, check: () => undefined },
    defaults: {},
    async import(ctx) {
      runs++;
      const text = new TextDecoder().decode(await ctx.read(ctx.path));
      return { "": new TextEncoder().encode(text.toUpperCase()) };
    },
  };
  const load = async () => {
    const game = definePlugin({
      name: "game",
      build: (app) =>
        app
          .add(AssetSourceKind, fileAssetSource("game.files", join(dir, "assets")))
          .add(AssetKindKind, { id: "game.text", decode: (b) => new TextDecoder().decode(b) })
          .add(ImporterKind, upper),
    });
    const app = createApp({ plugins: [game], host: nodeHost({ root: dir, threads: false }) });
    await app.start();
    const a = app.assets.load("game.text:a.txt");
    await app.assets.settled();
    app.step(0);
    return [app.assets.get(a), app.assets.info(a).cached];
  };
  expect(await load()).toEqual(["AB", undefined]);
  expect(await readdir(join(dir, ".icicle/cache/imports"))).toEqual([
    expect.stringMatching(/^[0-9a-f]{32}\.bin$/),
  ]);
  expect(await load()).toEqual(["AB", true]);
  expect(runs).toBe(1);
  await rm(dir, { recursive: true });
});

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

test("an image rewritten while it is read is always read whole", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-host-"));
  const image = { width: 64, height: 64, data: new Uint8Array(64 * 64 * 4).fill(7) };
  const path = join(dir, "shot.png");
  const host = nodeHost();
  await host.writeImage?.(path, image);
  const writes = Array.from({ length: 20 }, () => host.writeImage?.(path, image));
  const reads = Array.from({ length: 200 }, async () => decodePng(await readFile(path)));
  const [, read] = await Promise.all([Promise.all(writes), Promise.all(reads)]);
  for (const r of read) expect(r).toEqual(image);
  await rm(dir, { recursive: true });
});
