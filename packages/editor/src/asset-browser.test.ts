// The test stands in for the Host: it builds an App, steps it in real time and serves it to the
// Editor's client.
import {
  type AssetKind,
  AssetKindKind,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  drive,
  type Importer,
  ImporterKind,
  InspectionPlugin,
  memoryAssetSource,
  schema,
  serveInspection,
  stopDriver,
} from "@icicle-engine/core";
import { afterEach, expect, test } from "vitest";
import { assetBrowser, folderTree } from "./asset-browser.ts";

test("Asset Paths make a tree of folders, each with its folders and then its files", () => {
  const tree = folderTree(["a.txt", "notes/b.txt", "notes/deep/c.txt", "notes/d.txt"]);
  expect(tree).toEqual({
    folders: new Map([
      [
        "notes",
        {
          folders: new Map([["deep", { folders: new Map(), files: ["notes/deep/c.txt"] }]]),
          files: ["notes/b.txt", "notes/d.txt"],
        },
      ],
    ]),
    files: ["a.txt"],
  });
});

const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => new TextDecoder().decode(bytes),
};

/** Upper-cases a text file and appends its `suffix`. */
const upper: Importer<{ suffix: string; loud: boolean }> = {
  id: "game.upper",
  version: 1,
  extensions: [".txt"],
  produces: ["game.text"],
  settings: schema.object({ suffix: schema.string(), loud: schema.boolean() }),
  defaults: { suffix: "", loud: true },
  async import(ctx) {
    const source = new TextDecoder().decode(await ctx.read(ctx.path));
    return { "": new TextEncoder().encode(source.toUpperCase() + ctx.settings.suffix) };
  },
};

const stops: (() => void)[] = [];
afterEach(() => {
  for (const stop of stops.splice(0)) stop();
});

async function browse(files: Record<string, string>, ...importers: (typeof upper)[]) {
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(AssetKindKind, text)
        .add(AssetSourceKind, memoryAssetSource("game.files", files))
        .add(ImporterKind, upper);
      for (const i of importers) app.add(ImporterKind, i);
    },
  });
  const app = createApp({ plugins: [InspectionPlugin, game] });
  await app.start();
  drive(app, (step) => setTimeout(() => step(performance.now()), 1));
  stops.push(() => stopDriver(app));
  // The Editor's one connection: asset.changes notifications reach the browser, as in the panel.
  const client = createInspectionClient(
    serveInspection(app, {
      notify: (message) => browser.changed(JSON.parse(message).params.result.events),
    }),
  );
  const browser = assetBrowser(client);
  await client.call("rpc.subscribe", { method: "asset.changes" });
  await browser.load();
  return { app, client, browser };
}

test("the asset browser lists the source files, not their Import Settings files", async () => {
  const { browser } = await browse({
    "notes/a.txt": "ab",
    "notes/a.txt.import.json": "{}",
    "scenes/main.scene.json": "{}",
  });
  expect(browser.paths.value).toEqual(["notes/a.txt", "scenes/main.scene.json"]);
});

test("selecting a file an Importer claims shows its import without requesting its Asset", async () => {
  const { client, browser } = await browse({ "a.txt": "ab" });
  await browser.select("a.txt");
  expect(browser.selected.value).toBe("a.txt");
  expect(browser.importer.value?.id).toBe("game.upper");
  expect(browser.file.value).toEqual({
    path: "a.txt",
    importer: "game.upper@1",
    settings: { suffix: "", loud: true },
    dependencies: ["a.txt"],
    assets: [{ path: "a.txt", kind: "game.text" }],
  });
  expect(await client.call("asset.changes", {})).toEqual({ events: [], cursor: 0 });
});

test("the selected file's Assets show each load and release of theirs that takes effect", async () => {
  const { client, browser } = await browse({ "a.txt": "ab" });
  await browser.select("a.txt");
  await client.call("asset.load", { ref: "game.text:a.txt" });
  await expect
    .poll(() => browser.file.value?.assets)
    .toEqual([{ path: "a.txt", kind: "game.text", state: "ready" }]);
  await client.call("asset.release", { ref: "game.text:a.txt" });
  await expect
    .poll(() => browser.file.value?.assets)
    .toEqual([{ path: "a.txt", kind: "game.text", state: "released" }]);
});

test("changing an Import Setting writes the file's Import Settings and imports the App's Assets of it again", async () => {
  const { app, browser } = await browse({ "a.txt": "ab" });
  const a = app.assets.load("game.text:a.txt");
  await browser.select("a.txt");
  await browser.configure({ suffix: "!" });
  expect(browser.file.value).toMatchObject({
    settings: { suffix: "!", loud: true },
    assets: [{ path: "a.txt", kind: "game.text", state: "ready" }],
  });
  expect(app.assets.get(a)).toBe("AB!");
});

test("an Import Setting changed before the last change's import finished keeps that change", async () => {
  const { browser } = await browse({ "a.txt": "ab" });
  await browser.select("a.txt");
  await Promise.all([browser.configure({ suffix: "!" }), browser.configure({ loud: false })]);
  expect(browser.file.value).toMatchObject({ settings: { suffix: "!", loud: false } });
});

/** Appends its `marks` to a text file. */
const marked = {
  ...upper,
  id: "game.marked",
  extensions: [".marked"],
  settings: schema.object({ marks: schema.array(schema.string()) }),
  defaults: { marks: ["a", "b", "c"] },
} as unknown as typeof upper;

test("changes to items of an array setting keep the other items, even those an agent changed unseen", async () => {
  const { client, browser } = await browse({ "x.marked": "x" }, marked);
  await browser.select("x.marked");
  await client.call("asset.configure", { path: "x.marked", patch: { marks: { 1: "B" } } });
  await Promise.all([
    browser.configure({ marks: { 0: "A" } }),
    browser.configure({ marks: { 2: "C" } }),
  ]);
  expect((await client.call("asset.file", { path: "x.marked" })).settings).toEqual({
    marks: ["A", "B", "C"],
  });
});

test("an Import Setting the Importer rejects shows as the import error until a valid one replaces it", async () => {
  const { app, browser } = await browse({ "a.txt": "ab" });
  app.assets.load("game.text:a.txt");
  await browser.select("a.txt");
  await browser.configure({ suffix: 3 });
  expect(browser.file.value).toMatchObject({
    settings: { suffix: 3 },
    error: expect.stringContaining("suffix"),
    assets: [{ path: "a.txt", kind: "game.text", state: "failed" }],
  });
  await browser.configure({ suffix: "?" });
  expect(browser.file.value).toMatchObject({
    settings: { suffix: "?" },
    assets: [{ path: "a.txt", kind: "game.text", state: "ready" }],
  });
  expect(browser.file.value?.error).toBeUndefined();
});

test("a file that imports to several kinds lists each of its Assets with its kind; a file no Importer claims has no import", async () => {
  const both = {
    ...upper,
    id: "game.both",
    extensions: [".both"],
    produces: ["game.text", "game.count"],
    kindOf: (name: string) => (name === "count" ? "game.count" : "game.text"),
    import: async () => ({ "": new Uint8Array(), count: new Uint8Array() }),
  };
  const { browser } = await browse({ "main.scene.json": "{}", "a.both": "ab" }, both);
  await browser.select("a.both");
  expect(browser.importer.value?.id).toBe("game.both");
  expect(browser.file.value?.assets).toEqual([
    { path: "a.both", kind: "game.text" },
    { path: "a.both#count", kind: "game.count" },
  ]);
  await browser.select("main.scene.json");
  expect(browser.importer.value).toBeUndefined();
  expect(browser.file.value).toEqual({ path: "main.scene.json", assets: [] });
});
