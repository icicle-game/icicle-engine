import { mkdir, mkdtemp, readdir, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { createInspectionClient, type Optional } from "@icicle-engine/core";
import { afterEach, beforeEach, expect, test } from "vitest";
import { type AppHost, type AppHostOptions, createAppHost } from "./app-host.ts";
import { bake } from "./bake.ts";
import { runHeadless } from "./headless.ts";
import { assignProjectIds, checkProjectIds, listAssetIds } from "./project-ids.ts";

const pairGame = pathToFileURL(fileURLToPath(new URL("./test/game-pair.ts", import.meta.url))).href;
const SCENE = "scene1aaaa";
const sceneText = (id: string, text = "") =>
  `${id}format = "icicle.scene@1"\ncomponents = { "game.Label" = 1 }\n${text}`;

let dir: string;
let host: Optional<AppHost>;
beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-asset-ids-"));
});
afterEach(async () => {
  await host?.close();
  host = undefined;
  await rm(dir, { recursive: true, force: true });
});

/** Writes these files under the Project, whose Game imports `.pair` files. */
async function put(files: Record<string, string>) {
  for (const [path, text] of Object.entries(files)) {
    await mkdir(dirname(join(dir, path)), { recursive: true });
    await writeFile(join(dir, path), text);
  }
}

/** A Project whose start Scene has an Asset Id, and a source file and a Scene that have none. */
const project = (extra: Record<string, string> = {}) =>
  put({
    "icicle.toml": `format = "icicle.project@2"\ngame = "icicle.script:gaama1aaaa"\nassets = "assets"\ncode = "src"\nstartScene = "icicle.scene:${SCENE}"\n`,
    "src/game.ts.uid": 'id = "gaama1aaaa"\n',
    "src/game.ts": `export { default } from ${JSON.stringify(pairGame)};\n`,
    "assets/scenes/main.scene.toml": sceneText(
      `id = "${SCENE}"\n`,
      '\n[[entities]]\nid = "start"\n',
    ),
    "assets/scenes/bare.scene.toml": sceneText(""),
    "assets/words.pair": "hello|world",
    ...extra,
  });

/** Every file of the Project's assets and what it holds. */
async function tree() {
  const paths = (await readdir(join(dir, "assets"), { recursive: true, withFileTypes: true }))
    .filter((e) => e.isFile())
    .map((e) => join(e.parentPath, e.name))
    .sort();
  return Promise.all(paths.map(async (p) => [p, await readFile(p, "utf8")]));
}

const open = async (options: Partial<AppHostOptions> = {}) => {
  host = await createAppHost({ game: dir, paused: true, ...options });
  return createInspectionClient(host.connect("main"));
};

test("running and baking a Project give no file an Asset Id, and neither do Apps that play or that agents may only read", async () => {
  await project();
  const before = await tree();

  const result = await runHeadless({ game: dir, frames: 2, log: { write() {} } });
  expect(result.errors).toEqual([]);
  expect((await bake(dir)).problems).toEqual([]);
  expect(await tree()).toEqual(before);

  await open({ mode: "play" });
  await host?.close();
  await open({ mode: "edit", readOnly: true });
  await host?.close();
  expect(await tree()).toEqual(before);
});

test("an App that edits a Project gives its files Asset Ids as it opens, and keeps those they have", async () => {
  await project();
  const client = await open({ mode: "edit" });
  const ids = new Map((await client.call("asset.list")).files.map((f) => [f.path, f.id] as const));
  expect(ids.get("assets/scenes/main.scene.toml")).toBe(SCENE);
  const bare = ids.get("assets/scenes/bare.scene.toml");
  const words = ids.get("assets/words.pair");
  expect(await readFile(join(dir, "assets/scenes/bare.scene.toml"), "utf8")).toBe(
    sceneText(`id = "${bare}"\n`),
  );
  expect(await readFile(join(dir, "assets/words.pair.import.toml"), "utf8")).toBe(
    `id = "${words}"\n`,
  );
  expect((await client.call("asset.broken_refs")).broken).toEqual([]);
});

test("a Scene saved over its file after its id line was lost gets its id back", async () => {
  await project();
  const client = await open({ mode: "edit" });
  const path = "assets/scenes/main.scene.toml";
  await writeFile(join(dir, path), sceneText(""));
  await client.call("scene.save", { path });
  await expect
    .poll(() => readFile(join(dir, path), "utf8"), { timeout: 5000 })
    .toMatch(new RegExp(`^id = "${SCENE}"\n`));
  expect((await client.call("asset.resolve", { ref: path })).id).toBe(SCENE);
});

test("a file imported into a Project has its Asset Id in its Import Settings at once", async () => {
  await project();
  await put({ "outside/more.pair": "a|b" });
  const client = await open({ mode: "play" });
  const { imported } = await client.call("host.import_files", {
    paths: [join(dir, "outside/more.pair")],
    folder: "assets",
  });
  expect(imported.map((f) => f.path)).toEqual(["assets/more.pair"]);
  const { id } = await client.call("asset.resolve", { ref: "assets/more.pair" });
  expect(await readFile(join(dir, "assets/more.pair.import.toml"), "utf8")).toBe(`id = "${id}"\n`);
});

test("a Project's start Scene is found by its Asset Id wherever its file is, with nothing cached", async () => {
  await project();
  await put({
    "assets/levels/first.scene.toml": await readFile(
      join(dir, "assets/scenes/main.scene.toml"),
      "utf8",
    ),
  });
  await rm(join(dir, "assets/scenes"), { recursive: true });
  const client = await open({ mode: "play" });
  expect(await client.call("host.project")).toMatchObject({
    startScene: `icicle.scene:${SCENE}`,
    startScenePath: "assets/levels/first.scene.toml",
  });
  const { scene } = await client.call("scene.save");
  expect(scene?.entities.map((e) => e.id)).toEqual(["start"]);

  await client.call("asset.move", {
    from: "assets/levels/first.scene.toml",
    to: "assets/first.scene.toml",
  });
  expect((await client.call("host.project")).startScenePath).toBe("assets/first.scene.toml");
});

test("a Game moved while its App runs is what a rebuild and a new App run, and one that comes back by its id after a restart", async () => {
  await project();
  const client = await open({ mode: "edit" });
  const { instance } = await client.call("app.info");
  await client.call("asset.move", { from: "src/game.ts", to: "src/app/main.ts" });
  expect(await client.call("host.project")).toMatchObject({
    game: "icicle.script:gaama1aaaa",
    gamePath: "src/app/main.ts",
  });
  expect(await client.call("app.info")).toMatchObject({ instance });
  expect(await client.call("host.rebuild_app", { appId: "main" })).toMatchObject({
    generation: 1,
    game: "src/app/main.ts",
  });
  expect(
    await client.call("host.create_app", { appId: "play", mode: "play", sceneFrom: "main" }),
  ).toMatchObject({ game: "src/app/main.ts", status: "running" });
  await host?.close();
  const again = await open({ mode: "play" });
  expect((await again.call("host.project")).gamePath).toBe("src/app/main.ts");
});

test("a Game named by its path keeps working after it is moved, under its id", async () => {
  await project();
  const text = await readFile(join(dir, "icicle.toml"), "utf8");
  await put({ "icicle.toml": text.replace("gaama1aaaa", "src/game.ts") });
  const client = await open({ mode: "edit" });
  await client.call("asset.move", { from: "src/game.ts", to: "src/main.ts" });
  expect(await client.call("host.rebuild_app", { appId: "main" })).toMatchObject({
    generation: 1,
    game: "src/main.ts",
  });
});

test("of the copies of a file a Project had when it was closed, the one that had its Asset Id last keeps it", async () => {
  const files = {
    "assets/long/original.scene.toml": sceneText('id = "same1aaaaa"\n'),
    "assets/copy.scene.toml": sceneText('id = "same1aaaaa"\n'),
    ".icicle/cache/asset-ids.json": '{ "same1aaaaa": "assets/long/original.scene.toml" }',
  };
  await project(files);
  expect((await checkProjectIds(dir)).filter((p) => p.includes("copy.scene"))).toEqual([
    "assets/copy.scene.toml: is a copy of assets/long/original.scene.toml with its Asset Id.",
  ]);
  expect((await listAssetIds(dir)).find(([id]) => id === "same1aaaaa")).toEqual([
    "same1aaaaa",
    "assets/long/original.scene.toml",
  ]);
  const { changes, problems } = await assignProjectIds(dir, { fix: true });
  expect(problems).toEqual([]);
  expect(changes).toContainEqual(
    expect.stringMatching(
      /^\w{10} assets\/copy\.scene\.toml \(a copy of assets\/long\/original\.scene\.toml\)$/,
    ),
  );

  // Nothing tells them apart without the cache.
  await put(files);
  await rm(join(dir, ".icicle"), { recursive: true });
  expect((await assignProjectIds(dir)).problems).toEqual([
    'assets/copy.scene.toml: has the Asset Id "same1aaaaa" that "assets/long/original.scene.toml" has too.',
  ]);
});

test("a bake fails on a reference by path, on an Asset Id no file has and on one two files have", async () => {
  await project({
    "assets/words.pair.import.toml": 'id = "wards1aaaa"\n',
    "assets/scenes/bare.scene.toml": sceneText(
      'id = "bare1aaaaa"\n',
      [
        '\n[[entities]]\nid = "a"\ncomponents."game.Label" = { text = "game.text:assets/words.pair#left" }',
        '\n[[entities]]\nid = "b"\ncomponents."game.Label" = { text = "game.text:gane1aaaaa" }\n',
      ].join("\n"),
    ),
    "assets/one.scene.toml": sceneText('id = "same1aaaaa"\n'),
    "assets/two.scene.toml": sceneText('id = "same1aaaaa"\n'),
  });
  const { problems } = await bake(dir);
  expect(problems).toEqual([
    'assets/one.scene.toml: "same1aaaaa" is an Asset Id several files have: assets/one.scene.toml, assets/two.scene.toml.',
    'assets/two.scene.toml: "same1aaaaa" is an Asset Id several files have: assets/one.scene.toml, assets/two.scene.toml.',
    'assets/scenes/bare.scene.toml: "game.text:assets/words.pair#left" names a file by its path; write "game.text:wards1aaaa#left".',
    'assets/scenes/bare.scene.toml: "game.text:gane1aaaaa" names an Asset Id no file has.',
  ]);
});
