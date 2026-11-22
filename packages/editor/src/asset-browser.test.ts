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
  const client = createInspectionClient(serveInspection(app));
  const browser = assetBrowser(client);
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

test("selecting a file an Importer claims shows how its Asset was imported", async () => {
  const { browser } = await browse({ "a.txt": "ab" });
  await browser.select("a.txt");
  expect(browser.selected.value).toBe("a.txt");
  expect(browser.importer.value?.id).toBe("game.upper");
  expect(browser.info.value).toMatchObject({
    ref: "game.text:a.txt",
    state: "ready",
    importer: "game.upper@1",
    settings: { suffix: "", loud: true },
    dependencies: ["a.txt"],
  });
});

test("changing an Import Setting writes the file's Import Settings and imports it again", async () => {
  const { app, browser } = await browse({ "a.txt": "ab" });
  await browser.select("a.txt");
  await browser.configure("suffix", "!");
  expect(browser.info.value).toMatchObject({
    state: "ready",
    settings: { suffix: "!", loud: true },
  });
  expect(app.assets.get(browser.info.value?.handle ?? 0)).toBe("AB!");
});

test("an Import Setting changed before the last change's import finished keeps that change", async () => {
  const { browser } = await browse({ "a.txt": "ab" });
  await browser.select("a.txt");
  await Promise.all([browser.configure("suffix", "!"), browser.configure("loud", false)]);
  expect(browser.info.value).toMatchObject({ settings: { suffix: "!", loud: false } });
});

test("an Import Setting the Importer rejects shows as the import error until a valid one replaces it", async () => {
  const { browser } = await browse({ "a.txt": "ab" });
  await browser.select("a.txt");
  await browser.configure("suffix", 3);
  expect(browser.info.value).toMatchObject({
    state: "failed",
    error: expect.stringContaining("suffix"),
  });
  await browser.configure("suffix", "?");
  expect(browser.info.value).toMatchObject({ state: "ready", settings: { suffix: "?" } });
});

test("a file no Importer claims, or one that imports to several kinds, has no import to show", async () => {
  const both = { ...upper, id: "game.both", extensions: [".both"], produces: ["game.text", "x"] };
  const { browser } = await browse({ "main.scene.json": "{}", "a.both": "ab" }, both);
  await browser.select("main.scene.json");
  expect(browser.importer.value).toBeUndefined();
  expect(browser.info.value).toBeUndefined();
  await browser.select("a.both");
  expect(browser.importer.value?.id).toBe("game.both");
  expect(browser.info.value).toBeUndefined();
});
