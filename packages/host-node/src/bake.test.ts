import { createHash } from "node:crypto";
import { mkdir, mkdtemp, readdir, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { importSettingsSuffix, projectText, runScriptText } from "@icicle-engine/core";
import { afterEach, beforeEach, expect, test } from "vitest";
import { bake } from "./bake.ts";
import { projectInputs, runHeadless } from "./headless.ts";
import { imports } from "./test/game-pair.ts";

const fixture = pathToFileURL(fileURLToPath(new URL("./test/game-pair.ts", import.meta.url))).href;

let dir: string;
beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-bake-"));
  imports.count = 0;
});
afterEach(async () => {
  await rm(dir, { recursive: true, force: true });
});

const SCENE = "scene1aaaa";
const PAIR = "wards1aaaa";
const scene = (...refs: string[]) =>
  [
    `id = "${SCENE}"`,
    'format = "icicle.scene@1"',
    'components = { "game.Label" = 1 }',
    ...refs.flatMap((ref, i) => [
      "",
      "[[entities]]",
      `id = "label${i}"`,
      `components."game.Label" = { text = "${ref}" }`,
    ]),
    "",
  ].join("\n");

/** Writes a Project at `root` whose Game is the bake test Game, with these files under `assets/`. */
async function project(root: string, assets: Record<string, string> = {}) {
  const manifest = {
    format: "icicle.project@2",
    game: "icicle.script:gaama1aaaa",
    assets: "assets",
    code: "src",
    startScene: `icicle.scene:${SCENE}`,
  } as const;
  const files = {
    "icicle.toml": projectText(manifest),
    "src/game.ts.uid": 'id = "gaama1aaaa"\n',
    "src/game.ts": `export { default } from ${JSON.stringify(fixture)};\n`,
    ...Object.fromEntries(Object.entries(assets).map(([p, text]) => [`assets/${p}`, text])),
  };
  for (const [path, text] of Object.entries(files)) {
    await mkdir(dirname(join(root, path)), { recursive: true });
    await writeFile(join(root, path), text);
  }
}

const assets = {
  "words.pair": "hello|world",
  [`words.pair${importSettingsSuffix}`]: `id = "${PAIR}"\nfail = false\n`,
  "notes.txt": "plain",
  "scenes/main.scene.toml": scene(
    `game.text:${PAIR}#left`,
    `game.text:${PAIR}#right`,
    "game.text:assets/notes.txt",
  ),
};
/** The Scene as it is baked: its Asset Id is in the Asset Manifest. */
const bakedScene = assets["scenes/main.scene.toml"].replace(/^id = .*/, "");

const contentName = (bytes: Uint8Array | string) =>
  `${createHash("sha256").update(bytes).digest("hex").slice(0, 32)}.bin`;

test("bake writes each imported Asset's Baked Data and each other file as it is, named by content, and the Asset Manifest of them", async () => {
  await project(dir, assets);
  const out = join(dir, "out");
  expect(await bake(dir, { out })).toEqual({ problems: [], assets: 4 });
  const manifest = JSON.parse(await readFile(join(out, "baked", "manifest.json"), "utf8"));
  expect(manifest).toEqual({
    format: "icicle.assetManifest@1",
    assets: {
      "assets/notes.txt": contentName("plain"),
      "assets/scenes/main.scene.toml": contentName(bakedScene),
      "assets/words.pair#left": contentName("hello"),
      "assets/words.pair#right": contentName("world"),
    },
    ids: { "assets/scenes/main.scene.toml": SCENE, "assets/words.pair": PAIR },
  });
  const baked = async (path: string) =>
    readFile(join(out, "baked", manifest.assets[`assets/${path}`]), "utf8");
  expect(await baked("words.pair#left")).toBe("hello");
  expect(await baked("scenes/main.scene.toml")).toBe(bakedScene);
  expect((await readdir(join(out, "baked"))).sort()).toEqual(
    ["manifest.json", ...Object.values(manifest.assets)].sort(),
  );
});

test("bake leaves the Game a build wrote to its Asset Manifest, and gives no code of the Project a file", async () => {
  await project(dir, assets);
  const out = join(dir, "dist");
  await mkdir(join(out, "baked"), { recursive: true });
  await writeFile(
    join(out, "baked", "manifest.json"),
    JSON.stringify({
      format: "icicle.assetManifest@1",
      game: "chunks/game-1.js",
      assets: {},
      ids: {},
    }),
  );
  for (let i = 0; i < 2; i++) {
    expect(await bake(dir, { out })).toEqual({ problems: [], assets: 4 });
    const manifest = JSON.parse(await readFile(join(out, "baked", "manifest.json"), "utf8"));
    expect(manifest.game).toBe("chunks/game-1.js");
    expect(Object.keys(manifest.assets).filter((p) => p.startsWith("src/"))).toEqual([]);
  }
});

test("bake writes to dist under the Project by default", async () => {
  await project(dir, assets);
  await bake(dir);
  expect((await stat(join(dir, "dist", "baked", "manifest.json"))).isFile()).toBe(true);
});

test("a Headless run of the bake's output reaches the World Hash of the Project's run without importing", async () => {
  await project(dir, assets);
  const out = join(dir, "dist");
  await bake(dir, { out });
  // What vite build writes beside the bake: the Project Manifest and the Game.
  await project(out);
  const script = join(dir, "ready.run.toml");
  const ready = (ref: string) => ({
    frame: 1,
    call: "asset.info",
    params: { ref },
    expect: { state: "ready" },
  });
  const steps = ["words.pair#left", "words.pair#right", "notes.txt"].map((p) =>
    ready(`game.text:assets/${p}`),
  );
  await writeFile(script, runScriptText({ format: "icicle.run@1", steps }));
  const run = (game: string) => runHeadless({ game, frames: 3, script, log: { write() {} } });

  const project_ = await run(dir);
  expect(project_.errors).toEqual([]);
  imports.count = 0;
  const released = await run(out);
  expect(released.errors).toEqual([]);
  expect(released.expects.every((e) => e.ok)).toBe(true);
  expect(released.worldHash).toBe(project_.worldHash);
  expect(imports.count).toBe(0);
});

test.each([
  ["not JSON", "{"],
  ["of another format", '{ "format": "icicle.assetManifest@0", "assets": {} }'],
])("a Project whose Asset Manifest is %s fails to open, naming it", async (_, text) => {
  await project(dir, assets);
  await mkdir(join(dir, "baked"));
  await writeFile(join(dir, "baked", "manifest.json"), text);
  await expect(projectInputs({ game: dir })).rejects.toMatchObject({
    kind: "icicle.invalid_input",
    message: expect.stringContaining("baked/manifest.json"),
  });
});

test("a bake writes over a damaged one in the Project itself", async () => {
  await project(dir, assets);
  await mkdir(join(dir, "baked"));
  await writeFile(join(dir, "baked", "manifest.json"), "{");
  expect((await bake(dir, { out: dir })).problems).toEqual([]);
  expect(await projectInputs({ game: dir })).toMatchObject({ baked: true });
});

test("a second bake takes every import from the Import Cache", async () => {
  await project(dir, assets);
  await bake(dir);
  expect(imports.count).toBe(1);
  imports.count = 0;
  expect((await bake(dir)).problems).toEqual([]);
  expect(imports.count).toBe(0);
});

test("bake writes emitted chunks into manifest.chunks without polluting assets, and bakedAssetSource reads them back", async () => {
  await project(dir, {
    ...assets,
    "words.pair": "hello|world|chunk-payload",
  });
  const out = join(dir, "out");
  expect(await bake(dir, { out })).toEqual({ problems: [], assets: 4 });
  const manifest = JSON.parse(await readFile(join(out, "baked", "manifest.json"), "utf8"));
  expect(Object.keys(manifest.assets).sort()).toEqual([
    "assets/notes.txt",
    "assets/scenes/main.scene.toml",
    "assets/words.pair#left",
    "assets/words.pair#right",
  ]);
  expect(manifest.chunks).toEqual({
    "assets/words.pair#extra/page-1.bin": contentName("chunk-payload"),
  });

  // A second warm-cache bake still writes all chunks into the manifest.
  imports.count = 0;
  const out2 = join(dir, "out2");
  expect(await bake(dir, { out: out2 })).toEqual({ problems: [], assets: 4 });
  expect(imports.count).toBe(0);
  const manifest2 = JSON.parse(await readFile(join(out2, "baked", "manifest.json"), "utf8"));
  expect(manifest2.chunks).toEqual(manifest.chunks);

  // Loading through bakedAssetSource + AssetStore.readChunk returns the exact chunk bytes without importing.
  const { AssetsResource, bakedAssetSource, createApp, definePlugin, parseAssetManifest } =
    await import("@icicle-engine/core");
  const { default: game } = await import("./test/game-pair.ts");
  const source = bakedAssetSource(
    "test.baked",
    "assets/",
    (file) => readFile(join(out, "baked", file)),
    () => parseAssetManifest(JSON.stringify(manifest)),
  );
  const app = createApp({
    plugins: [game, definePlugin({ name: "test.source", register: [source] })],
  });
  try {
    await app.start();
    const store = app.world.resource(AssetsResource);
    if (!store) throw new Error("AssetsResource missing");
    const handle = store.load("game.text:assets/words.pair#left");
    await store.settled();
    app.step(0);
    const bytes = await store.readChunk(handle, "extra/page-1.bin");
    expect(new TextDecoder().decode(bytes)).toBe("chunk-payload");
    expect(imports.count).toBe(0);
  } finally {
    await app.dispose();
  }
});

test.each([
  {
    what: "a reference to a missing file",
    files: { "scenes/main.scene.toml": scene("game.text:assets/gone.txt") },
    problem: 'assets/scenes/main.scene.toml: "game.text:assets/gone.txt" names a missing file.',
  },
  {
    what: "a failed import",
    files: {
      "bad.pair": "a|b",
      "scenes/main.scene.toml": scene(),
      [`bad.pair${importSettingsSuffix}`]: "fail = true\n",
    },
    problem: '"assets/bad.pair" failed to import: This pair is set to fail.',
  },
])("bake lists $what as a problem and writes no Asset Manifest", async ({ files, problem }) => {
  await project(dir, files);
  const out = join(dir, "out");
  await mkdir(join(out, "baked"), { recursive: true });
  await writeFile(join(out, "baked", "manifest.json"), "{}");
  const { problems } = await bake(dir, { out });
  expect(problems).toEqual([problem]);
  await expect(stat(join(out, "baked", "manifest.json"))).rejects.toThrow();
});
